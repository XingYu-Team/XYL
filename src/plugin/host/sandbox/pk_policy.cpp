/* PluginKit host - sandbox policy decisions.  See pk_policy.h. */

#include "pk_policy.h"

#include <windows.h>

#include <string>
#include <vector>

#include "pk_sandbox_internal.h"

namespace pkhost {
namespace sandbox {

namespace {

/* Basename of an image path ("C:\x\cef_subprocess.exe" -> "cef_subprocess.exe"). */
std::wstring BaseNameOf(const std::wstring& path) {
  size_t cut = path.find_last_of(L"\\/");
  if (cut == std::wstring::npos) return path;
  return path.substr(cut + 1);
}

} /* namespace */

bool IsWriteIntent(DWORD desiredAccess, DWORD creationDisposition) {
  /* GENERIC_WRITE / GENERIC_ALL, or the file-specific write rights. */
  const DWORD writeRights =
      GENERIC_WRITE | GENERIC_ALL | FILE_WRITE_DATA | FILE_APPEND_DATA |
      FILE_WRITE_EA | FILE_WRITE_ATTRIBUTES | DELETE;
  if ((desiredAccess & writeRights) != 0) return true;
  /* Anything but "open an existing file" creates or truncates. */
  if (creationDisposition != OPEN_EXISTING) return true;
  return false;
}

FileDecision DecideFileWrite(const std::wstring& original) {
  FileDecision d; /* kPass by default */
  SandboxState& st = State();
  if (!st.active || !st.policy.enabled) return d;
  if (original.empty()) return d; /* let the API produce its own error */
  if (IsDeviceOrPipePath(original)) return d;

  const std::wstring norm = NormalizeForMatch(original);

  /* Already inside the sandbox directory (the host itself writes there): never
   * redirect a redirect. */
  if (!st.rootNorm.empty() && StartsWithNoCase(norm, st.rootNorm)) return d;

  /* Explicit whitelist first: an allowed prefix always passes untouched. */
  for (size_t i = 0; i < st.writeAllowW.size(); ++i) {
    if (StartsWithNoCase(norm, st.writeAllowW[i])) return d;
  }

  if (st.policy.whitelist) {
    /* mode = whitelist: anything not listed is refused outright (a redirect
     * would silently "work" for the plugin, which is not the point here). */
    d.kind = FileDecision::kDeny;
    return d;
  }

  d.kind = FileDecision::kRedirect;
  d.target = RedirectTargetFor(original);
  return d;
}

bool DecideProcessAllowed(const std::wstring& imagePathOrName) {
  SandboxState& st = State();
  if (!st.active || !st.policy.enabled) return true;
  const std::wstring base = NormalizeForMatch(BaseNameOf(imagePathOrName));
  for (size_t i = 0; i < st.allowProcessW.size(); ++i) {
    if (base == st.allowProcessW[i]) return true;
  }
  return false;
}

bool DecideRegistryAllowed(HKEY rootKey, const wchar_t* subKey) {
  SandboxState& st = State();
  if (!st.active || !st.policy.enabled) return true;
  /* This entry point only understands the pseudo-handle form (HKEY_CURRENT_USER
   * is 0x80000001).  An already-open key handle is resolved through
   * ntdll!NtQueryKey in pk_sandbox.cpp before this is consulted. */
  if (rootKey != HKEY_CURRENT_USER && rootKey != (HKEY)(ULONG_PTR)0x80000001) return false;
  if (subKey == NULL) return false;
  const std::wstring sub = NormalizeForMatch(subKey);
  if (sub.empty()) return false;
  /* SPEC 14.3: only HKCU\Software\PluginKit\ (and below) is allowed. */
  static const wchar_t kPrefix[] = L"software\\pluginkit";
  const std::wstring prefix(kPrefix);
  if (sub == prefix) return true;
  if (sub.size() > prefix.size() && sub.compare(0, prefix.size(), prefix) == 0 &&
      sub[prefix.size()] == L'\\') {
    return true;
  }
  return false;
}

} /* namespace sandbox */
} /* namespace pkhost */
