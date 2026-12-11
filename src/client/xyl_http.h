// XYL 客户端 · 同步 HTTP（转发层，实现已迁至 API.OS.dll 的 WinHTTP 部分）
#pragma once

#include <string>
#include <utility>
#include <vector>

#include "../api/xy_os_client.h"

namespace xyl {

struct HttpResult {
  int status = 0;
  std::string body;
  std::string error;
};

inline HttpResult HttpRequest(
    const std::string& url, const std::string& method, const std::string& body,
    const std::vector<std::pair<std::string, std::string>>& headers,
    int timeout_ms) {
  const XY::OS::HttpResult r =
      XY::OS::HttpRequest(url, method, body, headers, timeout_ms);
  HttpResult out;
  out.status = r.status;
  out.body = r.body;
  out.error = r.error;
  return out;
}

}  // namespace xyl
