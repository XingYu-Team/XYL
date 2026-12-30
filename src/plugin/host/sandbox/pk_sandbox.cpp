/* PluginKit host - sandbox B layer: install/uninstall and the hook detours.
 *
 * SPEC.md section 14.  The eight targets of 14.3 are implemented here:
 *
 *   CreateProcessW / CreateProcessAsUserW   deny unless allow_process
 *   CreateFileW / DeleteFileW / MoveFileExW redirect writes outside write_allow
 *   RegCreateKeyExW / RegSetValueExW / RegDeleteKeyW  deny outside HKCU\Software\PluginKit
 *   WriteProcessMemory / CreateRemoteThread deny
 *   SetWindowsHookExW                       deny
 *   LoadLibraryW / LoadLibraryExW           audit only
 *   socket / connect                        audit (deny when deny_net = 1)
 *
 * Two rules that are easy to break and are therefore spelled out:
 *
 *  1. NO RECURSION.  Every detour calls the original *through its trampoline*
 *     (g_real*), never the public name - the public name is what we patched.
 *     The redirect helpers below use CreateDirectoryW and plain string work
 *     only: no PathFileExists / GetFileAttributes / pk::MakeDirs, all of which
 *     can end up in CreateFileW and would re-enter the hook.
 *  2. audit_only = 1 changes nothing but the log.  Each detour computes the
 *     decision first, logs it, and then takes the "real call with the original
 *     arguments" branch.
 */
#include "pk_sandbox_internal.h"

#include <windows.h>

#include <stdio.h>
#include <string.h>

#include <string>
#include <vector>

#include "pk_hook.h"
#include "pk_log.h"
#include "pk_platform.h"
#include "pk_policy.h"

namespace pkhost {
namespace sandbox {

/* ------------------------------------------------------------------ state */

SandboxState::SandboxState() : active(false), dirReady(false) {}

SandboxState& State() {
  static SandboxState s;
  return s;
}

std::wstring ToWide(const std::string& utf8) {
  if (utf8.empty()) return std::wstring();
  const int need = ::MultiByteToWideChar(CP_UTF8, 0, utf8.c_str(), (int)utf8.size(), NULL, 0);
  if (need <= 0) return std::wstring();
  std::vector<wchar_t> buf((size_t)need, L'\0');
  ::MultiByteToWideChar(CP_UTF8, 0, utf8.c_str(), (int)utf8.size(), &buf[0], need);
  return std::wstring(&buf[0], (size_t)need);
}

std::string ToUtf8(const std::wstring& wide) {
  if (wide.empty()) return std::string();
  const int need = ::WideCharToMultiByte(CP_UTF8, 0, wide.c_str(), (int)wide.size(),
                                        NULL, 0, NULL, NULL);
  if (need <= 0) return std::string();
  std::vector<char> buf((size_t)need, '\0');
  ::WideCharToMultiByte(CP_UTF8, 0, wide.c_str(), (int)wide.size(), &buf[0], need, NULL, NULL);
  return std::string(&buf[0], (size_t)need);
}

std::wstring NormalizeForMatch(const std::wstring& path) {
  std::wstring out(path);
  for (size_t i = 0; i < out.size(); ++i) {
    if (out[i] == L'/') {
      out[i] = L'\\';
    } else if (out[i] >= L'A' && out[i] <= L'Z') {
      out[i] = (wchar_t)(out[i] - L'A' + L'a');
    }
  }
  return out;
}

bool StartsWithNoCase(const std::wstring& path, const std::wstring& prefix) {
  if (prefix.empty()) return false;
  if (path.size() < prefix.size()) return false;
  return path.compare(0, prefix.size(), prefix) == 0;
}

std::wstring ExpandPathSetting(const std::string& rawUtf8) {
  /* Already expanded by SandboxPolicyFromValue (it knows <exeDir> and <id>);
   * this is only normalisation. */
  return NormalizeForMatch(ToWide(rawUtf8));
}

std::wstring ParentDirOf(const std::wstring& path) {
  /* Skip a trailing separator so "C:\a\b\" gives "C:\a\". */
  size_t end = path.size();
  while (end > 0 && (path[end - 1] == L'\\' || path[end - 1] == L'/')) --end;
  const size_t cut = path.find_last_of(L"\\/", end == 0 ? 0 : end - 1);
  if (cut == std::wstring::npos) return std::wstring();
  return path.substr(0, cut + 1);
}

bool EnsureDirectoryTree(const std::wstring& dir) {
  if (dir.empty()) return false;
  std::wstring path = dir;
  while (path.size() > 3 && (path[path.size() - 1] == L'\\' || path[path.size() - 1] == L'/')) {
    path.erase(path.size() - 1);
  }
  size_t i = 0;
  if (path.size() >= 2 && path[1] == L':') i = 2;
  while (i < path.size() && (path[i] == L'\\' || path[i] == L'/')) ++i;

  for (;;) {
    const size_t sep = path.find_first_of(L"\\/", i);
    const std::wstring part = (sep == std::wstring::npos) ? path : path.substr(0, sep);
    if (part.size() > 1) { /* skip a bare "C:" */
      if (!::CreateDirectoryW(part.c_str(), NULL)) {
        const DWORD e = ::GetLastError();
        if (e != ERROR_ALREADY_EXISTS && e != ERROR_ACCESS_DENIED) {
          pk::LogW("沙箱 B 层: 建目录失败 '%s' (%s)", ToUtf8(part).c_str(),
                   pk::LastErrorText(e).c_str());
          return false;
        }
        if (e == ERROR_ACCESS_DENIED) {
          pk::LogW("沙箱 B 层: 建目录被拒绝 '%s' (%s)", ToUtf8(part).c_str(),
                   pk::LastErrorText(e).c_str());
        }
      }
    }
    if (sep == std::wstring::npos) break;
    i = sep + 1;
    while (i < path.size() && (path[i] == L'\\' || path[i] == L'/')) ++i;
    if (i >= path.size()) break;
  }
  return true;
}

std::wstring SandboxRoot() {
  SandboxState& st = State();
  if (!st.root.empty()) {
    if (!st.dirReady) st.dirReady = EnsureDirectoryTree(st.root);
    return st.root;
  }
  std::wstring base = ToWide(st.policy.exeDir);
  if (base.empty()) base = ToWide(pk::ExeDirectory());
  if (!base.empty() && base[base.size() - 1] != L'\\' && base[base.size() - 1] != L'/') {
    base.push_back(L'\\');
  }
  std::wstring id = ToWide(st.policy.pluginId);
  if (id.empty()) id = L"plugin";
  st.root = base + L"sandbox\\" + id + L"\\";
  for (size_t i = 0; i < st.root.size(); ++i) {
    if (st.root[i] == L'/') st.root[i] = L'\\';
  }
  st.dirReady = EnsureDirectoryTree(st.root);
  if (!st.dirReady) {
    pk::LogE("沙箱 B 层: 无法创建沙箱目录 '%s'，重定向写入可能失败",
             ToUtf8(st.root).c_str());
  }
  return st.root;
}

std::wstring RedirectTargetFor(const std::wstring& original) {
  const std::wstring root = SandboxRoot();
  std::wstring p = original;

  /* Different volumes / UNC roots must not collide inside one directory. */
  std::wstring tag;
  std::wstring rest;
  if (p.size() >= 2 && p[1] == L':') {
    tag += p[0];
    tag += L'_';
    rest = p.substr(2);
    if (!rest.empty() && (rest[0] == L'\\' || rest[0] == L'/')) rest.erase(0, 1);
  } else if (p.size() >= 2 && p[0] == L'\\' && p[1] == L'\\') {
    tag = L"UNC_";
    rest = p.substr(2);
    for (size_t i = 0; i < rest.size(); ++i) {
      if (rest[i] == L'\\' || rest[i] == L'/' || rest[i] == L':') rest[i] = L'_';
    }
  } else {
    rest = p;
  }

  for (size_t i = 0; i < rest.size(); ++i) {
    if (rest[i] == L'/') rest[i] = L'\\';
  }
  size_t lead = 0;
  while (lead < rest.size() && rest[lead] == L'\\') ++lead;
  rest = rest.substr(lead);

  /* ".." would climb out of the sandbox directory: neutralise those path
   * components (the plugin still gets a working file, just a flatter tree). */
  std::wstring safe;
  size_t at = 0;
  while (at <= rest.size()) {
    const size_t sep = rest.find(L'\\', at);
    const std::wstring comp =
        (sep == std::wstring::npos) ? rest.substr(at) : rest.substr(at, sep - at);
    if (comp == L"..") {
      safe += L"__up__";
    } else if (comp == L".") {
      safe += L"__dot__";
    } else {
      safe += comp;
    }
    if (sep == std::wstring::npos) break;
    safe += L'\\';
    at = sep + 1;
  }

  return root + tag + safe;
}

bool IsDeviceOrPipePath(const std::wstring& path) {
  if (path.empty()) return false;
  const std::wstring norm = NormalizeForMatch(path);
  if (norm.size() >= 4 && norm[0] == L'\\' && norm[1] == L'\\' &&
      (norm[2] == L'.' || norm[2] == L'?') && norm[3] == L'\\') {
    return true; /* \\\\.\\pipe\\, \\\\?\\c: ... */
  }
  /* Bare DOS device names. */
  const size_t cut = norm.find_last_of(L"\\/");
  std::wstring base = (cut == std::wstring::npos) ? norm : norm.substr(cut + 1);
  const size_t dot = base.find(L'.');
  if (dot != std::wstring::npos) base = base.substr(0, dot);
  static const wchar_t* kDevices[] = {L"con", L"nul", L"aux", L"prn", L"conin$", L"conout$"};
  for (size_t i = 0; i < sizeof(kDevices) / sizeof(kDevices[0]); ++i) {
    if (base == kDevices[i]) return true;
  }
  if (base.size() == 4 && (base.compare(0, 3, L"com") == 0 || base.compare(0, 3, L"lpt") == 0) &&
      base[3] >= L'1' && base[3] <= L'9') {
    return true;
  }
  return false;
}

void AuditInfo(const char* api, const std::string& detail) {
  pk::LogI("沙箱 B 层: %s %s", api, detail.c_str());
}
void AuditDebug(const char* api, const std::string& detail) {
  pk::LogD("沙箱 B 层: %s %s", api, detail.c_str());
}
void AuditWarn(const char* api, const std::string& detail) {
  pk::LogW("沙箱 B 层: %s %s", api, detail.c_str());
}

} /* namespace sandbox */
} /* namespace pkhost */

