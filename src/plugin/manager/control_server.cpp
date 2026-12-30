/* PluginKit - control channel server implementation.
 *
 * The ctl channel is a plain request/response pipe: every request is a VT_MAP
 * payload with a `cmd` string, every reply is {status:int, result:map}.
 *
 * Threading model:
 *   - ThreadMain (thread_) is the accept loop: it creates one listening pipe
 *     instance at a time, waits for a client, then hands the connected channel
 *     to a detached worker thread and immediately goes back to accepting.
 *   - Each connection therefore has its own thread, so a command that blocks
 *     (`call` into a wedged plugin, up to its timeout) only blocks that one
 *     connection.  `list` / `status` / a later `shutdown` stay responsive.
 *   - At most kMaxConnections workers exist; the surplus is answered with
 *     PK_E_LIMIT right away instead of piling up threads.
 *   - Stop() only joins the accept thread; the workers notice `stop_` on their
 *     next poll and finish by themselves, which is why shutdown never hangs on
 *     a worker that is blocked inside a plugin RPC.
 */

#include "control_server.h"

#include <windows.h>

#include <stdio.h>

#include <string>
#include <vector>

#include "manager.h"
#include "manager_util.h"
#include "pk_frame.h"
#include "pk_log.h"
#include "pk_platform.h"
#include "pk_wire.h"

