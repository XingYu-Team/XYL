/* PluginKit - plugin host pipe I/O: channel connect, frame send/receive,
 * reader loop and frame dispatch. */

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

namespace pk {
namespace mgr {

namespace {

const uint32_t kReaderPollMs = 500;        /* reader loop wake up / exit check */
const uint32_t kConnectTimeoutMs = 10000;  /* WaitForClient after spawn */
const uint32_t kHelloTimeoutMs = 5000;

const int      kApiVersion = 1;

/* Errors that mean the byte stream itself is broken (not just "no data yet"). */
bool IsStreamCorruption(const std::string& err) {
  return err.find("bad frame magic") != std::string::npos ||
         err.find("frame length exceeds") != std::string::npos ||
         err.find("payload decode failed") != std::string::npos;
}

} /* namespace */

/* ------------------------------------------------------------------ send */

/* Every frame write goes through here: sendMu_ makes "header + payload" one
 * atomic unit for this plugin pipe and keeps the blocking WriteFile outside the
 * state lock.  pk::PipeChannel::SendFrame has its own mutex as well; that one
 * cannot be relied on alone because a channel instance can be replaced while a
 * send is in flight. */
bool PluginInstance::SendValue(uint32_t type, const pk::Value& v) {
  std::lock_guard<std::mutex> sendLock(sendMu_);
  pk::PipeChannel* ch = NULL;
  {
    std::lock_guard<std::recursive_mutex> lk(mu_);
    ch = chan_;
  }
  if (ch == NULL || !ch->connected()) return false;
  return ch->SendValue(type, v);
}

void PluginInstance::CloseChannel() {
  std::lock_guard<std::mutex> sendLock(sendMu_);
  std::lock_guard<std::recursive_mutex> lk(mu_);
  if (chan_ != NULL) {
    chan_->Close();
    delete chan_;
    chan_ = NULL;
  }
}

bool PluginInstance::RunSession(std::string* err) {
  const std::string pipeName = pk::PipeNameForPlugin(opt_.session, manifest_.id);

  /* 1. create the server end first so the client cannot race us */
  std::string pipeErr;
  pk::PipeChannel* ch = pk::PipeChannel::CreateServer(pipeName, 1, &pipeErr);
  if (ch == NULL) {
    if (err) *err = "CreateServer(" + pipeName + ") failed: " + pipeErr;
    SetLastError(PK_E_IO, pipeErr);
    SetState(PS_FAILED);
    return false;
  }
  {
    std::lock_guard<std::recursive_mutex> lk(mu_);
    chan_ = ch;
  }

  /* 2. spawn the host */
  if (!SpawnProcess(err)) {
    SetLastError(PK_E_LOAD, "CreateProcessW failed");
    SetState(PS_FAILED);
    CloseChannel();
    return false;
  }

  SetState(PS_CONNECTING);

  /* 3. wait for the host to connect */
  if (!ch->WaitForClient(kConnectTimeoutMs)) {
    if (err) *err = "host did not connect to pipe within timeout";
    pk::LogE("插件 '%s'：宿主未在超时前连接管道 '%s'（上限 %ums）",
             manifest_.id.c_str(), pipeName.c_str(), (unsigned)kConnectTimeoutMs);
    SetLastError(PK_E_TIMEOUT, "host did not connect");
    SetState(PS_FAILED);
    KillProcess();
    CloseChannel();
    return false;
  }

  /* 4. HELLO handshake */
  uint32_t type = 0;
  pk::Value hello;
  if (!ch->RecvValue(&type, &hello, kHelloTimeoutMs) || type != FT_HELLO) {
    if (err) *err = "expected FT_HELLO from host";
    pk::LogE("插件 '%s'：期望 FT_HELLO，实际收到帧类型 %u", manifest_.id.c_str(),
             (unsigned)type);
    SetLastError(PK_E_ABI, "missing FT_HELLO");
    SetState(PS_FAILED);
    KillProcess();
    CloseChannel();
    return false;
  }

  const int32_t apiVersion = (int32_t)hello.getInt("api_version", 0);
  if (apiVersion != kApiVersion) {
    pk::LogE("插件 '%s'：api_version 不匹配 (host=%d manager=%d)",
             manifest_.id.c_str(), (int)apiVersion, kApiVersion);
    {
      pk::Value ack = pk::Value::Map();
      ack.set("status", pk::Value((int32_t)PK_E_ABI));
      ack.set("session", pk::Value(opt_.session));
      ack.set("config", pk::Value::Map());
      SendValue(FT_HELLO_ACK, ack);
    }
    SetLastError(PK_E_ABI, "api_version mismatch");
    SetState(PS_FAILED);
    KillProcess();
    CloseChannel();
    return false;
  }

  const uint32_t hostPid = (uint32_t)hello.getInt("pid", 0);
  const std::string hostPluginId = hello.getStr("plugin_id");
  const std::string hostVersion = hello.getStr("plugin_version");
  {
    std::lock_guard<std::recursive_mutex> lk(mu_);
    if (hostPid != 0) processId_ = hostPid;
  }
  if (!hostPluginId.empty() && hostPluginId != manifest_.id) {
    pk::LogW("插件 '%s'：宿主上报的 id 为 '%s'（清单中的 id 为 %s）", manifest_.id.c_str(),
             hostPluginId.c_str(), manifest_.id.c_str());
  }
  if (!hostVersion.empty() && hostVersion != manifest_.version) {
    pk::LogD("插件 '%s'：宿主版本 %s，清单版本 %s", manifest_.id.c_str(),
             hostVersion.c_str(), manifest_.version.c_str());
  }

  SetState(PS_HANDSHAKING);

  /* 5. HELLO_ACK with the [config] map */
  pk::Value ack = pk::Value::Map();
  ack.set("status", pk::Value((int32_t)PK_OK));
  ack.set("session", pk::Value(opt_.session));
  pk::Value cfg = pk::Value::Map();
  for (std::map<std::string, std::string>::const_iterator it = manifest_.config.begin();
       it != manifest_.config.end(); ++it) {
    cfg.set(it->first.c_str(), pk::Value(it->second));
  }
  ack.set("config", cfg);
  /* SPEC 14.2: the sandbox policy travels as an extra map next to `config`
   * (FT_HELLO_ACK stays the same frame type).  When the sandbox is off the map
   * is *not* added, so the disabled path stays byte-for-byte identical to the
   * pre-sandbox protocol. */
  if (manifest_.sandbox.enabled) {
    ack.set("sandbox", mgr::SandboxSettingsToValue(manifest_.sandbox));
  }
  if (!SendValue(FT_HELLO_ACK, ack)) {
    if (err) *err = "failed to send HELLO_ACK";
    SetLastError(PK_E_IO, "send HELLO_ACK failed");
    SetState(PS_FAILED);
    KillProcess();
    CloseChannel();
    return false;
  }

  /* 6. reader loop */
  bool clean = true;
  for (;;) {
    {
      std::lock_guard<std::recursive_mutex> lk(mu_);
      if (sessionEnd_) break;
    }
    uint32_t ftype = 0;
    pk::Value payload;
    if (!ch->RecvValue(&ftype, &payload, kReaderPollMs)) {
      if (!ch->connected()) {
        clean = false;
        break;
      }
      const std::string recvErr = ch->error();
      if (IsStreamCorruption(recvErr)) {
        /* pk::PipeChannel::RecvFrame abandons a partially read frame when the
         * poll timeout expires mid-frame, which desynchronises the byte stream.
         * There is no way to resynchronise from here: recycle the host instead
         * of silently hanging on every later request. */
        pk::LogE("插件 '%s'：帧流已损坏（%s），回收宿主进程",
                 manifest_.id.c_str(), recvErr.c_str());
        SetLastError(PK_E_IO, "frame stream corrupted: " + recvErr);
        sessionEnd_ = true;
        broken_ = true;
        clean = false;
        KillProcess();
        break;
      }
      continue; /* poll timeout */
    }
    DispatchFrame(ftype, payload);
  }

  CloseChannel();
  if (!clean) {
    bool expected = false;
    {
      std::lock_guard<std::recursive_mutex> lk(mu_);
      expected = stopRequested_ || sawShutdownAck_;
    }
    if (!expected) {
      pk::LogW("插件 '%s'：管道被宿主关闭", manifest_.id.c_str());
    }
  }
  return true;
}


void PluginInstance::DispatchFrame(uint32_t type, const pk::Value& v) {
  switch (type) {
    case FT_STATE: {
      const std::string st = v.getStr("state");
      const std::string errorText = v.getStr("error");
      if (st == "loaded") {
        SetState(PS_LOADED);
      } else if (st == "ready") {
        {
          std::lock_guard<std::recursive_mutex> lk(mu_);
          lastStatus_ = PK_OK;
        }
        SetState(PS_READY);
        pk::LogI("插件 '%s' 已就绪 (ready)", manifest_.id.c_str());
      } else if (st == "stopped") {
        SetState(PS_STOPPED);
      } else if (st == "failed") {
        pk::LogE("插件 '%s'：宿主上报失败：%s", manifest_.id.c_str(),
                 errorText.empty() ? "(no detail)" : errorText.c_str());
        SetLastError(PK_E_LOAD, errorText.empty() ? "host reported failure" : errorText);
        SetState(PS_FAILED);
        {
          std::lock_guard<std::recursive_mutex> lk(mu_);
          sessionEnd_ = true;
        }
        KillProcess();
      } else {
        pk::LogD("插件 '%s'：未知状态 '%s'", manifest_.id.c_str(), st.c_str());
      }
      break;
    }
    case FT_LOG: {
      const int level = (int)v.getInt("level", PKL_INFO);
      std::string text = v.getStr("text");
      if (listener_ != NULL) listener_->OnHostLog(this, level, text);
      break;
    }
    case FT_EVENT:
      if (listener_ != NULL) listener_->OnHostEvent(this, v);
      break;
    case FT_EVENT_SUB:
      if (listener_ != NULL) listener_->OnHostSubscribe(this, v);
      break;
    case FT_RPC_REQ:
      if (listener_ != NULL) listener_->OnHostRpcReq(this, v);
      break;
    case FT_RPC_OUT:
      if (listener_ != NULL) listener_->OnHostRpcOut(this, v);
      break;
    case FT_PONG: {
      std::lock_guard<std::recursive_mutex> lk(mu_);
      missedPings_ = 0;
      break;
    }
    case FT_SHUTDOWN_ACK:
      pk::LogD("插件 '%s'：收到 shutdown ack", manifest_.id.c_str());
      if (shutdownAckEvent_ != NULL) SetEvent(shutdownAckEvent_);
      {
        std::lock_guard<std::recursive_mutex> lk(mu_);
        sawShutdownAck_ = true;
      }
      /* keep reading: the host still closes the pipe when it exits, which is
       * what ends the loop (and lets its final log lines through). */
      break;
    case FT_HELLO:
      pk::LogW("插件 '%s'：重复的 FT_HELLO 已忽略", manifest_.id.c_str());
      break;
    default:
      pk::LogD("插件 '%s'：未处理的帧类型 %u", manifest_.id.c_str(), (unsigned)type);
      break;
  }
}

} /* namespace mgr */
} /* namespace pk */