/* ====================================================================== */
/* detours                                                                */
/* ====================================================================== */

namespace pkhost {
namespace sandbox {

namespace {

typedef HANDLE(WINAPI* PfnCreateFileW)(LPCWSTR, DWORD, DWORD, LPSECURITY_ATTRIBUTES, DWORD,
                                       DWORD, HANDLE);
typedef BOOL(WINAPI* PfnDeleteFileW)(LPCWSTR);
typedef BOOL(WINAPI* PfnMoveFileExW)(LPCWSTR, LPCWSTR, DWORD);
typedef BOOL(WINAPI* PfnCreateProcessW)(LPCWSTR, LPWSTR, LPSECURITY_ATTRIBUTES,
                                        LPSECURITY_ATTRIBUTES, BOOL, DWORD, LPVOID, LPCWSTR,
                                        LPSTARTUPINFOW, LPPROCESS_INFORMATION);
typedef BOOL(WINAPI* PfnCreateProcessAsUserW)(HANDLE, LPCWSTR, LPWSTR, LPSECURITY_ATTRIBUTES,
                                              LPSECURITY_ATTRIBUTES, BOOL, DWORD, LPVOID,
                                              LPCWSTR, LPSTARTUPINFOW, LPPROCESS_INFORMATION);
typedef LONG(WINAPI* PfnRegCreateKeyExW)(HKEY, LPCWSTR, DWORD, LPWSTR, DWORD, REGSAM,
                                         LPSECURITY_ATTRIBUTES, PHKEY, LPDWORD);
typedef LONG(WINAPI* PfnRegSetValueExW)(HKEY, LPCWSTR, DWORD, DWORD, const BYTE*, DWORD);
typedef LONG(WINAPI* PfnRegDeleteKeyW)(HKEY, LPCWSTR);
typedef BOOL(WINAPI* PfnWriteProcessMemory)(HANDLE, LPVOID, LPCVOID, SIZE_T, SIZE_T*);
typedef HANDLE(WINAPI* PfnCreateRemoteThread)(HANDLE, LPSECURITY_ATTRIBUTES, SIZE_T,
                                              LPTHREAD_START_ROUTINE, LPVOID, DWORD, LPDWORD);
typedef HHOOK(WINAPI* PfnSetWindowsHookExW)(int, HOOKPROC, HINSTANCE, DWORD);
typedef HMODULE(WINAPI* PfnLoadLibraryW)(LPCWSTR);
typedef HMODULE(WINAPI* PfnLoadLibraryExW)(LPCWSTR, HANDLE, DWORD);
/* SOCKET is an unsigned pointer-sized integer and the sockaddr argument is a
 * pointer; spelled without the winsock headers to keep this translation unit
 * free of the winsock2.h-before-windows.h ordering trap. */
typedef UINT_PTR(WINAPI* PfnSocket)(int, int, int);
typedef int(WINAPI* PfnConnect)(UINT_PTR, const void*, int);

PfnCreateFileW        g_realCreateFileW = NULL;
PfnDeleteFileW        g_realDeleteFileW = NULL;
PfnMoveFileExW        g_realMoveFileExW = NULL;
PfnCreateProcessW     g_realCreateProcessW = NULL;
PfnCreateProcessAsUserW g_realCreateProcessAsUserW = NULL;
PfnRegCreateKeyExW    g_realRegCreateKeyExW = NULL;
PfnRegSetValueExW     g_realRegSetValueExW = NULL;
PfnRegDeleteKeyW      g_realRegDeleteKeyW = NULL;
PfnWriteProcessMemory g_realWriteProcessMemory = NULL;
PfnCreateRemoteThread g_realCreateRemoteThread = NULL;
PfnSetWindowsHookExW  g_realSetWindowsHookExW = NULL;
PfnLoadLibraryW       g_realLoadLibraryW = NULL;
PfnLoadLibraryExW     g_realLoadLibraryExW = NULL;
PfnSocket             g_realSocket = NULL;
PfnConnect            g_realConnect = NULL;

/* void* <-> function pointer without a C4191 "unsafe conversion" warning. */
template <typename FnT>
FnT AsFn(void* p) {
  FnT fn = NULL;
  if (p != NULL) memcpy(&fn, &p, sizeof(fn));
  return fn;
}

std::wstring WithLongPathPrefix(const std::wstring& p) {
  if (p.size() < 240) return p;
  if (p.size() >= 4 && p[0] == L'\\' && p[1] == L'\\' && p[2] == L'?' && p[3] == L'\\') return p;
  return std::wstring(L"\\\\?\\") + p;
}

/* First token of a command line, used when CreateProcessW got
 * lpApplicationName = NULL. */
std::wstring FirstCommandToken(LPCWSTR cmdLine) {
  if (cmdLine == NULL) return std::wstring();
  std::wstring s(cmdLine);
  size_t i = 0;
  while (i < s.size() && (s[i] == L' ' || s[i] == L'\t')) ++i;
  if (i < s.size() && s[i] == L'"') {
    ++i;
    const size_t end = s.find(L'"', i);
    return (end == std::wstring::npos) ? s.substr(i) : s.substr(i, end - i);
  }
  const size_t end = s.find_first_of(L" \t", i);
  return (end == std::wstring::npos) ? s.substr(i) : s.substr(i, end - i);
}

/* Every audit line carries the SPEC 14.3/14.4 action word as an ASCII tag
 * (`[redirect]` / `[deny]` / `[audit]`), because that vocabulary is the
 * contract the tests grep for; the Chinese text after it is for humans. */
std::string Tag(const char* action) {
  std::string s = "[";
  s += action;
  s += "]";
  if (State().policy.auditOnly) s += "[audit_only]";
  s += " ";
  return s;
}

/* ------------------------------------------------------------------ files */

HANDLE WINAPI DetourCreateFileW(LPCWSTR lpFileName, DWORD dwDesiredAccess, DWORD dwShareMode,
                                LPSECURITY_ATTRIBUTES lpSecurityAttributes,
                                DWORD dwCreationDisposition, DWORD dwFlagsAndAttributes,
                                HANDLE hTemplateFile) {
  PfnCreateFileW real = g_realCreateFileW;
  if (real == NULL) {
    ::SetLastError(ERROR_CALL_NOT_IMPLEMENTED);
    return INVALID_HANDLE_VALUE;
  }
  if (lpFileName == NULL) {
    return real(lpFileName, dwDesiredAccess, dwShareMode, lpSecurityAttributes,
                dwCreationDisposition, dwFlagsAndAttributes, hTemplateFile);
  }

  const std::wstring path(lpFileName);

  if (!IsWriteIntent(dwDesiredAccess, dwCreationDisposition)) {
    /* Read intent: audited only, never redirected (SPEC 14.3). */
    AuditDebug("CreateFileW", Tag("audit") + "[read] " + ToUtf8(path));
    return real(lpFileName, dwDesiredAccess, dwShareMode, lpSecurityAttributes,
                dwCreationDisposition, dwFlagsAndAttributes, hTemplateFile);
  }

  const FileDecision d = DecideFileWrite(path);
  if (d.kind == FileDecision::kPass) {
    AuditDebug("CreateFileW", Tag("allow") + "[write] " + ToUtf8(path));
    return real(lpFileName, dwDesiredAccess, dwShareMode, lpSecurityAttributes,
                dwCreationDisposition, dwFlagsAndAttributes, hTemplateFile);
  }

  if (d.kind == FileDecision::kDeny) {
    AuditInfo("CreateFileW",
              Tag("deny") + "拒绝写入(whitelist): " + ToUtf8(path));
    if (!State().policy.auditOnly) {
      ::SetLastError(ERROR_ACCESS_DENIED);
      return INVALID_HANDLE_VALUE;
    }
    return real(lpFileName, dwDesiredAccess, dwShareMode, lpSecurityAttributes,
                dwCreationDisposition, dwFlagsAndAttributes, hTemplateFile);
  }

  AuditInfo("CreateFileW", Tag("redirect") + "写入重定向: 原=" + ToUtf8(path) +
                              " 实际=" + ToUtf8(d.target));
  if (State().policy.auditOnly) {
    return real(lpFileName, dwDesiredAccess, dwShareMode, lpSecurityAttributes,
                dwCreationDisposition, dwFlagsAndAttributes, hTemplateFile);
  }

  EnsureDirectoryTree(ParentDirOf(d.target));
  const std::wstring callPath = WithLongPathPrefix(d.target);
  return real(callPath.c_str(), dwDesiredAccess, dwShareMode, lpSecurityAttributes,
              dwCreationDisposition, dwFlagsAndAttributes, hTemplateFile);
}

BOOL WINAPI DetourDeleteFileW(LPCWSTR lpFileName) {
  PfnDeleteFileW real = g_realDeleteFileW;
  if (real == NULL) {
    ::SetLastError(ERROR_CALL_NOT_IMPLEMENTED);
    return FALSE;
  }
  if (lpFileName == NULL) return real(lpFileName);

  const std::wstring path(lpFileName);
  const FileDecision d = DecideFileWrite(path);
  if (d.kind == FileDecision::kPass) return real(lpFileName);

  if (d.kind == FileDecision::kDeny) {
    AuditInfo("DeleteFileW", Tag("deny") + "拒绝删除(whitelist): " + ToUtf8(path));
    if (!State().policy.auditOnly) {
      ::SetLastError(ERROR_ACCESS_DENIED);
      return FALSE;
    }
    return real(lpFileName);
  }

  AuditInfo("DeleteFileW", Tag("redirect") + "删除重定向: 原=" + ToUtf8(path) +
                               " 实际=" + ToUtf8(d.target));
  if (State().policy.auditOnly) return real(lpFileName);
  const std::wstring callPath = WithLongPathPrefix(d.target);
  return real(callPath.c_str());
}

BOOL WINAPI DetourMoveFileExW(LPCWSTR lpExistingFileName, LPCWSTR lpNewFileName, DWORD dwFlags) {
  PfnMoveFileExW real = g_realMoveFileExW;
  if (real == NULL) {
    ::SetLastError(ERROR_CALL_NOT_IMPLEMENTED);
    return FALSE;
  }
  if (lpExistingFileName == NULL || lpNewFileName == NULL) {
    return real(lpExistingFileName, lpNewFileName, dwFlags);
  }

  const std::wstring from(lpExistingFileName);
  const std::wstring to(lpNewFileName);
  const FileDecision dFrom = DecideFileWrite(from);
  const FileDecision dTo = DecideFileWrite(to);

  if (dFrom.kind == FileDecision::kDeny || dTo.kind == FileDecision::kDeny) {
    AuditInfo("MoveFileExW", Tag("deny") + "拒绝移动(whitelist): " +
                                 ToUtf8(from) + " -> " + ToUtf8(to));
    if (!State().policy.auditOnly) {
      ::SetLastError(ERROR_ACCESS_DENIED);
      return FALSE;
    }
    return real(lpExistingFileName, lpNewFileName, dwFlags);
  }
  if (dFrom.kind == FileDecision::kPass && dTo.kind == FileDecision::kPass) {
    return real(lpExistingFileName, lpNewFileName, dwFlags);
  }

  const std::wstring realFrom = (dFrom.kind == FileDecision::kRedirect) ? dFrom.target : from;
  const std::wstring realTo = (dTo.kind == FileDecision::kRedirect) ? dTo.target : to;
  AuditInfo("MoveFileExW", Tag("redirect") + "移动重定向: 原=" + ToUtf8(from) +
                               "->" + ToUtf8(to) + " 实际=" + ToUtf8(realFrom) + "->" +
                               ToUtf8(realTo));
  if (State().policy.auditOnly) return real(lpExistingFileName, lpNewFileName, dwFlags);

  EnsureDirectoryTree(ParentDirOf(realTo));
  const std::wstring p1 = WithLongPathPrefix(realFrom);
  const std::wstring p2 = WithLongPathPrefix(realTo);
  return real(p1.c_str(), p2.c_str(), dwFlags);
}

/* --------------------------------------------------------------- processes */

BOOL WINAPI DetourCreateProcessW(LPCWSTR lpApplicationName, LPWSTR lpCommandLine,
                                 LPSECURITY_ATTRIBUTES lpProcessAttributes,
                                 LPSECURITY_ATTRIBUTES lpThreadAttributes, BOOL bInheritHandles,
                                 DWORD dwCreationFlags, LPVOID lpEnvironment,
                                 LPCWSTR lpCurrentDirectory, LPSTARTUPINFOW lpStartupInfo,
                                 LPPROCESS_INFORMATION lpProcessInformation) {
  PfnCreateProcessW real = g_realCreateProcessW;
  if (real == NULL) {
    ::SetLastError(ERROR_CALL_NOT_IMPLEMENTED);
    return FALSE;
  }
  const std::wstring image = (lpApplicationName != NULL)
                                 ? std::wstring(lpApplicationName)
                                 : FirstCommandToken(lpCommandLine);
  if (!DecideProcessAllowed(image)) {
    AuditInfo("CreateProcessW", Tag("deny") + "拒绝启动进程: " + ToUtf8(image) +
                                    "（不在 allow_process 内）");
    if (!State().policy.auditOnly) {
      ::SetLastError(ERROR_ACCESS_DENIED);
      return FALSE;
    }
  } else {
    AuditDebug("CreateProcessW", Tag("allow") + ToUtf8(image));
  }
  return real(lpApplicationName, lpCommandLine, lpProcessAttributes, lpThreadAttributes,
              bInheritHandles, dwCreationFlags, lpEnvironment, lpCurrentDirectory,
              lpStartupInfo, lpProcessInformation);
}

BOOL WINAPI DetourCreateProcessAsUserW(HANDLE hToken, LPCWSTR lpApplicationName,
                                       LPWSTR lpCommandLine,
                                       LPSECURITY_ATTRIBUTES lpProcessAttributes,
                                       LPSECURITY_ATTRIBUTES lpThreadAttributes,
                                       BOOL bInheritHandles, DWORD dwCreationFlags,
                                       LPVOID lpEnvironment, LPCWSTR lpCurrentDirectory,
                                       LPSTARTUPINFOW lpStartupInfo,
                                       LPPROCESS_INFORMATION lpProcessInformation) {
  PfnCreateProcessAsUserW real = g_realCreateProcessAsUserW;
  if (real == NULL) {
    ::SetLastError(ERROR_CALL_NOT_IMPLEMENTED);
    return FALSE;
  }
  const std::wstring image = (lpApplicationName != NULL)
                                 ? std::wstring(lpApplicationName)
                                 : FirstCommandToken(lpCommandLine);
  if (!DecideProcessAllowed(image)) {
    AuditInfo("CreateProcessAsUserW", Tag("deny") + "拒绝启动进程: " +
                                          ToUtf8(image) + "（不在 allow_process 内）");
    if (!State().policy.auditOnly) {
      ::SetLastError(ERROR_ACCESS_DENIED);
      return FALSE;
    }
  } else {
    AuditDebug("CreateProcessAsUserW", Tag("allow") + ToUtf8(image));
  }
  return real(hToken, lpApplicationName, lpCommandLine, lpProcessAttributes, lpThreadAttributes,
              bInheritHandles, dwCreationFlags, lpEnvironment, lpCurrentDirectory,
              lpStartupInfo, lpProcessInformation);
}

/* -------------------------------------------------------------- registry */

/* An already-open key handle carries no path, so the policy needs the real key
 * name.  ntdll!NtQueryKey is used directly: it is NOT one of the hooked APIs
 * (and not a wrapper around any of them), so there is no recursion. */
typedef LONG(NTAPI* PfnNtQueryKey)(HANDLE, int, void*, ULONG, PULONG);

const int kNtKeyNameInformation = 3; /* KEY_INFORMATION_CLASS::KeyNameInformation */

bool QueryKeyPath(HKEY key, std::wstring* out) {
  PfnNtQueryKey fn = NULL;
  HMODULE ntdll = ::GetModuleHandleW(L"ntdll.dll");
  if (ntdll == NULL) return false;
  fn = (PfnNtQueryKey)::GetProcAddress(ntdll, "NtQueryKey");
  if (fn == NULL) return false;

  unsigned char buf[2048];
  ULONG got = 0;
  const LONG st = fn((HANDLE)key, kNtKeyNameInformation, buf, (ULONG)sizeof(buf), &got);
  if (st < 0) return false;
  ULONG nameLen = 0;
  memcpy(&nameLen, buf, sizeof(nameLen));
  if (nameLen == 0 || nameLen > sizeof(buf) - sizeof(ULONG)) return false;
  out->assign((const wchar_t*)(buf + sizeof(ULONG)), (size_t)(nameLen / sizeof(wchar_t)));
  return true;
}

/* "\Registry\User\S-1-5-...\Software\PluginKit\Sub" -> allowed.
 * Anything else (other hives, other software keys) -> refused. */
bool OpenKeyAllowed(HKEY key, const wchar_t* subKey) {
  const bool wellKnown =
      key == HKEY_CURRENT_USER || key == (HKEY)(ULONG_PTR)0x80000001 ||
      key == HKEY_LOCAL_MACHINE || key == HKEY_CLASSES_ROOT || key == HKEY_USERS ||
      key == HKEY_CURRENT_CONFIG;
  if (wellKnown) return DecideRegistryAllowed(key, subKey);

  std::wstring base;
  if (!QueryKeyPath(key, &base)) return false;
  std::wstring full = NormalizeForMatch(base);
  if (subKey != NULL && subKey[0] != L'\0') {
    full += L"\\";
    full += NormalizeForMatch(std::wstring(subKey));
  }
  static const std::wstring kHive(L"\\registry\\user\\");
  static const std::wstring kUnder(L"\\software\\pluginkit");
  if (!StartsWithNoCase(full, kHive)) return false;
  return full.find(kUnder) != std::wstring::npos;
}

std::string RegistryDetail(HKEY key, const wchar_t* subKey) {
  std::wstring base;
  std::string text = "[";
  if (QueryKeyPath(key, &base)) {
    text += ToUtf8(base);
  } else {
    text += "key=?";
  }
  text += "]+";
  text += (subKey != NULL) ? ToUtf8(std::wstring(subKey)) : std::string("(null)");
  return text;
}

LONG WINAPI DetourRegCreateKeyExW(HKEY hKey, LPCWSTR lpSubKey, DWORD Reserved, LPWSTR lpClass,
                                  DWORD dwOptions, REGSAM samDesired,
                                  LPSECURITY_ATTRIBUTES lpSecurityAttributes,
                                  PHKEY phkResult, LPDWORD lpdwDisposition) {
  PfnRegCreateKeyExW real = g_realRegCreateKeyExW;
  if (real == NULL) return ERROR_CALL_NOT_IMPLEMENTED;
  if (!OpenKeyAllowed(hKey, lpSubKey)) {
    AuditInfo("RegCreateKeyExW", Tag("deny") + "拒绝创建/打开注册表键: " +
                                    RegistryDetail(hKey, lpSubKey));
    if (!State().policy.auditOnly) {
      if (phkResult != NULL) *phkResult = NULL;
      if (lpdwDisposition != NULL) *lpdwDisposition = 0;
      return ERROR_ACCESS_DENIED;
    }
  }
  return real(hKey, lpSubKey, Reserved, lpClass, dwOptions, samDesired, lpSecurityAttributes,
              phkResult, lpdwDisposition);
}

LONG WINAPI DetourRegSetValueExW(HKEY hKey, LPCWSTR lpValueName, DWORD Reserved, DWORD dwType,
                                 const BYTE* lpData, DWORD cbData) {
  PfnRegSetValueExW real = g_realRegSetValueExW;
  if (real == NULL) return ERROR_CALL_NOT_IMPLEMENTED;
  /* The key handle was already opened (and judged) by RegCreateKeyExW /
   * RegOpenKeyExW; this just re-checks where it lives. */
  if (!OpenKeyAllowed(hKey, NULL)) {
    AuditInfo("RegSetValueExW", Tag("deny") + "拒绝写注册表值: " +
                                   RegistryDetail(hKey, lpValueName));
    if (!State().policy.auditOnly) return ERROR_ACCESS_DENIED;
  }
  return real(hKey, lpValueName, Reserved, dwType, lpData, cbData);
}

LONG WINAPI DetourRegDeleteKeyW(HKEY hKey, LPCWSTR lpSubKey) {
  PfnRegDeleteKeyW real = g_realRegDeleteKeyW;
  if (real == NULL) return ERROR_CALL_NOT_IMPLEMENTED;
  if (!OpenKeyAllowed(hKey, lpSubKey)) {
    AuditInfo("RegDeleteKeyW", Tag("deny") + "拒绝删除注册表键: " +
                                  RegistryDetail(hKey, lpSubKey));
    if (!State().policy.auditOnly) return ERROR_ACCESS_DENIED;
  }
  return real(hKey, lpSubKey);
}

/* ------------------------------------------------ cross-process machinery */

BOOL WINAPI DetourWriteProcessMemory(HANDLE hProcess, LPVOID lpBaseAddress, LPCVOID lpBuffer,
                                     SIZE_T nSize, SIZE_T* lpNumberOfBytesWritten) {
  PfnWriteProcessMemory real = g_realWriteProcessMemory;
  if (real == NULL) {
    ::SetLastError(ERROR_CALL_NOT_IMPLEMENTED);
    return FALSE;
  }
  /* SPEC 14.3 lists this target as "deny" without carving out the self case.
   * Denying self-writes too keeps the rule simple and auditable; a plugin that
   * legitimately patches its own image would need [sandbox] audit_only = 1. */
  AuditInfo("WriteProcessMemory", Tag("deny") + "拒绝写入进程内存 (target=" +
                                     (hProcess == ::GetCurrentProcess() ? "self" : "other") +
                                     ")");
  if (State().policy.auditOnly) {
    return real(hProcess, lpBaseAddress, lpBuffer, nSize, lpNumberOfBytesWritten);
  }
  ::SetLastError(ERROR_ACCESS_DENIED);
  return FALSE;
}

HANDLE WINAPI DetourCreateRemoteThread(HANDLE hProcess, LPSECURITY_ATTRIBUTES lpThreadAttributes,
                                       SIZE_T dwStackSize, LPTHREAD_START_ROUTINE lpStartAddress,
                                       LPVOID lpParameter, DWORD dwCreationFlags,
                                       LPDWORD lpThreadId) {
  PfnCreateRemoteThread real = g_realCreateRemoteThread;
  if (real == NULL) {
    ::SetLastError(ERROR_CALL_NOT_IMPLEMENTED);
    return NULL;
  }
  AuditInfo("CreateRemoteThread", Tag("deny") + "拒绝创建远程线程 (target=" +
                                     (hProcess == ::GetCurrentProcess() ? "self" : "other") +
                                     ")");
  if (State().policy.auditOnly) {
    return real(hProcess, lpThreadAttributes, dwStackSize, lpStartAddress, lpParameter,
                dwCreationFlags, lpThreadId);
  }
  ::SetLastError(ERROR_ACCESS_DENIED);
  return NULL;
}

HHOOK WINAPI DetourSetWindowsHookExW(int idHook, HOOKPROC lpfn, HINSTANCE hMod, DWORD dwThreadId) {
  PfnSetWindowsHookExW real = g_realSetWindowsHookExW;
  if (real == NULL) {
    ::SetLastError(ERROR_CALL_NOT_IMPLEMENTED);
    return NULL;
  }
  /* A thread-local hook (dwThreadId != 0) only affects the caller's own thread;
   * a global hook (dwThreadId == 0) is what the policy refuses. */
  if (dwThreadId == 0) {
    char detail[128];
    sprintf_s(detail, sizeof(detail), "拒绝安装全局钩子 (idHook=%d)", idHook);
    AuditInfo("SetWindowsHookExW", Tag("deny") + detail);
    if (!State().policy.auditOnly) {
      ::SetLastError(ERROR_ACCESS_DENIED);
      return NULL;
    }
    return real(idHook, lpfn, hMod, dwThreadId);
  }
  return real(idHook, lpfn, hMod, dwThreadId);
}

/* ------------------------------------------------------------ load / net */

HMODULE WINAPI DetourLoadLibraryW(LPCWSTR lpLibFileName) {
  PfnLoadLibraryW real = g_realLoadLibraryW;
  if (real == NULL) {
    ::SetLastError(ERROR_CALL_NOT_IMPLEMENTED);
    return NULL;
  }
  AuditDebug("LoadLibraryW", Tag("audit") + (lpLibFileName ? ToUtf8(std::wstring(lpLibFileName)) : std::string("(null)")));
  return real(lpLibFileName);
}

HMODULE WINAPI DetourLoadLibraryExW(LPCWSTR lpLibFileName, HANDLE hFile, DWORD dwFlags) {
  PfnLoadLibraryExW real = g_realLoadLibraryExW;
  if (real == NULL) {
    ::SetLastError(ERROR_CALL_NOT_IMPLEMENTED);
    return NULL;
  }
  AuditDebug("LoadLibraryExW", Tag("audit") + (lpLibFileName ? ToUtf8(std::wstring(lpLibFileName)) : std::string("(null)")));
  return real(lpLibFileName, hFile, dwFlags);
}

UINT_PTR WINAPI DetourSocket(int af, int type, int protocol) {
  PfnSocket real = g_realSocket;
  if (real == NULL) return (UINT_PTR)-1;
  if (State().policy.denyNet) {
    AuditInfo("socket", Tag("deny") + "拒绝创建套接字 (deny_net=1)");
    if (!State().policy.auditOnly) {
      ::SetLastError(ERROR_ACCESS_DENIED);
      return (UINT_PTR)-1; /* INVALID_SOCKET */
    }
  } else {
    AuditDebug("socket", Tag("audit") + "放行（deny_net=0）");
  }
  return real(af, type, protocol);
}

int WINAPI DetourConnect(UINT_PTR s, const void* name, int namelen) {
  PfnConnect real = g_realConnect;
  if (real == NULL) return -1; /* SOCKET_ERROR */
  if (State().policy.denyNet) {
    AuditInfo("connect", Tag("deny") + "拒绝 connect (deny_net=1)");
    if (!State().policy.auditOnly) {
      ::SetLastError(ERROR_ACCESS_DENIED);
      return -1;
    }
  } else {
    AuditDebug("connect", Tag("audit") + "放行（deny_net=0）");
  }
  return real(s, name, namelen);
}

} /* namespace */

/* ====================================================================== */
/* install / uninstall                                                    */
/* ====================================================================== */

enum SlotIndex {
  kSlotCreateProcessW = 0,
  kSlotCreateProcessAsUserW,
  kSlotCreateFileW,
  kSlotDeleteFileW,
  kSlotMoveFileExW,
  kSlotWriteProcessMemory,
  kSlotCreateRemoteThread,
  kSlotSetWindowsHookExW,
  kSlotLoadLibraryW,
  kSlotLoadLibraryExW,
  kSlotRegCreateKeyExW,
  kSlotRegSetValueExW,
  kSlotRegDeleteKeyW,
  kSlotSocket,
  kSlotConnect,
  kSlotCount
};

HookSlot g_slots[kSlotCount];

struct SlotSpec {
  const char* moduleName;
  const char* procName;
};

const SlotSpec kSpecs[kSlotCount] = {
    {"kernel32.dll", "CreateProcessW"},
    {"kernel32.dll", "CreateProcessAsUserW"},
    {"kernel32.dll", "CreateFileW"},
    {"kernel32.dll", "DeleteFileW"},
    {"kernel32.dll", "MoveFileExW"},
    {"kernel32.dll", "WriteProcessMemory"},
    {"kernel32.dll", "CreateRemoteThread"},
    {"user32.dll", "SetWindowsHookExW"},   /* not kernel32 on Win7 */
    {"kernel32.dll", "LoadLibraryW"},
    {"kernel32.dll", "LoadLibraryExW"},
    {"advapi32.dll", "RegCreateKeyExW"},
    {"advapi32.dll", "RegSetValueExW"},
    {"advapi32.dll", "RegDeleteKeyW"},
    {"ws2_32.dll", "socket"},
    {"ws2_32.dll", "connect"},
};

const char* kSlotApiName[kSlotCount] = {
    "CreateProcessW",  "CreateProcessAsUserW", "CreateFileW",
    "DeleteFileW",     "MoveFileExW",           "WriteProcessMemory",
    "CreateRemoteThread", "SetWindowsHookExW",  "LoadLibraryW",
    "LoadLibraryExW",  "RegCreateKeyExW",       "RegSetValueExW",
    "RegDeleteKeyW",   "socket",                "connect",
};

void* DetourFor(int slot) {
  switch (slot) {
    case kSlotCreateProcessW: return (void*)&DetourCreateProcessW;
    case kSlotCreateProcessAsUserW: return (void*)&DetourCreateProcessAsUserW;
    case kSlotCreateFileW: return (void*)&DetourCreateFileW;
    case kSlotDeleteFileW: return (void*)&DetourDeleteFileW;
    case kSlotMoveFileExW: return (void*)&DetourMoveFileExW;
    case kSlotWriteProcessMemory: return (void*)&DetourWriteProcessMemory;
    case kSlotCreateRemoteThread: return (void*)&DetourCreateRemoteThread;
    case kSlotSetWindowsHookExW: return (void*)&DetourSetWindowsHookExW;
    case kSlotLoadLibraryW: return (void*)&DetourLoadLibraryW;
    case kSlotLoadLibraryExW: return (void*)&DetourLoadLibraryExW;
    case kSlotRegCreateKeyExW: return (void*)&DetourRegCreateKeyExW;
    case kSlotRegSetValueExW: return (void*)&DetourRegSetValueExW;
    case kSlotRegDeleteKeyW: return (void*)&DetourRegDeleteKeyW;
    case kSlotSocket: return (void*)&DetourSocket;
    case kSlotConnect: return (void*)&DetourConnect;
    default: return NULL;
  }
}

void BindOriginal(int slot, void* trampoline) {
  switch (slot) {
    case kSlotCreateProcessW: g_realCreateProcessW = AsFn<PfnCreateProcessW>(trampoline); break;
    case kSlotCreateProcessAsUserW:
      g_realCreateProcessAsUserW = AsFn<PfnCreateProcessAsUserW>(trampoline);
      break;
    case kSlotCreateFileW: g_realCreateFileW = AsFn<PfnCreateFileW>(trampoline); break;
    case kSlotDeleteFileW: g_realDeleteFileW = AsFn<PfnDeleteFileW>(trampoline); break;
    case kSlotMoveFileExW: g_realMoveFileExW = AsFn<PfnMoveFileExW>(trampoline); break;
    case kSlotWriteProcessMemory:
      g_realWriteProcessMemory = AsFn<PfnWriteProcessMemory>(trampoline);
      break;
    case kSlotCreateRemoteThread:
      g_realCreateRemoteThread = AsFn<PfnCreateRemoteThread>(trampoline);
      break;
    case kSlotSetWindowsHookExW:
      g_realSetWindowsHookExW = AsFn<PfnSetWindowsHookExW>(trampoline);
      break;
    case kSlotLoadLibraryW: g_realLoadLibraryW = AsFn<PfnLoadLibraryW>(trampoline); break;
    case kSlotLoadLibraryExW: g_realLoadLibraryExW = AsFn<PfnLoadLibraryExW>(trampoline); break;
    case kSlotRegCreateKeyExW:
      g_realRegCreateKeyExW = AsFn<PfnRegCreateKeyExW>(trampoline);
      break;
    case kSlotRegSetValueExW: g_realRegSetValueExW = AsFn<PfnRegSetValueExW>(trampoline); break;
    case kSlotRegDeleteKeyW: g_realRegDeleteKeyW = AsFn<PfnRegDeleteKeyW>(trampoline); break;
    case kSlotSocket: g_realSocket = AsFn<PfnSocket>(trampoline); break;
    case kSlotConnect: g_realConnect = AsFn<PfnConnect>(trampoline); break;
    default: break;
  }
}

/* Log what the OS actually did to *this* process: that is the only honest
 * evidence that the A layer took effect (the B layer cannot see the token). */
void LogProcessRestrictions() {
  bool tokenRestricted = false;
  bool elevated = false;
  DWORD denyOnlyGroups = 0;
  DWORD tokenErr = 0;
  HANDLE tok = NULL;
  if (::OpenProcessToken(::GetCurrentProcess(), TOKEN_QUERY, &tok)) {
    DWORD restricted = 0;
    DWORD got = 0;
    if (!::GetTokenInformation(tok, TokenIsRestricted, &restricted, sizeof(restricted), &got)) {
      tokenErr = ::GetLastError();
    }
    tokenRestricted = (restricted != 0);

    /* TokenIsRestricted is not implemented on every Win7 build (returns
     * ERROR_INVALID_PARAMETER), so the authoritative check is "does this token
     * carry restricting SIDs": a token built by CreateRestrictedToken with
     * WRITE_RESTRICTED always has 3 of them (user + logon + Everyone). */
    BYTE restrictedBuf[512];
    got = 0;
    DWORD restrictedCount = 0;
    if (::GetTokenInformation(tok, TokenRestrictedSids, restrictedBuf,
                              (DWORD)sizeof(restrictedBuf), &got)) {
      restrictedCount = ((const TOKEN_GROUPS*)restrictedBuf)->GroupCount;
    }

    TOKEN_ELEVATION el;
    ZeroMemory(&el, sizeof(el));
    got = 0;
    if (::GetTokenInformation(tok, TokenElevation, &el, sizeof(el), &got)) {
      elevated = (el.TokenIsElevated != 0);
    }

    /* A filtered (LUA) token shows up as Administrators turned into a
     * deny-only group; that is the practical evidence of the A layer. */
    BYTE groupBuf[4096];
    got = 0;
    if (::GetTokenInformation(tok, TokenGroups, groupBuf, sizeof(groupBuf), &got)) {
      const TOKEN_GROUPS* g = (const TOKEN_GROUPS*)groupBuf;
      for (DWORD i = 0; i < g->GroupCount; ++i) {
        if ((g->Groups[i].Attributes & SE_GROUP_USE_FOR_DENY_ONLY) != 0) ++denyOnlyGroups;
      }
    }
    if (restrictedCount > 0) tokenRestricted = true;
    ::CloseHandle(tok);

    BOOL inJob = FALSE;
    ::IsProcessInJob(::GetCurrentProcess(), NULL, &inJob);
    pk::LogI("沙箱状态: 令牌受限=%s(restricting SID=%u TokenIsRestricted 查询错误=%u)"
             " 提权=%s 仅拒绝组=%u Job已Assign=%s（B 层不是安全边界，见 SPEC 14.0）",
             tokenRestricted ? "是" : "否", (unsigned)restrictedCount, (unsigned)tokenErr,
             elevated ? "是" : "否", (unsigned)denyOnlyGroups, inJob ? "是" : "否");
    return;
  }
  BOOL inJob = FALSE;
  ::IsProcessInJob(::GetCurrentProcess(), NULL, &inJob);
  pk::LogI("沙箱状态: 无法打开进程令牌 Job已Assign=%s", inJob ? "是" : "否");
}

} /* namespace sandbox */
} /* namespace pkhost */

