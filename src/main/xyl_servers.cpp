// xyl_servers.cpp —— 服务器列表存储（servers.json 原子写）与 Minecraft Java 1.7+ SLP Ping。
// 约束：只用 BCL/Win32/Winsock2 + 现有 xyjson_*；无新库；Ping 无共享可变全局（Winsock 初始化 once）。
#include "xyl_servers.h"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>

#include <algorithm>
#include <chrono>
#include <climits>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <exception>
#include <mutex>
#include <string>
#include <utility>
#include <vector>

#include "../api/xy_os_client.h"
#include "../core/xy_core.h"

namespace xyl {
namespace {

// ============================ 通用小工具 ============================

bool IsBlank(const std::string& s) {
  for (size_t i = 0; i < s.size(); ++i) {
    const unsigned char c = static_cast<unsigned char>(s[i]);
    if (c != ' ' && c != '\t' && c != '\r' && c != '\n') {
      return false;
    }
  }
  return true;
}

void AppendUtf8(std::string& out, unsigned cp) {
  if (cp <= 0x7F) {
    out.push_back(static_cast<char>(cp));
  } else if (cp <= 0x7FF) {
    out.push_back(static_cast<char>(0xC0 | (cp >> 6)));
    out.push_back(static_cast<char>(0x80 | (cp & 0x3F)));
  } else if (cp <= 0xFFFF) {
    out.push_back(static_cast<char>(0xE0 | (cp >> 12)));
    out.push_back(static_cast<char>(0x80 | ((cp >> 6) & 0x3F)));
    out.push_back(static_cast<char>(0x80 | (cp & 0x3F)));
  } else if (cp <= 0x10FFFF) {
    out.push_back(static_cast<char>(0xF0 | (cp >> 18)));
    out.push_back(static_cast<char>(0x80 | ((cp >> 12) & 0x3F)));
    out.push_back(static_cast<char>(0x80 | ((cp >> 6) & 0x3F)));
    out.push_back(static_cast<char>(0x80 | (cp & 0x3F)));
  } else {
    out += "\xEF\xBF\xBD";  // U+FFFD
  }
}

std::string JsonEscapeText(const std::string& in) {
  std::string out;
  out.reserve(in.size() + 8);
  for (size_t i = 0; i < in.size(); ++i) {
    const unsigned char c = static_cast<unsigned char>(in[i]);
    switch (c) {
      case '"': out += "\\\""; break;
      case '\\': out += "\\\\"; break;
      case '\b': out += "\\b"; break;
      case '\f': out += "\\f"; break;
      case '\n': out += "\\n"; break;
      case '\r': out += "\\r"; break;
      case '\t': out += "\\t"; break;
      default:
        if (c < 0x20) {
          char buf[8] = {};
          std::snprintf(buf, sizeof(buf), "\\u%04x", static_cast<unsigned>(c));
          out += buf;
        } else {
          out.push_back(static_cast<char>(c));
        }
    }
  }
  return out;
}

// ============================ servers.json 解析 ============================
// 只实现本文件 schema 需要的严格 JSON 子集 + 未知字段跳过（便于今后只增字段）。
// 说明：core 的 xyjson C API 没有读取布尔值的导出，因此这里自带小解析器读取 favorite。

struct JsonReader {
  const std::string& s;
  size_t i = 0;
  std::string err;

  explicit JsonReader(const std::string& text) : s(text) {}

  void SkipWs() {
    while (i < s.size() && (s[i] == ' ' || s[i] == '\t' || s[i] == '\r' || s[i] == '\n')) {
      ++i;
    }
  }

  bool Fail(const std::string& msg) {
    if (err.empty()) {
      err = msg + "（偏移 " + std::to_string(i) + "）";
    }
    return false;
  }

  bool ReadHex4(unsigned& out) {
    if (i + 4 > s.size()) {
      return Fail("\\u 转义不完整");
    }
    unsigned v = 0;
    for (int k = 0; k < 4; ++k) {
      const char c = s[i++];
      v <<= 4;
      if (c >= '0' && c <= '9') v += static_cast<unsigned>(c - '0');
      else if (c >= 'a' && c <= 'f') v += static_cast<unsigned>(c - 'a' + 10);
      else if (c >= 'A' && c <= 'F') v += static_cast<unsigned>(c - 'A' + 10);
      else return Fail("\\u 转义含非法字符");
    }
    out = v;
    return true;
  }

