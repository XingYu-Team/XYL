/* PluginKit host process - shared runtime context.
 *
 * One host process loads exactly one plugin, so a single process-wide context
 * is enough.  Everything that is touched from more than one thread is guarded
 * by a mutex declared here; the services table (host_service.cpp), the plugin
 * loader (plugin_loader.cpp), the message pump and the plugin worker thread all
 * talk through this struct instead of through ad-hoc globals.
 */
#ifndef PKHOST_HOST_CONTEXT_H
#define PKHOST_HOST_CONTEXT_H

#include <atomic>
#include <condition_variable>
#include <deque>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <string>
#include <vector>

#include "pk_frame.h"
#include "pk_ini.h"
#include "pk_status.h"
#include "pk_value.h"
#include "plugin_api.h"

/* SandboxPolicy lives with the B layer sources; it arrives in FT_HELLO_ACK
 * (SPEC 14.2) and main.cpp installs it after the handshake, before the plugin
 * DLL is loaded.  Default-constructed means "disabled". */
#include "sandbox/pk_sandbox.h"

namespace pkhost {

/* Result slot for one in-flight services->rpc_call().
 * Held by std::shared_ptr so that the message pump may still be filling it
 * after the waiter timed out and dropped its map entry. */
struct PendingRpc {
  std::mutex mu;
  std::condition_variable cv;
  bool done;
  int32_t status;
  std::vector<uint8_t> payload;

  PendingRpc() : done(false), status(PK_E_TIMEOUT) {}
};

/* Parsed command line. */
struct HostOptions {
  std::string dllPath;      /* --plugin (as given, made absolute if possible) */
  std::string pluginId;     /* --id */
  std::string pipeName;     /* --pipe */
  std::string session;      /* --session (informational; mgr resends in ACK) */
  bool verbose;             /* --verbose */
  uint32_t parentPid;       /* --parent-pid (0 = no watchdog) */

  HostOptions() : verbose(false), parentPid(0) {}
};

class TaskQueue;

class HostContext {
 public:
  static HostContext& Get();

  /* ---- immutable-ish state, filled during startup ---- */
  HostOptions opts;
  pk::PipeChannel* pipe;          /* owned by main.cpp */
  pk::Value config;               /* config map received in FT_HELLO_ACK */
  SandboxPolicy sandbox;          /* sandbox map received in FT_HELLO_ACK */
  std::string exeDir;             /* UTF-8, trailing backslash */
  std::string stateDir;           /* XYL_PLUGIN_STATE_DIR 或回退 <exeDir>state\ */
  std::string hostVersion;        /* "XingYu.Plugin.System/0.1.0" */
  std::string ackSession;         /* session echoed by the manager */
  uint32_t mainThreadId;          /* message pump thread id */
  uint64_t startTickMs;
  TaskQueue* taskQueue;           /* owned by main.cpp, may be NULL early */

  /* ---- lifecycle ---- */
  std::atomic<bool> shutdownRequested;
  std::atomic<int32_t> requestedExitCode;
  std::atomic<bool> pluginLoaded;
  std::atomic<bool> pluginStarted;
  std::atomic<bool> stopping;     /* true once the shutdown sequence started */

  /* ---- plugin callbacks registered through the services table ---- */
  PkRpcFnV1 rpcFn;
  void* rpcUser;
  PkEventFnV1 eventFn;
  void* eventUser;
  std::mutex handlerMu;

  /* ---- outbound rpc bookkeeping ---- */
  std::mutex rpcMu;
  std::map<uint32_t, std::shared_ptr<PendingRpc> > pendingRpc;
  uint32_t nextReqId;

  /* ---- event subscriptions (full set is pushed to the manager) ---- */
  std::mutex subMu;
  std::set<std::string> subs;

  /* ---- persistent key/value store (stateDir\<id>.ini；stateDir 优先 XYL_PLUGIN_STATE_DIR) ---- */
  std::mutex kvMu;
  pk::Ini kv;
  bool kvLoaded;
  bool kvDirty;

  /* ---- log frames emitted before the pipe was usable (SPEC 10) ---- */
  std::mutex logMu;
  std::deque<pk::Value> pendingLogs;
  bool pipeReady;

  HostContext();

  /* --- messaging helpers --- */
  bool SendFrameValue(uint32_t type, const pk::Value& v);
  /* Log to the manager (FT_LOG) and never to the log sink (no recursion). */
  void SendLog(int level, const std::string& text, const std::string& source);
  /* Log locally only (stderr sink), no FT_LOG frame. */
  void LocalLog(int level, const std::string& text);
  void SendState(const char* state, const std::string& error);
  /* Called once the pipe handshake finished; flushes buffered log frames. */
  void MarkPipeReady();

  /* --- rpc waiters --- */
  uint32_t NextReqId();
  void RegisterRpc(uint32_t reqId, const std::shared_ptr<PendingRpc>& p);
  void DropRpc(uint32_t reqId);
  void CompleteRpc(uint32_t reqId, int32_t status, const std::vector<uint8_t>& payload);

  /* --- kv helpers (callers must hold kvMu) --- */
  std::string KvPath() const;
  bool KvEnsureLoadedLocked();
  bool KvFlushLocked();

  /* Escape a plugin supplied key into something pk::Ini can round-trip
   * (no '/', '=', '%', no leading/trailing space; '[' and ']' would start a
   * section so they are escaped too). */
  static std::string KvKeyEncode(const std::string& key);

 private:
  HostContext(const HostContext&);
  HostContext& operator=(const HostContext&);
};

/* Convert a pk::Value to its textual form (used by config_get / kv_get). */
std::string ValueToText(const pk::Value& v);

/* Size in bytes the value would occupy on the wire (header excluded).
 * Allocation free: used by the frame tracer so tracing a huge snapshot binary
 * does not cost a second copy. */
size_t WireSize(const pk::Value& v);

/* One line summary of a frame for the DEBUG tracer:
 *   "recv frame type=8(FT_RPC_IN) len=123 reqId=45 from=$ctl method=echo"
 * `dir` is "recv" or "send". */
std::string FrameTraceLine(const char* dir, uint32_t type, size_t len, const pk::Value& v);

} /* namespace pkhost */

#endif /* PKHOST_HOST_CONTEXT_H */
