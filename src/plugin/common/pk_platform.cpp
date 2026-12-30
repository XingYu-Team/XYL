/* PluginKit - pk_platform implementation.
 *
 * UTF-8 everywhere on the inside, Win32 wide APIs only at the boundary.
 * C++11 only, Win7 SP1+ (no GetSystemTimePreciseAsFileTime, no <codecvt>).
 */

/* Keeps the CRT deprecation chatter quiet even when a caller does not pass
 * /D_CRT_SECURE_NO_WARNINGS (the root CMakeLists does).  Must precede every
 * header so that <stdio.h> sees it. */
#ifndef _CRT_SECURE_NO_WARNINGS
#define _CRT_SECURE_NO_WARNINGS 1
#endif

#include "pk_platform.h"

#include <windows.h>

#include <stdlib.h>
#include <string.h>
#include <stdio.h>
#include <stdarg.h>

#include <string>
#include <vector>

namespace pk {

namespace {

const unsigned long long kUnixEpochAsFileTime = 11644473600000000ULL; /* 100ns units */

inline bool IsSep(char c) { return c == '\\' || c == '/'; }

inline bool IsSpaceChar(char c) {
  return c == ' ' || c == '\t' || c == '\r' || c == '\n' || c == '\v' || c == '\f';
}

inline char AsciiLower(char c) {
  return (c >= 'A' && c <= 'Z') ? (char)(c - 'A' + 'a') : c;
}

/* Our own RTL_OSVERSIONINFOW so we do not need <winternl.h> or a
 * NtDll import library (Win7 has no RtlGetVersion in the import libs). */
struct PkOsVersionInfoW {
  ULONG dwOSVersionInfoSize;
  ULONG dwMajorVersion;
  ULONG dwMinorVersion;
  ULONG dwBuildNumber;
  ULONG dwPlatformId;
  WCHAR szCSDVersion[128];
};

typedef LONG(WINAPI* RtlGetVersionFn)(PkOsVersionInfoW*);

/* printf-style convenience on top of FormatV (which takes a va_list). */
std::string Sprintf(const char* fmt, ...) {
  va_list ap;
  va_start(ap, fmt);
  std::string s = FormatV(fmt, ap);
  va_end(ap);
  return s;
}

std::string WideToUtf8(const wchar_t* w, int wlen) {
  if (w == NULL || wlen <= 0) return std::string();
  int need = WideCharToMultiByte(CP_UTF8, 0, w, wlen, NULL, 0, NULL, NULL);
  if (need <= 0) return std::string();
  std::vector<char> buf((size_t)need);
  int got = WideCharToMultiByte(CP_UTF8, 0, w, wlen, &buf[0], need, NULL, NULL);
  if (got <= 0) return std::string();
  return std::string(&buf[0], (size_t)got);
}

} /* namespace */

/* ------------------------------------------------------------------ strings */

std::string Utf8FromWide(const wchar_t* w) {
  if (w == NULL) return std::string();
  int wlen = 0;
  while (w[wlen] != L'\0') ++wlen;
  return WideToUtf8(w, wlen);
}

std::wstring WideFromUtf8(const std::string& utf8) {
  if (utf8.empty()) return std::wstring();
  int need = MultiByteToWideChar(CP_UTF8, 0, utf8.c_str(), (int)utf8.size(), NULL, 0);
  if (need <= 0) return std::wstring();
  std::vector<wchar_t> buf((size_t)need);
  int got = MultiByteToWideChar(CP_UTF8, 0, utf8.c_str(), (int)utf8.size(), &buf[0], need);
  if (got <= 0) return std::wstring();
  return std::wstring(&buf[0], (size_t)got);
}

std::string FormatV(const char* fmt, va_list ap) {
  if (fmt == NULL) return std::string();

  va_list probe;
  va_copy(probe, ap);
  int n = _vscprintf(fmt, probe);
  va_end(probe);
  if (n < 0) return std::string();
  if (n == 0) return std::string();

  std::vector<char> buf((size_t)n + 1, '\0');

  va_list render;
  va_copy(render, ap);
  int m = vsnprintf(&buf[0], (size_t)n + 1, fmt, render);
  va_end(render);

  if (m < 0) return std::string();
  if (m > n) m = n;
  return std::string(&buf[0], (size_t)m);
}

std::string LastErrorText(uint32_t err) {
  if (err == 0) return std::string();

  std::wstring out;
  LPWSTR msg = NULL;
  DWORD flags = FORMAT_MESSAGE_ALLOCATE_BUFFER | FORMAT_MESSAGE_FROM_SYSTEM |
                FORMAT_MESSAGE_IGNORE_INSERTS;
  DWORD n = FormatMessageW(flags, NULL, (DWORD)err,
                           MAKELANGID(LANG_NEUTRAL, SUBLANG_DEFAULT),
                           (LPWSTR)&msg, 0, NULL);
  if (n != 0 && msg != NULL) {
    /* Trim trailing CR/LF/space that FormatMessage appends. */
    DWORD end = n;
    while (end > 0) {
      wchar_t c = msg[end - 1];
      if (c == L'\r' || c == L'\n' || c == L' ' || c == L'\t' || c == L'.') {
        --end;
      } else {
        break;
      }
    }
    out.assign(msg, (size_t)end);
  }
  if (msg != NULL) LocalFree((HLOCAL)msg);

  std::string head = "error " + Sprintf("%u", (unsigned)err);
  if (out.empty()) return head;
  std::string text = Utf8FromWide(out.c_str());
  if (text.empty()) return head;
  return head + ": " + text;
}

uint32_t LastError() { return (uint32_t)GetLastError(); }

/* -------------------------------------------------------------------- paths */

std::string JoinPath(const std::string& a, const std::string& b) {
  if (a.empty()) return b;
  if (b.empty()) return a;
  std::string out = a;
  if (!IsSep(out[out.size() - 1])) out.push_back('\\');
  size_t i = 0;
  while (i < b.size() && IsSep(b[i])) ++i; /* avoid doubled separators */
  out.append(b, i, std::string::npos);
  return out;
}

std::string ExePath() {
  std::vector<wchar_t> buf(MAX_PATH);
  for (;;) {
    DWORD n = GetModuleFileNameW(NULL, &buf[0], (DWORD)buf.size());
    if (n == 0) return std::string();
    if (n < (DWORD)buf.size()) return WideToUtf8(&buf[0], (int)n);
    if (buf.size() >= 32768) return WideToUtf8(&buf[0], (int)n);
    buf.resize(buf.size() * 2);
  }
}

std::string CurrentProcessPath() { return ExePath(); }

std::string ExeDirectory() {
  std::string p = ExePath();
  std::string d = DirName(p);
  if (d.empty()) return std::string();
  return d;
}

std::string DirName(const std::string& path) {
  if (path.empty()) return std::string();
  size_t i = path.size();
  while (i > 0) {
    --i;
    if (IsSep(path[i])) {
      std::string out = path.substr(0, i + 1);
      /* Normalise the separator we stopped at to a backslash. */
      out[out.size() - 1] = '\\';
      return out;
    }
  }
  return std::string();
}

std::string BaseName(const std::string& path) {
  if (path.empty()) return std::string();
  size_t i = path.size();
  while (i > 0) {
    --i;
    if (IsSep(path[i])) return path.substr(i + 1);
  }
  return path;
}

std::string StripExt(const std::string& path) {
  size_t dot = std::string::npos;
  size_t i = path.size();
  while (i > 0) {
    --i;
    if (IsSep(path[i])) break;
    if (path[i] == '.') {
      dot = i;
      break;
    }
  }
  if (dot == std::string::npos) return path;
  return path.substr(0, dot);
}

std::string LowerAscii(const std::string& s) {
  std::string out(s);
  for (size_t i = 0; i < out.size(); ++i) out[i] = AsciiLower(out[i]);
  return out;
}

std::string Trim(const std::string& s) {
  size_t b = 0;
  size_t e = s.size();
  while (b < e && IsSpaceChar(s[b])) ++b;
  while (e > b && IsSpaceChar(s[e - 1])) --e;
  if (b == 0 && e == s.size()) return s;
  return s.substr(b, e - b);
}

bool StrEqNoCase(const std::string& a, const std::string& b) {
  if (a.size() != b.size()) return false;
  for (size_t i = 0; i < a.size(); ++i) {
    if (AsciiLower(a[i]) != AsciiLower(b[i])) return false;
  }
  return true;
}

std::vector<std::string> SplitString(const std::string& s, char sep) {
  std::vector<std::string> out;
  if (s.empty()) return out;
  size_t start = 0;
  for (;;) {
    size_t pos = s.find(sep, start);
    if (pos == std::string::npos) {
      out.push_back(s.substr(start));
      break;
    }
    out.push_back(s.substr(start, pos - start));
    start = pos + 1;
  }
  return out;
}

/* -------------------------------------------------------------------- files */

bool FileExists(const std::string& utf8Path) {
  if (utf8Path.empty()) return false;
  std::wstring w = WideFromUtf8(utf8Path);
  if (w.empty()) return false;
  DWORD attr = GetFileAttributesW(w.c_str());
  if (attr == INVALID_FILE_ATTRIBUTES) return false;
  return (attr & FILE_ATTRIBUTE_DIRECTORY) == 0;
}

bool DirExists(const std::string& utf8Path) {
  if (utf8Path.empty()) return false;
  std::wstring w = WideFromUtf8(utf8Path);
  if (w.empty()) return false;
  DWORD attr = GetFileAttributesW(w.c_str());
  if (attr == INVALID_FILE_ATTRIBUTES) return false;
  return (attr & FILE_ATTRIBUTE_DIRECTORY) != 0;
}

bool MakeDirs(const std::string& utf8Path) {
  std::string path = Trim(utf8Path);
  if (path.empty()) return false;
  if (DirExists(path)) return true;

  /* Walk the string and create every intermediate component. */
  size_t i = 0;
  /* Skip a drive specifier or UNC prefix. */
  if (path.size() >= 2 && path[1] == ':') i = 2;
  while (i < path.size() && IsSep(path[i])) ++i;

  for (;;) {
    size_t sep = std::string::npos;
    for (size_t k = i; k < path.size(); ++k) {
      if (IsSep(path[k])) {
        sep = k;
        break;
      }
    }
    std::string part;
    if (sep == std::string::npos) {
      part = path;
    } else {
      part = path.substr(0, sep);
    }
    if (!part.empty() && part.size() > 1) { /* skip bare "C:" */
      std::wstring w = WideFromUtf8(part);
      if (!w.empty()) {
        if (!CreateDirectoryW(w.c_str(), NULL)) {
          DWORD e = GetLastError();
          if (e != ERROR_ALREADY_EXISTS && e != ERROR_ACCESS_DENIED) return false;
          if (e == ERROR_ACCESS_DENIED && !DirExists(part)) return false;
        }
      }
    }
    if (sep == std::string::npos) break;
    i = sep + 1;
    while (i < path.size() && IsSep(path[i])) ++i;
    if (i >= path.size()) break;
  }
  return DirExists(path);
}

bool ReadFileAll(const std::string& utf8Path, std::string* out) {
  if (out == NULL) return false;
  out->clear();
  if (utf8Path.empty()) return false;

  std::wstring w = WideFromUtf8(utf8Path);
  if (w.empty()) return false;

  HANDLE h = CreateFileW(w.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, NULL,
                         OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
  if (h == INVALID_HANDLE_VALUE) return false;

  LARGE_INTEGER size;
  size.QuadPart = 0;
  if (!GetFileSizeEx(h, &size)) {
    CloseHandle(h);
    return false;
  }
  if (size.HighPart != 0 && size.LowPart == 0) { /* > 4GiB, refuse */
    CloseHandle(h);
    return false;
  }

  const unsigned long long total = (unsigned long long)size.QuadPart;
  if (total == 0) {
    CloseHandle(h);
    return true;
  }
  if (total > (unsigned long long)0x7FFFFFF0ULL) {
    CloseHandle(h);
    return false;
  }

  std::string data;
  try {
    data.resize((size_t)total);
  } catch (...) {
    CloseHandle(h);
    return false;
  }

  size_t done = 0;
  char* dst = &data[0];
  while (done < data.size()) {
    DWORD chunk = (DWORD)((data.size() - done) > 0x00100000u ? 0x00100000u
                                                            : (data.size() - done));
    DWORD got = 0;
    if (!ReadFile(h, dst + done, chunk, &got, NULL) || got == 0) {
      CloseHandle(h);
      return false;
    }
    done += (size_t)got;
  }
  CloseHandle(h);
  out->swap(data);
  return true;
}

bool WriteFileAll(const std::string& utf8Path, const void* data, size_t len) {
  if (utf8Path.empty()) return false;
  if (data == NULL && len != 0) return false;

  std::wstring w = WideFromUtf8(utf8Path);
  if (w.empty()) return false;

  HANDLE h = CreateFileW(w.c_str(), GENERIC_WRITE, FILE_SHARE_READ, NULL, CREATE_ALWAYS,
                         FILE_ATTRIBUTE_NORMAL, NULL);
  if (h == INVALID_HANDLE_VALUE) return false;

  const unsigned char* src = (const unsigned char*)data;
  size_t done = 0;
  while (done < len) {
    DWORD chunk = (DWORD)((len - done) > 0x00100000u ? 0x00100000u : (len - done));
    DWORD put = 0;
    if (!WriteFile(h, src + done, chunk, &put, NULL) || put == 0) {
      CloseHandle(h);
      return false;
    }
    done += (size_t)put;
  }
  FlushFileBuffers(h);
  CloseHandle(h);
  return true;
}

/* ------------------------------------------------------------------ process */

uint32_t CurrentPid() { return (uint32_t)GetCurrentProcessId(); }

uint64_t TickMs() { return (uint64_t)GetTickCount64(); }

uint64_t UnixTimeMs() {
  FILETIME ft;
  GetSystemTimeAsFileTime(&ft);
  ULARGE_INTEGER u;
  u.LowPart = ft.dwLowDateTime;
  u.HighPart = ft.dwHighDateTime;
  const unsigned long long ticks = u.QuadPart; /* 100ns since 1601-01-01 */
  if (ticks < kUnixEpochAsFileTime) return 0;
  return (uint64_t)((ticks - kUnixEpochAsFileTime) / 10000ULL);
}

std::string IsoTimeNow() {
  SYSTEMTIME st;
  GetLocalTime(&st);
  return Sprintf("%04u-%02u-%02uT%02u:%02u:%02u.%03u", (unsigned)st.wYear,
                 (unsigned)st.wMonth, (unsigned)st.wDay, (unsigned)st.wHour,
                 (unsigned)st.wMinute, (unsigned)st.wSecond, (unsigned)st.wMilliseconds);
}

uint32_t OsMajorMinor() {
  HMODULE ntdll = LoadLibraryW(L"ntdll.dll");
  if (ntdll != NULL) {
    RtlGetVersionFn fn =
        (RtlGetVersionFn)(void*)GetProcAddress(ntdll, "RtlGetVersion");
    if (fn != NULL) {
      PkOsVersionInfoW vi;
      ZeroMemory(&vi, sizeof(vi));
      vi.dwOSVersionInfoSize = (ULONG)sizeof(vi);
      LONG rc = fn(&vi);
      if (rc == 0 && vi.dwMajorVersion != 0) {
        FreeLibrary(ntdll);
        return ((uint32_t)vi.dwMajorVersion << 8) | ((uint32_t)vi.dwMinorVersion & 0xFFu);
      }
    }
    FreeLibrary(ntdll);
  }

  /* Fallback (lies on newer systems without a manifest, but still usable). */
#pragma warning(push)
#pragma warning(disable : 4996) /* GetVersionExW is deprecated but Win7-safe */
  OSVERSIONINFOW vi;
  ZeroMemory(&vi, sizeof(vi));
  vi.dwOSVersionInfoSize = (DWORD)sizeof(vi);
  if (GetVersionExW(&vi)) {
    return ((uint32_t)vi.dwMajorVersion << 8) | ((uint32_t)vi.dwMinorVersion & 0xFFu);
  }
#pragma warning(pop)
  return 0;
}

bool IsWow64() {
  typedef BOOL(WINAPI * IsWow64ProcessFn)(HANDLE, PBOOL);
  HMODULE k32 = GetModuleHandleW(L"kernel32.dll");
  if (k32 == NULL) return false;
  IsWow64ProcessFn fn =
      (IsWow64ProcessFn)(void*)GetProcAddress(k32, "IsWow64Process");
  if (fn == NULL) return false;
  BOOL wow = FALSE;
  if (!fn(GetCurrentProcess(), &wow)) return false;
  return wow != FALSE;
}

} /* namespace pk */
