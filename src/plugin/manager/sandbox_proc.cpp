/* PluginKit - A layer of the plugin sandbox: restricted token + Job Object.
 *
 * SPEC.md section 14.1 (A) / 14.4 (failure handling).  Nothing in this file
 * runs unless the manifest set `[sandbox] enabled = 1`.
 *
 * Design notes
 * ------------
 * * Token flags are DISABLE_MAX_PRIVILEGE | LUA_TOKEN | WRITE_RESTRICTED.
 *   WRITE_RESTRICTED only tightens *write* access checks, so a plugin can keep
 *   reading its own files while it loses the ability to write objects the user
 *   has no write ACE for.  It is not "isolated" from anything the user can
 *   already write - see SPEC 14.0, the real limit is the user account.
 * * Low integrity (A', S-1-16-4096) is off by default: it also stops the host
 *   from writing <exeDir>state\ and the browser cache unless those directories
 *   were relabelled with `icacls <dir> /setintegritylevel (OI)(CI)L` first.
 * * The Job Object is kept in a process-wide map keyed by plugin id, because
 *   the manager keeps no sandbox member on PluginInstance: closing the Job
 *   kills its processes (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE), so it has to
 *   outlive the local scope of SpawnProcess() and be closed on the *next*
 *   spawn of the same plugin (the previous generation is gone by then).
 * * On Windows 7 a process that already belongs to a Job cannot be assigned to
 *   a second one; AssignProcessToJobObject then fails with ERROR_ACCESS_DENIED.
 *   That is logged as a WARN and the plugin still starts (fail_open).
 */
#include "sandbox_proc.h"

#include <windows.h>

#include <stdlib.h>

#include <map>
#include <mutex>
#include <string>
#include <vector>

#include "manager_util.h"
#include "pk_log.h"
#include "pk_platform.h"

namespace pk {
namespace mgr {

namespace {

std::string TrimLocal(const std::string& s) {
  size_t b = 0;
  size_t e = s.size();
  while (b < e && (s[b] == ' ' || s[b] == '\t' || s[b] == '\r' || s[b] == '\n')) ++b;
  while (e > b && (s[e - 1] == ' ' || s[e - 1] == '\t' || s[e - 1] == '\r' || s[e - 1] == '\n')) --e;
  return s.substr(b, e - b);
}

bool ParseBoolText(const std::string& raw, bool def) {
  const std::string v = pk::LowerAscii(TrimLocal(raw));
  if (v.empty()) return def;
  if (v == "1" || v == "true" || v == "yes" || v == "on") return true;
  if (v == "0" || v == "false" || v == "no" || v == "off") return false;
  return def;
}

int ParseIntText(const std::string& raw, int def) {
  const std::string v = TrimLocal(raw);
  if (v.empty()) return def;
  const long n = strtol(v.c_str(), NULL, 10);
  if (n == 0 && v != "0") return def;
  return (int)n;
}

/* "a;b,c" -> {"a","b","c"} (trimmed, empties dropped, NOT lowercased) */
std::vector<std::string> SplitListText(const std::string& s) {
  std::vector<std::string> out;
  std::string cur;
  for (size_t i = 0; i < s.size(); ++i) {
    const char c = s[i];
    if (c == ';' || c == ',') {
      const std::string t = TrimLocal(cur);
      if (!t.empty()) out.push_back(t);
      cur.clear();
      continue;
    }
    cur.push_back(c);
  }
  const std::string t = TrimLocal(cur);
  if (!t.empty()) out.push_back(t);
  return out;
}

/* ------------------------------------------------------------------ jobs */

/* One Job Object per plugin id, owned process-wide.  Guarded by g_jobMu. */
std::mutex g_jobMu;
std::map<std::string, HANDLE> g_jobs;

HANDLE TakeExistingJob(const std::string& pluginId, bool* hadOne) {
  std::map<std::string, HANDLE>::iterator it = g_jobs.find(pluginId);
  if (it == g_jobs.end()) {
    if (hadOne) *hadOne = false;
    return NULL;
  }
  HANDLE h = it->second;
  g_jobs.erase(it);
  if (hadOne) *hadOne = true;
  return h;
}

void StoreJob(const std::string& pluginId, HANDLE job) {
  g_jobs[pluginId] = job;
}

HANDLE FindJob(const std::string& pluginId) {
  std::map<std::string, HANDLE>::iterator it = g_jobs.find(pluginId);
  return it == g_jobs.end() ? NULL : it->second;
}

HANDLE CreateSandboxJob(int maxProcs, int maxMemMb, std::string* err) {
  HANDLE job = CreateJobObjectW(NULL, NULL);
  if (job == NULL) {
    if (err) *err = "CreateJobObjectW 失败: " + pk::LastErrorText(GetLastError());
    return NULL;
  }

  JOBOBJECT_EXTENDED_LIMIT_INFORMATION eli;
  ZeroMemory(&eli, sizeof(eli));
  eli.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
  if (maxProcs > 0) {
    eli.BasicLimitInformation.LimitFlags |= JOB_OBJECT_LIMIT_ACTIVE_PROCESS;
    eli.BasicLimitInformation.ActiveProcessLimit = (DWORD)maxProcs;
  }
  if (maxMemMb > 0) {
    eli.BasicLimitInformation.LimitFlags |= JOB_OBJECT_LIMIT_PROCESS_MEMORY;
    eli.ProcessMemoryLimit = (SIZE_T)maxMemMb * 1024u * 1024u;
  }
  if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, &eli, sizeof(eli))) {
    if (err) {
      *err = "SetInformationJobObject(扩展限制) 失败: " + pk::LastErrorText(GetLastError());
    }
    CloseHandle(job);
    return NULL;
  }

