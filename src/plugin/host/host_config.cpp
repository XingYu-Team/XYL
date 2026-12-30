/* PluginKit host process - config_get / config_set and the persistent kv store.
 *
 * The config map is the read-only view the manager pushed in FT_HELLO_ACK;
 * plugins may override it inside this process but it is never written back.
 * The kv store is a pk::Ini file at stateDir\<pluginId>.ini (stateDir prefers
 * XYL_PLUGIN_STATE_DIR, falling back to <exeDir>state\), flushed on every mutation.
 */
#include <cstring>
#include <string>
#include <vector>

#include "host_context.h"
#include "host_internal.h"
#include "pk_ini.h"
#include "pk_log.h"
#include "pk_platform.h"

namespace pkhost {

using namespace pk;

namespace {

int32_t CopyOut(const std::string& val, char* buf, uint32_t bufLen, uint32_t* outLenNeeded) {
  const uint32_t need = (uint32_t)val.size() + 1u;
  if (outLenNeeded) *outLenNeeded = need;
  if (!buf || bufLen < need) return PK_E_NOMEM;
  memcpy(buf, val.c_str(), (size_t)need);
  return PK_OK;
}

} /* namespace */

/* ------------------------------------------------------------------ */
/* services->config_get / config_set                                   */
/* ------------------------------------------------------------------ */
int32_t SvcConfigGet(void* ctx, const char* key, char* buf, uint32_t bufLen,
                     uint32_t* outLenNeeded) {
  if (outLenNeeded) *outLenNeeded = 0;
  HostContext* c = C(ctx);
  if (!c || !key || !*key) return PK_E_INVALID_ARG;
  if (!c->config.isMap()) return PK_E_NOT_FOUND;
  const pk::Value* v = c->config.find(key);
  if (!v) return PK_E_NOT_FOUND;
  return CopyOut(ValueToText(*v), buf, bufLen, outLenNeeded);
}

/* config is documented as read-only (pushed by the manager).  We accept a
 * process-local override so plugins can still mutate their view, but never
 * write it back to disk or to the manager. */
int32_t SvcConfigSet(void* ctx, const char* key, const char* value) {
  HostContext* c = C(ctx);
  if (!c || !key || !*key) return PK_E_INVALID_ARG;
  if (!c->config.isMap()) c->config = pk::Value::Map();
  c->config.set(key, pk::Value(std::string(value ? value : "")));
  pk::LogD("config_set(%s) 仅在进程内生效 (上游下发的 config 为只读)", key);
  return PK_OK;
}

/* ------------------------------------------------------------------ */
/* services->kv_get / kv_set / kv_delete                               */
/* ------------------------------------------------------------------ */
int32_t SvcKvGet(void* ctx, const char* key, char* buf, uint32_t bufLen,
                 uint32_t* outLenNeeded) {
  if (outLenNeeded) *outLenNeeded = 0;
  HostContext* c = C(ctx);
  if (!c || !key || !*key) return PK_E_INVALID_ARG;
  std::lock_guard<std::mutex> lk(c->kvMu);
  c->KvEnsureLoadedLocked();
  const std::string ek = HostContext::KvKeyEncode(key);
  if (!c->kv.has(ek)) return PK_E_NOT_FOUND;
  return CopyOut(c->kv.get(ek), buf, bufLen, outLenNeeded);
}

int32_t SvcKvSet(void* ctx, const char* key, const char* value) {
  HostContext* c = C(ctx);
  if (!c || !key || !*key) return PK_E_INVALID_ARG;
  std::lock_guard<std::mutex> lk(c->kvMu);
  c->KvEnsureLoadedLocked();
  c->kv.set(HostContext::KvKeyEncode(key), std::string(value ? value : ""));
  c->kvDirty = true;
  return c->KvFlushLocked() ? PK_OK : PK_E_IO;
}

int32_t SvcKvDelete(void* ctx, const char* key) {
  HostContext* c = C(ctx);
  if (!c || !key || !*key) return PK_E_INVALID_ARG;
  std::lock_guard<std::mutex> lk(c->kvMu);
  c->KvEnsureLoadedLocked();
  const std::string ek = HostContext::KvKeyEncode(key);
  if (!c->kv.has(ek)) return PK_E_NOT_FOUND;
  /* pk::Ini has no erase(); rewrite through a fresh instance. */
  pk::Ini fresh;
  const std::vector<std::string> keys = c->kv.keys();
  for (size_t i = 0; i < keys.size(); ++i) {
    if (keys[i] == ek) continue;
    fresh.set(keys[i], c->kv.get(keys[i]));
  }
  c->kv = fresh;
  c->kvDirty = true;
  return c->KvFlushLocked() ? PK_OK : PK_E_IO;
}

/* ------------------------------------------------------------------ */
/* kv helpers (callers must hold kvMu)                                 */
/* ------------------------------------------------------------------ */
std::string HostContext::KvPath() const {
  return pk::JoinPath(stateDir, opts.pluginId + ".ini");
}

std::string HostContext::KvKeyEncode(const std::string& key) {
  static const char* kHex = "0123456789ABCDEF";
  std::string out;
  out.reserve(key.size() + 8);
  for (size_t i = 0; i < key.size(); ++i) {
    unsigned char c = (unsigned char)key[i];
    bool esc = (c < 0x21 || c > 0x7E || c == '%' || c == '/' || c == '=' ||
                c == '[' || c == ']' || c == ';' || c == '#');
    if (esc) {
      out += '%';
      out += kHex[(c >> 4) & 0xF];
      out += kHex[c & 0xF];
    } else {
      out += (char)c;
    }
  }
  if (out.empty()) out = "%20"; /* never emit an empty key */
  return out;
}

bool HostContext::KvEnsureLoadedLocked() {
  if (kvLoaded) return true;
  kvLoaded = true;
  const std::string path = KvPath();
  if (pk::FileExists(path)) {
    if (!kv.parseFile(path)) {
      pk::LogW("kv: 解析 %s 失败, 以空表启动", path.c_str());
      return true;
    }
    pk::LogD("kv: 已加载 %s", path.c_str());
  }
  return true;
}

bool HostContext::KvFlushLocked() {
  const std::string path = KvPath();
  const std::string text = kv.serialize();
  if (!pk::MakeDirs(stateDir)) {
    pk::LogE("kv: 无法创建状态目录 %s", stateDir.c_str());
    return false;
  }
  if (!pk::WriteFileAll(path, text.data(), text.size())) {
    pk::LogE("kv: 无法写入 %s (%s)", path.c_str(), pk::LastErrorText(pk::LastError()).c_str());
    return false;
  }
  kvDirty = false;
  return true;
}

} /* namespace pkhost */
