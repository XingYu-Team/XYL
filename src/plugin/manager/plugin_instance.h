/* PluginKit - one plugin host process: lifecycle, pipe, reader thread, restart.
 *
 * The manager owns one PluginInstance per discovered plugin.  Each instance
 * spawns pkhost.exe, connects the per plugin named pipe, performs the HELLO /
 * HELLO_ACK handshake, then runs a reader thread that dispatches frames up to
 * the manager through InstanceListener.  All process death detection,
 * heartbeat accounting and (graceful) stopping lives here; the restart policy
 * is decided by the manager.
 */
#ifndef PK_MGR_PLUGIN_INSTANCE_H
#define PK_MGR_PLUGIN_INSTANCE_H

#include <windows.h>

#include <stdint.h>

#include <map>
#include <mutex>
#include <string>
#include <vector>

#include "manager_util.h"
#include "pk_frame.h"
#include "pk_value.h"
#include "plugin_manifest.h"

namespace pk {
namespace mgr {

class PluginInstance;

struct InstanceOptions {
  std::string hostPath;      /* absolute pkhost.exe path */
  std::string session;       /* pipe session name */
  std::string pluginDir;     /* for diagnostics only */
  uint32_t managerPid;
  bool verbose;

  InstanceOptions() : managerPid(0), verbose(false) {}
};

/* Manager side callbacks.  All are invoked from the instance's session thread
 * or from the manager ticker thread; the manager must not block indefinitely. */
class InstanceListener {
 public:
  virtual ~InstanceListener() {}
  virtual void OnStateChanged(PluginInstance* inst, PluginState st) = 0;
  virtual void OnHostLog(PluginInstance* inst, int level, const std::string& text) = 0;
  virtual void OnHostEvent(PluginInstance* inst, const pk::Value& payload) = 0;
  virtual void OnHostSubscribe(PluginInstance* inst, const pk::Value& payload) = 0;
  virtual void OnHostRpcReq(PluginInstance* inst, const pk::Value& payload) = 0;
  virtual void OnHostRpcOut(PluginInstance* inst, const pk::Value& payload) = 0;
  /* Reported exactly once per host generation, from the manager ticker. */
  virtual void OnInstanceDown(PluginInstance* inst, uint32_t exitCode, bool pipeBroken) = 0;
};

class PluginInstance {
 public:
  PluginInstance(const PluginManifest& m, const InstanceOptions& opt, InstanceListener* listener);
  ~PluginInstance();

  const PluginManifest& manifest() const { return manifest_; }
  const std::string& id() const { return manifest_.id; }

  PluginState state() const;
  bool is_ready() const;
  bool stop_requested() const;
  bool session_active() const;
  bool down_reported() const;
  uint32_t pid() const;
  uint32_t restarts() const;
  void IncRestarts();
  /* 重启预算（restarts_）的清零与时间窗起点。
   * 预算只增不减会让"曾经崩过几次、后来恢复得很好"的插件在之后再死一次时被
   * 永久放弃，所以两处要清零：① 距窗口起点超过 restart_window_ms（策略侧判）；
   * ② 人工 ctl load / ctl restart 成功之后（OpLoad 里调）。 */
  void ResetRestartBudget();
  uint64_t restart_window_start_ms() const;
  void SetRestartWindowStartMs(uint64_t tickMs);
  uint32_t uptime_ms() const;
  int last_status() const;
  std::string last_error() const;
  uint32_t exit_code() const;

  void SetState(PluginState s);
  void SetLastError(int status, const std::string& text);

  /* Spawn the host and start the session thread.  False if a session is live. */
  bool StartAsync();
  /* Ask the host to shut down (returns immediately). */
  void StopAsync(uint32_t timeoutMs);
  /* Block until FT_SHUTDOWN_ACK or the process exits, at most timeoutMs+2000,
   * then TerminateProcess.  Only meaningful after StopAsync(). */
  bool WaitStop(uint32_t timeoutMs);
  /* Blocking helpers used by `unload` / `shutdown`. */
  bool WaitDown(uint32_t timeoutMs);
  bool WaitSessionIdle(uint32_t timeoutMs);
  void KillProcess();

  bool SendValue(uint32_t type, const pk::Value& v);
  /* Heartbeat the ticker thread fires at `seq`; never blocks on the state lock. */
  void SendPing(uint32_t seq);

  /* Called by the manager ticker (~500ms): heartbeat, process exit polling. */
  void Ticker(uint64_t nowMs);

  std::vector<std::string> subscriptions() const;
  void set_subscriptions(const std::vector<std::string>& topics);
  bool IsSubscribed(const std::string& topic) const;

 private:
  PluginInstance(const PluginInstance&);
  PluginInstance& operator=(const PluginInstance&);

  void SessionMain();
  bool RunSession(std::string* err);
  bool SpawnProcess(std::string* err);
  void DispatchFrame(uint32_t type, const pk::Value& v);
  void CloseChannel();
  std::string BuildCommandLine(const std::string& pipeName) const;
  std::wstring BuildEnvironmentBlockW() const;

  /* Guards the channel pointer AND serialises every frame write.  Lock order is
   * always sendMu_ before mu_.  A write can block (full pipe, wedged host), so
   * no frame may be written while mu_ is held: that would also block status
   * queries, the heartbeat bookkeeping and the control channel. */
  std::mutex sendMu_;

  PluginManifest manifest_;
  InstanceOptions opt_;
  InstanceListener* listener_;

  mutable std::recursive_mutex mu_;
  pk::PipeChannel* chan_;
  HANDLE proc_;
  uint32_t processId_;

  PluginState state_;
  uint32_t restarts_;
  uint64_t restartWindowStartMs_; /* 本窗口第一次重启的 TickMs；0 = 窗口未开始 */
  int lastStatus_;
  std::string lastError_;

  uint64_t readyTickMs_;
  uint64_t lastPingMs_;
  uint32_t pingSeq_;
  int missedPings_;

  bool stopRequested_;
  bool sessionActive_;
  bool downReported_;
  bool sessionEnd_;
  bool broken_;
  bool sawShutdownAck_;
  uint32_t exitCode_;

  HANDLE shutdownAckEvent_;
  std::vector<std::string> subs_;
};

} /* namespace mgr */
} /* namespace pk */

#endif /* PK_MGR_PLUGIN_INSTANCE_H */