  bool ParseString(std::string& out) {
    SkipWs();
    if (i >= s.size() || s[i] != '"') {
      return Fail("期望字符串");
    }
    ++i;
    out.clear();
    while (i < s.size()) {
      const unsigned char c = static_cast<unsigned char>(s[i++]);
      if (c == '"') {
        return true;
      }
      if (c == '\\') {
        if (i >= s.size()) {
          return Fail("字符串转义不完整");
        }
        const char e = s[i++];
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
            unsigned cp = 0;
            if (!ReadHex4(cp)) return false;
            if (cp >= 0xD800 && cp <= 0xDBFF) {
              // 高代理：尝试读取紧跟的低代理，否则替换为 U+FFFD
              if (i + 1 < s.size() && s[i] == '\\' && s[i + 1] == 'u') {
                i += 2;
                unsigned low = 0;
                if (!ReadHex4(low)) return false;
                if (low >= 0xDC00 && low <= 0xDFFF) {
                  cp = 0x10000 + ((cp - 0xD800) << 10) + (low - 0xDC00);
                } else {
                  cp = 0xFFFD;
                }
              } else {
                cp = 0xFFFD;
              }
            } else if (cp >= 0xDC00 && cp <= 0xDFFF) {
              cp = 0xFFFD;
            }
            AppendUtf8(out, cp);
            break;
          }
          default:
            return Fail("未知的字符串转义");
        }
      } else if (c < 0x20) {
        return Fail("字符串含未转义的控制字符");
      } else {
        out.push_back(static_cast<char>(c));
      }
    }
    return Fail("字符串未闭合");
  }

  bool ParseInt(int& out) {
    SkipWs();
    if (i >= s.size()) {
      return Fail("期望整数");
    }
    bool neg = false;
    if (s[i] == '-') {
      neg = true;
      ++i;
    }
    if (i >= s.size() || s[i] < '0' || s[i] > '9') {
      return Fail("期望整数");
    }
    long long v = 0;
    while (i < s.size() && s[i] >= '0' && s[i] <= '9') {
      v = v * 10 + (s[i] - '0');
      if (v > 1000000000LL) {
        return Fail("整数过大");
      }
      ++i;
    }
    if (i < s.size() && (s[i] == '.' || s[i] == 'e' || s[i] == 'E')) {
      return Fail("端口必须是整数");
    }
    if (neg) v = -v;
    if (v < INT_MIN || v > INT_MAX) {
      return Fail("整数越界");
    }
    out = static_cast<int>(v);
    return true;
  }

  bool ParseBool(bool& out) {
    SkipWs();
    if (s.compare(i, 4, "true") == 0) {
      i += 4;
      out = true;
      return true;
    }
    if (s.compare(i, 5, "false") == 0) {
      i += 5;
      out = false;
      return true;
    }
    return Fail("期望布尔值");
  }

  // 跳过任意合法 JSON 值（用于未知字段，保持前向兼容）。
  bool SkipValue(int depth) {
    if (depth > 64) {
      return Fail("JSON 嵌套过深");
    }
    SkipWs();
    if (i >= s.size()) {
      return Fail("JSON 意外结束");
    }
    const char c = s[i];
    if (c == '"') {
      std::string tmp;
      return ParseString(tmp);
    }
    if (c == '{') {
      ++i;
      SkipWs();
      if (i < s.size() && s[i] == '}') {
        ++i;
        return true;
      }
      for (;;) {
        std::string key;
        if (!ParseString(key)) return false;
        SkipWs();
        if (i >= s.size() || s[i] != ':') return Fail("对象缺少冒号");
        ++i;
        if (!SkipValue(depth + 1)) return false;
        SkipWs();
        if (i >= s.size()) return Fail("对象未闭合");
        if (s[i] == ',') {
          ++i;
          SkipWs();
          continue;
        }
        if (s[i] == '}') {
          ++i;
          return true;
        }
        return Fail("对象成员分隔符非法");
      }
    }
    if (c == '[') {
      ++i;
      SkipWs();
      if (i < s.size() && s[i] == ']') {
        ++i;
        return true;
      }
      for (;;) {
        if (!SkipValue(depth + 1)) return false;
        SkipWs();
        if (i >= s.size()) return Fail("数组未闭合");
        if (s[i] == ',') {
          ++i;
          SkipWs();
          continue;
        }
        if (s[i] == ']') {
          ++i;
          return true;
        }
        return Fail("数组成员分隔符非法");
      }
    }
    if (s.compare(i, 4, "true") == 0) {
      i += 4;
      return true;
    }
    if (s.compare(i, 5, "false") == 0) {
      i += 5;
      return true;
    }
    if (s.compare(i, 4, "null") == 0) {
      i += 4;
      return true;
    }
    if (c == '-' || (c >= '0' && c <= '9')) {
      // 宽松扫描数字（未知字段只做语法跳读）
      if (s[i] == '-') ++i;
      while (i < s.size() && s[i] >= '0' && s[i] <= '9') ++i;
      if (i < s.size() && s[i] == '.') {
        ++i;
        while (i < s.size() && s[i] >= '0' && s[i] <= '9') ++i;
      }
      if (i < s.size() && (s[i] == 'e' || s[i] == 'E')) {
        ++i;
        if (i < s.size() && (s[i] == '+' || s[i] == '-')) ++i;
        while (i < s.size() && s[i] >= '0' && s[i] <= '9') ++i;
      }
      return true;
    }
    return Fail("非法 JSON 值");
  }
};

