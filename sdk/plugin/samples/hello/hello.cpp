/* PluginKit - sample plugin "hello".
 *
 * This plugin is the integration probe for the whole system: it walks every
 * host service once (log / config / kv / rpc / event / task / publish /
 * subscribe / sleep_ms) so a failure in any of them shows up here first.
 *
 * Constraints (SPEC.md section 1): C++11 only, x64, /MT (XYL first sample build), Win7 SP1+,
 * zero third-party dependencies.  No DllMain - all initialisation happens in
 * the exported lifecycle functions.
 */

#define PK_PLUGIN_BUILD 1

#include <windows.h>

#include <chrono>
#include <condition_variable>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#include "plugin_api.h"
#include "pk_log.h"
#include "pk_value.h"
#include "pk_wire.h"
#include "xyl_os_c_api.h"
#include "xyl_json_c_api.h"
#include "xyl_c_api.h"

namespace {

/* ------------------------------------------------------------------ */
/* plugin state - deliberately tiny                                      */

PkHostServicesV1        g_svc;                 /* copied value of the host table */
bool                    g_svcOk = false;       /* table copied and usable        */

std::mutex              g_mu;
std::condition_variable g_cv;
bool                    g_stop = false;        /* stop request for the worker    */
std::thread             g_worker;
long long               g_heartbeats = 0;

/* ------------------------------------------------------------------ */
/* small helpers                                                         */

std::string ToStr(long long v) {
  return std::to_string(v);
}

void LogLine(int level, const std::string& text) {
  if (!g_svcOk || g_svc.log == NULL) return;
  g_svc.log(g_svc.ctx, level, text.c_str());
}

/* config_get: fixed-size probe first, grow once on PK_E_NOMEM. */
std::string GetConfigValue(const char* key) {
  if (!g_svcOk || g_svc.config_get == NULL) return std::string();
  char small[256];
  std::memset(small, 0, sizeof(small));
  uint32_t need = 0;
  int32_t st = g_svc.config_get(g_svc.ctx, key, small, (uint32_t)sizeof(small), &need);
  if (st == PK_OK) return std::string(small);
  if (st == PK_E_NOMEM && need > 0) {
    std::vector<char> big((size_t)need + 1, '\0');
    uint32_t need2 = 0;
    st = g_svc.config_get(g_svc.ctx, key, &big[0], (uint32_t)big.size(), &need2);
    if (st == PK_OK) return std::string(&big[0]);
  }
  return std::string();
}

std::string GetKvValue(const char* key) {
  if (!g_svcOk || g_svc.kv_get == NULL) return std::string();
  char small[256];
  std::memset(small, 0, sizeof(small));
  uint32_t need = 0;
  int32_t st = g_svc.kv_get(g_svc.ctx, key, small, (uint32_t)sizeof(small), &need);
  if (st == PK_OK) return std::string(small);
  if (st == PK_E_NOMEM && need > 0) {
    std::vector<char> big((size_t)need + 1, '\0');
    uint32_t need2 = 0;
    st = g_svc.kv_get(g_svc.ctx, key, &big[0], (uint32_t)big.size(), &need2);
    if (st == PK_OK) return std::string(&big[0]);
  }
  return std::string();
}

/* ---- XYL C ABI（API.OS + XingYu.Core）演示：直接调用 xyos_* / xyjson_* ---- */

/* 通过 XYL C ABI 取根目录或配置目录（UTF-8）；失败/缓冲区不够时返回空串。 */
std::string XylDir(bool want_config) {
  char buf[4096];
  std::memset(buf, 0, sizeof(buf));
  size_t len = 0;
  const bool ok = want_config ? xyos_config_dir(buf, sizeof(buf), &len)
                              : xyos_exe_dir(buf, sizeof(buf), &len);
  if (!ok) return std::string();
  return std::string(buf, len);
}

/* capi.info 的固定扁平文本：顺序严格为
 * os_abi;json_abi;exe_dir;config_dir;json_ok;json_key。
 * JSON 用固定文档 {"hello":"xyl"} 解析键 hello -> json_key=xyl。 */
std::string CapiInfoFlat() {
  const int os_abi = xyos_abi_version();
  const int json_abi = xyjson_abi_version();
  const std::string exe_dir = XylDir(false);
  const std::string config_dir = XylDir(true);

  bool json_ok = false;
  std::string json_key;
  char jerr[256];
  std::memset(jerr, 0, sizeof(jerr));
  void* node = xyjson_parse("{\"hello\":\"xyl\"}", jerr, sizeof(jerr));
  if (node != NULL) {
    char kb[128];
    std::memset(kb, 0, sizeof(kb));
    size_t klen = 0;
    if (xyjson_get_string(node, "hello", kb, sizeof(kb), &klen) == 1) {
      json_ok = true;
      json_key.assign(kb, klen);
    }
    xyjson_free(node);
  }

  std::string flat = "os_abi=" + ToStr((long long)os_abi);
  flat += ";json_abi=" + ToStr((long long)json_abi);
  flat += ";exe_dir=" + exe_dir;
  flat += ";config_dir=" + config_dir;
  flat += ";json_ok=" + std::string(json_ok ? "1" : "0");
  flat += ";json_key=" + json_key;
  return flat;
}

/* Encode a top level map {key: string} - the payload shape of SPEC section 4. */
std::vector<uint8_t> EncodeStringMap(const char* key, const std::string& value) {
  pk::Value m = pk::Value::Map();
  m[key] = pk::Value(value);
  pk::Writer w;
  w.value(m);
  return w.data();
}

/* Serialise `v` into the host supplied reply buffer. */
int32_t Reply(PkOutBufV1* out, const pk::Value& v) {
  if (out == NULL || out->alloc == NULL) return PK_E_INVALID_ARG;
  pk::Writer w;
  w.value(v);
  const uint32_t n = (uint32_t)w.size();
  void* p = out->alloc(out->opaque, n);
  if (p == NULL) return PK_E_NOMEM;
  if (n > 0) std::memcpy(p, &w.data()[0], (size_t)n);
  out->data = (uint8_t*)p;
  out->size = n;
  return PK_OK;
}

void SleepFor(uint32_t ms) {
  if (g_svcOk && g_svc.sleep_ms != NULL) {
    g_svc.sleep_ms(g_svc.ctx, ms);
    return;
  }
  std::this_thread::sleep_for(std::chrono::milliseconds(ms));
}

/* ------------------------------------------------------------------ */
/* worker thread - started by pkPluginStart, joined by pkPluginStop       */

void WorkerMain() {
  for (;;) {
    std::unique_lock<std::mutex> lk(g_mu);
    if (g_stop) break;
    g_cv.wait_for(lk, std::chrono::milliseconds(200));
    if (g_stop) break;
    ++g_heartbeats;
    const long long hb = g_heartbeats;
    const bool report = ((hb % 25) == 0);
    lk.unlock();
    if (report) LogLine(pk::PKL_DEBUG, "hello: 心跳 " + ToStr(hb));
  }
}

/* ------------------------------------------------------------------ */
/* event handler                                                         */

int32_t OnEvent(void* user, const char* topic, const uint8_t* payload, uint32_t len) {
  (void)user;
  const std::string t = (topic != NULL) ? std::string(topic) : std::string();
  LogLine(pk::PKL_INFO, "hello: 事件 topic=" + t + " len=" + ToStr((long long)len));

  if (!g_svcOk) return PK_E_STATE;
  if (t == "hello.topic" && g_svc.publish != NULL) {
    const int32_t st = g_svc.publish(g_svc.ctx, "hello.topic.echo", payload, len);
    if (st != PK_OK) {
      LogLine(pk::PKL_WARN, "hello: 发布 hello.topic.echo 失败 st=" + ToStr((long long)st));
    }
    return st;
  }
  return PK_OK;
}

/* ------------------------------------------------------------------ */
/* rpc handler                                                           */

int32_t OnRpc(void* user, const char* method, const uint8_t* in, uint32_t inLen, PkOutBufV1* out) {
  (void)user;
  const std::string m = (method != NULL) ? std::string(method) : std::string();
  LogLine(pk::PKL_INFO, "hello: 收到 rpc " + m);

  pk::Value req = pk::Value::Map();
  if (in != NULL && inLen > 0) {
    pk::Reader r(in, (size_t)inLen);
    if (!r.value(&req)) {
      LogLine(pk::PKL_WARN, "hello: rpc " + m + " 载荷格式错误");
      return PK_E_INVALID_ARG;
    }
  }

  if (m == "capi.info") {
    /* 顶层返回字符串，使 PkEmbedCall 的扁平文本严格按约定顺序输出（map 会被
     * 框架按字典序重排，故此处用标量承载固定顺序的 k=v;k=v 文本）。 */
    return Reply(out, pk::Value(CapiInfoFlat()));
  }

  if (m == "echo") {
    pk::Value resp = pk::Value::Map();
    resp["text"]    = pk::Value(req.getStr("text", ""));
    resp["pid"]     = pk::Value((int64_t)::GetCurrentProcessId());
    resp["plugin"]  = pk::Value(std::string("hello"));
    resp["version"] = pk::Value(std::string("1.0.0"));
    return Reply(out, resp);
  }

  if (m == "add") {
    const int64_t a = req.getInt("a", 0);
    const int64_t b = req.getInt("b", 0);
    pk::Value resp = pk::Value::Map();
    resp["sum"] = pk::Value(a + b);
    return Reply(out, resp);
  }

  if (m == "sleep") {
    int64_t ms = req.getInt("ms", 0);
    if (ms < 0) ms = 0;
    if (ms > 60000) ms = 60000;
    SleepFor((uint32_t)ms);
    pk::Value resp = pk::Value::Map();
    resp["slept_ms"] = pk::Value(ms);
    return Reply(out, resp);
  }

  if (m == "kv.roundtrip") {
    const std::string key = req.getStr("key", "");
    const std::string val = req.getStr("value", "");
    if (key.empty()) return PK_E_INVALID_ARG;
    if (!g_svcOk || g_svc.kv_set == NULL || g_svc.kv_get == NULL) return PK_E_STATE;

    const int32_t setSt = g_svc.kv_set(g_svc.ctx, key.c_str(), val.c_str());
    const std::string got = GetKvValue(key.c_str());
    const bool rt = (setSt == PK_OK && got == val);
    if (!rt) {
      LogLine(pk::PKL_WARN, "hello: kv.roundtrip 回读不一致 key=" + key + " setSt=" + ToStr((long long)setSt) +
                            " 实际='" + got + "' 期望='" + val + "'");
    }
    pk::Value resp = pk::Value::Map();
    resp["key"]       = pk::Value(key);
    resp["value"]     = pk::Value(got);
    resp["roundtrip"] = pk::Value(rt);
    return Reply(out, resp);
  }

  if (m == "config.dump") {
    pk::Value resp = pk::Value::Map();
    resp["greeting"] = pk::Value(GetConfigValue("greeting"));
    return Reply(out, resp);
  }

  if (m == "crash") {
    const int32_t code = (int32_t)req.getInt("code", 1);
    LogLine(pk::PKL_WARN, "hello: rpc crash code=" + ToStr((long long)code) +
                          " - 按要求让宿主进程崩溃");
    /* Deliberate access violation: the host process must die, the manager must
     * survive and restart us.  volatile keeps the store from being elided. */
    *(volatile int*)0 = (int)code;
    return PK_E_INTERNAL; /* not reached */
  }

  if (m == "pub") {
    const std::string topic   = req.getStr("topic", "");
    const std::string payload = req.getStr("payload", "");
    if (topic.empty()) return PK_E_INVALID_ARG;
    if (!g_svcOk || g_svc.publish == NULL) return PK_E_STATE;
    const int32_t st = g_svc.publish(g_svc.ctx, topic.c_str(),
                                     (const uint8_t*)payload.data(), (uint32_t)payload.size());
    pk::Value resp = pk::Value::Map();
    resp["published"] = pk::Value(st == PK_OK);
    return Reply(out, resp);
  }

  if (m == "sub") {
    const std::string topic = req.getStr("topic", "");
    if (topic.empty()) return PK_E_INVALID_ARG;
    if (!g_svcOk || g_svc.subscribe == NULL) return PK_E_STATE;
    const int32_t st = g_svc.subscribe(g_svc.ctx, topic.c_str());
    pk::Value resp = pk::Value::Map();
    resp["ok"] = pk::Value(st == PK_OK);
    return Reply(out, resp);
  }

  LogLine(pk::PKL_WARN, "hello: rpc " + m + " 不支持");
  return PK_E_UNSUPPORTED;
}

} /* anonymous namespace */

