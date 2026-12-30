/* PluginKit - pkembed_text: pkembed 的**文本与缓冲层**（纯函数，无状态）。
 *
 * 只放这些东西：
 *   - 数值 -> 文本（Dec/DecU/DecD）
 *   - pk::Value <-> 扁平文本（FlattenText / ScalarText / ParseArgText）
 *   - 协议 payload(binary) 的解码（DecodePayload / EventPayloadText）
 *   - 输出缓冲协议（EmitText：out / out_cap / out_need，PK_EMBED_NEED_BUFFER）
 *   - 状态名收敛与 List/Status 的行格式（NormalizeState / EntryLine）
 *
 * 这一层不碰句柄、不加锁、不调 Win32：所以它既不会和 C ABI 层抢锁，
 * 也能被任何宿主侧的小工具复用。文本规则与拍板项见 pkembed_internal.h 顶部。
 */

#include "pkembed_internal.h"

#include <stdint.h>
#include <stdio.h>
#include <string.h>

#include <string>
#include <vector>

#include "pk_platform.h"
#include "pk_value.h"
#include "pk_wire.h"

namespace pk {
namespace embed {

std::string Dec(int64_t v) {
  char buf[32];
  sprintf_s(buf, sizeof(buf), "%lld", (long long)v);
  return std::string(buf);
}

std::string DecU(uint64_t v) {
  char buf[32];
  sprintf_s(buf, sizeof(buf), "%llu", (unsigned long long)v);
  return std::string(buf);
}

std::string DecD(double v) {
  char buf[64];
  sprintf_s(buf, sizeof(buf), "%g", v);
  return std::string(buf);
}

namespace {

/* ---------------------------------------------------------------- 文本规则
 * 契约："k1=v1;k2=v2"，';' 分隔，第一个 '=' 左边是键，值可以是空串。
 * 实现额外拍板（见汇报）：键 trim、值逐字保留；无 '=' 的片段按"键+空值"；
 * 空片段跳过；值里不转义 ';' / '='（要嵌套/二进制请用 CallRaw）。 */

/* 任意值的单值渲染（嵌套用）。二进制按契约显示 <bin len=N>。 */
std::string ScalarText(const pk::Value& v, int depth) {
  switch (v.type()) {
    case pk::VT_NULL:
      return std::string();
    case pk::VT_BOOL:
      return v.asBool() ? std::string("true") : std::string("false");
    case pk::VT_INT:
      return Dec(v.asInt());
    case pk::VT_DOUBLE:
      return DecD(v.asDouble());
    case pk::VT_STRING:
      return v.asString();
    case pk::VT_BINARY:
      return std::string("<bin len=") + DecU((uint64_t)v.asBinary().size()) + ">";
    case pk::VT_ARRAY: {
      if (depth <= 0) return std::string("[...]");
      std::string out = "[";
      for (size_t i = 0; i < v.size(); ++i) {
        if (i != 0) out += ",";
        out += ScalarText(v.at(i), depth - 1);
      }
      return out + "]";
    }
    case pk::VT_MAP: {
      if (depth <= 0) return std::string("{...}");
      std::string out = "{";
      const std::vector<std::string> ks = v.keys(); /* Value::keys() 已是字典序 */
      for (size_t i = 0; i < ks.size(); ++i) {
        if (i != 0) out += ";";
        const pk::Value* c = v.find(ks[i].c_str());
        out += ks[i];
        out += "=";
        out += (c != NULL) ? ScalarText(*c, depth - 1) : std::string();
      }
      return out + "}";
    }
    default:
      break;
  }
  return std::string();
}

} /* namespace */

/* 事件体与 RPC 应答的 payload 在协议里是 `payload:binary`（SPEC §5），即
 * pk::Writer 编码过的 pk::Value。文本通道必须先解码再套文本规则，否则宿主
 * 只会看到 "<bin len=77>"。非 binary 的值原样透传（已经就是 Value）。
 * 返回 false 表示二进制解不开——调用方决定是报错还是退回原始值，绝不许崩。 */
bool DecodePayload(const pk::Value& v, pk::Value* out) {
  if (v.type() != pk::VT_BINARY) {
    *out = v;
    return true;
  }
  const std::vector<uint8_t>& b = v.asBinary();
  if (b.empty()) {
    *out = pk::Value::Map();
    return true;
  }
  pk::Reader r((const void*)&b[0], b.size());
  pk::Value decoded;
  if (!r.value(&decoded)) return false;
  *out = decoded;
  return true;
}

/* 顶层 Map -> "k=v;k=v"（键按字典序，同一份数据每次输出一致）；
 * 非 Map 结果按契约输出"单个值"。 */
std::string FlattenText(const pk::Value& v) {
  if (!v.isMap()) return ScalarText(v, 2);
  std::string out;
  const std::vector<std::string> ks = v.keys();
  for (size_t i = 0; i < ks.size(); ++i) {
    if (i != 0) out.push_back(';');
    const pk::Value* c = v.find(ks[i].c_str());
    out += ks[i];
    out.push_back('=');
    out += (c != NULL) ? ScalarText(*c, 1) : std::string();
  }
  return out;
}

/* 事件体 -> 文本：优先当 pk::Value 解码再扁平化；解不开就按 UTF-8 文本原样
 * 给出（插件可以 publish 任意字节，hello 的 pub 就是裸文本），实在不像文本
 * 才退回 "<bin len=N>"。事件路径**永不失败**：最差也只是不可读，不会崩。 */
std::string EventPayloadText(const pk::Value& payload) {
  if (payload.type() != pk::VT_BINARY) return FlattenText(payload);
  const std::vector<uint8_t>& b = payload.asBinary();
  if (b.empty()) return std::string();

  pk::Value decoded;
  if (DecodePayload(payload, &decoded) && (decoded.isMap() || decoded.isArray())) {
    return FlattenText(decoded);
  }
  bool text = true;
  for (size_t i = 0; i < b.size(); ++i) {
    const uint8_t c = b[i];
    if (c == 0 || c < 0x09 || (c > 0x0d && c < 0x20)) {
      text = false;
      break;
    }
  }
  if (text) return std::string(reinterpret_cast<const char*>(&b[0]), b.size());
  return std::string("<bin len=") + DecU((uint64_t)b.size()) + ">";
}

void ParseArgText(const char* args, pk::Value* out) {
  *out = pk::Value::Map();
  if (args == NULL || *args == '\0') return; /* NULL / "" -> 空 map */

  const std::string s(args);
  size_t pos = 0;
  for (;;) {
    const size_t sep = s.find(';', pos);
    const bool last = (sep == std::string::npos);
    const std::string seg = s.substr(pos, last ? std::string::npos : (sep - pos));
    if (!seg.empty()) {
      const size_t eq = seg.find('=');
      if (eq == std::string::npos) {
        const std::string key = pk::Trim(seg);
        if (!key.empty()) out->set(key.c_str(), pk::Value(std::string()));
      } else {
        const std::string key = pk::Trim(seg.substr(0, eq));
        if (!key.empty()) out->set(key.c_str(), pk::Value(seg.substr(eq + 1)));
      }
    }
    if (last) break;
    pos = sep + 1;
  }
}

/* 缓冲区模式：不够就只填 *outNeed 并返回 PK_EMBED_NEED_BUFFER。 */
int32_t EmitText(const std::string& text, char* out, uint32_t outCap, uint32_t* outNeed) {
  const size_t need = text.size() + 1; /* 含结尾 '\0' */
  if (outNeed != NULL) *outNeed = (uint32_t)need;
  if (out == NULL || (size_t)outCap < need) return PK_EMBED_NEED_BUFFER;
  memcpy(out, text.c_str(), need);
  return PK_OK;
}

/* state 的合法取值见 pk_embed.h：discovered | handshaking | loaded | ready |
 * stopping | stopped | failed。Manager 内部还有 spawning / connecting 两个握手期
 * 中间态，这里统一收敛成 handshaking——宿主 switch 不该看到文档外的名字。 */
const char* NormalizeState(const char* s) {
  if (s == NULL || *s == '\0') return "discovered";
  if (strcmp(s, "spawning") == 0 || strcmp(s, "connecting") == 0) return "handshaking";
  return s;
}

/* List / Status 的单行格式：字段名小写、顺序固定。 */
std::string EntryLine(const pk::Value& e, bool withLastError) {
  std::string line = "id=";
  line += e.getStr("id");
  const std::string st = e.getStr("state");
  line += ";state=";
  line += NormalizeState(st.c_str());
  line += ";pid=" + Dec(e.getInt("pid", 0));
  line += ";version=" + e.getStr("version");
  line += ";restarts=" + Dec(e.getInt("restarts", 0));
  line += ";uptimeMs=" + Dec(e.getInt("uptimeMs", 0));
  if (withLastError) line += ";lastError=" + e.getStr("lastError");
  return line;
}

} /* namespace embed */
} /* namespace pk */
