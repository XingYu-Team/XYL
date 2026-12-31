// XYL · API.OS.dll 的客户端侧薄包装（header-only）
//
// 把 C 导出接口包装成 std::string / std::vector，**在调用方堆上分配**，
// 因此由调用方析构是安全的。业务代码请只依赖本头文件，不要直接调 xyos_*。
#pragma once

#include <string>
#include <utility>
#include <vector>

#include "../core/xy_string.h"
#include "xy_os.h"

namespace XY::OS {

inline std::string WideToUtf8(const std::wstring& w) {
  if (w.empty()) {
    return std::string();
  }
  std::vector<char> buf((w.size() + 1) * 4, '\0');
  std::size_t len = 0;
  if (!xyos_wide_to_utf8(w.c_str(), buf.data(), buf.size(), &len)) {
    return std::string();
  }
  return std::string(buf.data(), len);
}

inline std::wstring Utf8ToWide(const std::string& s) {
  if (s.empty()) {
    return std::wstring();
  }
  std::vector<wchar_t> buf(s.size() + 1, L'\0');
  std::size_t len = 0;
  if (!xyos_utf8_to_wide(s.c_str(), buf.data(), buf.size(), &len)) {
    return std::wstring();
  }
  return std::wstring(buf.data(), len);
}

inline std::string ExeDir() {
  std::vector<char> buf(4096, '\0');
  std::size_t len = 0;
  if (!xyos_exe_dir(buf.data(), buf.size(), &len)) {
    return std::string();
  }
  return std::string(buf.data(), len);
}

inline std::string ConfigDir() {
  std::vector<char> buf(4096, '\0');
  std::size_t len = 0;
  if (!xyos_config_dir(buf.data(), buf.size(), &len)) {
    return std::string();
  }
  return std::string(buf.data(), len);
}

// Chromium 数据目录：<root>/XYLData/Chromium（旧 ChromiumData 会 best-effort 改名迁移）
inline std::string ChromiumDataDir() {
  std::vector<char> buf(4096, '\0');
  std::size_t len = 0;
  if (!xyos_chromium_data_dir(buf.data(), buf.size(), &len)) {
    return std::string();
  }
  return std::string(buf.data(), len);
}

// 运行库目录：<root>/XYLData/bin（XingYu.*.dll + CEF 运行时）
inline std::string BinDir() {
  std::vector<char> buf(4096, '\0');
  std::size_t len = 0;
  if (!xyos_bin_dir(buf.data(), buf.size(), &len)) {
    return std::string();
  }
  return std::string(buf.data(), len);
}

// 前端静态资源目录：<root>/XYLData/WebUI
inline std::string WebUIDir() {
  std::vector<char> buf(4096, '\0');
  std::size_t len = 0;
  if (!xyos_webui_dir(buf.data(), buf.size(), &len)) {
    return std::string();
  }
  return std::string(buf.data(), len);
}

// 外部工具目录：<root>/XYLData/Tools（authlib-injector.jar 等）
inline std::string ToolsDir() {
  std::vector<char> buf(4096, '\0');
  std::size_t len = 0;
  if (!xyos_tools_dir(buf.data(), buf.size(), &len)) {
    return std::string();
  }
  return std::string(buf.data(), len);
}

inline std::string JoinPath(const std::string& a, const std::string& b) {
  std::vector<char> buf(4096, '\0');
  std::size_t len = 0;
  if (!xyos_join(a.c_str(), b.c_str(), buf.data(), buf.size(), &len)) {
    return std::string();
  }
  return std::string(buf.data(), len);
}

inline bool EnsureDir(const std::string& path) {
  return xyos_ensure_dir(path.c_str());
}

inline std::string MimeForExtension(const std::string& ext) {
  const char* p = xyos_mime_for_ext(ext.c_str());
  return p != nullptr ? std::string(p) : std::string("application/octet-stream");
}

inline bool ReadFileBytes(const std::string& path, std::vector<char>& out) {
  out.clear();
  unsigned char* data = nullptr;
  std::size_t len = 0;
  if (!xyos_read_file(path.c_str(), &data, &len)) {
    return false;
  }
  out.assign(reinterpret_cast<char*>(data),
             reinterpret_cast<char*>(data) + len);
  xyos_free(data);
  return true;
}

inline bool FileExists(const std::string& path) {
  return xyos_file_exists(path.c_str());
}

inline bool WriteFileBytes(const std::string& path, const void* data,
                           std::size_t len) {
  return xyos_write_file(path.c_str(), data, len);
}

inline bool WriteFileText(const std::string& path, const std::string& text) {
  return xyos_write_file(path.c_str(), text.data(), text.size());
}

// 服务端地址：环境变量 > <root>/XYLData/Config/server.txt > 默认
inline std::string ServerBase() {
  std::vector<char> buf(512, '\0');
  std::size_t len = 0;
  if (!xyos_server_base(buf.data(), buf.size(), &len)) {
    return std::string("http://127.0.0.1:7010");
  }
  return std::string(buf.data(), len);
}

inline bool SetServerBase(const std::string& base) {
  return xyos_set_server_base(base.c_str());
}

inline std::string Sha1Hex(const void* data, std::size_t len) {
  char buf[64] = {};
  if (!xyos_sha1_hex(data, len, buf, sizeof(buf))) {
    return std::string();
  }
  return std::string(buf);
}

inline std::string Sha1FileHex(const std::string& path) {
  char buf[64] = {};
  if (!xyos_sha1_file_hex(path.c_str(), buf, sizeof(buf))) {
    return std::string();
  }
  return std::string(buf);
}

inline std::string Sha256Hex(const void* data, std::size_t len) {
  char buf[96] = {};
  if (!xyos_sha256_hex(data, len, buf, sizeof(buf))) {
    return std::string();
  }
  return std::string(buf);
}

inline bool FetchToString(const std::string& url, int timeout_ms,
                          std::string& out, std::string& error) {
  out.clear();
  error.clear();
  char* data = nullptr;
  std::size_t len = 0;
  char err[512] = {};
  if (!xyos_fetch_string(url.c_str(), timeout_ms, &data, &len, err,
                         sizeof(err))) {
    error.assign(err);
    return false;
  }
  out.assign(data, len);
  xyos_free(data);
  return true;
}

struct DownloadResult {
  bool ok = false;
  long long bytes = 0;
  std::string error;
};

inline DownloadResult DownloadToFile(const std::string& url,
                                     const std::string& dest, int timeout_ms) {
  DownloadResult r;
  char err[512] = {};
  r.ok = xyos_download_file(url.c_str(), dest.c_str(), timeout_ms, &r.bytes,
                            err, sizeof(err));
  if (!r.ok) {
    r.error.assign(err);
  }
  return r;
}

struct HttpResult {
  int status = 0;
  std::string body;
  std::string error;
};

inline HttpResult HttpRequest(
    const std::string& url, const std::string& method,
    const std::string& body,
    const std::vector<std::pair<std::string, std::string>>& headers,
    int timeout_ms) {
  HttpResult r;
  std::string header_block;
  for (const auto& kv : headers) {
    header_block += kv.first;
    header_block += ": ";
    header_block += kv.second;
    header_block += "\r\n";
  }
  char* out_body = nullptr;
  std::size_t out_len = 0;
  char err[512] = {};
  const bool ok = xyos_http_request(
      url.c_str(), method.c_str(), body.empty() ? nullptr : body.c_str(),
      header_block.empty() ? nullptr : header_block.c_str(), timeout_ms,
      &r.status, &out_body, &out_len, err, sizeof(err));
  if (!ok) {
    r.error.assign(err);
    return r;
  }
  r.body.assign(out_body, out_len);
  xyos_free(out_body);
  return r;
}

}  // namespace XY::OS