  /* SPEC 14.1 只要 HANDLES；再多加限制会误伤浏览器插件的窗口/剪贴板相关路径。 */
  JOBOBJECT_BASIC_UI_RESTRICTIONS ui;
  ZeroMemory(&ui, sizeof(ui));
  ui.UIRestrictionsClass = JOB_OBJECT_UILIMIT_HANDLES;
  if (!SetInformationJobObject(job, JobObjectBasicUIRestrictions, &ui, sizeof(ui))) {
    pk::LogW("沙箱 A 层: 设置 Job UILIMIT 失败 (%s)，继续",
             pk::LastErrorText(GetLastError()).c_str());
  }
  return job;
}

/* Collect the restricting SIDs a WRITE_RESTRICTED token needs in order to be
 * able to start a process at all.
 *
 * Measured on this box (Win7 SP1 x86, pkhost.exe and cmd.exe behave the same):
 *   WRITE_RESTRICTED with no restricting SID   -> child exits 0xC0000022
 *   WRITE_RESTRICTED with {user}               -> 0xC0000022
 *   WRITE_RESTRICTED with {Everyone}           -> 0xC0000142 (DLL init failed)
 *   WRITE_RESTRICTED with {user, logon}        -> 0xC0000022
 *   WRITE_RESTRICTED with {user, logon, Everyone} -> works
 * i.e. the flag is not usable on its own: the loader's own write-access checks
 * need one of the restricting SIDs on the objects it touches.  SPEC 14.1 only
 * names the flags, so this set is an implementation decision, not a contract.
 * If a SID cannot be obtained the token is built without WRITE_RESTRICTED
 * (that would be a token no process could start under) and it is logged. */
/* Collect the restricting SIDs a WRITE_RESTRICTED token needs in order to be
 * able to start a process and write to its own working directories.
 *
 * Measured on this box (Win7 SP1 x86; pkhost.exe and cmd.exe behave the same):
 *   WRITE_RESTRICTED, restricting = {}                          -> 0xC0000022
 *   {user}                                                      -> 0xC0000022
 *   {Everyone}                                                  -> 0xC0000142
 *   {user, logon}                                               -> 0xC0000022
 *   {user, logon, Everyone}                                     -> starts, but
 *      CreateDirectoryW under out\ fails with ERROR_ACCESS_DENIED (the DACLs
 *      there grant write through inheritable Authenticated Users / Administrators
 *      ACEs, neither of which was in the restricting list)
 *   {user, logon, Everyone, Authenticated Users}                -> works
 *
 * So the flag is not usable on its own and the SID set decides the real
 * behaviour; this is an implementation decision, SPEC 14.1 only names the flags.
 * Note what the set means: with LUA_TOKEN the Administrators group is deny-only,
 * so adding Authenticated Users does not hand administrative writes back - it
 * only keeps "what a normal logged-on user may write" working, which the host
 * needs for <exeDir>state\ and the browser cache.
 * If the SIDs cannot be obtained the token is built without WRITE_RESTRICTED
 * (a token nothing could start under) and that is logged. */
struct SidStore {
  BYTE user[256];    /* TOKEN_USER + its SID */
  BYTE groups[4096]; /* TOKEN_GROUPS + its SIDs */
  BYTE world[SECURITY_MAX_SID_SIZE];
  BYTE authenticated[SECURITY_MAX_SID_SIZE];
  SID_AND_ATTRIBUTES rids[4];
  DWORD count;
  SidStore() : count(0) { ZeroMemory(rids, sizeof(rids)); }
};

DWORD CollectRestrictingSids(HANDLE current, SidStore* st) {
  DWORD count = 0;
  DWORD need = 0;
  ZeroMemory(st->user, sizeof(st->user));
  ZeroMemory(st->groups, sizeof(st->groups));
  ZeroMemory(st->world, sizeof(st->world));
  ZeroMemory(st->authenticated, sizeof(st->authenticated));

  if (GetTokenInformation(current, TokenUser, st->user, (DWORD)sizeof(st->user), &need)) {
    /* the SID lives inside TOKEN_USER::User, not at the buffer start */
    st->rids[count].Sid = ((const TOKEN_USER*)st->user)->User.Sid;
    st->rids[count].Attributes = 0;
    ++count;
  }

  need = 0;
  if (GetTokenInformation(current, TokenGroups, st->groups, (DWORD)sizeof(st->groups), &need)) {
    const TOKEN_GROUPS* g = (const TOKEN_GROUPS*)st->groups;
    for (DWORD i = 0; i < g->GroupCount; ++i) {
      if ((g->Groups[i].Attributes & SE_GROUP_LOGON_ID) == SE_GROUP_LOGON_ID) {
        st->rids[count].Sid = g->Groups[i].Sid;
        st->rids[count].Attributes = 0;
        ++count;
        break;
      }
    }
  }

  DWORD worldLen = (DWORD)sizeof(st->world);
  if (CreateWellKnownSid(WinWorldSid, NULL, st->world, &worldLen)) {
    st->rids[count].Sid = (PSID)st->world;
    st->rids[count].Attributes = 0;
    ++count;
  }

  DWORD authLen = (DWORD)sizeof(st->authenticated);
  if (CreateWellKnownSid(WinAuthenticatedUserSid, NULL, st->authenticated, &authLen)) {
    st->rids[count].Sid = (PSID)st->authenticated;
    st->rids[count].Attributes = 0;
    ++count;
  }
  st->count = count;
  return count;
}

HANDLE CreateRestrictedTokenForSelf(bool lowIntegrity, std::string* err) {
  HANDLE current = NULL;
  if (!OpenProcessToken(GetCurrentProcess(),
                        TOKEN_DUPLICATE | TOKEN_ASSIGN_PRIMARY | TOKEN_QUERY | TOKEN_ADJUST_DEFAULT,
                        &current)) {
    if (err) *err = "OpenProcessToken 失败: " + pk::LastErrorText(GetLastError());
    return NULL;
  }

  /* SID buffers must stay alive until CreateRestrictedToken returned. */
  SidStore store;
  const DWORD ridCount = CollectRestrictingSids(current, &store);

  DWORD flags = DISABLE_MAX_PRIVILEGE | LUA_TOKEN;
  if (ridCount >= 4) {
    flags |= WRITE_RESTRICTED;
  } else {
    pk::LogW("沙箱 A 层: 只取到 %d 个 restricting SID (需要 4 个)，本次不启用 "
             "WRITE_RESTRICTED（该标志单独使用会让子进程无法启动，实测 0xC0000022/0xC0000142）",
             (int)ridCount);
  }

  HANDLE restricted = NULL;
  const BOOL ok = CreateRestrictedToken(current, flags, 0, NULL, 0, NULL, ridCount,
                                        store.rids, &restricted);
  const DWORD createErr = GetLastError();
  CloseHandle(current);
  if (!ok) {
    if (err) *err = "CreateRestrictedToken 失败: " + pk::LastErrorText(createErr);
    return NULL;
  }
  pk::LogD("沙箱 A 层: 受限令牌已创建 (flags=0x%X, restricting SID 数=%u)", (unsigned)flags,
           (unsigned)ridCount);

  if (lowIntegrity) {
    /* A' (SPEC 14.1).  Off by default; see the header comment. */
    BYTE label[SECURITY_MAX_SID_SIZE];
    DWORD labelLen = (DWORD)sizeof(label);
    if (CreateWellKnownSid(WinLowLabelSid, NULL, label, &labelLen)) {
      TOKEN_MANDATORY_LABEL tml;
      ZeroMemory(&tml, sizeof(tml));
      tml.Label.Attributes = SE_GROUP_INTEGRITY;
      tml.Label.Sid = (PSID)label;
      if (!SetTokenInformation(restricted, TokenIntegrityLevel, &tml,
                               (DWORD)(sizeof(tml) + labelLen))) {
        pk::LogE("沙箱 A 层: 设置低完整性标签失败 (%s)",
                 pk::LastErrorText(GetLastError()).c_str());
      } else {
        pk::LogI("沙箱 A 层: 已设置低完整性令牌 (S-1-16-4096)");
      }
    } else {
      pk::LogE("沙箱 A 层: CreateWellKnownSid(WinLowLabelSid) 失败 (%s)",
               pk::LastErrorText(GetLastError()).c_str());
    }
  }
  return restricted;
}

} /* namespace */

