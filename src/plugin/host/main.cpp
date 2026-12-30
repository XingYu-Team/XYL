/* PluginKit host process (pkhost.exe) - entry point.
 *
 *   pkhost.exe --plugin <dll> --id <pluginId> --pipe <pipeName>
 *              [--cef 0|1] [--session <name>] [--verbose] [--parent-pid <pid>]
 *
 * The host knows nothing about the browser engine used by plugins (SPEC 8.0): it
 * does not link libcef, does not include any browser-engine header and never
 * initialises or shuts it down.  Plugins do that themselves through the pkcef
 * library, and the engine's child processes are served by a separate image.
 * --cef is accepted only for command line compatibility and then ignored.
 *
 * Startup order is frozen by SPEC.md section 9 - do not shuffle it:
 *   1. parse the command line (tolerantly: foreign switches must pass)
 *   2. logging sink
 *   3. pipe connect + HELLO / HELLO_ACK
 *   4. LoadLibraryEx -> api version -> pkPluginQuery -> Load -> Start
 *   5. message pump (main thread) + plugin worker thread (serial task queue)
 *   6. SHUTDOWN -> stop queue -> Stop -> Unload -> FreeLibrary
 *                 -> SHUTDOWN_ACK -> exit with the requested exit code
 *
 * Steps 1 and 3 live in host_cmdline.cpp / host_lifecycle.cpp; this file owns
 * the ordering, the message pump and the plugin load sequence.
 */
#include <windows.h>
#include <shellapi.h>

#include <cstdio>
#include <cstring>
#include <map>
#include <string>
#include <vector>

#include "pk_frame.h"
#include "pk_log.h"
#include "pk_platform.h"
#include "pk_status.h"
#include "pk_value.h"
#include "pk_wire.h"
#include "plugin_api.h"

#include "host_cmdline.h"
#include "host_context.h"
#include "host_lifecycle.h"
#include "host_service.h"
#include "plugin_loader.h"
#include "sandbox/pk_sandbox.h"
#include "task_queue.h"

using namespace pkhost;
using namespace pk;