namespace pk {
namespace mgr {

namespace {

const int kMaxConnections = 16;      /* concurrent served connections */
const uint32_t kRecvPollMs = 500;    /* worker wake up / stop check */
const uint32_t kStopDrainMs = 6000;  /* how long Stop() waits for workers */

} /* namespace */

ControlServer::ControlServer(Manager* mgr)
    : mgr_(mgr),
      stop_(0),
      threadRunning_(false),
      active_(0),
      shutdownRequested_(false) {}

ControlServer::~ControlServer() { Stop(); }

bool ControlServer::running() const { return threadRunning_; }

int ControlServer::active_connections() const { return active_.load(); }

bool ControlServer::Start(const std::string& session, std::string* err) {
  pipeName_ = pk::PipeNameForControl(session);
  if (threadRunning_) {
    if (err) *err = "control server already running";
    return false;
  }
  InterlockedExchange(&stop_, 0);
  shutdownRequested_.store(false);
  active_.store(0);
  threadRunning_ = true;
  thread_ = std::thread(&ControlServer::ThreadMain, this);
  if (err) err->clear();
  return true;
}

void ControlServer::Stop() {
  InterlockedExchange(&stop_, 1);
  /* Only the accept thread is joined.  Workers may be blocked inside a plugin
   * RPC; they exit on their own once their current command returns (bounded by
   * the rpc timeout), which is exactly what keeps shutdown responsive. */
  if (thread_.joinable()) thread_.join();

  /* Wait for the workers before the owner destroys us (bounded).  No new
   * worker can appear: the only spawner is the accept thread and it is gone. */
  const uint64_t deadline = pk::TickMs() + kStopDrainMs;
  while (active_.load() > 0 && pk::TickMs() < deadline) Sleep(20);
  const int left = active_.load();
  if (left > 0) {
    pk::LogW("控制通道：%d 个连接线程在 %ums 后仍未退出",
             left, (unsigned)kStopDrainMs);
  }
  threadRunning_ = false;
}

void ControlServer::ThreadMain() {
  pk::LogI("控制通道：正在监听 %s", pipeName_.c_str());

  while (InterlockedCompareExchange(&stop_, 0, 0) == 0) {
    std::string err;
    pk::PipeChannel* srv = pk::PipeChannel::CreateServer(pipeName_, 4, &err);
    if (srv == NULL) {
      pk::LogE("控制通道：CreateServer(%s) 失败：%s", pipeName_.c_str(), err.c_str());
      Sleep(500);
      continue;
    }

    bool gotClient = false;
    for (int i = 0; i < 20; ++i) {
      if (InterlockedCompareExchange(&stop_, 0, 0) != 0) break;
      if (shutdownRequested_.load()) break;
      if (srv->WaitForClient(100)) {
        gotClient = true;
        break;
      }
    }

    if (shutdownRequested_.load()) {
      /* `shutdown` was answered on a worker thread; stop accepting at once. */
      srv->Close();
      delete srv;
      break;
    }

    if (!gotClient) {
      srv->Close();
      delete srv;
      continue;
    }

    if (active_.load() >= kMaxConnections) {
      RejectBusy(srv);
      continue;
    }

    /* Count first, then spawn: the worker decrements as its very last step, so
     * Stop()'s drain can never miss a live worker. */
    active_.fetch_add(1);
    std::thread worker;
    bool spawned = false;
    try {
      worker = std::thread(&ControlServer::ServeConnection, this, srv);
      worker.detach();
      spawned = true;
    } catch (...) {
      spawned = false;
    }
    if (!spawned) {
      active_.fetch_sub(1);
      pk::LogE("控制通道：无法创建连接线程");
      srv->Close();
      delete srv;
      Sleep(50);
      continue;
    }
    pk::LogD("控制通道：客户端已连接（当前 %d 个活动连接）", active_.load());
  }

  if (shutdownRequested_.load() && mgr_ != NULL) mgr_->RequestQuit("ctl shutdown");
  pk::LogI("控制通道：已停止");
}

void ControlServer::RejectBusy(pk::PipeChannel* ch) {
  /* Read the pending request (best effort) so the client gets a real answer
   * instead of a broken pipe. */
  uint32_t type = 0;
  pk::Value req;
  ch->RecvValue(&type, &req, 2000);

  pk::Value resp = pk::Value::Map();
  resp.set("status", pk::Value((int32_t)PK_E_LIMIT));
  pk::Value res = pk::Value::Map();
  res.set("error", pk::Value(std::string("too many concurrent control connections")));
  resp.set("result", res);
  ch->SendValue(FT_RPC_RESP, resp);

  pk::LogW("控制通道：拒绝连接，已有 %d 个活动连接", active_.load());
  ch->Close();
  delete ch;
}

void ControlServer::ServeConnection(pk::PipeChannel* ch) {
  for (;;) {
    if (InterlockedCompareExchange(&stop_, 0, 0) != 0) break;

    uint32_t type = 0;
    pk::Value req;
    if (!ch->RecvValue(&type, &req, kRecvPollMs)) {
      if (!ch->connected()) break;
      continue;
    }
    if (!req.isMap()) {
      pk::Value resp = pk::Value::Map();
      resp.set("status", pk::Value((int32_t)PK_E_INVALID_ARG));
      pk::Value res = pk::Value::Map();
      res.set("error", pk::Value(std::string("request payload is not a map")));
      resp.set("result", res);
      if (!ch->SendValue(FT_RPC_RESP, resp)) break;
      continue;
    }

    pk::Value result = pk::Value::Map();
    bool shutdown = false;
    const int status = HandleRequest(req, &result, &shutdown);

    pk::Value resp = pk::Value::Map();
    resp.set("status", pk::Value((int32_t)status));
    resp.set("result", result);
    if (!ch->SendValue(FT_RPC_RESP, resp)) break;

    if (shutdown) {
      /* Reply first, then flag: the accept thread turns it into RequestQuit. */
      shutdownRequested_.store(true);
      break;
    }
  }

  ch->Close();
  delete ch;
  pk::LogD("控制通道：客户端已断开（当前 %d 个活动连接）", active_.load() - 1);
  active_.fetch_sub(1);
}

int ControlServer::HandleRequest(const pk::Value& req, pk::Value* result, bool* wantShutdown) {
  if (mgr_ == NULL) return PK_E_INTERNAL;

  const std::string cmd = pk::LowerAscii(pk::Trim(req.getStr("cmd")));
  const std::string id = pk::LowerAscii(pk::Trim(req.getStr("id")));
  if (cmd.empty()) {
    result->set("error", pk::Value(std::string("missing 'cmd'")));
    return PK_E_INVALID_ARG;
  }

  if (cmd == "ping") return mgr_->OpPing(result);

  if (cmd == "list") {
    mgr_->OpList(result);
    return PK_OK;
  }

  if (cmd == "status") {
    if (id.empty()) {
      result->set("error", pk::Value(std::string("'status' needs id=<plugin>")));
      return PK_E_INVALID_ARG;
    }
    return mgr_->OpStatus(id, result);
  }

  if (cmd == "load" || cmd == "unload" || cmd == "restart") {
    if (id.empty()) {
      result->set("error", pk::Value(std::string("'" + cmd + "' needs id=<plugin>")));
      return PK_E_INVALID_ARG;
    }
    if (cmd == "load") return mgr_->OpLoad(id, result);
    if (cmd == "unload") return mgr_->OpUnload(id, result);
    return mgr_->OpRestart(id, result);
  }

  if (cmd == "call") {
    if (id.empty()) {
      result->set("error", pk::Value(std::string("'call' needs id=<plugin>")));
      return PK_E_INVALID_ARG;
    }
    const std::string method = pk::Trim(req.getStr("method"));
    if (method.empty()) {
      result->set("error", pk::Value(std::string("'call' needs method=<name>")));
      return PK_E_INVALID_ARG;
    }
    /* RPC arguments are a pk::Writer-encoded pk::Value map (SPEC 4/6).
     * Every key=value except the ctl control keys becomes a string field of
     * that map; plugins convert to numbers themselves (asInt). */
    pk::Value encodedPayload;
    const pk::Value* raw = req.find("payload");
    if (raw != NULL && raw->isBinary()) {
      /* advanced client: payload already carries an encoded map, pass through */
      encodedPayload = *raw;
    } else {
      pk::Value args = pk::Value::Map();
      std::vector<std::string> keys = req.keys();
      for (size_t i = 0; i < keys.size(); ++i) {
        const std::string& k = keys[i];
        if (k == "cmd" || k == "id" || k == "method" || k == "timeout" ||
            k == "payload") {
          continue;
        }
        const pk::Value* v = req.find(k.c_str());
        if (v == NULL) continue;
        args.set(k.c_str(), pk::Value(v->asString()));
      }
      if (raw != NULL && raw->isString()) {
        const std::string text = raw->asString();
        if (!text.empty()) args.set("text", pk::Value(text));
      }
      pk::Writer w;
      w.value(args);
      const std::vector<uint8_t>& bytes = w.data();
      const void* bytesPtr = bytes.empty() ? NULL : (const void*)&bytes[0];
      encodedPayload = pk::Value::Binary(bytesPtr, bytes.size());
      pk::LogD("ctl call '%s.%s'：%u 个参数 %s", id.c_str(), method.c_str(),
               (unsigned)args.keys().size(), args.dump().c_str());
    }
    const uint32_t timeoutMs = (uint32_t)req.getInt("timeout", 0);
    return mgr_->OpCall(id, method, &encodedPayload, result, timeoutMs);
  }

  if (cmd == "shutdown") {
    result->set("ok", pk::Value((int32_t)1));
    if (wantShutdown != NULL) *wantShutdown = true;
    return PK_OK;
  }

  result->set("error", pk::Value(std::string("unknown command '" + cmd + "'")));
  return PK_E_UNSUPPORTED;
}

} /* namespace mgr */
} /* namespace pk */