/* ------------------------------------------------------------------ settings */

SandboxSettings::SandboxSettings()
    : enabled(false),
      whitelist(false),
      auditOnly(false),
      failOpen(true),
      lowIntegrity(false),
      denyNet(false),
      jobMaxProcs(16),
      jobMaxMemMb(0) {}

void SandboxSettingsFromIni(bool iniOk, const pk::Ini& ini,
                            const std::vector<SandboxRawEntry>* raw,
                            SandboxSettings* out) {
  if (out == NULL) return;

  struct Lookup {
    static std::string Get(bool iniOk2, const pk::Ini& ini2,
                           const std::vector<SandboxRawEntry>* raw2,
                           const char* key) {
      if (iniOk2) {
        const std::string q = std::string("sandbox/") + key;
        if (ini2.has(q)) return ini2.get(q);
        return std::string();
      }
      if (raw2 != NULL) {
        for (size_t i = 0; i < raw2->size(); ++i) {
          if ((*raw2)[i].section == "sandbox" && (*raw2)[i].key == key) {
            return (*raw2)[i].value;
          }
        }
      }
      return std::string();
    }
  };

  out->enabled = ParseBoolText(Lookup::Get(iniOk, ini, raw, "enabled"), false);
  out->whitelist = (pk::LowerAscii(TrimLocal(Lookup::Get(iniOk, ini, raw, "mode"))) == "whitelist");
  out->auditOnly = ParseBoolText(Lookup::Get(iniOk, ini, raw, "audit_only"), false);
  out->failOpen = ParseBoolText(Lookup::Get(iniOk, ini, raw, "fail_open"), true);
  out->lowIntegrity = ParseBoolText(Lookup::Get(iniOk, ini, raw, "low_integrity"), false);
  out->denyNet = ParseBoolText(Lookup::Get(iniOk, ini, raw, "deny_net"), false);
  out->jobMaxProcs = ParseIntText(Lookup::Get(iniOk, ini, raw, "job_max_procs"), 16);
  if (out->jobMaxProcs < 0) out->jobMaxProcs = 0;
  out->jobMaxMemMb = ParseIntText(Lookup::Get(iniOk, ini, raw, "job_max_mem_mb"), 0);
  if (out->jobMaxMemMb < 0) out->jobMaxMemMb = 0;
  out->allowProcess = TrimLocal(Lookup::Get(iniOk, ini, raw, "allow_process"));
  out->writeAllow = TrimLocal(Lookup::Get(iniOk, ini, raw, "write_allow"));
}

