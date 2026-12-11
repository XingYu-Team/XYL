// XYL · API.OS.dll —— 服务端地址配置
//
// 取值优先级：环境变量 XYL_SERVER > XYLData/Config/server.txt > 内置默认
// 之所以放在 API.OS 而不是 XY.Core：这里需要 GetEnvironmentVariableW 与文件
// 读写，都属于 OS 层；XY.Core 保持"与平台无关"的定位。
#define XY_MODULE_OS
#define XYL_SHARED_BUILD

#include <cstring>
#include <string>
#include <vector>

#include <windows.h>

#include "xy_os.h"

namespace {

const char kDefaultBase[] = "http://127.0.0.1:7010";
const char kConfigFile[] = "server.txt";

std::string ToUtf8(const wchar_t* w, int chars) {
  if (w == nullptr || chars <= 0) {
    return std::string();
  }
  const int need = WideCharToMultiByte(CP_UTF8, 0, w, chars, nullptr, 0, nullptr,
                                      nullptr);
  if (need <= 0) {
    return std::string();
  }
  std::string out(static_cast<size_t>(need), '\0');
  WideCharToMultiByte(CP_UTF8, 0, w, chars, &out[0], need, nullptr, nullptr);
  return out;
}

std::string ConfigDirUtf8() {
  char buf[4096] = {};
  size_t len = 0;
  if (!xyos_config_dir(buf, sizeof(buf), &len)) {
    return std::string();
  }
  return std::string(buf, len);
}

std::string ConfigPath() {
  const std::string dir = ConfigDirUtf8();
  if (dir.empty()) {
    return std::string();
  }
  char buf[4096] = {};
  size_t len = 0;
  if (!xyos_join(dir.c_str(), kConfigFile, buf, sizeof(buf), &len)) {
    return std::string();
  }
  return std::string(buf, len);
}

// 去掉首尾空白与行尾 CR
std::string Trim(std::string s) {
  size_t begin = 0;
  while (begin < s.size() && (s[begin] == ' ' || s[begin] == '\t' ||
                              s[begin] == '\r' || s[begin] == '\n')) {
    ++begin;
  }
  size_t end = s.size();
  while (end > begin && (s[end - 1] == ' ' || s[end - 1] == '\t' ||
                         s[end - 1] == '\r' || s[end - 1] == '\n')) {
    --end;
  }
  return s.substr(begin, end - begin);
}

bool CopyOut(const std::string& s, char* buf, size_t cap, size_t* out_len) {
  if (buf == nullptr || cap == 0) {
    return false;
  }
  if (s.size() + 1 > cap) {
    return false;
  }
  if (!s.empty()) {
    memcpy(buf, s.data(), s.size());
  }
  buf[s.size()] = '\0';
  if (out_len != nullptr) {
    *out_len = s.size();
  }
  return true;
}

}  // namespace

extern "C" {

bool xyos_server_base(char* buf, size_t cap, size_t* out_len) {
  // 1) 环境变量（便于调试与临时切换，不改文件）
  wchar_t env[512] = {};
  const DWORD n = GetEnvironmentVariableW(L"XYL_SERVER", env,
                                          static_cast<DWORD>(_countof(env)));
  if (n > 0 && static_cast<size_t>(n) < _countof(env)) {
    const std::string from_env = Trim(ToUtf8(env, static_cast<int>(n)));
    if (!from_env.empty()) {
      return CopyOut(from_env, buf, cap, out_len);
    }
  }

  // 2) 配置文件
  const std::string path = ConfigPath();
  if (!path.empty()) {
    unsigned char* data = nullptr;
    size_t len = 0;
    if (xyos_read_file(path.c_str(), &data, &len)) {
      const std::string text = Trim(
          std::string(reinterpret_cast<char*>(data), len));
      xyos_free(data);
      if (!text.empty()) {
        return CopyOut(text, buf, cap, out_len);
      }
    }
  }

  // 3) 默认
  return CopyOut(std::string(kDefaultBase), buf, cap, out_len);
}

bool xyos_set_server_base(const char* base) {
  const std::string path = ConfigPath();
  if (path.empty()) {
    return false;
  }
  std::string text = Trim(base != nullptr ? base : "");
  if (text.empty()) {
    return false;
  }
  // 只允许 http/https，避免写进乱七八糟的内容
  if (text.rfind("http://", 0) != 0 && text.rfind("https://", 0) != 0) {
    return false;
  }
  // 去掉末尾多余的 '/'
  while (text.size() > 1 && text.back() == '/') {
    text.pop_back();
  }
  text += "\r\n";
  return xyos_write_file(path.c_str(), text.data(), text.size());
}

}  // extern "C"
