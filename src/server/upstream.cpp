// upstream.cpp —— WinHTTP 实现的上游拉取
// 职责：见 upstream.h。不使用任何第三方网络库，全部走 winhttp.dll。
#include "upstream.h"

#include <windows.h>
#include <winhttp.h>

#include <atomic>

#include "common.h"

namespace xyl {
namespace {

std::string Win32ErrText(const char* what) {
  DWORD code = ::GetLastError();
  char buf[256];
  buf[0] = '\0';
  ::FormatMessageA(FORMAT_MESSAGE_FROM_SYSTEM | FORMAT_MESSAGE_IGNORE_INSERTS, nullptr, code, 0, buf,
                   (DWORD)sizeof(buf), nullptr);
  std::string msg = what;
  msg += " (win32=" + std::to_string((int)code) + ")";
  std::string detail = TrimAscii(buf);
  if (!detail.empty()) msg += ": " + detail;
  return msg;
}

// 单次请求（不重试、不回退）
UpstreamResult FetchOnce(const std::string& url, int timeoutMs, size_t maxBytes) {
  UpstreamResult r;

  std::wstring wurl = Utf8ToWide(url);
  if (wurl.empty()) {
    r.error = "URL 为空或无法转换为宽字符";
    return r;
  }

  URL_COMPONENTS uc;
  ::ZeroMemory(&uc, sizeof(uc));
  uc.dwStructSize = sizeof(uc);
  uc.dwSchemeLength = (DWORD)-1;
  uc.dwHostNameLength = (DWORD)-1;
  uc.dwUrlPathLength = (DWORD)-1;
  uc.dwExtraInfoLength = (DWORD)-1;
  if (!::WinHttpCrackUrl(wurl.c_str(), (DWORD)wurl.size(), 0, &uc)) {
    r.error = "WinHttpCrackUrl 失败 " + Win32ErrText("crack");
    return r;
  }
  const bool isHttps = (uc.nScheme == INTERNET_SCHEME_HTTPS);
  if (!isHttps && uc.nScheme != INTERNET_SCHEME_HTTP) {
    r.error = "仅支持 http/https 上游";
    return r;
  }
  std::wstring host(uc.lpszHostName, uc.dwHostNameLength);
  std::wstring path;
  if (uc.dwUrlPathLength > 0) path.assign(uc.lpszUrlPath, uc.dwUrlPathLength);
  if (path.empty()) path = L"/";
  if (uc.dwExtraInfoLength > 0) path.append(uc.lpszExtraInfo, uc.dwExtraInfoLength);
  const INTERNET_PORT port = uc.nPort;

  HINTERNET session = ::WinHttpOpen(L"XYL-Server/0.1", WINHTTP_ACCESS_TYPE_NO_PROXY,
                                    WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
  if (session == nullptr) {
    r.error = "WinHttpOpen 失败 " + Win32ErrText("open");
    return r;
  }
  ::WinHttpSetTimeouts(session, timeoutMs, timeoutMs, timeoutMs, timeoutMs);

  HINTERNET connect = ::WinHttpConnect(session, host.c_str(), port, 0);
  if (connect == nullptr) {
    r.error = "WinHttpConnect 失败 " + Win32ErrText("connect");
    ::WinHttpCloseHandle(session);
    return r;
  }

  HINTERNET request =
      ::WinHttpOpenRequest(connect, L"GET", path.c_str(), nullptr, WINHTTP_NO_REFERER,
                           WINHTTP_DEFAULT_ACCEPT_TYPES, isHttps ? WINHTTP_FLAG_SECURE : 0);
  if (request == nullptr) {
    r.error = "WinHttpOpenRequest 失败 " + Win32ErrText("request");
    ::WinHttpCloseHandle(connect);
    ::WinHttpCloseHandle(session);
    return r;
  }

  do {
    if (isHttps) {
      // Windows 8.1+ 支持在 request 句柄上声明 TLS 协议；Windows 7 会返回 12018，
      // 此时忽略即可（后续会走明文回退）。
      DWORD protocols = WINHTTP_FLAG_SECURE_PROTOCOL_TLS1_2 |
                        WINHTTP_FLAG_SECURE_PROTOCOL_TLS1_1 | WINHTTP_FLAG_SECURE_PROTOCOL_TLS1;
      ::WinHttpSetOption(request, WINHTTP_OPTION_SECURE_PROTOCOLS, &protocols, sizeof(protocols));
    }
    if (!::WinHttpSendRequest(request, WINHTTP_NO_ADDITIONAL_HEADERS, 0, WINHTTP_NO_REQUEST_DATA, 0,
                              0, 0)) {
      r.error = "WinHttpSendRequest 失败 " + Win32ErrText("send");
      break;
    }
    if (!::WinHttpReceiveResponse(request, nullptr)) {
      r.error = "WinHttpReceiveResponse 失败 " + Win32ErrText("recv");
      break;
    }
    DWORD statusCode = 0;
    DWORD size = sizeof(statusCode);
    if (!::WinHttpQueryHeaders(request, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                               WINHTTP_HEADER_NAME_BY_INDEX, &statusCode, &size,
                               WINHTTP_NO_HEADER_INDEX)) {
      r.error = "读取状态码失败 " + Win32ErrText("query-status");
      break;
    }
    r.httpStatus = (int)statusCode;
    if (statusCode != 200) {
      r.error = "上游返回 HTTP " + std::to_string((int)statusCode);
      break;
    }
    std::string body;
    for (;;) {
      DWORD avail = 0;
      if (!::WinHttpQueryDataAvailable(request, &avail)) {
        r.error = "WinHttpQueryDataAvailable 失败 " + Win32ErrText("avail");
        break;
      }
      if (avail == 0) break;
      size_t want = (size_t)avail;
      if (body.size() + want > maxBytes) {
        r.error = "上游响应超过上限 " + std::to_string((unsigned long long)maxBytes) + " 字节";
        break;
      }
      std::string chunk;
      chunk.resize(want);
      DWORD read = 0;
      if (!::WinHttpReadData(request, &chunk[0], (DWORD)want, &read)) {
        r.error = "WinHttpReadData 失败 " + Win32ErrText("read");
        break;
      }
      if (read == 0) break;
      body.append(chunk.data(), (size_t)read);
    }
    if (!r.error.empty()) break;
    r.body = std::move(body);
    r.ok = true;
  } while (false);

  ::WinHttpCloseHandle(request);
  ::WinHttpCloseHandle(connect);
  ::WinHttpCloseHandle(session);
  return r;
}

}  // namespace

UpstreamResult HttpGetUrl(const std::string& url, int timeoutMs, size_t maxBytes,
                          bool allowPlainFallback) {
  UpstreamResult r = FetchOnce(url, timeoutMs, maxBytes);
  if (r.ok) return r;

  // 仅当失败原因是 TLS 不可用（12175 SECURE_FAILURE）时才考虑明文回退，
  // 避免超时/连不上时把等待时间翻倍。
  const bool secureFailure = (r.httpStatus == 0 && r.error.find("12175") != std::string::npos);
  if (!allowPlainFallback || !secureFailure || url.compare(0, 8, "https://") != 0) return r;

  static std::atomic<bool> warned{false};
  if (!warned.exchange(true)) {
    LogWarn("本机 WinHTTP 不支持 TLS 1.2（12175），上游改为 http 明文回退；"
            "上游为公开只读元数据，不涉及凭据。首个回退地址: " + url);
  }
  UpstreamResult plain = FetchOnce("http://" + url.substr(8), timeoutMs, maxBytes);
  if (plain.ok) {
    plain.usedPlainFallback = true;
    return plain;
  }
  r.error += "；http 明文回退也失败: " + plain.error;
  return r;
}

}  // namespace xyl
