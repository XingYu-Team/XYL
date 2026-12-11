// json.cpp —— 最小 JSON 解析器与原文扫描器实现
// 职责：见 json.h。刻意不追求完备（不支持注释、不预设最大深度以外的扩展），
// 因为上游大 JSON 只用扫描器透传，不经过 DOM。
#include "xy_json.h"

#include <cstdlib>
#include <cstring>

namespace xyl {
namespace {

const int kMaxDepth = 64;

struct Parser {
  const std::string& s;
  size_t i = 0;
  std::string err;

  explicit Parser(const std::string& text) : s(text) {}

  void Ws() {
    while (i < s.size()) {
      char c = s[i];
      if (c == ' ' || c == '\t' || c == '\r' || c == '\n') {
        ++i;
      } else {
        break;
      }
    }
  }

  bool Fail(const char* msg) {
    if (err.empty()) err = msg;
    return false;
  }

  static void AppendUtf8(std::string& out, uint32_t cp) {
    if (cp <= 0x7f) {
      out.push_back((char)cp);
    } else if (cp <= 0x7ff) {
      out.push_back((char)(0xc0 | (cp >> 6)));
      out.push_back((char)(0x80 | (cp & 0x3f)));
    } else if (cp <= 0xffff) {
      out.push_back((char)(0xe0 | (cp >> 12)));
      out.push_back((char)(0x80 | ((cp >> 6) & 0x3f)));
      out.push_back((char)(0x80 | (cp & 0x3f)));
    } else {
      out.push_back((char)(0xf0 | (cp >> 18)));
      out.push_back((char)(0x80 | ((cp >> 12) & 0x3f)));
      out.push_back((char)(0x80 | ((cp >> 6) & 0x3f)));
      out.push_back((char)(0x80 | (cp & 0x3f)));
    }
  }

  bool ParseHex4(uint32_t& out) {
    if (i + 4 > s.size()) return false;
    uint32_t v = 0;
    for (int k = 0; k < 4; ++k) {
      char c = s[i + k];
      v <<= 4;
      if (c >= '0' && c <= '9') {
        v |= (uint32_t)(c - '0');
      } else if (c >= 'a' && c <= 'f') {
        v |= (uint32_t)(c - 'a' + 10);
      } else if (c >= 'A' && c <= 'F') {
        v |= (uint32_t)(c - 'A' + 10);
      } else {
        return false;
      }
    }
    i += 4;
    out = v;
    return true;
  }

  bool ParseString(std::string& out) {
    if (i >= s.size() || s[i] != '"') return Fail("期望字符串起始引号");
    ++i;
    out.clear();
    while (i < s.size()) {
      unsigned char c = (unsigned char)s[i];
      if (c == '"') {
        ++i;
        return true;
      }
      if (c == '\\') {
        ++i;
        if (i >= s.size()) return Fail("字符串转义截断");
        char e = s[i++];
        switch (e) {
          case '"': out.push_back('"'); break;
          case '\\': out.push_back('\\'); break;
          case '/': out.push_back('/'); break;
          case 'b': out.push_back('\b'); break;
          case 'f': out.push_back('\f'); break;
          case 'n': out.push_back('\n'); break;
          case 'r': out.push_back('\r'); break;
          case 't': out.push_back('\t'); break;
          case 'u': {
            uint32_t cp = 0;
            if (!ParseHex4(cp)) return Fail("\\u 转义非法");
            // 代理对处理
            if (cp >= 0xd800 && cp <= 0xdbff && i + 6 <= s.size() && s[i] == '\\' && s[i + 1] == 'u') {
              size_t save = i;
              i += 2;
              uint32_t lo = 0;
              if (ParseHex4(lo) && lo >= 0xdc00 && lo <= 0xdfff) {
                cp = 0x10000 + ((cp - 0xd800) << 10) + (lo - 0xdc00);
              } else {
                i = save;
              }
            }
            AppendUtf8(out, cp);
            break;
          }
          default: return Fail("未知字符串转义");
        }
        continue;
      }
      if (c < 0x20) return Fail("字符串含未转义控制字符");
      out.push_back((char)c);
      ++i;
    }
    return Fail("字符串未闭合");
  }

