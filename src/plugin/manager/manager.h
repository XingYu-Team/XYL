/* PluginKit - manager: discovery, start ordering, routing, heartbeat, restart.
 *
 * One Manager per process.  It owns every PluginInstance, routes events and
 * rpc between hosts, aggregates host logs and answers control channel
 * commands.  All public command helpers are thread safe (called from the
 * control channel thread).
 */
#ifndef PK_MGR_MANAGER_H
#define PK_MGR_MANAGER_H

#include <windows.h>

#include <stdint.h>

#include <condition_variable>
#include <map>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#include "pk_value.h"
#include "plugin_instance.h"
#include "plugin_manifest.h"

namespace pk {
namespace mgr {

class ControlServer;

/* 嵌入模式的观察者（XingYu.Plugin.System.dll 用）。
 *
 * 守护进程模式只把事件写进日志文件/转发给订阅者；嵌入模式没有"日志文件"这条
 * 必经之路，所以 Manager 在原有的三条处理路径上**额外**把事件交给 observer。
 * Manager **不拥有** observer：调用方保证它在 Manager 存活期间有效（pkembed
 * 让 observer 活得比 Manager 长）。
 *
 * 线程模型：三个回调都在 Manager 自己的线程上触发（插件会话线程 / ticker 线程 /
 * ctl 连接线程），并且**在 Manager 的内部锁之外**调用——因为外层（宿主回调）
 * 很可能再调回 PkEmbed* API，持锁跨边界会自锁。 */
class ManagerObserver {
 public:
  virtual ~ManagerObserver() {}
  /* 插件日志：pluginId 为插件 id，level 与 pk_log.h 的 LogLevel 数值一致。 */
  virtual void OnEmbedLog(int level, const std::string& pluginId, const std::string& text) {
    (void)level;
    (void)pluginId;
    (void)text;
  }
  /* 状态变化：state 是 StateName() 的字符串（discovered/spawning/ready/...），
   * status 是本代最后一次已知的 pk 状态码。 */
  virtual void OnEmbedState(const std::string& pluginId, const std::string& state, int status) {
    (void)pluginId;
    (void)state;
    (void)status;
  }
  /* 插件 publish 的事件：topic 取自事件帧，payload 是事件体（可能为 null）。 */
  virtual void OnEmbedEvent(const std::string& pluginId, const std::string& topic,
                            const pk::Value& payload) {
    (void)pluginId;
    (void)topic;
    (void)payload;
  }
};

struct ManagerOptions {
  std::string pluginDir;
  std::string session;
  std::string logDir;
  std::string hostPath;
  bool verbose;
  bool noAutoStart;
  uint32_t runForMs; /* 0 = run until asked to stop */
  /* false = 不创建 ControlServer、不监听命名管道（嵌入模式的正常取值）。
   *
   * 默认 true 是刻意的：pkmgr.exe 的守护/ctl/smoke 路径在 Init 之前不会碰这个
   * 字段，把它默认成 false 会让 ctl 管道凭空消失、tests\smoke.cmd 全挂。
   * 嵌入方（pkembed.cpp）**永远显式赋值**，所以 pk_embed.h 里
   * "enable_ctl 默认不监听" 的契约不受这个默认值影响。 */
  bool enableCtl;
  /* 不拥有；默认 NULL = 行为与改造前完全一致。 */
  ManagerObserver* observer;

  ManagerOptions()
      : verbose(false), noAutoStart(false), runForMs(0), enableCtl(true), observer(NULL) {}
};

class Manager : public InstanceListener {
 public:
  Manager();
  virtual ~Manager();

  /* Discover plugins, start the control channel and the ticker, then start the
   * auto_start plugins in dependency/priority order. */
  bool Init(const ManagerOptions& opt, std::string* err);

  /* Daemon main loop.  Returns the process exit code (0 = clean). */
  int Run();

  /* Thread safe quit request (control handler, ctl `shutdown`). */
  void RequestQuit(const std::string& reason);
  bool quitting() const;

  const std::string& session() const { return opt_.session; }

  /* ---- control commands (each returns a pk status code) ---- */
  void OpList(pk::Value* result);
  int OpStatus(const std::string& id, pk::Value* result);
  int OpLoad(const std::string& id, pk::Value* result);
  int OpUnload(const std::string& id, pk::Value* result);
  int OpRestart(const std::string& id, pk::Value* result);
  int OpCall(const std::string& id, const std::string& method, const pk::Value* payload,
             pk::Value* result, uint32_t timeoutMs);
  void OpShutdown();
  int OpPing(pk::Value* result);

  /* ---- InstanceListener ---- */
  virtual void OnStateChanged(PluginInstance* inst, PluginState st);
  virtual void OnHostLog(PluginInstance* inst, int level, const std::string& text);
  virtual void OnHostEvent(PluginInstance* inst, const pk::Value& payload);
  virtual void OnHostSubscribe(PluginInstance* inst, const pk::Value& payload);
  virtual void OnHostRpcReq(PluginInstance* inst, const pk::Value& payload);
  virtual void OnHostRpcOut(PluginInstance* inst, const pk::Value& payload);
  virtual void OnInstanceDown(PluginInstance* inst, uint32_t exitCode, bool pipeBroken);

 private:
  Manager(const Manager&);
  Manager& operator=(const Manager&);

  struct CtlWait {
    std::mutex mu;
    std::condition_variable cv;
    bool done;
    int status;
    pk::Value payload;
    CtlWait() : done(false), status(PK_E_INTERNAL) {}
  };

  struct PendingRpc {
    std::string source;     /* plugin id, empty when the ctl client is the caller */
    uint32_t sourceReqId;
    std::string target;
    std::string method;
    uint64_t deadlineMs;
    std::shared_ptr<CtlWait> wait;
    PendingRpc() : sourceReqId(0), deadlineMs(0) {}
  };

  void TickerMain();
  void ShutdownAll();
  uint32_t NextReqId();
  PluginInstance* Find(const std::string& id) const;
  std::vector<PluginInstance*> Snapshot() const;
  void ReplyRpcError(PluginInstance* target, uint32_t reqId, int status);
  void ExpirePending(uint64_t nowMs);
  /* Wake every ctl caller still waiting on a plugin reply (PK_E_STATE). */
  void AbortPendingRpcs(const char* reason);
  void HandleRestartPolicy(PluginInstance* inst, uint32_t exitCode);
  void FillEntry(PluginInstance* inst, pk::Value* out);

  ManagerOptions opt_;
  ControlServer* ctl_;
  HANDLE quitEvent_;
  volatile LONG tickerStop_;
  std::thread tickerThread_;
  bool tickerRunning_;
  uint32_t managerPid_;

  mutable std::mutex mu_;
  std::map<std::string, PluginInstance*> instances_;
  std::vector<std::string> order_; /* discovery order for logs */
  std::map<uint32_t, PendingRpc> pending_;
  uint32_t nextReqId_;
  bool quitting_;
  bool shuttingDown_;
};

} /* namespace mgr */
} /* namespace pk */

#endif /* PK_MGR_MANAGER_H */