/* ================================================================== */
/* required exports                                                    */

PK_PLUGIN_EXPORT uint32_t pkPluginApiVersion(void) {
  return PK_PLUGIN_API_VERSION;
}

PK_PLUGIN_EXPORT const char* pkPluginQuery(PkHostServicesV1* services) {
  if (services != NULL) {
    /* Copy only as much as the host actually offers: struct_size is the
     * forward-compatibility gate, so never read past it. */
    size_t n = sizeof(PkHostServicesV1);
    if (services->struct_size > 0 && (size_t)services->struct_size < n) {
      n = (size_t)services->struct_size;
    }
    std::memset(&g_svc, 0, sizeof(g_svc));
    std::memcpy(&g_svc, services, n);
    g_svcOk = true;

    if (services->abi_version != PK_PLUGIN_API_VERSION) {
      LogLine(pk::PKL_WARN, "hello: 宿主 abi_version=" + ToStr((long long)services->abi_version) +
                            " 期望 " + ToStr((long long)PK_PLUGIN_API_VERSION));
    }
  }
  return "id=hello;version=1.0.0;name=Hello Sample;requires=;capabilities=rpc,task,event";
}

PK_PLUGIN_EXPORT int32_t pkPluginLoad(void) {
  LogLine(pk::PKL_INFO, "hello: 加载");
  LogLine(pk::PKL_INFO, "hello: XYL 根目录 exe_dir=" + XylDir(false) +
                        " config_dir=" + XylDir(true));

  const std::string greeting = GetConfigValue("greeting");
  LogLine(pk::PKL_INFO, "hello: 配置 greeting=" +
                        (greeting.empty() ? std::string("<未配置>") : greeting));

  /* boot_count: read, bump, write back - proves kv persistence across restarts */
  const std::string raw = GetKvValue("boot_count");
  long long boot = 0;
  if (!raw.empty()) boot = std::strtoll(raw.c_str(), NULL, 10);
  if (boot < 0) boot = 0;
  boot += 1;
  if (g_svcOk && g_svc.kv_set != NULL) {
    const std::string nv = ToStr(boot);
    const int32_t st = g_svc.kv_set(g_svc.ctx, "boot_count", nv.c_str());
    if (st != PK_OK) {
      LogLine(pk::PKL_WARN, "hello: kv_set boot_count 失败 st=" + ToStr((long long)st));
    } else {
      LogLine(pk::PKL_INFO, "hello: boot_count=" + nv + "（上次='" + raw + "'）");
    }
  }

  if (!g_svcOk) {
    LogLine(pk::PKL_ERROR, "hello: 未拿到宿主服务表");
    return PK_E_STATE;
  }

  if (g_svc.set_rpc_handler != NULL) {
    const int32_t st = g_svc.set_rpc_handler(g_svc.ctx, &OnRpc, NULL);
    if (st != PK_OK) LogLine(pk::PKL_WARN, "hello: set_rpc_handler 注册失败 st=" + ToStr((long long)st));
  }
  if (g_svc.set_event_handler != NULL) {
    const int32_t st = g_svc.set_event_handler(g_svc.ctx, &OnEvent, NULL);
    if (st != PK_OK) LogLine(pk::PKL_WARN, "hello: set_event_handler 注册失败 st=" + ToStr((long long)st));
  }
  if (g_svc.subscribe != NULL) {
    const int32_t st = g_svc.subscribe(g_svc.ctx, "hello.topic");
    if (st != PK_OK) LogLine(pk::PKL_WARN, "hello: 订阅 hello.topic 失败 st=" + ToStr((long long)st));
  }
  if (g_svc.post_task != NULL) {
    const std::vector<uint8_t> payload = EncodeStringMap("origin", "pkPluginLoad");
    const int32_t st = g_svc.post_task(g_svc.ctx, 1u,
                                       payload.empty() ? NULL : &payload[0],
                                       (uint32_t)payload.size());
    if (st != PK_OK) LogLine(pk::PKL_WARN, "hello: post_task 投递失败 st=" + ToStr((long long)st));
  }

  LogLine(pk::PKL_INFO, "hello: 加载完成");
  return PK_OK;
}