namespace {

PluginLoader* g_loader = NULL;
TaskQueue* g_tasks = NULL;

/* ------------------------------------------------------------------ */
/* parent watchdog                                                     */
/* ------------------------------------------------------------------ */
DWORD WINAPI ParentWatchdogThread(LPVOID param) {
  const uint32_t pid = (uint32_t)(uintptr_t)param;
  HANDLE h = ::OpenProcess(SYNCHRONIZE, FALSE, (DWORD)pid);
  if (!h) {
    pk::LogW("父进程守护: OpenProcess(%u) 失败 (%s) - 不启用守护",
             (unsigned)pid, pk::LastErrorText(::GetLastError()).c_str());
    return 0;
  }
  pk::LogI("父进程守护已启用: pid=%u", (unsigned)pid);
  ::WaitForSingleObject(h, INFINITE);
  ::CloseHandle(h);
  pk::LogW("父进程 pid=%u 已退出; 宿主进程随之终止", (unsigned)pid);
  ::ExitProcess(1);
  return 0;
}

void StartParentWatchdog(uint32_t pid) {
  if (!pid) return;
  HANDLE t = ::CreateThread(NULL, 0, &ParentWatchdogThread, (LPVOID)(uintptr_t)pid, 0, NULL);
  if (!t) {
    pk::LogW("无法启动父进程守护线程 (%s)",
             pk::LastErrorText(::GetLastError()).c_str());
    return;
  }
  ::CloseHandle(t);
}

/* ------------------------------------------------------------------ */
/* inbound rpc / event execution (runs on the plugin worker thread)     */
/* ------------------------------------------------------------------ */
void* OutBufAlloc(void* /*opaque*/, uint32_t bytes) {
  if (bytes == 0) return NULL;
  return (void*)(new uint8_t[bytes]);
}

void ExecuteRpcIn(uint32_t reqId, const std::string& from, const std::string& method,
                  const std::vector<uint8_t>& payload) {
  HostContext& ctx = HostContext::Get();
  int32_t status = PK_E_UNSUPPORTED;
  std::vector<uint8_t> reply;

  pk::LogD("rpc_in 派发到插件工作线程: reqId=%u from=%s method=%s bytes=%u",
           (unsigned)reqId, from.c_str(), method.c_str(), (unsigned)payload.size());

  PkRpcFnV1 fn = NULL;
  void* user = NULL;
  {
    std::lock_guard<std::mutex> lk(ctx.handlerMu);
    fn = ctx.rpcFn;
    user = ctx.rpcUser;
  }

  const uint8_t* in = payload.empty() ? NULL : &payload[0];
  const uint32_t inLen = (uint32_t)payload.size();

  if (fn) {
    PkOutBufV1 ob;
    memset(&ob, 0, sizeof(ob));
    ob.opaque = NULL;
    ob.alloc = &OutBufAlloc;
    status = fn(user, method.c_str(), in, inLen, &ob);
    if (ob.data) {
      if (ob.size) reply.assign(ob.data, ob.data + ob.size);
      delete[] ob.data; /* host owns whatever the plugin allocated */
    }
  } else if (g_loader && g_loader->hasRpc()) {
    status = g_loader->InvokeRpc(method.c_str(), in, inLen, &reply);
  } else {
    pk::LogW("rpc_in reqId=%u method=%s: 插件既未注册 rpc 处理器, 也没有导出 "
             "pkPluginRpc, 将回复 UNSUPPORTED",
             (unsigned)reqId, method.c_str());
  }

  pk::LogD("rpc_in 处理完成: from=%s method=%s reqId=%u 结果=%s (%u bytes)", from.c_str(), method.c_str(),
           (unsigned)reqId, pk::StatusName(status), (unsigned)reply.size());

  pk::Value v = pk::Value::Map();
  v["reqId"] = (int32_t)reqId;
  v["status"] = status;
  if (reply.empty()) v["payload"] = pk::Value::Binary("", 0);
  else v["payload"] = pk::Value::Binary(&reply[0], reply.size());
  if (!ctx.SendFrameValue(FT_RPC_OUT, v)) {
    pk::LogW("rpc_in reqId=%u: FT_RPC_OUT 帧未能发出", (unsigned)reqId);
  }
}

void ExecuteEventFwd(const std::string& topic, const std::vector<uint8_t>& payload) {
  HostContext& ctx = HostContext::Get();
  PkEventFnV1 fn = NULL;
  void* user = NULL;
  {
    std::lock_guard<std::mutex> lk(ctx.handlerMu);
    fn = ctx.eventFn;
    user = ctx.eventUser;
  }
  const uint8_t* p = payload.empty() ? NULL : &payload[0];
  const uint32_t len = (uint32_t)payload.size();
  if (fn) {
    const int32_t rc = fn(user, topic.c_str(), p, len);
    if (rc != PK_OK) pk::LogW("事件处理器(%s) 返回 rc=%d", topic.c_str(), (int)rc);
  } else if (g_loader && g_loader->hasEvent()) {
    const int32_t rc = g_loader->InvokeEvent(topic.c_str(), p, len);
    if (rc != PK_OK) pk::LogW("pkPluginEvent(%s) 返回 rc=%d", topic.c_str(), (int)rc);
  } else {
    pk::LogD("事件 %s 已丢弃: 插件未注册事件处理器", topic.c_str());
  }
}

/* ------------------------------------------------------------------ */
/* message pump                                                        */
/* ------------------------------------------------------------------ */
void HandleFrame(uint32_t type, const pk::Value& v) {
  HostContext& ctx = HostContext::Get();
  switch (type) {
    case FT_PING: {
      pk::Value r = pk::Value::Map();
      r["seq"] = (int32_t)v.getInt("seq", 0);
      r["busy"] = (int32_t)((g_tasks && g_tasks->Pending() > 0) ? 1 : 0);
      ctx.SendFrameValue(FT_PONG, r);
      break;
    }
    case FT_SHUTDOWN: {
      const int64_t code = v.getInt("exitCode", 0);
      const std::string reason = v.getStr("reason");
      pk::LogI("收到 FT_SHUTDOWN: reason='%s' exitCode=%d timeoutMs=%d", reason.c_str(),
               (int)code, (int)v.getInt("timeoutMs", 0));
      ctx.requestedExitCode = (int32_t)code;
      ctx.shutdownRequested = true;
      break;
    }
    case FT_RPC_IN: {
      const uint32_t reqId = (uint32_t)v.getInt("reqId", 0);
      const std::string from = v.getStr("from");
      const std::string method = v.getStr("method");
      std::vector<uint8_t> payload;
      const std::vector<uint8_t>* pb = v.getBinary("payload");
      if (pb) payload = *pb;
      if (!g_tasks || ctx.stopping) {
        pk::LogW("rpc_in reqId=%u method=%s 被拒绝: 工作队列不可用 "
                 "(g_tasks=%d stopping=%d), 将回复 STATE",
                 (unsigned)reqId, method.c_str(), g_tasks ? 1 : 0, ctx.stopping ? 1 : 0);
        pk::Value r = pk::Value::Map();
        r["reqId"] = (int32_t)reqId;
        r["status"] = (int32_t)PK_E_STATE;
        r["payload"] = pk::Value::Binary("", 0);
        ctx.SendFrameValue(FT_RPC_OUT, r);
        break;
      }
      if (!g_tasks->PushJob([reqId, from, method, payload]() {
            ExecuteRpcIn(reqId, from, method, payload);
          })) {
        pk::LogW("rpc_in reqId=%u method=%s 被拒绝: 工作队列已满 (pending=%u)",
                 (unsigned)reqId, method.c_str(), (unsigned)g_tasks->Pending());
        pk::Value r = pk::Value::Map();
        r["reqId"] = (int32_t)reqId;
        r["status"] = (int32_t)PK_E_LIMIT;
        r["payload"] = pk::Value::Binary("", 0);
        ctx.SendFrameValue(FT_RPC_OUT, r);
      } else if (pk::GetLogMinLevel() <= pk::PKL_DEBUG) {
        pk::LogD("rpc_in reqId=%u 已入插件工作队列 (pending=%u)", (unsigned)reqId,
                 (unsigned)g_tasks->Pending());
      }
      break;
    }
    case FT_EVENT_FWD: {
      const std::string topic = v.getStr("topic");
      std::vector<uint8_t> payload;
      const std::vector<uint8_t>* pb = v.getBinary("payload");
      if (pb) payload = *pb;
      if (!g_tasks || ctx.stopping) {
        pk::LogW("event_fwd topic=%s 已丢弃: 工作队列不可用", topic.c_str());
        break;
      }
      if (!g_tasks->PushJob([topic, payload]() { ExecuteEventFwd(topic, payload); })) {
        pk::LogW("event_fwd topic=%s 已丢弃: 工作队列已满 (pending=%u)",
                 topic.c_str(), (unsigned)g_tasks->Pending());
      }
      break;
    }
    case FT_TASK: {
      const uint32_t taskId = (uint32_t)v.getInt("taskId", 0);
      std::vector<uint8_t> payload;
      const std::vector<uint8_t>* pb = v.getBinary("payload");
      if (pb) payload = *pb;
      if (!g_tasks) {
        pk::LogW("任务 %u 已丢弃: 没有任务队列", (unsigned)taskId);
        break;
      }
      if (!g_tasks->PushTask(taskId, payload)) {
        pk::LogW("任务 %u 被拒绝: 队列已满或正在退出 (pending=%u)",
                 (unsigned)taskId, (unsigned)g_tasks->Pending());
      }
      break;
    }
    case FT_RPC_RESP: {
      const uint32_t reqId = (uint32_t)v.getInt("reqId", 0);
      const int32_t status = (int32_t)v.getInt("status", (int64_t)PK_OK);
      std::vector<uint8_t> payload;
      const std::vector<uint8_t>* pb = v.getBinary("payload");
      if (pb) payload = *pb;
      ctx.CompleteRpc(reqId, status, payload);
      break;
    }
    case FT_HELLO_ACK:
      pk::LogD("重复的 HELLO_ACK 已忽略");
      break;
    default:
      pk::LogD("忽略未知帧 type=%u (%s)", (unsigned)type, pk::FrameTypeName(type));
      break;
  }
}

void Pump() {
  HostContext& ctx = HostContext::Get();
  while (!ctx.shutdownRequested) {
    uint32_t type = 0;
    std::vector<uint8_t> payload;
    if (!ctx.pipe->RecvFrame(&type, &payload, 200)) {
      if (!ctx.pipe->connected()) {
        pk::LogW("管理端已关闭管道 (%s)", ctx.pipe->error().c_str());
        break;
      }
      continue; /* timeout: re-check the shutdown flag */
    }

    pk::Value v = pk::Value::Map();
    bool decoded = true;
    if (!payload.empty()) {
      pk::Reader rd(payload);
      decoded = rd.value(&v);
      if (decoded && !v.isMap()) {
        /* A frame carried a non-map top level value; the protocol says map. */
        pk::LogW("接收帧 type=%u(%s) len=%u: 顶层值不是 map (type=%d)",
                 (unsigned)type, pk::FrameTypeName(type), (unsigned)payload.size(), v.type());
      }
    }

    /* Trace *before* any business handling so that "host received it" is
     * provable even when the frame is dropped further down. */
    if (pk::GetLogMinLevel() <= pk::PKL_DEBUG) {
      pk::LogD("%s", FrameTraceLine("recv", type, payload.size(), v).c_str());
    }
    if (!decoded) {
      pk::LogW("接收帧 type=%u(%s) len=%u: payload 不是合法的 pk::Value, 已丢弃",
               (unsigned)type, pk::FrameTypeName(type), (unsigned)payload.size());
      continue;
    }
    HandleFrame(type, v);
  }
}

/* ------------------------------------------------------------------ */
/* failure helper                                                      */
/* ------------------------------------------------------------------ */
int Fail(HostContext& ctx, PluginLoader* loader, const std::string& msg, int code) {
  pk::LogE("%s", msg.c_str());
  ctx.SendState("failed", msg);
  if (loader) {
    std::string ignored;
    loader->ReleaseModule(&ignored);
  }
  if (ctx.pipe) {
    ctx.pipe->Close();
    delete ctx.pipe;
    ctx.pipe = NULL;
  }
  pk::ShutdownLog();
  return code;
}

} /* namespace */

