// XYL 客户端 · 网络下载（转发层，实现已迁至 API.OS.dll 的 WinINet 部分）
#pragma once

#include <cstdint>
#include <string>

#include "../api/xy_os_client.h"

namespace xyl {

struct DownloadResult {
  bool ok = false;
  int64_t bytes = 0;
  std::string error;
};

using DownloadProgress = void (*)(int64_t received, int64_t total);

inline DownloadResult DownloadToFile(const std::string& url,
                                     const std::string& dest_path,
                                     int timeout_ms,
                                     DownloadProgress progress) {
  (void)progress;  // 进度回调暂未接到 DLL 侧，保留签名以免上层改动
  const XY::OS::DownloadResult r =
      XY::OS::DownloadToFile(url, dest_path, timeout_ms);
  DownloadResult out;
  out.ok = r.ok;
  out.bytes = static_cast<int64_t>(r.bytes);
  out.error = r.error;
  return out;
}

inline bool FetchToString(const std::string& url, int timeout_ms,
                          std::string& out, std::string& error) {
  return XY::OS::FetchToString(url, timeout_ms, out, error);
}

}  // namespace xyl