pk::Value SandboxSettingsToValue(const SandboxSettings& s) {
  pk::Value v = pk::Value::Map();
  v.set("enabled", pk::Value((int32_t)(s.enabled ? 1 : 0)));
  v.set("mode", pk::Value(std::string(s.whitelist ? "whitelist" : "blacklist")));
  v.set("audit_only", pk::Value((int32_t)(s.auditOnly ? 1 : 0)));
  v.set("fail_open", pk::Value((int32_t)(s.failOpen ? 1 : 0)));
  v.set("low_integrity", pk::Value((int32_t)(s.lowIntegrity ? 1 : 0)));
  v.set("deny_net", pk::Value((int32_t)(s.denyNet ? 1 : 0)));
  v.set("job_max_procs", pk::Value((int32_t)s.jobMaxProcs));
  v.set("job_max_mem_mb", pk::Value((int32_t)s.jobMaxMemMb));
  v.set("allow_process", pk::Value(s.allowProcess));
  v.set("write_allow", pk::Value(s.writeAllow));
  return v;
}

/* ------------------------------------------------------------------ process */

SandboxProcess::SandboxProcess() : token_(NULL), job_(NULL), jobAssigned_(false) {}

SandboxProcess::~SandboxProcess() {
  if (token_ != NULL) {
    CloseHandle(token_);
    token_ = NULL;
  }
  /* job_ intentionally stays in g_jobs: closing it would kill the host. */
}