int main(int /*argc*/, char** /*argv*/) {
  /* ---- 1. command line ------------------------------------------- */
  int wargc = 0;
  wchar_t** wargv = ::CommandLineToArgvW(::GetCommandLineW(), &wargc);
  CmdLine cmd;
  std::string perr;
  if (wargv) {
    if (!ParseArgs(wargc, wargv, &cmd, &perr)) {
      ::LocalFree(wargv);
      fprintf(stderr, "pkhost: bad command line: %s\n", perr.c_str());
      return 2;
    }
  }

  /* HostContext must be built on the pump (main) thread so that
   * mainThreadId is correct for rpc self-lock detection. */
  HostContext& ctx = HostContext::Get();
  ctx.mainThreadId = (uint32_t)::GetCurrentThreadId();

  std::string err;

  if (wargv) ::LocalFree(wargv);

  if (cmd.help) {
    PrintUsage();
    return 0;
  }
  if (!ValidateArgs(cmd, &err)) {
    fprintf(stderr, "pkhost: %s\n", err.c_str());
    return 2;
  }

  /* ---- 2. logging -------------------------------------------------- */
  pk::SetLogMinLevel(cmd.verbose ? pk::PKL_DEBUG : pk::PKL_INFO);
  pk::AddStderrSink();
  InstallPipeLogSink();

  FillHostOptions(cmd, &ctx.opts);

  pk::LogI("PluginKit 宿主启动: %s pid=%u id=%s dll=%s pipe=%s",
           ctx.hostVersion.c_str(), ::GetCurrentProcessId(), cmd.pluginId.c_str(),
           ctx.opts.dllPath.c_str(), cmd.pipeName.c_str());

  /* Compatibility only: the plugin initialises CEF itself (SPEC 8.0), so the
   * legacy switches are accepted and then ignored - never an error. */
  if (cmd.compatEngineFlag) {
    pk::LogD("忽略 --cef: 本宿主不含 CEF 代码, CEF 由插件自行初始化");
  }
  if (cmd.compatSingleProcessFlag) {
    pk::LogD("忽略 --cef-single-process: 本宿主不含 CEF 代码");
  }

  StartParentWatchdog(cmd.parentPid);

  /* ---- 3. pipe handshake ------------------------------------------- */
  {
    const int hsRc = ConnectAndHandshake(ctx, cmd);
    if (hsRc != 0) return hsRc;
  }

  /* ---- 3b. sandbox (B layer) --------------------------------------- *
   * SPEC 14.3: install after the handshake (the policy arrives in HELLO_ACK)
   * and before LoadLibraryExW, so the plugin's very first calls are covered.
   * When the sandbox is off this returns immediately and logs nothing. */
  if (!SandboxInstall(ctx.sandbox)) {
    return Fail(ctx, NULL, "沙箱安装失败且 fail_open = 0", 11);
  }

  /* ---- 4. plugin --------------------------------------------------- */
  TaskQueue tasks;
  g_tasks = &tasks;
  ctx.taskQueue = &tasks;

  PluginLoader loader;
  g_loader = &loader;

  if (!loader.Load(ctx.opts.dllPath, &err)) return Fail(ctx, &loader, err, 6);

  if (!loader.CheckApiVersion(&err)) return Fail(ctx, &loader, err, 7);

  PkHostServicesV1 services;
  BuildServices(&services, &ctx);

  std::string desc;
  if (!loader.Query(&services, &desc, &err)) return Fail(ctx, &loader, err, 8);

  std::map<std::string, std::string> meta;
  if (!ParsePluginDescriptor(desc, &meta)) {
    pk::LogW("pkPluginQuery 返回的描述串无法解析: '%s'", desc.c_str());
  }
  std::string metaId, metaVersion, metaRequires, metaCaps;
  if (meta.count("id")) metaId = meta["id"];
  if (meta.count("version")) metaVersion = meta["version"];
  if (meta.count("requires")) metaRequires = meta["requires"];
  if (meta.count("capabilities")) metaCaps = meta["capabilities"];
  pk::LogI("插件描述: id=%s version=%s requires=%s capabilities=%s",
           metaId.c_str(), metaVersion.c_str(), metaRequires.c_str(), metaCaps.c_str());

  if (!metaId.empty() && metaId != cmd.pluginId) {
    pk::LogW("描述串中的 id '%s' 与 --id '%s' 不一致 (以 --id 为准)",
             metaId.c_str(), cmd.pluginId.c_str());
  }
  /* `requires=cef` is manifest metadata for the manager, not a host switch
   * (SPEC 8.0): the plugin initialises CEF itself, so nothing to verify here. */

  tasks.SetTaskSink([&loader](uint32_t taskId, const std::vector<uint8_t>& payload) {
    const int32_t rc = loader.InvokeTask(taskId, payload);
    if (rc == PK_E_UNSUPPORTED) {
      pk::LogW("任务 %u 已丢弃: 插件未导出 pkPluginTask", (unsigned)taskId);
    } else if (rc != PK_OK) {
      pk::LogW("pkPluginTask(%u) 返回 rc=%d", (unsigned)taskId, (int)rc);
    }
  });

  if (!loader.CallLoad(&err)) return Fail(ctx, &loader, err, 9);
  ctx.pluginLoaded = true;
  ctx.SendState("loaded", "");

  if (!loader.CallStart(&err)) return Fail(ctx, &loader, err, 10);
  ctx.pluginStarted = true;
  ctx.SendState("ready", "");

  /* Worker starts only now: nothing the plugin posted during Load/Start may run
   * concurrently with those calls. */
  if (!tasks.Start(cmd.pluginId + ":worker")) {
    pk::LogW("无法创建插件工作线程");
  }

  /* ---- 5. message pump --------------------------------------------- */
  Pump();

  /* ---- 6. orderly shutdown ----------------------------------------- */
  ctx.stopping = true;
  ctx.shutdownRequested = true;
  pk::LogI("开始退出流程: exitCode=%d", (int)ctx.requestedExitCode.load());

  tasks.Stop();
  ctx.taskQueue = NULL;
  g_tasks = NULL;

  StopPluginAndAck(ctx, loader);

  /* SPEC 14.3: uninstall *after* FreeLibrary so the plugin's own unload
   * sequence is not caught by hooks it may trip over. */
  SandboxUninstall();

  const int exitCode = (int)ctx.requestedExitCode.load();
  pk::LogI("宿主进程退出, 退出码=%d", exitCode);

  ClosePipe(ctx);
  pk::ShutdownLog();
  return exitCode;
}
