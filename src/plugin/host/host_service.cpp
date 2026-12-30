/* PluginKit host process - PkHostServicesV1 assembly and host side plumbing.
 *
 * This translation unit fills the frozen services table (see host_service.h)
 * and owns the pieces every other host source depends on: the process wide
 * HostContext, the messaging helpers (FT_LOG / FT_STATE / frame tracing), the
 * rpc waiter bookkeeping and the log plumbing.  The service callbacks
 * themselves live in host_config.cpp (config + kv) and host_rpc.cpp (rpc,
 * events, tasks).
 */
#include "host_service.h"

#include <windows.h>

#include <cstring>
#include <sstream>
#include <string>
#include <vector>

#include "host_context.h"
#include "host_internal.h"
#include "pk_log.h"
#include "pk_platform.h"
#include "task_queue.h"

namespace pkhost {

using namespace pk;


/* Writes to the builtin sinks only (stderr / file), never to the pipe sink.
 * Declared here because HostContext::LocalLog needs it before its definition. */
void HostLocalLog(int level, const std::string& text);

/* static_cast<HostContext*>(void*) shortcut used by every service callback. */
HostContext* C(void* ctx) { return static_cast<HostContext*>(ctx); }

/* ------------------------------------------------------------------ */
/* Value formatting                                                     */
/* ------------------------------------------------------------------ */
std::string ValueToText(const pk::Value& v) {
  if (v.isString()) return v.asString();
  if (v.isBool()) return v.asBool() ? std::string("true") : std::string("false");
  if (v.isInt()) {
    std::ostringstream os;
    os << v.asInt();
    return os.str();
  }
  if (v.type() == pk::VT_DOUBLE) {
    std::ostringstream os;
    os << v.asDouble();
    return os.str();
  }
  return v.dump();
}

/* ------------------------------------------------------------------ */
/* Frame tracing (DEBUG only, enabled by --verbose)                     */
/* ------------------------------------------------------------------ */
size_t WireSize(const pk::Value& v) {
  switch (v.type()) {
    case pk::VT_NULL:
      return 1;
    case pk::VT_BOOL:
      return 2;
    case pk::VT_INT:
      return 9; /* tag + i64 */
    case pk::VT_DOUBLE:
      return 9;
    case pk::VT_STRING:
      return 1u + 4u + v.asString().size();
    case pk::VT_BINARY:
      return 1u + 4u + v.asBinary().size();
    case pk::VT_ARRAY: {
      size_t n = 5; /* tag + count */
      const size_t cnt = v.size();
      for (size_t i = 0; i < cnt; ++i) n += WireSize(v.at(i));
      return n;
    }
    case pk::VT_MAP: {
      size_t n = 5;
      const std::vector<std::string> ks = v.keys();
      for (size_t i = 0; i < ks.size(); ++i) {
        n += 4u + ks[i].size();
        const pk::Value* child = v.find(ks[i].c_str());
        if (child) n += WireSize(*child);
      }
      return n;
    }
    default:
      return 0;
  }
}

std::string FrameTraceLine(const char* dir, uint32_t type, size_t len, const pk::Value& v) {
  std::ostringstream os;
  /* pk::FrameTypeName() returns "RPC_IN"; the wire enum is FT_RPC_IN, which is
   * what the integration logs are grepping for. */
  const std::string tname = std::string("FT_") + pk::FrameTypeName(type);
  os << (dir ? dir : "?") << " frame type=" << (unsigned)type << "(" << tname
     << ") len=" << (unsigned long long)len;
  if (!v.isMap()) {
    if (!v.isNull()) os << " payload_type=" << v.type();
    return os.str();
  }
  if (v.has("reqId")) os << " reqId=" << v.getInt("reqId", 0);
  if (v.has("seq")) os << " seq=" << v.getInt("seq", 0);
  if (v.has("taskId")) os << " taskId=" << v.getInt("taskId", 0);
  if (v.has("status")) os << " status=" << v.getInt("status", 0);
  if (v.has("from")) os << " from=" << v.getStr("from");
  if (v.has("target")) os << " target=" << v.getStr("target");
  if (v.has("method")) os << " method=" << v.getStr("method");
  if (v.has("topic")) os << " topic=" << v.getStr("topic");
  if (v.has("state")) os << " state=" << v.getStr("state");
  if (v.has("source")) os << " source=" << v.getStr("source");
  if (v.has("level")) os << " level=" << v.getInt("level", 0);
  const std::vector<uint8_t>* pb = v.getBinary("payload");
  if (pb) os << " bytes=" << (unsigned long long)pb->size();
  return os.str();
}

/* ------------------------------------------------------------------ */
/* HostContext                                                         */
/* ------------------------------------------------------------------ */

/* 读取 UTF-8 路径环境变量（XYL_PLUGIN_STATE_DIR）。返回空串 = 未设置 / 空值 /
 * 读取失败 —— 调用方按旧行为回退 <exeDir>state\。用 GetEnvironmentVariableW
 * 读取宽字符再转 UTF-8，避免依赖 ANSI 代码页；环境变量值超过初始缓冲区时按需
 * 扩大重试一次。 */
std::string ReadStateDirEnvUtf8() {
  DWORD cap = 512;
  for (int attempt = 0; attempt < 2; ++attempt) {
    std::vector<wchar_t> buf(cap);
    const DWORD n = ::GetEnvironmentVariableW(L"XYL_PLUGIN_STATE_DIR", &buf[0], cap);
    if (n == 0) return std::string(); /* 未设置、空值或读取失败：回退 */
    if (n < cap) return pk::Utf8FromWide(&buf[0]);
    cap = n + 1; /* 需要更大缓冲区（含结尾 NUL）：重试一次 */
  }
  return std::string();
}

HostContext::HostContext()
    : pipe(NULL),
      mainThreadId(GetCurrentThreadId()),
      startTickMs(pk::TickMs()),
      taskQueue(NULL),
      rpcFn(NULL),
      rpcUser(NULL),
      eventFn(NULL),
      eventUser(NULL),
      nextReqId(0),
      kvLoaded(false),
      kvDirty(false),
      pipeReady(false) {
  shutdownRequested = false;
  requestedExitCode = 0;
  pluginLoaded = false;
  pluginStarted = false;
  stopping = false;
  /* 公开 host_version：XYL 插件运行时标识（原 PluginKit/1.0.0）。 */
  hostVersion = "XingYu.Plugin.System/0.1.0";
  exeDir = pk::ExeDirectory();
  /* 状态目录（kv）：优先环境变量 XYL_PLUGIN_STATE_DIR（由 XYL 主程序在启动 pkhost
   * 前设置的 UTF-8 路径；pkhost 继承环境）；未设置/空/读取失败才回退旧行为
   * <exeDir>state\（测试 harness 无 env 时仍落这里）。 */
  const std::string envStateDir = ReadStateDirEnvUtf8();
  stateDir = !envStateDir.empty() ? envStateDir : pk::JoinPath(exeDir, "state");
}

HostContext& HostContext::Get() {
  static HostContext* inst = new HostContext();
  return *inst;
}

namespace {
/* Guards against the tracer re-entering itself: logging a "send frame" line
 * emits an FT_LOG frame, which would otherwise be traced again. */
thread_local bool t_sendTraceBusy = false;
} /* namespace */

bool HostContext::SendFrameValue(uint32_t type, const pk::Value& v) {
  if (!pipe || !pipe->valid()) {
    pk::LogW("发送帧 type=%u(%s): 通道不可用, 该帧已丢弃",
             (unsigned)type, pk::FrameTypeName(type));
    return false;
  }
  /* FT_LOG is never traced: its content *is* the log line it would produce. */
  const bool trace = (pk::GetLogMinLevel() <= pk::PKL_DEBUG) && type != (uint32_t)FT_LOG;
  const size_t len = trace ? WireSize(v) : 0;

  const bool ok = pipe->SendValue(type, v);
  if (!ok) {
    pk::LogW("发送帧 type=%u(%s) reqId=%d 失败: %s", (unsigned)type,
             pk::FrameTypeName(type), (int)v.getInt("reqId", -1), pipe->error().c_str());
    return false;
  }
  if (trace && !t_sendTraceBusy) {
    t_sendTraceBusy = true;
    pk::LogD("%s", FrameTraceLine("send", type, len, v).c_str());
    t_sendTraceBusy = false;
  }
  return true;
}

void HostContext::SendLog(int level, const std::string& text, const std::string& source) {
  pk::Value v = pk::Value::Map();
  v["level"] = (int32_t)level;
  v["text"] = text;
  v["source"] = source;
  {
    std::lock_guard<std::mutex> lk(logMu);
    if (!pipeReady) {
      /* Buffer while the pipe is not usable yet (SPEC 10). */
      if (pendingLogs.size() >= 1024) pendingLogs.pop_front();
      pendingLogs.push_back(v);
      return;
    }
  }
  SendFrameValue(FT_LOG, v);
}

void HostContext::LocalLog(int level, const std::string& text) {
  /* Deliberately bypasses the pipe forwarding sink so a single plugin log
   * message produces exactly one FT_LOG frame and one stderr line. */
  HostLocalLog(level, text);
}

void HostContext::MarkPipeReady() {
  std::deque<pk::Value> backlog;
  {
    std::lock_guard<std::mutex> lk(logMu);
    pipeReady = true;
    backlog.swap(pendingLogs);
  }
  for (size_t i = 0; i < backlog.size(); ++i) SendFrameValue(FT_LOG, backlog[i]);
}

uint32_t HostContext::NextReqId() {
  std::lock_guard<std::mutex> lk(rpcMu);
  if (nextReqId == 0) nextReqId = 1;
  return nextReqId++;
}

void HostContext::RegisterRpc(uint32_t reqId, const std::shared_ptr<PendingRpc>& p) {
  std::lock_guard<std::mutex> lk(rpcMu);
  pendingRpc[reqId] = p;
}

void HostContext::DropRpc(uint32_t reqId) {
  std::lock_guard<std::mutex> lk(rpcMu);
  pendingRpc.erase(reqId);
}

void HostContext::CompleteRpc(uint32_t reqId, int32_t status,
                              const std::vector<uint8_t>& payload) {
  std::shared_ptr<PendingRpc> p;
  {
    std::lock_guard<std::mutex> lk(rpcMu);
    std::map<uint32_t, std::shared_ptr<PendingRpc> >::iterator it = pendingRpc.find(reqId);
    if (it == pendingRpc.end()) {
      pk::LogD("未知 reqId=%u 的 rpc 应答已丢弃", (unsigned)reqId);
      return;
    }
    p = it->second;
    pendingRpc.erase(it);
  }
  {
    std::lock_guard<std::mutex> lk(p->mu);
    p->status = status;
    p->payload = payload;
    p->done = true;
  }
  p->cv.notify_all();
}

/* ------------------------------------------------------------------ */
/* Log plumbing                                                        */
/* ------------------------------------------------------------------ */
namespace {
/* set while the current thread is emitting a log that must not be forwarded
 * to the pipe a second time. */
thread_local bool t_localOnly = false;
} /* namespace */

void HostLocalLog(int level, const std::string& text) {
  t_localOnly = true;
  pk::LogWrite(level, "%s", text.c_str());
  t_localOnly = false;
}

namespace {

/* pk::LogWrite() formats ONE line ("<iso> [<L>] <text>") and hands that already
 * formatted line to the primary sink (see src/common/pk_log.cpp: LogVA).  The
 * manager prepends its own timestamp plus "host:<id> pid=<n>", so forwarding the
 * line verbatim puts two timestamps and two level tags on every manager log
 * line.  We strip our prefix here and send only the text; the builtin stderr
 * sink still prints the fully formatted line locally. */
const char* StripLogPrefix(const char* line, size_t* outLen) {
  if (line == NULL) {
    *outLen = 0;
    return "";
  }
  const size_t n = strlen(line);
  /* Anchored on our own timestamp ("yyyy-mm-ddT..."): the first "] " in such a
   * line is always the level tag, so a body that itself contains "] " is safe. */
  if (n > 16 && line[4] == '-' && line[7] == '-' && line[10] == 'T') {
    for (size_t i = 11; i + 2 < n && i < 40; ++i) {
      if (line[i] == ']' && line[i + 1] == ' ') {
        *outLen = n - (i + 2);
        return line + i + 2;
      }
    }
  }
  *outLen = n;
  return line;
}

void PipeLogSink(void* user, int level, const char* text, uint64_t /*tickMs*/) {
  if (t_localOnly) return;
  HostContext* c = static_cast<HostContext*>(user);
  if (!c) return;
  size_t bodyLen = 0;
  const char* body = StripLogPrefix(text, &bodyLen);
  c->SendLog(level, std::string(body, bodyLen), "host");
}

} /* namespace */

void InstallPipeLogSink() { pk::SetLogSink(PipeLogSink, &HostContext::Get()); }

/* ------------------------------------------------------------------ */
/* services->log / request_shutdown / host_version / host_pid / sleep   */
/* ------------------------------------------------------------------ */
void SvcLog(void* ctx, int32_t level, const char* msg) {
  HostContext* c = C(ctx);
  if (!c) return;
  const std::string text = msg ? msg : "";
  c->LocalLog(level, text);
  c->SendLog(level, text, c->opts.pluginId);
}

void SvcRequestShutdown(void* ctx, int32_t exitCode) {
  HostContext* c = C(ctx);
  if (!c) return;
  pk::LogI("插件请求退出 (exitCode=%d)", (int)exitCode);
  c->requestedExitCode = exitCode;
  c->shutdownRequested = true;
}

const char* SvcHostVersion(void* ctx) {
  HostContext* c = C(ctx);
  return c ? c->hostVersion.c_str() : "XingYu.Plugin.System/0.1.0";
}

uint32_t SvcHostPid(void* /*ctx*/) { return (uint32_t)GetCurrentProcessId(); }

void SvcSleepMs(void* /*ctx*/, uint32_t ms) { ::Sleep(ms); }

/* ------------------------------------------------------------------ */
/* services table                                                      */
/* ------------------------------------------------------------------ */
void BuildServices(PkHostServicesV1* out, HostContext* ctx) {
  if (!out) return;
  memset(out, 0, sizeof(*out));
  out->struct_size = (uint32_t)sizeof(PkHostServicesV1);
  out->abi_version = (uint32_t)PK_PLUGIN_API_VERSION;
  out->ctx = ctx;

  out->log = &SvcLog;
  out->config_get = &SvcConfigGet;
  out->config_set = &SvcConfigSet;
  out->kv_get = &SvcKvGet;
  out->kv_set = &SvcKvSet;
  out->kv_delete = &SvcKvDelete;
  out->rpc_call = &SvcRpcCall;
  out->free_mem = &SvcFreeMem;
  out->set_rpc_handler = &SvcSetRpcHandler;
  out->set_event_handler = &SvcSetEventHandler;
  out->publish = &SvcPublish;
  out->subscribe = &SvcSubscribe;
  out->unsubscribe = &SvcUnsubscribe;
  out->post_task = &SvcPostTask;
  out->request_shutdown = &SvcRequestShutdown;
  out->host_version = &SvcHostVersion;
  out->host_pid = &SvcHostPid;
  out->sleep_ms = &SvcSleepMs;
}

} /* namespace pkhost */