namespace pkhost {

bool SandboxInstall(const SandboxPolicy& p) {
  sandbox::SandboxState& st = sandbox::State();
  st.policy = p;

  if (!p.enabled) {
    st.active = false;
    return true; /* SPEC 14.0: nothing installed, nothing logged */
  }

  st.active = true;
  const std::wstring root = sandbox::SandboxRoot();
  st.rootNorm = sandbox::NormalizeForMatch(root);

  st.writeAllowW.clear();
  for (size_t i = 0; i < p.writeAllow.size(); ++i) {
    st.writeAllowW.push_back(sandbox::ExpandPathSetting(p.writeAllow[i]));
  }
  st.allowProcessW.clear();
  for (size_t i = 0; i < p.allowProcess.size(); ++i) {
    st.allowProcessW.push_back(sandbox::NormalizeForMatch(sandbox::ToWide(p.allowProcess[i])));
  }

  pk::LogI("沙箱 B 层启用: %s", SandboxPolicySummary(p).c_str());
  pk::LogI("沙箱 B 层: 重定向根目录 = %s", sandbox::ToUtf8(root).c_str());

  /* Preload the modules whose exports we patch.  Do this *before* anything is
   * hooked so that the load itself cannot hit a detour. */
  ::LoadLibraryW(L"advapi32.dll");
  ::LoadLibraryW(L"ws2_32.dll");

  int installed = 0;
  int skipped = 0;
  for (int i = 0; i < sandbox::kSlotCount; ++i) {
    sandbox::HookSlot& slot = sandbox::g_slots[i];
    slot.moduleName = sandbox::kSpecs[i].moduleName;
    slot.procName = sandbox::kSpecs[i].procName;
    slot.replace = sandbox::DetourFor(i);
    slot.installed = false;
    slot.skipReason = NULL;
    slot.trampoline = NULL;
    slot.target = NULL;
    slot.displaced = 0;

    if (slot.replace == NULL) {
      slot.skipReason = "无替换函数";
      ++skipped;
      continue;
    }
    if (!sandbox::HookInstall(&slot)) {
      pk::LogW("沙箱 B 层: 跳过 %s!%s - %s", slot.moduleName, slot.procName,
               slot.skipReason ? slot.skipReason : "未知原因");
      ++skipped;
      continue;
    }
    sandbox::BindOriginal(i, slot.trampoline);
    ++installed;
  }

  {
    std::string list;
    for (int i = 0; i < sandbox::kSlotCount; ++i) {
      if (!sandbox::g_slots[i].installed) continue;
      if (!list.empty()) list += ",";
      list += sandbox::kSlotApiName[i];
    }
    pk::LogI("沙箱 B 层安装完成: %d 个 API hook 已生效, %d 个跳过; 已装=[%s]", installed,
             skipped, list.c_str());
  }
  sandbox::LogProcessRestrictions();

  if (installed == 0) {
    if (!p.failOpen) {
      pk::LogE("沙箱 B 层: 一个 hook 都没装上，且 fail_open=0");
      return false;
    }
    pk::LogE("沙箱 B 层: 一个 hook 都没装上（fail_open=1，继续以未加钩状态运行）");
  }
  return true;
}

void SandboxUninstall() {
  sandbox::SandboxState& st = sandbox::State();
  if (!st.active) return;

  int removed = 0;
  for (int i = sandbox::kSlotCount - 1; i >= 0; --i) {
    if (!sandbox::g_slots[i].installed) continue;
    sandbox::HookRemove(&sandbox::g_slots[i]);
    sandbox::BindOriginal(i, NULL);
    ++removed;
  }
  st.active = false;
  pk::LogI("沙箱 B 层已卸载: %d 个 API hook 已还原", removed);
}

bool SandboxActive() { return sandbox::State().active; }

} /* namespace pkhost */