bool ParseServerEntry(JsonReader& r, std::vector<ServerEntry>& out, size_t index,
                      std::string& error) {
  r.SkipWs();
  if (r.i >= r.s.size() || r.s[r.i] != '{') {
    error = "servers[" + std::to_string(index) + "] 不是对象";
    return false;
  }
  ++r.i;
  ServerEntry entry;
  bool has_name = false;
  bool has_host = false;
  bool has_port = false;
  bool has_favorite = false;
  r.SkipWs();
  if (r.i < r.s.size() && r.s[r.i] == '}') {
    error = "servers[" + std::to_string(index) + "] 缺少字段（name/host/port/favorite）";
    return false;
  }
  for (;;) {
    std::string key;
    if (!r.ParseString(key)) {
      error = "servers[" + std::to_string(index) + "] 结构非法：" + r.err;
      return false;
    }
    r.SkipWs();
    if (r.i >= r.s.size() || r.s[r.i] != ':') {
      error = "servers[" + std::to_string(index) + "] 对象缺少冒号";
      return false;
    }
    ++r.i;
    if (key == "name") {
      if (!r.ParseString(entry.name)) {
        error = "servers[" + std::to_string(index) + "].name 不是字符串";
        return false;
      }
      has_name = true;
    } else if (key == "host") {
      if (!r.ParseString(entry.host)) {
        error = "servers[" + std::to_string(index) + "].host 不是字符串";
        return false;
      }
      has_host = true;
    } else if (key == "port") {
      if (!r.ParseInt(entry.port)) {
        error = "servers[" + std::to_string(index) + "].port 不是整数";
        return false;
      }
      has_port = true;
    } else if (key == "favorite") {
      if (!r.ParseBool(entry.favorite)) {
        error = "servers[" + std::to_string(index) + "].favorite 不是布尔值";
        return false;
      }
      has_favorite = true;
    } else {
      if (!r.SkipValue(1)) {
        error = "servers[" + std::to_string(index) + "] 未知字段 " + key + " 非法：" + r.err;
        return false;
      }
    }
    r.SkipWs();
    if (r.i >= r.s.size()) {
      error = "servers[" + std::to_string(index) + "] 对象未闭合";
      return false;
    }
    if (r.s[r.i] == ',') {
      ++r.i;
      r.SkipWs();
      continue;
    }
    if (r.s[r.i] == '}') {
      ++r.i;
      break;
    }
    error = "servers[" + std::to_string(index) + "] 对象成员分隔符非法";
    return false;
  }

  if (!has_name || IsBlank(entry.name)) {
    error = "servers[" + std::to_string(index) + "].name 缺失或为空";
    return false;
  }
  if (!has_host || IsBlank(entry.host)) {
    error = "servers[" + std::to_string(index) + "].host 缺失或为空";
    return false;
  }
  if (!has_port) {
    error = "servers[" + std::to_string(index) + "].port 缺失";
    return false;
  }
  if (entry.port < 1 || entry.port > 65535) {
    error = "servers[" + std::to_string(index) + "].port 必须在 1..65535 之间";
    return false;
  }
  if (!has_favorite) {
    error = "servers[" + std::to_string(index) + "].favorite 缺失";
    return false;
  }
  out.push_back(std::move(entry));
  return true;
}

bool ParseServersArray(JsonReader& r, std::vector<ServerEntry>& out, std::string& error) {
  r.SkipWs();
  if (r.i >= r.s.size() || r.s[r.i] != '[') {
    error = "servers 字段不是数组";
    return false;
  }
  ++r.i;
  r.SkipWs();
  if (r.i < r.s.size() && r.s[r.i] == ']') {
    ++r.i;
    return true;
  }
  size_t index = 0;
  for (;;) {
    ++index;
    if (!ParseServerEntry(r, out, index, error)) {
      return false;
    }
    r.SkipWs();
    if (r.i >= r.s.size()) {
      error = "servers 数组未闭合";
      return false;
    }
    if (r.s[r.i] == ',') {
      ++r.i;
      r.SkipWs();
      continue;
    }
    if (r.s[r.i] == ']') {
      ++r.i;
      return true;
    }
    error = "servers 数组成员分隔符非法";
    return false;
  }
}

