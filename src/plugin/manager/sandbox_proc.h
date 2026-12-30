/* PluginKit - A layer of the plugin sandbox (SPEC.md section 14.1 / 14.2).
 *
 * This is the *OS boundary* half: it runs in the manager process, before
 * CreateProcessW, and prepares a restricted token plus a Job Object for the
 * host process of one plugin.  It has nothing to do with the in-process API
 * hooks (B layer, src\host\sandbox\*) - those live in pkhost.
 *
 * What it stops: privilege escalation, writes outside the user's own objects,
 * runaway process counts.  It is independent of which API the plugin calls.
 *
 * Everything here is a no-op unless the plugin manifest says
 * `[sandbox] enabled = 1`; the disabled path must stay byte-for-byte identical
 * to the pre-sandbox behaviour (tests\smoke.cmd is that regression).
 */
#ifndef PK_MGR_SANDBOX_PROC_H
#define PK_MGR_SANDBOX_PROC_H

#include <windows.h>

#include <stdint.h>

#include <string>
#include <vector>

#include "pk_ini.h"
#include "pk_value.h"

namespace pk {
namespace mgr {

/* Parsed `[sandbox]` section of plugin.ini.  Raw strings are kept verbatim
 * (`<exeDir>` / `<id>` placeholders are expanded by whoever knows the actual
 * paths: the manager for the Job Object, pkhost for the write whitelist). */
struct SandboxSettings {
  bool        enabled;      /* master switch, default false */
  bool        whitelist;    /* mode = whitelist (default: blacklist) */
  bool        auditOnly;    /* 1 = log only, never change a return value */
  bool        failOpen;     /* 1 = degrade with ERROR when A layer fails */
  bool        lowIntegrity; /* A' : low mandatory integrity label (default off) */
  bool        denyNet;      /* 1 = deny socket()/connect() */
  int         jobMaxProcs;  /* ACTIVE_PROCESS limit, default 16 */
  int         jobMaxMemMb;  /* PROCESS_MEMORY limit, 0 = unlimited */
  std::string allowProcess; /* executable name whitelist, ';' or ',' separated */
  std::string writeAllow;   /* path prefix whitelist, ';' separated */

  SandboxSettings();
};

/* Read the [sandbox] section out of an already parsed manifest.
 * `raw` carries the file lines so the same lookup works even when pk::Ini
 * rejected the file; pass NULL to use `ini` only. */
struct SandboxRawEntry {
  std::string section;
  std::string key;
  std::string value;
};
void SandboxSettingsFromIni(bool iniOk, const pk::Ini& ini,
                            const std::vector<SandboxRawEntry>* raw,
                            SandboxSettings* out);

/* The `sandbox` map carried by FT_HELLO_ACK (SPEC 14.2).  Field names match
 * the plugin.ini keys so both sides stay readable. */
pk::Value SandboxSettingsToValue(const SandboxSettings& s);

/* One host process worth of sandbox state.  Owns the restricted token; the
 * Job Object is kept process-wide (see sandbox_proc.cpp) so that it outlives
 * the local scope of SpawnProcess(). */
class SandboxProcess {
 public:
  SandboxProcess();
  ~SandboxProcess();

  /* Create token + Job for `pluginId`.  Returns false only when the caller
   * must refuse to start the plugin (fail_open = 0 and a step failed); a
   * degraded start is reported as true plus a logged ERROR. */
  bool Prepare(const SandboxSettings& s, const std::string& pluginId,
               const std::string& exeDir, std::string* err);

  /* True when a restricted token was created and should be used to launch. */
  bool hasToken() const { return token_ != NULL; }
  HANDLE token() const { return token_; }
  HANDLE job() const { return job_; }
  bool jobAssigned() const { return jobAssigned_; }
  void set_job_assigned(bool v) { jobAssigned_ = v; }

 private:
  SandboxProcess(const SandboxProcess&);
  SandboxProcess& operator=(const SandboxProcess&);

  HANDLE token_;
  HANDLE job_;
  bool   jobAssigned_;
};

/* CreateProcessW / CreateProcessAsUserW + Job assignment.
 *
 * When `sp` carries a restricted token the child is created suspended, put in
 * the Job and only then resumed, so nothing it spawns can escape the Job.
 * `si`/`pi` must be zeroed by the caller.  On failure *lastError gets the
 * Win32 code and the caller decides what to do (fail_open). */
BOOL SandboxSpawn(SandboxProcess* sp, const std::wstring& applicationName,
                  LPWSTR commandLine, LPVOID environmentBlock,
                  const std::wstring& currentDirectory, STARTUPINFOW* si,
                  PROCESS_INFORMATION* pi, DWORD* lastError);

} /* namespace mgr */
} /* namespace pk */

#endif /* PK_MGR_SANDBOX_PROC_H */
