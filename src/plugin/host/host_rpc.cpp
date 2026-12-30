/* PluginKit host process - rpc_call, handler registration, event bus, tasks.
 *
 * rpc_call() is synchronous for the plugin (it blocks until the manager replies
 * or 30 s pass) and is therefore rejected on the message pump thread, where it
 * would deadlock.  Events are fire and forget; post_task() hands work to the
 * serial plugin worker thread through the task queue.
 */
#include <windows.h>

#include <chrono>
#include <cstring>
#include <string>
#include <vector>

#include "host_context.h"
#include "host_internal.h"
#include "pk_log.h"
#include "task_queue.h"

namespace pkhost {

using namespace pk;

/* ------------------------------------------------------------------ */
/* services->rpc_call / free_mem                                        */
/* ------------------------------------------------------------------ */
int32_t SvcRpcCall(void* ctx, const char* target, const char* method,
                   const uint8_t* in, uint32_t inLen, uint8_t** out, uint32_t* outLen) {
  if (out) *out = NULL;
  if (outLen) *outLen = 0;
  HostContext* c = C(ctx);
  if (!c || !target || !*target || !method || !*method) return PK_E_INVALID_ARG;
  if (GetCurrentThreadId() == (DWORD)c->mainThreadId) {
    /* Would deadlock: the reply can only be delivered by the message pump. */
    pk::LogE("rpc_call(%s.%s) 在消息泵线程上被拒绝 (会自锁)",
             target, method);
    return PK_E_STATE;
  }
  if (c->shutdownRequested || c->stopping) return PK_E_STATE;

  std::shared_ptr<PendingRpc> p(new PendingRpc());
  const uint32_t reqId = c->NextReqId();
  c->RegisterRpc(reqId, p);

  pk::Value v = pk::Value::Map();
  v["reqId"] = (int32_t)reqId;
  v["target"] = target;
  v["method"] = method;
  if (in && inLen) v["payload"] = pk::Value::Binary(in, inLen);
  else v["payload"] = pk::Value::Binary("", 0);

  if (!c->SendFrameValue(FT_RPC_REQ, v)) {
    c->DropRpc(reqId);
    pk::LogE("rpc_call(%s.%s): 发送失败", target, method);
    return PK_E_IO;
  }

  bool done = false;
  {
    std::unique_lock<std::mutex> lk(p->mu);
    done = p->cv.wait_for(lk, std::chrono::seconds(30), [&p]() { return p->done; });
  }
  if (!done) {
    c->DropRpc(reqId);
    pk::LogW("rpc_call(%s.%s) 等待 30 秒后超时", target, method);
    return PK_E_TIMEOUT;
  }

  const int32_t st = p->status;
  if (st == PK_OK && out && outLen) {
    const size_t n = p->payload.size();
    if (n > 0) {
      uint8_t* buf = new uint8_t[n];
      memcpy(buf, &p->payload[0], n);
      *out = buf;
      *outLen = (uint32_t)n;
    }
  }
  return st;
}

void SvcFreeMem(void* /*ctx*/, void* p) {
  if (p) delete[] static_cast<uint8_t*>(p);
}

/* ------------------------------------------------------------------ */
/* services->set_rpc_handler / set_event_handler                        */
/* ------------------------------------------------------------------ */
int32_t SvcSetRpcHandler(void* ctx, PkRpcFnV1 fn, void* user) {
  HostContext* c = C(ctx);
  if (!c) return PK_E_INVALID_ARG;
  std::lock_guard<std::mutex> lk(c->handlerMu);
  c->rpcFn = fn;
  c->rpcUser = user;
  pk::LogD("rpc 处理器已注册 (%p)", (void*)fn);
  return PK_OK;
}

int32_t SvcSetEventHandler(void* ctx, PkEventFnV1 fn, void* user) {
  HostContext* c = C(ctx);
  if (!c) return PK_E_INVALID_ARG;
  std::lock_guard<std::mutex> lk(c->handlerMu);
  c->eventFn = fn;
  c->eventUser = user;
  pk::LogD("事件处理器已注册 (%p)", (void*)fn);
  return PK_OK;
}

/* ------------------------------------------------------------------ */
/* services->publish / subscribe / unsubscribe                          */
/* ------------------------------------------------------------------ */
namespace {

int32_t PushSubscriptions(HostContext* c) {
  pk::Value topics = pk::Value::Array();
  {
    std::lock_guard<std::mutex> lk(c->subMu);
    std::set<std::string>::const_iterator it = c->subs.begin();
    for (; it != c->subs.end(); ++it) topics.push(pk::Value(*it));
  }
  pk::Value v = pk::Value::Map();
  v["topics"] = topics;
  if (!c->SendFrameValue(FT_EVENT_SUB, v)) return PK_E_IO;
  return PK_OK;
}

} /* namespace */

int32_t SvcPublish(void* ctx, const char* topic, const uint8_t* payload, uint32_t len) {
  HostContext* c = C(ctx);
  if (!c || !topic || !*topic) return PK_E_INVALID_ARG;
  pk::Value v = pk::Value::Map();
  v["topic"] = topic;
  if (payload && len) v["payload"] = pk::Value::Binary(payload, len);
  else v["payload"] = pk::Value::Binary("", 0);
  if (!c->SendFrameValue(FT_EVENT, v)) return PK_E_IO;
  return PK_OK;
}

int32_t SvcSubscribe(void* ctx, const char* topic) {
  HostContext* c = C(ctx);
  if (!c || !topic || !*topic) return PK_E_INVALID_ARG;
  {
    std::lock_guard<std::mutex> lk(c->subMu);
    c->subs.insert(std::string(topic));
  }
  return PushSubscriptions(c);
}

int32_t SvcUnsubscribe(void* ctx, const char* topic) {
  HostContext* c = C(ctx);
  if (!c || !topic || !*topic) return PK_E_INVALID_ARG;
  {
    std::lock_guard<std::mutex> lk(c->subMu);
    c->subs.erase(std::string(topic));
  }
  return PushSubscriptions(c);
}

/* ------------------------------------------------------------------ */
/* services->post_task                                                 */
/* ------------------------------------------------------------------ */
int32_t SvcPostTask(void* ctx, uint32_t taskId, const uint8_t* payload, uint32_t len) {
  HostContext* c = C(ctx);
  if (!c) return PK_E_INVALID_ARG;
  if (!c->taskQueue) return PK_E_STATE;
  if (c->stopping || c->shutdownRequested) return PK_E_STATE;
  std::vector<uint8_t> data;
  if (payload && len) data.assign(payload, payload + len);
  if (!c->taskQueue->PushTask(taskId, data)) return PK_E_LIMIT;
  return PK_OK;
}

} /* namespace pkhost */