bool ParseServersDocument(const std::string& text, std::vector<ServerEntry>& out,
                          std::string& error) {
  JsonReader r(text);
  if (text.size() >= 3 && static_cast<unsigned char>(text[0]) == 0xEF &&
      static_cast<unsigned char>(text[1]) == 0xBB &&
      static_cast<unsigned char>(text[2]) == 0xBF) {
    r.i = 3;  // 容忍带 BOM 的旧文件
  }
  r.SkipWs();
  if (r.i >= r.s.size() || r.s[r.i] != '{') {
    error = "servers.json 根节点不是对象";
    return false;
  }
  ++r.i;
  r.SkipWs();
  bool found_servers = false;
  if (r.i < r.s.size() && r.s[r.i] == '}') {
    error = "servers.json 缺少 servers 数组";
    return false;
  }
  for (;;) {
    std::string key;
    if (!r.ParseString(key)) {
      error = "servers.json 结构非法：" + r.err;
      return false;
    }
    r.SkipWs();
    if (r.i >= r.s.size() || r.s[r.i] != ':') {
      error = "servers.json 对象缺少冒号";
      return false;
    }
    ++r.i;
    if (key == "servers") {
      if (found_servers) {
        error = "servers.json 含重复的 servers 字段";
        return false;
      }
      found_servers = true;
      if (!ParseServersArray(r, out, error)) {
        return false;
      }
    } else {
      if (!r.SkipValue(1)) {
        error = "servers.json 未知字段 " + key + " 非法：" + r.err;
        return false;
      }
    }
    r.SkipWs();
    if (r.i >= r.s.size()) {
      error = "servers.json 对象未闭合";
      return false;
    }
    if (r.s[r.i] == ',') {
      ++r.i;
      r.SkipWs();
      continue;
    }
    if (r.s[r.i] == '}') {
      ++r.i;
      break;
    }
    error = "servers.json 对象成员分隔符非法";
    return false;
  }
  r.SkipWs();
  if (r.i != r.s.size()) {
    error = "servers.json 末尾存在多余内容";
    return false;
  }
  if (!found_servers) {
    error = "servers.json 缺少 servers 数组";
    return false;
  }
  return true;
}

bool ValidateEntryForSave(const ServerEntry& entry, size_t index, std::string& error) {
  if (IsBlank(entry.name)) {
    error = "servers[" + std::to_string(index) + "].name 不能为空";
    return false;
  }
  if (IsBlank(entry.host)) {
    error = "servers[" + std::to_string(index) + "].host 不能为空";
    return false;
  }
  if (entry.port < 1 || entry.port > 65535) {
    error = "servers[" + std::to_string(index) + "].port 必须在 1..65535 之间";
    return false;
  }
  return true;
}

std::string SerializeServers(const std::vector<ServerEntry>& servers) {
  std::string out = "{\"servers\":[";
  for (size_t i = 0; i < servers.size(); ++i) {
    if (i > 0) out += ",";
    const ServerEntry& s = servers[i];
    out += "{\"name\":\"";
    out += JsonEscapeText(s.name);
    out += "\",\"host\":\"";
    out += JsonEscapeText(s.host);
    out += "\",\"port\":";
    out += std::to_string(s.port);
    out += ",\"favorite\":";
    out += s.favorite ? "true" : "false";
    out += "}";
  }
  out += "]}\n";
  return out;
}

}  // namespace

// ============================ 公开存储接口 ============================

std::string ServersFilePath() {
  const std::string dir = XY::OS::ConfigDir();
  if (dir.empty()) {
    return std::string();
  }
  return XY::OS::JoinPath(dir, "servers.json");
}