bool SandboxProcess::Prepare(const SandboxSettings& s, const std::string& pluginId,
                             const std::string& exeDir, std::string* err) {
  (void)exeDir;
  if (!s.enabled) return true; /* sandbox off: nothing to prepare */

  bool hadExisting = false;
  {
    std::lock_guard<std::mutex> lk(g_jobMu);
    HANDLE old = TakeExistingJob(pluginId, &hadExisting);
    if (old != NULL) {
      CloseHandle(old); /* previous generation is gone; KILL_ON_JOB_CLOSE is moot */
    }
  }
  if (hadExisting) {
    pk::LogD("沙箱 A 层: 已关闭插件 '%s' 上一代 Job Object", pluginId.c_str());
  }

  /* --- token --- */
  std::string tokenErr;
  token_ = CreateRestrictedTokenForSelf(s.lowIntegrity, &tokenErr);
  if (token_ == NULL && !tokenErr.empty()) {
    pk::LogE("沙箱 A 层: 插件 '%s' 受限令牌创建失败: %s", pluginId.c_str(), tokenErr.c_str());
  }

  /* --- job --- */
  std::string jobErr;
  HANDLE job = CreateSandboxJob(s.jobMaxProcs, s.jobMaxMemMb, &jobErr);
  if (job == NULL && !jobErr.empty()) {
    pk::LogE("沙箱 A 层: 插件 '%s' Job Object 创建失败: %s", pluginId.c_str(), jobErr.c_str());
  }
  {
    std::lock_guard<std::mutex> lk(g_jobMu);
    if (job != NULL) StoreJob(pluginId, job);
  }
  job_ = job;

  const bool hardFail = (token_ == NULL) || (job_ == NULL);
  if (hardFail) {
    if (!s.failOpen) {
      if (err != NULL) {
        *err = "沙箱 A 层不可用，且 [sandbox] fail_open = 0，拒绝启动插件 '" + pluginId + "'";
      }
      pk::LogE("沙箱 A 层: fail_open=0，插件 '%s' 不予启动", pluginId.c_str());
      return false;
    }
    pk::LogE("沙箱 A 层: 降级为普通启动（fail_open=1）: 令牌=%s Job=%s",
             token_ != NULL ? "OK" : "失败", job_ != NULL ? "OK" : "失败");
  } else {
    pk::LogI("沙箱 A 层就绪: 插件 '%s' 受限令牌=1 Job=1 (进程上限=%d 内存上限=%dMB%s)",
             pluginId.c_str(), s.jobMaxProcs, s.jobMaxMemMb,
             s.lowIntegrity ? " 低完整性" : "");
  }
  return true;
}

