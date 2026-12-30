/* PluginKit - plugin host process lifecycle implementation. */

#include "plugin_instance.h"

#include <windows.h>

#include <stdio.h>
#include <string.h>

#include <string>
#include <thread>
#include <vector>

#include "manager_util.h"
#include "pk_log.h"
#include "pk_platform.h"
#include "sandbox_proc.h"

namespace pk {
namespace mgr {

namespace {

const uint32_t kPingIntervalMs = 500;
const int      kMaxMissedPings = 6;        /* 6 x 500ms = 3s of silence */

} /* namespace */

PluginInstance::PluginInstance(const PluginManifest& m,
                               const InstanceOptions& opt,
                               InstanceListener* listener)
    : manifest_(m),
      opt_(opt),
      listener_(listener),
      chan_(NULL),
      proc_(NULL),
      processId_(0),
      state_(PS_DISCOVERED),
      restarts_(0),
      restartWindowStartMs_(0),
      lastStatus_(PK_OK),
      readyTickMs_(0),
      lastPingMs_(0),
      pingSeq_(0),
      missedPings_(0),
      stopRequested_(false),
      sessionActive_(false),
      downReported_(false),
      sessionEnd_(false),
      broken_(false),
      sawShutdownAck_(false),
      exitCode_(0),
      shutdownAckEvent_(NULL) {
  shutdownAckEvent_ = CreateEventW(NULL, TRUE, FALSE, NULL);
}

PluginInstance::~PluginInstance() {
  stopRequested_ = true;
  KillProcess();
  WaitSessionIdle(12000);
  CloseChannel();
  if (proc_ != NULL) {
    CloseHandle(proc_);
    proc_ = NULL;
  }
  if (shutdownAckEvent_ != NULL) {
    CloseHandle(shutdownAckEvent_);
    shutdownAckEvent_ = NULL;
  }
}

/* ------------------------------------------------------------------ state */

PluginState PluginInstance::state() const {
  std::lock_guard<std::recursive_mutex> lk(mu_);
  return state_;
}

bool PluginInstance::is_ready() const {
  std::lock_guard<std::recursive_mutex> lk(mu_);
  return state_ == PS_READY && chan_ != NULL;
}

bool PluginInstance::stop_requested() const {
  std::lock_guard<std::recursive_mutex> lk(mu_);
  return stopRequested_;
}

bool PluginInstance::session_active() const {
  std::lock_guard<std::recursive_mutex> lk(mu_);
  return sessionActive_;
}

bool PluginInstance::down_reported() const {
  std::lock_guard<std::recursive_mutex> lk(mu_);
  return downReported_;
}

uint32_t PluginInstance::pid() const {
  std::lock_guard<std::recursive_mutex> lk(mu_);
  return processId_;
}

uint32_t PluginInstance::restarts() const {
  std::lock_guard<std::recursive_mutex> lk(mu_);
  return restarts_;
}

void PluginInstance::IncRestarts() {
  std::lock_guard<std::recursive_mutex> lk(mu_);
  ++restarts_;
}

void PluginInstance::ResetRestartBudget() {
  std::lock_guard<std::recursive_mutex> lk(mu_);
  restarts_ = 0;
  restartWindowStartMs_ = 0;
}

uint64_t PluginInstance::restart_window_start_ms() const {
  std::lock_guard<std::recursive_mutex> lk(mu_);
  return restartWindowStartMs_;
}

void PluginInstance::SetRestartWindowStartMs(uint64_t tickMs) {
  std::lock_guard<std::recursive_mutex> lk(mu_);
  restartWindowStartMs_ = tickMs;
}

uint32_t PluginInstance::uptime_ms() const {
  std::lock_guard<std::recursive_mutex> lk(mu_);
  if (readyTickMs_ == 0) return 0;
  const uint64_t now = pk::TickMs();
  if (now <= readyTickMs_) return 0;
  return (uint32_t)(now - readyTickMs_);
}

int PluginInstance::last_status() const {
  std::lock_guard<std::recursive_mutex> lk(mu_);
  return lastStatus_;
}

std::string PluginInstance::last_error() const {
  std::lock_guard<std::recursive_mutex> lk(mu_);
  return lastError_;
}

uint32_t PluginInstance::exit_code() const {
  std::lock_guard<std::recursive_mutex> lk(mu_);
  return exitCode_;
}

void PluginInstance::SetState(PluginState s) {
  bool changed = false;
  {
    std::lock_guard<std::recursive_mutex> lk(mu_);
    if (state_ != s) {
      state_ = s;
      changed = true;
    }
    if (s == PS_READY) {
      readyTickMs_ = pk::TickMs();
      missedPings_ = 0;
      lastPingMs_ = readyTickMs_;
    }
  }
  if (changed) {
    pk::LogD("插件 '%s' -> %s", manifest_.id.c_str(), StateName(s));
    if (listener_ != NULL) listener_->OnStateChanged(this, s);
  }
}

void PluginInstance::SetLastError(int status, const std::string& text) {
  std::lock_guard<std::recursive_mutex> lk(mu_);
  lastStatus_ = status;
  lastError_ = text;
}

/* ------------------------------------------------------------------ subscription table */

std::vector<std::string> PluginInstance::subscriptions() const {
  std::lock_guard<std::recursive_mutex> lk(mu_);
  return subs_;
}

void PluginInstance::set_subscriptions(const std::vector<std::string>& topics) {
  std::lock_guard<std::recursive_mutex> lk(mu_);
  subs_ = topics;
}

bool PluginInstance::IsSubscribed(const std::string& topic) const {
  std::lock_guard<std::recursive_mutex> lk(mu_);
  for (size_t i = 0; i < subs_.size(); ++i) {
    if (subs_[i] == topic) return true;
  }
  return false;
}

/* ------------------------------------------------------------------ start / stop */

bool PluginInstance::StartAsync() {
  {
    std::lock_guard<std::recursive_mutex> lk(mu_);
    if (sessionActive_) {
      pk::LogW("插件 '%s'：会话仍在进行时收到启动请求", manifest_.id.c_str());
      return false;
    }
    if (proc_ != NULL) {
      CloseHandle(proc_);
      proc_ = NULL;
    }
    if (shutdownAckEvent_ != NULL) ResetEvent(shutdownAckEvent_);
    processId_ = 0;
    stopRequested_ = false;
    downReported_ = false;
    sessionEnd_ = false;
    broken_ = false;
    sawShutdownAck_ = false;
    missedPings_ = 0;
    pingSeq_ = 0;
    readyTickMs_ = 0;
    exitCode_ = 0;
    lastStatus_ = PK_OK;
    lastError_.clear();
    sessionActive_ = true;
    state_ = PS_SPAWNING;
  }
  if (listener_ != NULL) listener_->OnStateChanged(this, PS_SPAWNING);

  std::thread t(&PluginInstance::SessionMain, this);
  t.detach();
  return true;
}

void PluginInstance::StopAsync(uint32_t timeoutMs) {
  bool already = false;
  {
    std::lock_guard<std::recursive_mutex> lk(mu_);
    already = stopRequested_;
    stopRequested_ = true;
  }
  if (!already) SetState(PS_STOPPING);

  pk::Value v = pk::Value::Map();
  v.set("reason", pk::Value(std::string("manager stop")));
  v.set("exitCode", pk::Value((int32_t)0));
  v.set("timeoutMs", pk::Value((int32_t)(int)timeoutMs));
  if (!SendValue(FT_SHUTDOWN, v)) {
    /* nothing connected: drop the process if there is one */
    KillProcess();
  }
}

bool PluginInstance::WaitStop(uint32_t timeoutMs) {
  HANDLE handles[2];
  DWORD count = 0;
  {
    std::lock_guard<std::recursive_mutex> lk(mu_);
    if (proc_ != NULL) handles[count++] = proc_;
    if (shutdownAckEvent_ != NULL) handles[count++] = shutdownAckEvent_;
  }
  if (count == 0) return true;

  const DWORD r = WaitForMultipleObjects(count, handles, FALSE, timeoutMs + 2000);
  if (r == WAIT_TIMEOUT) {
    pk::LogW("插件 '%s'：%ums 内未收到 shutdown ack，强制终止",
             manifest_.id.c_str(), (unsigned)(timeoutMs + 2000));
    KillProcess();
    return false;
  }
  HANDLE proc = NULL;
  {
    std::lock_guard<std::recursive_mutex> lk(mu_);
    proc = proc_;
  }
  if (proc != NULL) WaitForSingleObject(proc, 3000);
  return true;
}

bool PluginInstance::WaitDown(uint32_t timeoutMs) {
  const uint64_t deadline = pk::TickMs() + (uint64_t)timeoutMs;
  for (;;) {
    {
      std::lock_guard<std::recursive_mutex> lk(mu_);
      if (downReported_) return true;
    }
    if (pk::TickMs() >= deadline) return false;
    Sleep(20);
  }
}

bool PluginInstance::WaitSessionIdle(uint32_t timeoutMs) {
  const uint64_t deadline = pk::TickMs() + (uint64_t)timeoutMs;
  for (;;) {
    {
      std::lock_guard<std::recursive_mutex> lk(mu_);
      if (!sessionActive_) return true;
    }
    if (pk::TickMs() >= deadline) return false;
    Sleep(20);
  }
}

void PluginInstance::KillProcess() {
  std::lock_guard<std::recursive_mutex> lk(mu_);
  if (proc_ == NULL) return;
  DWORD code = 0;
  if (GetExitCodeProcess(proc_, &code) && code == STILL_ACTIVE) {
    pk::LogW("插件 '%s'：正在终止宿主进程 pid=%u", manifest_.id.c_str(), processId_);
    TerminateProcess(proc_, 1);
  }
}

/* ------------------------------------------------------------------ session thread */

void PluginInstance::SessionMain() {
  const uint64_t started = pk::TickMs();
  std::string err;
  bool ok = RunSession(&err);
  (void)started;
  if (!ok) {
    pk::LogE("插件 '%s'：会话失败：%s", manifest_.id.c_str(), err.c_str());
  }
  std::lock_guard<std::recursive_mutex> lk(mu_);
  sessionActive_ = false;
  if (!ok) broken_ = true;
}

std::string PluginInstance::BuildCommandLine(const std::string& pipeName) const {
  std::string cmd = QuoteCmdArg(opt_.hostPath);
  cmd += " --plugin " + QuoteCmdArg(manifest_.dllPath);
  cmd += " --id " + QuoteCmdArg(manifest_.id);
  cmd += " --pipe " + QuoteCmdArg(pipeName);
  cmd += " --cef ";
  cmd += manifest_.requiresCef ? "1" : "0";
  cmd += " --parent-pid " + ToDecU((uint64_t)opt_.managerPid);
  if (opt_.verbose) cmd += " --verbose";
  return cmd;
}

/* Build a UTF-16 environment block: current environment + manifest `env`
 * entries (KEY=VALUE separated by ':').  Returns an empty string when no extra
 * variables were requested, in which case the child inherits ours. */
std::wstring PluginInstance::BuildEnvironmentBlockW() const {
  std::vector<std::string> extras = pk::SplitString(manifest_.env, ':');
  bool hasExtra = false;
  for (size_t i = 0; i < extras.size(); ++i) {
    std::string e = pk::Trim(extras[i]);
    if (e.find('=') != std::string::npos) {
      hasExtra = true;
      break;
    }
  }
  if (!hasExtra) return std::wstring();

  std::wstring block;
  LPWCH cur = GetEnvironmentStringsW();
  if (cur != NULL) {
    const wchar_t* p = cur;
    while (*p != L'\0') {
      const size_t len = wcslen(p);
      block.append(p, len);
      block.push_back(L'\0');
      p += len + 1;
    }
    FreeEnvironmentStringsW(cur);
  }
  for (size_t i = 0; i < extras.size(); ++i) {
    std::string e = pk::Trim(extras[i]);
    if (e.empty() || e.find('=') == std::string::npos) continue;
    std::wstring we = pk::WideFromUtf8(e);
    block.append(we);
    block.push_back(L'\0');
  }
  block.push_back(L'\0');
  return block;
}

bool PluginInstance::SpawnProcess(std::string* err) {
  const std::string pipeName = pk::PipeNameForPlugin(opt_.session, manifest_.id);
  const std::string cmd = BuildCommandLine(pipeName);

  std::wstring cmdW = pk::WideFromUtf8(cmd);
  std::vector<wchar_t> cmdBuf(cmdW.begin(), cmdW.end());
  cmdBuf.push_back(L'\0');

  const std::wstring hostW = pk::WideFromUtf8(opt_.hostPath);
  const std::wstring cwdW = pk::WideFromUtf8(manifest_.dirPath);
  const std::wstring envW = BuildEnvironmentBlockW();
  LPVOID envBlock = NULL;
  std::vector<wchar_t> envBuf;
  if (!envW.empty()) {
    envBuf.assign(envW.begin(), envW.end());
    envBlock = &envBuf[0];
  }

  STARTUPINFOW si;
  ZeroMemory(&si, sizeof(si));
  si.cb = sizeof(si);
  PROCESS_INFORMATION pi;
  ZeroMemory(&pi, sizeof(pi));

  pk::LogI("插件 '%s'：启动宿主 %s", manifest_.id.c_str(), cmd.c_str());

  /* SPEC 14.1 (A layer): restricted token + Job Object, built here, before
   * CreateProcessW.  With the sandbox disabled `sb` stays empty and the call
   * below is byte-for-byte the old CreateProcessW. */
  const std::string exeDir = pk::DirName(opt_.hostPath);
  SandboxProcess sb;
  {
    std::string sbErr;
    if (!sb.Prepare(manifest_.sandbox, manifest_.id, exeDir, &sbErr)) {
      if (err) *err = sbErr.empty() ? std::string("沙箱 A 层不可用") : sbErr;
      pk::LogE("插件 '%s'：%s", manifest_.id.c_str(), (err ? err->c_str() : "沙箱拒绝启动"));
      return false;
    }
  }

  DWORD spawnErr = 0;
  BOOL ok = FALSE;
  if (manifest_.sandbox.enabled) {
    ok = mgr::SandboxSpawn(&sb, hostW, &cmdBuf[0], envBlock, cwdW, &si, &pi, &spawnErr);
    if (ok && sb.hasToken()) {
      pk::LogI("沙箱 A 层: 插件 '%s' 用受限令牌启动 pid=%u (Job %s)", manifest_.id.c_str(),
               (unsigned)pi.dwProcessId, sb.jobAssigned() ? "已 Assign" : "未 Assign");
    }
    if (!ok) {
      /* fail_open = 1: degrade to a normal CreateProcessW instead of leaving the
       * plugin unstartable.  The ERROR above already says what broke. */
      pk::LogE("沙箱 A 层: CreateProcessAsUserW 失败 (%s)，降级为普通启动",
               pk::LastErrorText(spawnErr).c_str());
      ZeroMemory(&pi, sizeof(pi));
      ZeroMemory(&si, sizeof(si));
      si.cb = sizeof(si);
      const DWORD flags = CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT;
      ok = CreateProcessW(hostW.c_str(), &cmdBuf[0], NULL, NULL, FALSE, flags, envBlock,
                          cwdW.empty() ? NULL : cwdW.c_str(), &si, &pi);
    }
  } else {
    const DWORD flags = CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT;
    ok = CreateProcessW(hostW.c_str(), &cmdBuf[0], NULL, NULL, FALSE, flags, envBlock,
                        cwdW.empty() ? NULL : cwdW.c_str(), &si, &pi);
  }
  if (!ok) {
    const uint32_t e = GetLastError();
    if (err) *err = "CreateProcessW failed: " + pk::LastErrorText(e);
    pk::LogE("插件 '%s'：CreateProcessW 失败（%s），宿主为 '%s'",
             manifest_.id.c_str(), pk::LastErrorText(e).c_str(), opt_.hostPath.c_str());
    return false;
  }

  CloseHandle(pi.hThread);
  {
    std::lock_guard<std::recursive_mutex> lk(mu_);
    proc_ = pi.hProcess;
    processId_ = pi.dwProcessId;
  }
  pk::LogI("插件 '%s'：宿主进程 pid=%u", manifest_.id.c_str(), (unsigned)pi.dwProcessId);
  return true;
}

/* ------------------------------------------------------------------ ticker */

void PluginInstance::SendPing(uint32_t seq) {
  pk::Value v = pk::Value::Map();
  v.set("seq", pk::Value((int64_t)seq));
  if (!SendValue(FT_PING, v)) {
    pk::LogD("插件 '%s'：心跳发送失败", manifest_.id.c_str());
  }
}

void PluginInstance::Ticker(uint64_t nowMs) {
  bool report = false;
  bool pipeBroken = false;
  bool wasStopping = false;
  bool ping = false;
  uint32_t pingSeq = 0;
  uint32_t code = 0;

  {
    std::lock_guard<std::recursive_mutex> lk(mu_);
    if (downReported_) return;

    if (state_ == PS_READY && (nowMs - lastPingMs_) >= kPingIntervalMs) {
      /* Bookkeeping only; the frame is written below without the state lock. */
      ++pingSeq_;
      lastPingMs_ = nowMs;
      ++missedPings_;
      ping = true;
      pingSeq = pingSeq_;
    }

    if (state_ == PS_READY && missedPings_ >= kMaxMissedPings) {
      pk::LogE("插件 '%s'：心跳丢失（%d 次 ping 未应答），按卡死处理",
               manifest_.id.c_str(), missedPings_);
      pipeBroken = true;
      report = true;
    }

    if (!report && proc_ != NULL) {
      if (WaitForSingleObject(proc_, 0) == WAIT_OBJECT_0) {
        DWORD ec = 0;
        if (GetExitCodeProcess(proc_, &ec)) code = (uint32_t)ec;
        report = true;
      }
    }

    if (!report && broken_) {
      report = true;
      pipeBroken = true;
    }

    if (report) {
      downReported_ = true;
      sessionEnd_ = true;
      wasStopping = stopRequested_ || sawShutdownAck_;
      if (pipeBroken && proc_ != NULL) {
        DWORD ec = 0;
        if (GetExitCodeProcess(proc_, &ec) && ec == STILL_ACTIVE) {
          /* killed by us: the host never reported a failure code itself, so
           * record 0xFFFFFFFF ("died without an exit code") to make the
           * on-fail restart policy treat this like a crash. */
          TerminateProcess(proc_, 1);
          if (code == 0) code = 0xFFFFFFFFu;
        }
      }
      exitCode_ = code;
    }
  }

  /* Frame write outside every lock held above.  If another send is already in
   * flight (a wedged host), skip this heartbeat instead of queueing behind it:
   * the missed-pong counter then kills the host. */
  if (ping && !report) {
    if (sendMu_.try_lock()) {
      pk::PipeChannel* ch = NULL;
      {
        std::lock_guard<std::recursive_mutex> lk(mu_);
        ch = chan_;
      }
      if (ch != NULL && ch->connected()) {
        pk::Value v = pk::Value::Map();
        v.set("seq", pk::Value((int64_t)pingSeq));
        if (!ch->SendValue(FT_PING, v)) {
          pk::LogD("插件 '%s'：心跳发送失败", manifest_.id.c_str());
        }
      }
      sendMu_.unlock();
    } else {
      pk::LogD("插件 '%s'：跳过本次心跳，已有发送在进行中",
               manifest_.id.c_str());
    }
  }

  if (report) {
    if (wasStopping) {
      pk::LogI("插件 '%s' 已正常退出 (exitCode=%u%s)", manifest_.id.c_str(), (unsigned)code,
               pipeBroken ? "，管道已关闭" : "");
    } else {
      pk::LogW("插件 '%s' 异常退出 (exitCode=%u%s)", manifest_.id.c_str(), (unsigned)code,
               pipeBroken ? "，管道断开" : "");
    }
    if (listener_ != NULL) listener_->OnInstanceDown(this, code, pipeBroken);
  }
}

} /* namespace mgr */
} /* namespace pk */
