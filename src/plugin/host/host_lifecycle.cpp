/* PluginKit host process - pipe handshake, FT_STATE reporting, shutdown.
 *
 * Moved verbatim out of main.cpp.  The order inside StopPluginAndAck() is
 * frozen by SPEC.md 9: pkPluginStop -> pkPluginUnload -> FreeLibrary
 * (ReleaseModule) -> SHUTDOWN_ACK.  Do not shuffle it.
 */
#include "host_lifecycle.h"

#include <windows.h>

#include <string>

#include "host_cmdline.h"
#include "pk_frame.h"
#include "pk_log.h"
#include "pk_platform.h"
#include "pk_value.h"
#include "plugin_loader.h"
#include "sandbox/pk_sandbox.h"

namespace pkhost {

using namespace pk;

void HostContext::SendState(const char* state, const std::string& error) {
  pk::Value v = pk::Value::Map();
  v["state"] = state ? state : "";
  v["error"] = error;
  pk::LogI("状态上报 -> %s%s%s", state ? state : "?",
           error.empty() ? "" : " error=", error.c_str());
  SendFrameValue(FT_STATE, v);
}

int ConnectAndHandshake(HostContext& ctx, const CmdLine& cmd) {
  std::string err;

  ctx.pipe = pk::PipeChannel::ConnectClient(cmd.pipeName, 5000, &err);
  if (!ctx.pipe) {
    pk::LogE("无法连接管道 '%s': %s", cmd.pipeName.c_str(), err.c_str());
    pk::ShutdownLog();
    return 3;
  }
  pk::LogI("管道已连接: %s", cmd.pipeName.c_str());

  {
    pk::Value hello = pk::Value::Map();
    hello["api_version"] = (int32_t)PK_PLUGIN_API_VERSION;
    hello["pid"] = (int32_t)::GetCurrentProcessId();
    hello["plugin_id"] = cmd.pluginId;
    hello["plugin_version"] = std::string(); /* unknown before the DLL loads */
    hello["dll"] = ctx.opts.dllPath;
    /* The host cannot know the manifest yet (the DLL is not loaded); manager
     * takes `requires` from plugin.ini (SPEC 8.0). */
    hello["requires"] = std::string();
    if (!ctx.SendFrameValue(FT_HELLO, hello)) {
      pk::LogE("发送 FT_HELLO 帧失败");
      ctx.pipe->Close();
      pk::ShutdownLog();
      return 3;
    }
  }

  {
    uint32_t type = 0;
    pk::Value ack;
    if (!ctx.pipe->RecvValue(&type, &ack, 3000) || type != FT_HELLO_ACK) {
      pk::LogE("3 秒内未收到 FT_HELLO_ACK (收到的 type=%u)", (unsigned)type);
      ctx.pipe->Close();
      pk::ShutdownLog();
      return 4;
    }
    const int32_t hs = (int32_t)ack.getInt("status", (int64_t)PK_OK);
    if (hs != PK_OK) {
      pk::LogE("管理端拒绝了 HELLO_ACK: %s (%d)", pk::StatusName(hs), (int)hs);
      ctx.pipe->Close();
      pk::ShutdownLog();
      return 4;
    }
    ctx.ackSession = ack.getStr("session", cmd.rawSession.c_str());
    const pk::Value* cfg = ack.find("config");
    if (cfg && cfg->isMap()) ctx.config = *cfg;
    /* SPEC 14.2: `sandbox` is a sibling map of `config` in the same frame.
     * Absent map = sandbox off (the manager omits it entirely when disabled). */
    const pk::Value* sb = ack.find("sandbox");
    const pk::Value noSandbox = pk::Value();
    SandboxPolicyFromValue(sb != NULL ? *sb : noSandbox, cmd.pluginId, pk::ExeDirectory(),
                           &ctx.sandbox);
    if (ctx.sandbox.enabled) {
      pk::LogI("HELLO_ACK 成功: session=%s config 键数=%u 沙箱=%s", ctx.ackSession.c_str(),
               cfg ? (unsigned)cfg->size() : 0u, SandboxPolicySummary(ctx.sandbox).c_str());
    } else {
      /* 沙箱关闭：保持和改造前逐字一致的一行。 */
      pk::LogI("HELLO_ACK 成功: session=%s config 键数=%u", ctx.ackSession.c_str(),
               cfg ? (unsigned)cfg->size() : 0u);
    }
    ctx.MarkPipeReady();
  }

  return 0;
}

void StopPluginAndAck(HostContext& ctx, PluginLoader& loader) {
  if (ctx.pluginLoaded) {
    std::string serr;
    if (ctx.pluginStarted) {
      loader.CallStop(&serr);
      ctx.pluginStarted = false;
    }
    ctx.SendState("stopped", "");
    loader.CallUnload(&serr);
    loader.ReleaseModule(&serr);
    ctx.pluginLoaded = false;
  }

  {
    pk::Value ack = pk::Value::Map();
    ack["status"] = (int32_t)PK_OK;
    ctx.SendFrameValue(FT_SHUTDOWN_ACK, ack);
  }
}

void ClosePipe(HostContext& ctx) {
  if (ctx.pipe) {
    ctx.pipe->Close();
    delete ctx.pipe;
    ctx.pipe = NULL;
  }
}

} /* namespace pkhost */