BOOL SandboxSpawn(SandboxProcess* sp, const std::wstring& applicationName,
                  LPWSTR commandLine, LPVOID environmentBlock,
                  const std::wstring& currentDirectory, STARTUPINFOW* si,
                  PROCESS_INFORMATION* pi, DWORD* lastError) {
  if (si == NULL || pi == NULL || commandLine == NULL) {
    if (lastError) *lastError = ERROR_INVALID_PARAMETER;
    return FALSE;
  }

  const DWORD baseFlags = CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT;
  const LPCWSTR app = applicationName.empty() ? NULL : applicationName.c_str();
  const LPCWSTR cwd = currentDirectory.empty() ? NULL : currentDirectory.c_str();
  LPVOID env = environmentBlock;

  HANDLE token = (sp != NULL) ? sp->token() : NULL;
  HANDLE job = (sp != NULL) ? sp->job() : NULL;

  if (token == NULL && job == NULL) {
    /* Degraded path: exactly the pre-sandbox call. */
    return CreateProcessW(app, commandLine, NULL, NULL, FALSE, baseFlags, env, cwd, si, pi);
  }

  DWORD flags = baseFlags;
  if (job != NULL) flags |= CREATE_SUSPENDED; /* assign first, resume after */
  if (job != NULL) {
    /* If this process already belongs to a Job (Windows 7 has no nested jobs),
     * the child inherits that membership and AssignProcessToJobObject would
     * fail with ERROR_ACCESS_DENIED.  Breakaway is only attempted when we are
     * in a job ourselves; the enclosing job must allow it, otherwise the
     * CreateProcess call below fails and we retry without the flag. */
    BOOL inJob = FALSE;
    if (::IsProcessInJob(::GetCurrentProcess(), NULL, &inJob) && inJob) {
      flags |= CREATE_BREAKAWAY_FROM_JOB;
      pk::LogD("沙箱 A 层: 管理进程已在 Job 内，本次带 CREATE_BREAKAWAY_FROM_JOB 启动");
    }
  }

  BOOL ok = FALSE;
  DWORD lastErr = 0;
  const bool tryBreakaway = ((flags & CREATE_BREAKAWAY_FROM_JOB) != 0);
  /* The desktop name is retried once because CreateProcessAsUserW resolves the
   * desktop against the *new* token when lpDesktop is NULL. */
  if (token != NULL) {
    ok = CreateProcessAsUserW(token, app, commandLine, NULL, NULL, FALSE, flags, env, cwd, si, pi);
    if (!ok) {
      lastErr = GetLastError();
      si->lpDesktop = (LPWSTR)L"winsta0\\default";
      ok = CreateProcessAsUserW(token, app, commandLine, NULL, NULL, FALSE, flags, env, cwd, si,
                                pi);
      if (!ok) lastErr = GetLastError();
    }
    if (!ok && tryBreakaway) {
      flags &= ~CREATE_BREAKAWAY_FROM_JOB;
      ok = CreateProcessAsUserW(token, app, commandLine, NULL, NULL, FALSE, flags, env, cwd, si,
                                pi);
      if (!ok) lastErr = GetLastError();
    }
  } else {
    ok = CreateProcessW(app, commandLine, NULL, NULL, FALSE, flags, env, cwd, si, pi);
    if (!ok && tryBreakaway) {
      lastErr = GetLastError();
      flags &= ~CREATE_BREAKAWAY_FROM_JOB;
      ok = CreateProcessW(app, commandLine, NULL, NULL, FALSE, flags, env, cwd, si, pi);
    }
    if (!ok) lastErr = GetLastError();
  }

  if (!ok) {
    pk::LogE("沙箱 A 层: 创建宿主进程失败 (%s)", pk::LastErrorText(lastErr).c_str());
    if (lastError) *lastError = lastErr;
    return FALSE;
  }

  /* --- job assignment (only possible while the child is suspended) --- */
  if (job != NULL) {
    if (AssignProcessToJobObject(job, pi->hProcess)) {
      if (sp != NULL) sp->set_job_assigned(true);
      pk::LogI("沙箱 A 层: 宿主 pid=%u 已 Assign 到 Job Object", (unsigned)pi->dwProcessId);
    } else {
      const DWORD jobErr = GetLastError();
      pk::LogW("沙箱 A 层: AssignProcessToJobObject 失败 (%s); 进程数上限不生效"
               "（Windows 7 上进程已在别的 Job 里时会这样）",
               pk::LastErrorText(jobErr).c_str());
    }
  }

  if ((flags & CREATE_SUSPENDED) != 0) {
    if (ResumeThread(pi->hThread) == (DWORD)-1) {
      const DWORD rErr = GetLastError();
      pk::LogE("沙箱 A 层: ResumeThread 失败 (%s)，终止该宿主",
               pk::LastErrorText(rErr).c_str());
      TerminateProcess(pi->hProcess, 1);
      CloseHandle(pi->hThread);
      CloseHandle(pi->hProcess);
      ZeroMemory(pi, sizeof(*pi));
      if (lastError) *lastError = rErr;
      return FALSE;
    }
  }
  return TRUE;
}

} /* namespace mgr */
} /* namespace pk */
