/* PluginKit host - sandbox B layer (in-process API hooks).
 *
 * SPEC.md section 14.  Read 14.0 first: this layer is **not** a security
 * boundary.  It makes a handful of high-risk call sites redirect / deny / audit
 * so that a plugin's accidental misuse is visible and contained, nothing more.
 * The OS boundary is the A layer in the manager (restricted token + Job).
 *
 * Lifecycle: pkhost parses the `sandbox` map out of FT_HELLO_ACK into a
 * SandboxPolicy, then calls SandboxInstall() *after* the handshake and *before*
 * the plugin DLL is loaded, and SandboxUninstall() *after* FreeLibrary - so the
 * plugin's own unload sequence is not caught by its own hooks.
 *
 * When policy.enabled is false every entry point here returns immediately:
 * no hooks, no extra log lines, no behaviour change.
 */
#ifndef PKHOST_SANDBOX_PK_SANDBOX_H
#define PKHOST_SANDBOX_PK_SANDBOX_H

#include <string>
#include <vector>

namespace pk {
class Value;
} /* namespace pk */

namespace pkhost {

struct SandboxPolicy {
  bool        enabled;      /* master switch (default false) */
  bool        whitelist;    /* mode = whitelist: unmatched actions are denied */
  bool        auditOnly;    /* log only, every API keeps its own result */
  bool        failOpen;     /* install failures are logged, not fatal */
  bool        lowIntegrity; /* informational on the host side (A' is in mgr) */
  bool        denyNet;      /* deny socket()/connect() instead of auditing */
  int         jobMaxProcs;  /* informational on the host side */
  int         jobMaxMemMb;  /* informational on the host side */
  std::string pluginId;     /* used for <exeDir>sandbox\<pluginId>\ */
  std::string exeDir;       /* <exeDir>, trailing backslash */
  /* `allow_process` / `write_allow` with the <exeDir> / <id> placeholders
   * already expanded; `writeAllow` entries are normalised (lowercase,
   * backslash separated, trailing slash kept). */
  std::vector<std::string> allowProcess;
  std::vector<std::string> writeAllow;

  SandboxPolicy();
};

SandboxPolicy DefaultSandboxPolicy();

/* Fill `out` from the `sandbox` map of FT_HELLO_ACK.  A missing or non-map
 * value leaves the policy disabled. */
void SandboxPolicyFromValue(const pk::Value& v, const std::string& pluginId,
                            const std::string& exeDir, SandboxPolicy* out);

/* One line for the log ("enabled mode=blacklist audit_only=0 ..."). */
std::string SandboxPolicySummary(const SandboxPolicy& p);

/* Install every hook the policy asks for.  Returns false only when the policy
 * said fail_open = 0 and nothing could be installed; individual API failures
 * are logged and skipped (SPEC 14.4). */
bool SandboxInstall(const SandboxPolicy& p);

/* Restore all patched prologues.  Safe to call when nothing was installed. */
void SandboxUninstall();

bool SandboxActive();

} /* namespace pkhost */

#endif /* PKHOST_SANDBOX_PK_SANDBOX_H */
