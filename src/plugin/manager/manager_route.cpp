/* PluginKit - manager frame routing: host to manager frames, manager to host
 * responses, rpc bookkeeping and topic fan-out. */

#include "manager.h"

#include <windows.h>

#include <stdio.h>

#include <algorithm>
#include <chrono>
#include <string>
#include <vector>

#include "control_server.h"
#include "manager_internal.h"
#include "manager_util.h"
#include "pk_frame.h"
#include "pk_log.h"
#include "pk_platform.h"

namespace pk {
namespace mgr {

uint32_t Manager::NextReqId() {
  std::lock_guard<std::mutex> lk(mu_);
  ++nextReqId_;
  if (nextReqId_ == 0) nextReqId_ = 1;
  return nextReqId_;
}

int Manager::OpCall(const std::string& id, const std::string& method,
                    const pk::Value* payload, pk::Value* result,
                    uint32_t timeoutMs) {
  PluginInstance* tgt = Find(id);
  if (tgt == NULL) return PK_E_NOT_FOUND;
  if (!tgt->is_ready()) return PK_E_NO_TARGET;

  const uint32_t waitMs = timeoutMs ? timeoutMs : kRpcDefaultTimeoutMs;
  const uint32_t gid = NextReqId();
  std::shared_ptr<CtlWait> wait(new CtlWait());
  {
    std::lock_guard<std::mutex> lk(mu_);
    PendingRpc p;
    p.source.clear();
    p.sourceReqId = gid;
    p.target = id;
    p.method = method;
    p.deadlineMs = pk::TickMs() + waitMs + 5000;
    p.wait = wait;
    pending_[gid] = p;
  }

  pk::Value in = pk::Value::Map();
  in.set("reqId", pk::Value((int32_t)gid));
  in.set("from", pk::Value(std::string("$ctl")));
  in.set("method", pk::Value(method));
  if (payload != NULL) in.set("payload", *payload);

  const uint64_t sendStart = pk::TickMs();
  pk::LogD("rpc %u：正在发送 '%s.%s'（参数共 %u 字节）", (unsigned)gid, id.c_str(),
           method.c_str(), payload != NULL ? (unsigned)payload->asBinary().size() : 0u);
  if (!tgt->SendValue(FT_RPC_IN, in)) {
    pk::LogW("rpc %u：向 '%s' 写帧失败", (unsigned)gid, id.c_str());
    std::lock_guard<std::mutex> lk(mu_);
    pending_.erase(gid);
    return PK_E_NO_TARGET;
  }
  pk::LogD("rpc %u：FT_RPC_IN 已写出（耗时 %ums），最多等待 %ums", (unsigned)gid,
           (unsigned)(pk::TickMs() - sendStart), (unsigned)waitMs);

  bool done = false;
  {
    std::unique_lock<std::mutex> lk(wait->mu);
    done = wait->cv.wait_for(lk, std::chrono::milliseconds(waitMs),
                             [&wait]() { return wait->done; });
    if (done) {
      result->set("status", pk::Value((int32_t)wait->status));
      result->set("statusName", pk::Value(std::string(pk::StatusName(wait->status))));
      result->set("payload", wait->payload);
      if (wait->payload.isBinary()) {
        result->set("payloadText", pk::Value(BinaryToText(wait->payload.asBinary())));
      }
    }
  }
  if (!done) {
    pk::LogE("rpc %u：'%s' 在 %ums 内无应答（帧已写出，距今 %ums）",
             (unsigned)gid, id.c_str(), (unsigned)waitMs,
             (unsigned)(pk::TickMs() - sendStart));
    std::lock_guard<std::mutex> lk(mu_);
    pending_.erase(gid);
    return PK_E_TIMEOUT;
  }
  if (wait->status == PK_E_STATE) {
    pk::LogW("rpc %u：'%s.%s' 未获应答即被释放（manager 正在退出）",
             (unsigned)gid, id.c_str(), method.c_str());
  } else {
    pk::LogD("rpc %u：应答耗时 %ums", (unsigned)gid,
             (unsigned)(pk::TickMs() - sendStart));
  }
  return PK_OK;
}

void Manager::AbortPendingRpcs(const char* reason) {
  std::vector<std::shared_ptr<CtlWait> > waits;
  {
    std::lock_guard<std::mutex> lk(mu_);
    for (std::map<uint32_t, PendingRpc>::iterator it = pending_.begin();
         it != pending_.end(); ++it) {
      if (it->second.wait) waits.push_back(it->second.wait);
    }
    pending_.clear();
  }
  size_t aborted = 0;
  for (size_t i = 0; i < waits.size(); ++i) {
    {
      std::lock_guard<std::mutex> lk(waits[i]->mu);
      if (!waits[i]->done) {
        waits[i]->status = PK_E_STATE;
        waits[i]->done = true;
        ++aborted;
      }
    }
    waits[i]->cv.notify_all();
  }
  if (aborted > 0) {
    pk::LogW("已释放 %u 个等待中的 rpc 调用：%s", (unsigned)aborted,
             reason != NULL ? reason : "");
  }
}

void Manager::ExpirePending(uint64_t nowMs) {
  std::vector<std::shared_ptr<CtlWait> > waits;
  {
    std::lock_guard<std::mutex> lk(mu_);
    std::map<uint32_t, PendingRpc>::iterator it = pending_.begin();
    while (it != pending_.end()) {
      if (it->second.deadlineMs != 0 && nowMs > it->second.deadlineMs) {
        if (it->second.wait) waits.push_back(it->second.wait);
        pk::LogW("rpc %u（'%s' -> '%s'）等待超时", (unsigned)it->first,
                 it->second.source.empty() ? "$ctl" : it->second.source.c_str(),
                 it->second.target.c_str());
        it = pending_.erase(it);
      } else {
        ++it;
      }
    }
  }
  for (size_t i = 0; i < waits.size(); ++i) {
    {
      std::lock_guard<std::mutex> lk(waits[i]->mu);
      waits[i]->status = PK_E_TIMEOUT;
      waits[i]->done = true;
    }
    waits[i]->cv.notify_all();
  }
}

void Manager::OnHostLog(PluginInstance* inst, int level, const std::string& text) {
  pk::LogWrite(level, "host:%s pid=%u %s", inst->id().c_str(), (unsigned)inst->pid(),
               text.c_str());
  /* 嵌入模式：同一条日志再交给 observer。此处不持任何 manager 锁
   * （LogWrite 内部的锁已释放），外层可以安全地回调进宿主。 */
  if (opt_.observer != NULL) {
    opt_.observer->OnEmbedLog(level, inst->id(), text);
  }
}

void Manager::OnHostEvent(PluginInstance* inst, const pk::Value& payload) {
  const std::string topic = payload.getStr("topic");
  if (topic.empty()) {
    pk::LogW("插件 '%s'：事件缺少 topic，已丢弃", inst->id().c_str());
    return;
  }
  const pk::Value* body = payload.find("payload");

  /* 嵌入模式：先原样交给 observer（topic 取自事件帧，payload 是事件体），
   * 再做原有的订阅转发——两条路径互不影响。 */
  if (opt_.observer != NULL) {
    pk::Value obody = (body != NULL) ? *body : pk::Value();
    opt_.observer->OnEmbedEvent(inst->id(), topic, obody);
  }

  pk::Value fwd = pk::Value::Map();
  fwd.set("topic", pk::Value(topic));
  if (body != NULL) fwd.set("payload", *body);

  std::vector<PluginInstance*> list = Snapshot();
  int delivered = 0;
  for (size_t i = 0; i < list.size(); ++i) {
    if (list[i] == inst) continue; /* never echo back to the publisher */
    if (!list[i]->is_ready()) continue;
    if (!list[i]->IsSubscribed(topic)) continue;
    if (list[i]->SendValue(FT_EVENT_FWD, fwd)) ++delivered;
  }
  pk::LogT("事件 '%s' 来自 '%s'，已转发给 %d 个订阅者", topic.c_str(),
           inst->id().c_str(), delivered);
}

void Manager::OnHostSubscribe(PluginInstance* inst, const pk::Value& payload) {
  std::vector<std::string> topics;
  const pk::Value* arr = payload.find("topics");
  if (arr != NULL && arr->isArray()) {
    for (size_t i = 0; i < arr->size(); ++i) {
      const std::string t = arr->at(i).asString();
      if (!t.empty()) topics.push_back(t);
    }
  }
  inst->set_subscriptions(topics);
  pk::LogD("插件 '%s'：%u 个订阅", inst->id().c_str(), (unsigned)topics.size());
}

void Manager::ReplyRpcError(PluginInstance* target, uint32_t reqId, int status) {
  if (target == NULL) return;
  pk::Value resp = pk::Value::Map();
  resp.set("reqId", pk::Value((int32_t)reqId));
  resp.set("status", pk::Value((int32_t)status));
  resp.set("payload", pk::Value());
  if (!target->SendValue(FT_RPC_RESP, resp)) {
    pk::LogW("插件 '%s'：无法投递 rpc 错误应答", target->id().c_str());
  }
}

void Manager::OnHostRpcReq(PluginInstance* inst, const pk::Value& payload) {
  const uint32_t srcReqId = (uint32_t)payload.getInt("reqId", 0);
  const std::string target = pk::LowerAscii(pk::Trim(payload.getStr("target")));
  const std::string method = payload.getStr("method");
  const pk::Value* body = payload.find("payload");

  PluginInstance* tgt = Find(target);
  if (tgt == NULL || !tgt->is_ready()) {
    pk::LogW("插件 '%s'：rpc '%s' -> 目标 '%s' 不可用", inst->id().c_str(),
             method.c_str(), target.c_str());
    ReplyRpcError(inst, srcReqId, PK_E_NO_TARGET);
    return;
  }

  const uint32_t gid = NextReqId();
  pk::LogD("rpc %u：转发 '%s' -> '%s.%s'", (unsigned)gid, inst->id().c_str(),
           target.c_str(), method.c_str());
  {
    std::lock_guard<std::mutex> lk(mu_);
    PendingRpc p;
    p.source = inst->id();
    p.sourceReqId = srcReqId;
    p.target = target;
    p.method = method;
    p.deadlineMs = pk::TickMs() + kRpcTtlMs;
    pending_[gid] = p;
  }

  pk::Value in = pk::Value::Map();
  in.set("reqId", pk::Value((int32_t)gid));
  in.set("from", pk::Value(inst->id()));
  in.set("method", pk::Value(method));
  if (body != NULL) in.set("payload", *body);

  if (!tgt->SendValue(FT_RPC_IN, in)) {
    std::lock_guard<std::mutex> lk(mu_);
    pending_.erase(gid);
    ReplyRpcError(inst, srcReqId, PK_E_NO_TARGET);
  }
}

void Manager::OnHostRpcOut(PluginInstance* inst, const pk::Value& payload) {
  const uint32_t gid = (uint32_t)payload.getInt("reqId", 0);
  const int status = (int)payload.getInt("status", PK_OK);
  const pk::Value* body = payload.find("payload");

  PendingRpc entry;
  bool found = false;
  {
    std::lock_guard<std::mutex> lk(mu_);
    std::map<uint32_t, PendingRpc>::iterator it = pending_.find(gid);
    if (it != pending_.end()) {
      entry = it->second;
      pending_.erase(it);
      found = true;
    }
  }
  if (!found) {
    /* Normal: the caller already gave up (timeout / shutdown) and its entry is
     * gone; the plugin's late answer has nowhere to go. */
    pk::LogD("插件 '%s'：reqId %u 的 rpc 应答迟到且调用方已不在，已丢弃",
             inst->id().c_str(), (unsigned)gid);
    return;
  }
  if (entry.target != inst->id()) {
    pk::LogW("reqId %u 的 rpc 应答来自 '%s'，但请求原本发往 '%s'",
             (unsigned)gid, inst->id().c_str(), entry.target.c_str());
  }

  if (entry.wait) {
    {
      std::lock_guard<std::mutex> lk(entry.wait->mu);
      entry.wait->status = status;
      entry.wait->payload = body != NULL ? *body : pk::Value();
      entry.wait->done = true;
    }
    entry.wait->cv.notify_all();
    return;
  }

  PluginInstance* src = Find(entry.source);
  if (src == NULL) {
    pk::LogW("reqId %u 的 rpc 应答：源插件 '%s' 已不存在", (unsigned)gid,
             entry.source.c_str());
    return;
  }
  pk::Value resp = pk::Value::Map();
  resp.set("reqId", pk::Value((int32_t)entry.sourceReqId));
  resp.set("status", pk::Value((int32_t)status));
  if (body != NULL) resp.set("payload", *body);
  if (!src->SendValue(FT_RPC_RESP, resp)) {
    pk::LogW("'%s' 的 rpc 应答无法投递给 '%s'", entry.method.c_str(),
             entry.source.c_str());
  }
}

} /* namespace mgr */
} /* namespace pk */