  bool ParseValue(JsonPtr& out, int depth) {
    if (depth > kMaxDepth) return Fail("嵌套过深");
    Ws();
    if (i >= s.size()) return Fail("值缺失");
    char c = s[i];
    if (c == '{') return ParseObject(out, depth);
    if (c == '[') return ParseArray(out, depth);
    if (c == '"') {
      out = std::make_shared<JsonValue>();
      out->type = JsonType::String;
      return ParseString(out->str);
    }
    if (c == 't' || c == 'f' || c == 'n') {
      if (s.compare(i, 4, "true") == 0) {
        out = std::make_shared<JsonValue>();
        out->type = JsonType::Bool;
        out->boolean = true;
        i += 4;
        return true;
      }
      if (s.compare(i, 5, "false") == 0) {
        out = std::make_shared<JsonValue>();
        out->type = JsonType::Bool;
        out->boolean = false;
        i += 5;
        return true;
      }
      if (s.compare(i, 4, "null") == 0) {
        out = std::make_shared<JsonValue>();
        out->type = JsonType::Null;
        i += 4;
        return true;
      }
      return Fail("无效字面量");
    }
    // 数字
    size_t start = i;
    if (i < s.size() && (s[i] == '-' || s[i] == '+')) ++i;
    bool any = false;
    while (i < s.size() && ((s[i] >= '0' && s[i] <= '9') || s[i] == '.' || s[i] == 'e' || s[i] == 'E' ||
                            s[i] == '+' || s[i] == '-')) {
      any = true;
      ++i;
    }
    if (!any) return Fail("无法识别的值");
    out = std::make_shared<JsonValue>();
    out->type = JsonType::Number;
    out->number = std::strtod(s.substr(start, i - start).c_str(), nullptr);
    return true;
  }

  bool ParseObject(JsonPtr& out, int depth) {
    ++i;  // '{'
    out = std::make_shared<JsonValue>();
    out->type = JsonType::Object;
    Ws();
    if (i < s.size() && s[i] == '}') {
      ++i;
      return true;
    }
    for (;;) {
      Ws();
      std::string key;
      if (!ParseString(key)) return false;
      Ws();
      if (i >= s.size() || s[i] != ':') return Fail("对象成员缺少冒号");
      ++i;
      JsonPtr val;
      if (!ParseValue(val, depth + 1)) return false;
      out->members.emplace_back(std::move(key), std::move(val));
      Ws();
      if (i < s.size() && s[i] == ',') {
        ++i;
        continue;
      }
      if (i < s.size() && s[i] == '}') {
        ++i;
        return true;
      }
      return Fail("对象未闭合");
    }
  }

