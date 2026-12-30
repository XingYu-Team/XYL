/* PluginKit host - sandbox policy decisions used by every hook detour.
 *
 * Pure(ish) helper layer: it looks at the process-wide state and answers
 * "pass / redirect / deny" plus the path to use.  Keeping the decisions here
 * (instead of inside the detours) is what makes "audit_only = 1 means the
 * return value is untouched" easy to verify.
 */
#ifndef PKHOST_SANDBOX_PK_POLICY_H
#define PKHOST_SANDBOX_PK_POLICY_H

#include <windows.h>

#include <string>

namespace pkhost {
namespace sandbox {

struct FileDecision {
  enum Kind { kPass, kRedirect, kDeny };
  Kind         kind;
  std::wstring target; /* only for kRedirect */

  FileDecision() : kind(kPass) {}
};

/* True when the CreateFileW arguments express a write/create intent.  Read
 * intent is audited only (SPEC 14.3). */
bool IsWriteIntent(DWORD desiredAccess, DWORD creationDisposition);

/* Decision for a path that is about to be written (or deleted/moved).
 * `original` is exactly what the plugin passed. */
FileDecision DecideFileWrite(const std::wstring& original);

/* CreateProcessW / CreateProcessAsUserW: allowed only when the image file name
 * is in allow_process. */
bool DecideProcessAllowed(const std::wstring& imagePathOrName);

/* Registry writes: only HKCU\Software\PluginKit\ is allowed.  `rootKey` is the
 * HKEY handed to the API (pseudo-handle value included). */
bool DecideRegistryAllowed(HKEY rootKey, const wchar_t* subKey);

} /* namespace sandbox */
} /* namespace pkhost */

#endif /* PKHOST_SANDBOX_PK_POLICY_H */