PK_PLUGIN_EXPORT int32_t pkPluginStart(void) {
  LogLine(pk::PKL_INFO, "hello: 启动");
  LogLine(pk::PKL_INFO, "hello: XYL 根目录 exe_dir=" + XylDir(false) +
                        " config_dir=" + XylDir(true));

  if (g_svcOk && g_svc.publish != NULL) {
    const std::vector<uint8_t> payload = EncodeStringMap("id", "hello");
    const int32_t st = g_svc.publish(g_svc.ctx, "plugin.started",
                                     payload.empty() ? NULL : &payload[0],
                                     (uint32_t)payload.size());
    if (st != PK_OK) LogLine(pk::PKL_WARN, "hello: 发布 plugin.started 失败 st=" + ToStr((long long)st));
  }

  {
    std::lock_guard<std::mutex> lk(g_mu);
    g_stop = false;
  }
  if (!g_worker.joinable()) {
    g_worker = std::thread(&WorkerMain);
  }

  LogLine(pk::PKL_INFO, "hello: 启动完成");
  return PK_OK;
}

PK_PLUGIN_EXPORT int32_t pkPluginStop(void) {
  LogLine(pk::PKL_INFO, "hello: 停止");

  {
    std::lock_guard<std::mutex> lk(g_mu);
    g_stop = true;
  }
  g_cv.notify_all();
  if (g_worker.joinable()) {
    g_worker.join();
  }

  LogLine(pk::PKL_INFO, "hello: 停止完成");
  return PK_OK; /* idempotent: calling again is harmless */
}