  bool ParseArray(JsonPtr& out, int depth) {
    ++i;  // '['
    out = std::make_shared<JsonValue>();
    out->type = JsonType::Array;
    Ws();
    if (i < s.size() && s[i] == ']') {
      ++i;
      return true;
    }
    for (;;) {
      JsonPtr val;
      if (!ParseValue(val, depth + 1)) return false;
      out->items.push_back(std::move(val));
      Ws();
      if (i < s.size() && s[i] == ',') {
        ++i;
        continue;
      }
      if (i < s.size() && s[i] == ']') {
        ++i;
        return true;
      }
      return Fail("数组未闭合");
    }
  }
};

// 解码 key 的常见转义（扫描器内部用，不回写）
std::string DecodeKeyRaw(const std::string& rawWithQuotes) {
  std::string out;
  for (size_t i = 1; i + 1 < rawWithQuotes.size(); ++i) {
    if (rawWithQuotes[i] == '\\' && i + 1 < rawWithQuotes.size() - 1) {
      char e = rawWithQuotes[++i];
      out.push_back(e == 'n' ? '\n' : (e == 't' ? '\t' : e));
    } else {
      out.push_back(rawWithQuotes[i]);
    }
  }
  return out;
}

}  // namespace

const JsonPtr* JsonValue::Find(const std::string& key) const {
  for (const auto& kv : members) {
    if (kv.first == key) return &kv.second;
  }
  return nullptr;
}

bool JsonValue::GetString(const std::string& key, std::string& out) const {
  const JsonPtr* v = Find(key);
  if (v == nullptr || (*v)->type != JsonType::String) return false;
  out = (*v)->str;
  return true;
}

bool JsonValue::GetInt(const std::string& key, long long& out) const {
  const JsonPtr* v = Find(key);
  if (v == nullptr || (*v)->type != JsonType::Number) return false;
  out = (long long)(*v)->number;
  return true;
}

bool JsonParse(const std::string& text, JsonPtr& out, std::string& err) {
  Parser p(text);
  err.clear();
  // 容忍前导 BOM
  if (p.s.size() >= 3 && (unsigned char)p.s[0] == 0xEF && (unsigned char)p.s[1] == 0xBB &&
      (unsigned char)p.s[2] == 0xBF) {
    p.i = 3;
  }
  JsonPtr v;
  if (!p.ParseValue(v, 0)) {
    err = p.err.empty() ? "JSON 解析失败" : p.err;
    out.reset();
    return false;
  }
  p.Ws();
  if (p.i != p.s.size()) {
    err = "JSON 尾部有多余内容";
    out.reset();
    return false;
  }
  out = std::move(v);
  return true;
}

// ------------------------------------------------------------------
// 扫描器
// ------------------------------------------------------------------
namespace jscan {

size_t SkipWs(const std::string& s, size_t i) {
  while (i < s.size()) {
    char c = s[i];
    if (c == ' ' || c == '\t' || c == '\r' || c == '\n') {
      ++i;
    } else {
      break;
    }
  }
  return i;
}

size_t SkipString(const std::string& s, size_t i) {
  if (i >= s.size() || s[i] != '"') return std::string::npos;
  ++i;
  while (i < s.size()) {
    if (s[i] == '\\') {
      i += 2;
      continue;
    }
    if (s[i] == '"') return i + 1;
    ++i;
  }
  return std::string::npos;
}

size_t SkipValue(const std::string& s, size_t i) {
  i = SkipWs(s, i);
  if (i >= s.size()) return std::string::npos;
  char c = s[i];
  if (c == '"') return SkipString(s, i);
  if (c == '{' || c == '[') {
    int depth = 0;
    while (i < s.size()) {
      char d = s[i];
      if (d == '"') {
        size_t nx = SkipString(s, i);
        if (nx == std::string::npos) return std::string::npos;
        i = nx;
        continue;
      }
      if (d == '{' || d == '[') {
        ++depth;
        ++i;
        continue;
      }
      if (d == '}' || d == ']') {
        --depth;
        ++i;
        if (depth == 0) return i;
        continue;
      }
      ++i;
    }
    return std::string::npos;
  }
  // 数字 / 字面量：扫到分隔符
  size_t start = i;
  while (i < s.size()) {
    char d = s[i];
    if (d == ',' || d == '}' || d == ']' || d == ' ' || d == '\t' || d == '\r' || d == '\n') break;
    ++i;
  }
  if (i == start) return std::string::npos;
  return i;
}

bool ScanObjectMembers(const std::string& s, size_t objStart, std::vector<Member>& out) {
  out.clear();
  if (objStart >= s.size() || s[objStart] != '{') return false;
  size_t i = objStart + 1;
  for (;;) {
    i = SkipWs(s, i);
    if (i >= s.size()) return false;
    if (s[i] == '}') return true;
    if (s[i] != '"') return false;
    size_t keyEnd = SkipString(s, i);
    if (keyEnd == std::string::npos) return false;
    Member m;
    m.keyRaw = s.substr(i, keyEnd - i);
    m.key = DecodeKeyRaw(m.keyRaw);
    i = SkipWs(s, keyEnd);
    if (i >= s.size() || s[i] != ':') return false;
    ++i;
    i = SkipWs(s, i);
    size_t vStart = i;
    size_t vEnd = SkipValue(s, i);
    if (vEnd == std::string::npos) return false;
    m.valStart = vStart;
    m.valEnd = vEnd;
    out.push_back(std::move(m));
    i = SkipWs(s, vEnd);
    if (i < s.size() && s[i] == ',') {
      ++i;
      continue;
    }
    if (i < s.size() && s[i] == '}') return true;
    return false;
  }
}

bool ScanArrayElements(const std::string& s, size_t arrStart,
                       std::vector<std::pair<size_t, size_t>>& out) {
  out.clear();
  if (arrStart >= s.size() || s[arrStart] != '[') return false;
  size_t i = arrStart + 1;
  for (;;) {
    i = SkipWs(s, i);
    if (i >= s.size()) return false;
    if (s[i] == ']') return true;
    size_t vStart = i;
    size_t vEnd = SkipValue(s, i);
    if (vEnd == std::string::npos) return false;
    out.emplace_back(vStart, vEnd);
    i = SkipWs(s, vEnd);
    if (i < s.size() && s[i] == ',') {
      ++i;
      continue;
    }
    if (i < s.size() && s[i] == ']') return true;
    return false;
  }
}

bool FindKeyRange(const std::string& s, size_t objStart, const std::string& key,
                  size_t& valStart, size_t& valEnd, bool* isString) {
  std::vector<Member> members;
  if (!ScanObjectMembers(s, objStart, members)) return false;
  for (const auto& m : members) {
    if (m.key == key) {
      valStart = m.valStart;
      valEnd = m.valEnd;
      if (isString != nullptr) *isString = (m.valStart < s.size() && s[m.valStart] == '"');
      return true;
    }
  }
  return false;
}

}  // namespace jscan

}  // namespace xyl