bool LoadServers(std::vector<ServerEntry>& out, std::string& error) {
  out.clear();
  error.clear();
  try {
  const std::string path = ServersFilePath();
  if (path.empty()) {
    error = "无法确定配置目录（XYLData/Config）";
    return false;
  }
  const std::wstring wpath = XY::OS::Utf8ToWide(path);
  if (wpath.empty()) {
    error = "配置目录路径无法转换为宽字符";
    return false;
  }

  const DWORD attr = ::GetFileAttributesW(wpath.c_str());
  if (attr == INVALID_FILE_ATTRIBUTES) {
    const DWORD e = ::GetLastError();
    if (e == ERROR_FILE_NOT_FOUND || e == ERROR_PATH_NOT_FOUND) {
      return true;  // 首次运行：没有 servers.json = 空列表
    }
    error = "读取 servers.json 失败：无法访问文件（GetLastError=" +
            std::to_string(static_cast<unsigned long>(e)) + "）";
    return false;
  }
  if ((attr & FILE_ATTRIBUTE_DIRECTORY) != 0) {
    error = "servers.json 路径是目录，不是文件";
    return false;
  }

  HANDLE h = ::CreateFileW(wpath.c_str(), GENERIC_READ,
                           FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                           nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
  if (h == INVALID_HANDLE_VALUE) {
    error = "读取 servers.json 失败（GetLastError=" +
            std::to_string(static_cast<unsigned long>(::GetLastError())) + "）";
    return false;
  }
  constexpr size_t kMaxFileBytes = 8u * 1024u * 1024u;
  std::string text;
  char buf[8192];
  bool ok = true;
  DWORD read_error = 0;
  for (;;) {
    DWORD n = 0;
    if (::ReadFile(h, buf, static_cast<DWORD>(sizeof(buf)), &n, nullptr) == FALSE) {
      read_error = ::GetLastError();
      ok = false;
      break;
    }
    if (n == 0) {
      break;
    }
    text.append(buf, n);
    if (text.size() > kMaxFileBytes) {
      read_error = ERROR_FILE_TOO_LARGE;
      ok = false;
      break;
    }
  }
  ::CloseHandle(h);
  if (!ok) {
    error = "读取 servers.json 失败（GetLastError=" +
            std::to_string(static_cast<unsigned long>(read_error)) + "）";
    return false;
  }

  // 空文件/纯空白 = 损坏（Save 不会写出这种文件）
  bool all_ws = true;
  size_t start = 0;
  if (text.size() >= 3 && static_cast<unsigned char>(text[0]) == 0xEF &&
      static_cast<unsigned char>(text[1]) == 0xBB &&
      static_cast<unsigned char>(text[2]) == 0xBF) {
    start = 3;
  }
  for (size_t i = start; i < text.size(); ++i) {
    const unsigned char c = static_cast<unsigned char>(text[i]);
    if (c != ' ' && c != '\t' && c != '\r' && c != '\n') {
      all_ws = false;
      break;
    }
  }
  if (all_ws) {
    error = "servers.json 为空或不是合法 JSON";
    return false;
  }

  std::vector<ServerEntry> parsed;
  std::string perr;
  if (!ParseServersDocument(text, parsed, perr)) {
    error = perr.empty() ? "servers.json 解析失败" : perr;
    return false;
  }
  out = std::move(parsed);
  return true;
  } catch (const std::exception& ex) {
    out.clear();
    error = std::string("读取 servers.json 失败：") + ex.what();
    return false;
  } catch (...) {
    out.clear();
    error = "读取 servers.json 失败：未知异常";
    return false;
  }
}

bool SaveServers(const std::vector<ServerEntry>& servers, std::string& error) {
  error.clear();
  try {
  for (size_t i = 0; i < servers.size(); ++i) {
    if (!ValidateEntryForSave(servers[i], i, error)) {
      return false;
    }
  }
  const std::string path = ServersFilePath();
  if (path.empty()) {
    error = "无法确定配置目录（XYLData/Config）";
    return false;
  }
  const std::string text = SerializeServers(servers);
  const std::wstring wfinal = XY::OS::Utf8ToWide(path);
  const std::wstring wtmp = XY::OS::Utf8ToWide(
      path + ".tmp-" + std::to_string(static_cast<unsigned long>(::GetCurrentProcessId())) +
      "-" + std::to_string(static_cast<unsigned long>(::GetCurrentThreadId())));
  if (wfinal.empty() || wtmp.empty()) {
    error = "servers.json 路径无法转换为宽字符";
    return false;
  }

  HANDLE h = ::CreateFileW(wtmp.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS,
                           FILE_ATTRIBUTE_NORMAL, nullptr);
  if (h == INVALID_HANDLE_VALUE) {
    error = "写入 servers.json 失败：无法创建临时文件（GetLastError=" +
            std::to_string(static_cast<unsigned long>(::GetLastError())) + "）";
    return false;
  }
  bool write_ok = true;
  DWORD write_error = 0;
  size_t off = 0;
  while (off < text.size()) {
    const size_t remain = text.size() - off;
    const DWORD chunk = static_cast<DWORD>(remain > (1u << 20) ? (1u << 20) : remain);
    DWORD written = 0;
    if (::WriteFile(h, text.data() + off, chunk, &written, nullptr) == FALSE || written == 0) {
      write_error = ::GetLastError();
      write_ok = false;
      break;
    }
    off += written;
  }
  if (write_ok) {
    ::FlushFileBuffers(h);
  }
  ::CloseHandle(h);
  if (!write_ok) {
    ::DeleteFileW(wtmp.c_str());
    error = "写入 servers.json 失败（GetLastError=" +
            std::to_string(static_cast<unsigned long>(write_error)) + "）";
    return false;
  }
  if (::MoveFileExW(wtmp.c_str(), wfinal.c_str(),
                    MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH) == FALSE) {
    const DWORD merr = ::GetLastError();
    ::DeleteFileW(wtmp.c_str());
    error = "替换 servers.json 失败（GetLastError=" +
            std::to_string(static_cast<unsigned long>(merr)) + "）";
    return false;
  }
  return true;
  } catch (const std::exception& ex) {
    error = std::string("写入 servers.json 失败：") + ex.what();
    return false;
  } catch (...) {
    error = "写入 servers.json 失败：未知异常";
    return false;
  }
}

// ============================ Minecraft SLP Ping ============================

namespace {

using Clock = std::chrono::steady_clock;

const int kErrTimeout = -1;
const int kErrProtocol = -2;
const int kErrClosed = -3;
const size_t kMaxResponseBytes = 1024u * 1024u;  // 1MB

std::once_flag g_wsa_once;
int g_wsa_error = 0;

bool EnsureWinsock() {
  std::call_once(g_wsa_once, []() {
    WSADATA wsa{};
    g_wsa_error = ::WSAStartup(MAKEWORD(2, 2), &wsa);
  });
  return g_wsa_error == 0;
}

class SocketGuard {
 public:
  explicit SocketGuard(SOCKET s = INVALID_SOCKET) : s_(s) {}
  ~SocketGuard() { Close(); }
  SocketGuard(const SocketGuard&) = delete;
  SocketGuard& operator=(const SocketGuard&) = delete;
  SOCKET get() const { return s_; }
  void Close() {
    if (s_ != INVALID_SOCKET) {
      ::closesocket(s_);
      s_ = INVALID_SOCKET;
    }
  }
 private:
  SOCKET s_;
};

long long RemainingMs(Clock::time_point deadline) {
  const auto d = std::chrono::duration_cast<std::chrono::milliseconds>(deadline - Clock::now()).count();
  return d > 0 ? static_cast<long long>(d) : 0;
}

// 返回 1=就绪，0=超时，-1=错误（err 写 WSA 错误码）。
int WaitSocket(SOCKET s, bool for_write, Clock::time_point deadline, int& err) {
  for (;;) {
    const long long rem = RemainingMs(deadline);
    if (rem <= 0) {
      err = kErrTimeout;
      return 0;
    }
    fd_set set;
    FD_ZERO(&set);
    FD_SET(s, &set);
    timeval tv;
    tv.tv_sec = static_cast<long>(rem / 1000);
    tv.tv_usec = static_cast<long>((rem % 1000) * 1000);
    const int r = ::select(0, for_write ? nullptr : &set, for_write ? &set : nullptr,
                           nullptr, &tv);
    if (r > 0) return 1;
    if (r == 0) {
      err = kErrTimeout;
      return 0;
    }
    const int e = ::WSAGetLastError();
    if (e == WSAEINTR) continue;
    err = e;
    return -1;
  }
}

bool SendAll(SOCKET s, const std::string& data, Clock::time_point deadline, int& err) {
  size_t off = 0;
  while (off < data.size()) {
    const int w = WaitSocket(s, true, deadline, err);
    if (w <= 0) return false;
    const size_t remain = data.size() - off;
    const int chunk = static_cast<int>(remain > (1u << 20) ? (1u << 20) : remain);
    const int n = ::send(s, data.data() + off, chunk, 0);
    if (n == SOCKET_ERROR) {
      const int e = ::WSAGetLastError();
      if (e == WSAEWOULDBLOCK) continue;
      err = e;
      return false;
    }
    if (n <= 0) {
      err = kErrClosed;
      return false;
    }
    off += static_cast<size_t>(n);
  }
  return true;
}

bool RecvExact(SOCKET s, char* buf, size_t need, Clock::time_point deadline, int& err) {
  size_t off = 0;
  while (off < need) {
    const int r = WaitSocket(s, false, deadline, err);
    if (r <= 0) return false;
    const size_t remain = need - off;
    const int chunk = static_cast<int>(remain > (1u << 20) ? (1u << 20) : remain);
    const int n = ::recv(s, buf + off, chunk, 0);
    if (n == SOCKET_ERROR) {
      const int e = ::WSAGetLastError();
      if (e == WSAEWOULDBLOCK) continue;
      err = e;
      return false;
    }
    if (n == 0) {
      err = kErrClosed;
      return false;
    }
    off += static_cast<size_t>(n);
  }
  return true;
}

void AppendVarInt(std::string& out, uint32_t value) {
  for (;;) {
    uint8_t b = static_cast<uint8_t>(value & 0x7Fu);
    value >>= 7;
    if (value != 0) {
      b |= 0x80u;
      out.push_back(static_cast<char>(b));
    } else {
      out.push_back(static_cast<char>(b));
      return;
    }
  }
}

bool ReadVarIntFromSocket(SOCKET s, int& out, Clock::time_point deadline, int& err) {
  uint32_t result = 0;
  int shift = 0;
  for (int i = 0; i < 5; ++i) {
    unsigned char b = 0;
    if (!RecvExact(s, reinterpret_cast<char*>(&b), 1, deadline, err)) {
      return false;
    }
    result |= static_cast<uint32_t>(b & 0x7Fu) << shift;
    if ((b & 0x80u) == 0) {
      out = static_cast<int>(result);
      return true;
    }
    shift += 7;
  }
  err = kErrProtocol;
  return false;
}

bool ReadVarIntFromString(const std::string& s, size_t& pos, int& out) {
  uint32_t result = 0;
  int shift = 0;
  for (int i = 0; i < 5; ++i) {
    if (pos >= s.size()) return false;
    const unsigned char b = static_cast<unsigned char>(s[pos++]);
    result |= static_cast<uint32_t>(b & 0x7Fu) << shift;
    if ((b & 0x80u) == 0) {
      out = static_cast<int>(result);
      return true;
    }
    shift += 7;
  }
  return false;
}

std::string ErrorText(int err, const char* prefix) {
  std::string p = prefix != nullptr ? prefix : "";
  if (err == kErrTimeout) return p + "超时";
  if (err == kErrProtocol) return p + "协议错误";
  if (err == kErrClosed) return p + "连接被服务器提前关闭";
  return p + "失败（WSA=" + std::to_string(err) + "）";
}

std::string JString(void* obj, const char* key) {
  if (obj == nullptr) return std::string();
  std::vector<char> buf(65536, '\0');
  size_t len = 0;
  if (!xyjson_get_string(obj, key, buf.data(), buf.size(), &len)) {
    return std::string();
  }
  return std::string(buf.data(), len);
}

void AppendDescription(void* node, std::string& out, int depth) {
  if (node == nullptr || depth > 8) return;
  const int type = xyjson_type(node);
  if (type == 3) {
    std::vector<char> buf(65536, '\0');
    size_t len = 0;
    if (xyjson_string_value(node, buf.data(), buf.size(), &len)) {
      out.append(buf.data(), len);
    }
    return;
  }
  if (type != 5) return;
  out += JString(node, "text");
  void* extra = xyjson_find(node, "extra");
  if (extra != nullptr && xyjson_type(extra) == 4) {
    const int n = xyjson_size(extra);
    for (int i = 0; i < n; ++i) {
      AppendDescription(xyjson_at(extra, i), out, depth + 1);
    }
  }
}

}  // namespace

static ServerPingResult PingServerImpl(const std::string& host, int port, int timeout_ms) {
  ServerPingResult result;
  auto Fail = [&result](const std::string& msg) -> ServerPingResult {
    result.online = false;
    result.error = msg.empty() ? "Ping 失败" : msg;
    return result;
  };

  if (IsBlank(host)) {
    return Fail("主机名为空");
  }
  if (port < 1 || port > 65535) {
    return Fail("端口非法（需 1..65535）");
  }
  if (!EnsureWinsock()) {
    return Fail("Winsock 初始化失败（WSA=" + std::to_string(g_wsa_error) + "）");
  }
  int t = timeout_ms;
  if (t <= 0) t = 2000;
  const Clock::time_point deadline = Clock::now() + std::chrono::milliseconds(t);

  // 主机名去掉 IPv6 字面量两侧方括号（getaddrinfo/握手都使用去掉后的形式）。
  std::string connect_host = host;
  if (connect_host.size() >= 2 && connect_host.front() == '[' && connect_host.back() == ']') {
    connect_host = connect_host.substr(1, connect_host.size() - 2);
  }

  // ---- DNS ----
  addrinfo hints{};
  hints.ai_family = AF_UNSPEC;
  hints.ai_socktype = SOCK_STREAM;
  hints.ai_protocol = IPPROTO_TCP;
  addrinfo* addrs = nullptr;
  const std::string port_str = std::to_string(port);
  const int gai = ::getaddrinfo(connect_host.c_str(), port_str.c_str(), &hints, &addrs);
  if (gai != 0) {
    return Fail(std::string("DNS 解析失败：") + ::gai_strerrorA(gai));
  }
  if (RemainingMs(deadline) <= 0) {
    ::freeaddrinfo(addrs);
    return Fail("DNS 解析超时");
  }

  // ---- TCP 连接（非阻塞 + select，受总 deadline 约束；多地址依次尝试）----
  // 地址排序：IPv4 优先、IPv6 其次。原因：localhost 常同时解析出 ::1 与 127.0.0.1，
  // 而本机 Minecraft/测试服务多监听 IPv4；若先连 ::1 可能在不可达地址上耗光整个超时预算。
  // 显式 IPv6 字面量仍只有 IPv6 地址，会正常尝试。
  std::vector<addrinfo*> order;
  for (addrinfo* ai = addrs; ai != nullptr; ai = ai->ai_next) {
    if (ai->ai_family == AF_INET) order.push_back(ai);
  }
  for (addrinfo* ai = addrs; ai != nullptr; ai = ai->ai_next) {
    if (ai->ai_family != AF_INET) order.push_back(ai);
  }
  const Clock::time_point latency_start = Clock::now();
  SOCKET sock = INVALID_SOCKET;
  int connect_err = 0;
  for (addrinfo* ai : order) {
    if (RemainingMs(deadline) <= 0) {
      connect_err = kErrTimeout;
      break;
    }
    SOCKET s = ::socket(ai->ai_family, ai->ai_socktype, ai->ai_protocol);
    if (s == INVALID_SOCKET) {
      connect_err = ::WSAGetLastError();
      continue;
    }
    u_long nb = 1;
    ::ioctlsocket(s, FIONBIO, &nb);
    const int cr = ::connect(s, ai->ai_addr, static_cast<int>(ai->ai_addrlen));
    if (cr == 0) {
      sock = s;
      break;
    }
    const int ce = ::WSAGetLastError();
    if (ce == WSAEWOULDBLOCK || ce == WSAEINPROGRESS) {
      int werr = 0;
      const int w = WaitSocket(s, true, deadline, werr);
      if (w == 1) {
        int soerr = 0;
        int slen = static_cast<int>(sizeof(soerr));
        if (::getsockopt(s, SOL_SOCKET, SO_ERROR, reinterpret_cast<char*>(&soerr), &slen) == 0 &&
            soerr == 0) {
          sock = s;
          break;
        }
        connect_err = soerr != 0 ? soerr : ::WSAGetLastError();
      } else {
        connect_err = (w == 0) ? kErrTimeout : werr;
      }
    } else {
      connect_err = ce;
    }
    ::closesocket(s);
    if (connect_err == kErrTimeout) {
      break;
    }
  }
  ::freeaddrinfo(addrs);

  if (sock == INVALID_SOCKET) {
    return Fail(ErrorText(connect_err, "连接"));
  }
  SocketGuard guard(sock);

  // ---- 握手 + status 请求 ----
  std::string handshake;
  AppendVarInt(handshake, 0x00);  // packet id
  AppendVarInt(handshake, 47);    // protocol version（1.8；status 握手服务端不校验）
  AppendVarInt(handshake, static_cast<uint32_t>(connect_host.size()));
  handshake += connect_host;
  handshake.push_back(static_cast<char>((port >> 8) & 0xFF));
  handshake.push_back(static_cast<char>(port & 0xFF));
  AppendVarInt(handshake, 1);  // next state = 1 (status)

  std::string request;
  AppendVarInt(request, static_cast<uint32_t>(handshake.size()));
  request += handshake;
  request.push_back(static_cast<char>(0x01));  // status request 包长度 = 1
  request.push_back(static_cast<char>(0x00));  // packet id = 0

  int io_err = 0;
  if (!SendAll(sock, request, deadline, io_err)) {
    return Fail(ErrorText(io_err, "发送请求"));
  }

  // ---- 读取响应：VarInt 包长 + 包体 ----
  int packet_len = 0;
  if (!ReadVarIntFromSocket(sock, packet_len, deadline, io_err)) {
    return Fail(ErrorText(io_err, "读取响应"));
  }
  if (packet_len < 1 || static_cast<size_t>(packet_len) > kMaxResponseBytes) {
    return Fail("响应长度非法或超过 1MB 上限（length=" + std::to_string(packet_len) + "）");
  }
  std::string body(static_cast<size_t>(packet_len), '\0');
  if (!RecvExact(sock, &body[0], body.size(), deadline, io_err)) {
    return Fail(ErrorText(io_err, "读取响应"));
  }
  guard.Close();

  // ---- 解析包体：packet id(0) + String(JSON) ----
  size_t pos = 0;
  int packet_id = 0;
  if (!ReadVarIntFromString(body, pos, packet_id)) {
    return Fail("响应包缺少 packet id");
  }
  if (packet_id != 0) {
    return Fail("响应 packet id 非 0（" + std::to_string(packet_id) + "）");
  }
  int json_len = 0;
  if (!ReadVarIntFromString(body, pos, json_len)) {
    return Fail("响应缺少 JSON 长度");
  }
  if (json_len < 0 || static_cast<size_t>(json_len) > body.size() - pos) {
    return Fail("响应 JSON 长度越界");
  }
  const std::string json_text = body.substr(pos, static_cast<size_t>(json_len));

  char parse_err[256] = {};
  void* root = xyjson_parse(json_text.c_str(), parse_err, sizeof(parse_err));
  if (root == nullptr) {
    return Fail(std::string("响应 JSON 解析失败：") + parse_err);
  }
  if (xyjson_type(root) != 5) {
    xyjson_free(root);
    return Fail("响应 JSON 根节点不是对象");
  }

  result.version = JString(xyjson_find(root, "version"), "name");
  void* players = xyjson_find(root, "players");
  if (players != nullptr && xyjson_type(players) == 5) {
    int ok = 0;
    long long online = xyjson_get_int(players, "online", &ok);
    if (ok != 0 && online >= 0) result.players_online = static_cast<int>(online);
    long long max_players = xyjson_get_int(players, "max", &ok);
    if (ok != 0 && max_players >= 0) result.players_max = static_cast<int>(max_players);
  }
  AppendDescription(xyjson_find(root, "description"), result.motd, 0);
  xyjson_free(root);

  result.online = true;
  const long long elapsed =
      std::chrono::duration_cast<std::chrono::milliseconds>(Clock::now() - latency_start).count();
  result.latency_ms = elapsed < 0 ? 0 : (elapsed > INT_MAX ? INT_MAX : static_cast<int>(elapsed));
  result.error.clear();
  return result;
}

ServerPingResult PingServer(const std::string& host, int port, int timeout_ms) {
  try {
    return PingServerImpl(host, port, timeout_ms);
  } catch (const std::exception& ex) {
    ServerPingResult r;
    r.online = false;
    r.error = std::string("Ping 异常：") + ex.what();
    return r;
  } catch (...) {
    ServerPingResult r;
    r.online = false;
    r.error = "Ping 异常：未知错误";
    return r;
  }
}

}  // namespace xyl