PK_PLUGIN_EXPORT void pkPluginUnload(void) {
  /* Stop the worker if the host skipped Stop; then drop the services table so
   * a late callback cannot call into a torn-down host. */
  {
    std::lock_guard<std::mutex> lk(g_mu);
    g_stop = true;
  }
  g_cv.notify_all();
  if (g_worker.joinable()) {
    g_worker.join();
  }

  LogLine(pk::PKL_INFO, "hello: 卸载");
  g_svcOk = false;
  std::memset(&g_svc, 0, sizeof(g_svc));
}

/* ================================================================== */
/* optional exports                                                    */

extern "C" __declspec(dllexport) int32_t pkPluginTask(uint32_t taskId,
                                                     const uint8_t* payload, uint32_t len) {
  LogLine(pk::PKL_INFO, "hello: 收到任务 id=" + ToStr((long long)taskId) +
                        " len=" + ToStr((long long)len));
  if (payload != NULL && len > 0) {
    pk::Reader r(payload, (size_t)len);
    pk::Value v = pk::Value::Map();
    if (r.value(&v)) {
      LogLine(pk::PKL_INFO, "hello: 任务载荷 " + v.dump());
    }
  }
  return PK_OK;
}

extern "C" __declspec(dllexport) int32_t pkPluginEvent(const char* topic,
                                                       const uint8_t* payload, uint32_t len) {
  /* The host normally routes events through the registered handler; this export
   * exists so a host may also deliver events through the direct ABI path. */
  return OnEvent(NULL, topic, payload, len);
}
