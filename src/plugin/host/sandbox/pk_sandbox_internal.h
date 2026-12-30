/* PluginKit host - sandbox B layer: state shared by pk_sandbox.cpp,
 * pk_policy.cpp and pk_sandbox_config.cpp.
 *
 * Nothing here is part of the plugin ABI.  The state is a single process-wide
 * object because pkhost runs exactly one plugin (SPEC section 3).
 */
#ifndef PKHOST_SANDBOX_PK_SANDBOX_INTERNAL_H
#define PKHOST_SANDBOX_PK_SANDBOX_INTERNAL_H

#include <windows.h>

#include <string>
#include <vector>

#include "pk_sandbox.h"

namespace pkhost {
namespace sandbox {

struct SandboxState {
  SandboxPolicy policy;
  bool          active;      /* hooks installed and policy enabled */
  bool          dirReady;    /* <exeDir>sandbox\<pluginId>\ exists */
  std::wstring  root;        /* <exeDir>sandbox\<pluginId>\ (wide, trailing \) */
  /* Pre-expanded, pre-normalised copies of policy.writeAllow / allowProcess:
   * the detours run on every file open, so no UTF-8 -> UTF-16 conversion (and
   * no allocation) may happen on the hot path. */
  std::wstring              rootNorm;
  std::vector<std::wstring> writeAllowW;
  std::vector<std::wstring> allowProcessW;

  SandboxState();
};

/* The one process-wide state. */
SandboxState& State();

/* --- string helpers (UTF-8 <-> UTF-16 at the Win32 edge only) --- */
std::wstring ToWide(const std::string& utf8);
std::string  ToUtf8(const std::wstring& wide);

/* Lowercase (ASCII only, which is all Windows paths need for a case
 * insensitive prefix test) and '/' -> '\'.  Does not resolve "." / "..". */
std::wstring NormalizeForMatch(const std::wstring& path);

/* Prefix test on already normalised strings ("C:\a\b" starts with "c:\a\"). */
bool StartsWithNoCase(const std::wstring& path, const std::wstring& prefix);

/* Expand <exeDir> and <id> in a UTF-8 policy string, then normalise. */
std::wstring ExpandPathSetting(const std::string& rawUtf8);

/* Create `dir` and every missing parent.  Only uses CreateDirectoryW and plain
 * string operations - deliberately *not* pk::MakeDirs/GetFileAttributesW,
 * because a filesystem probe inside a CreateFileW detour is exactly the
 * recursion SPEC 14.3 forbids. */
bool EnsureDirectoryTree(const std::wstring& dir);

/* Parent directory of a path ("C:\a\b.txt" -> "C:\a\"), "" when none. */
std::wstring ParentDirOf(const std::wstring& path);

/* <exeDir>sandbox\<pluginId>\ , created on first use. */
std::wstring SandboxRoot();

/* Redirect target for an original path (SPEC 14.3 redirect semantics):
 *   relative "logs\x.txt"      -> <root>logs\x.txt
 *   "C:\a\b.txt"               -> <root>C_\a\b.txt
 *   "\\srv\share\a\b.txt"      -> <root>UNC_srv_share_a_b.txt
 * Keeping the drive letter as a first component keeps two different volumes
 * from colliding, and keeps the original path readable in the audit line. */
std::wstring RedirectTargetFor(const std::wstring& original);

/* "\\\\.\\pipe\\x", "\\?\...", "NUL", "CON" and friends: never redirected. */
bool IsDeviceOrPipePath(const std::wstring& path);

/* --- audit ------------------------------------------------------------ */
/* INFO line: something was redirected or denied.  Format string stays ASCII,
 * the payload is a UTF-8 string built by the caller (C4819 avoided). */
void AuditInfo(const char* api, const std::string& detail);
/* DEBUG line: an audited-but-allowed call (loads of these; keep them quiet
 * unless --verbose). */
void AuditDebug(const char* api, const std::string& detail);
void AuditWarn(const char* api, const std::string& detail);

} /* namespace sandbox */
} /* namespace pkhost */

#endif /* PKHOST_SANDBOX_PK_SANDBOX_INTERNAL_H */
