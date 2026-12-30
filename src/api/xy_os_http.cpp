// XYL · API.OS.dll —— 网络：WinINet HTTP 请求（RPC 用；https + 遵循系统代理）
//
// 为什么不用 WinHTTP：本机 Windows 7 SP1 的 winhttp.dll(6.1.7600) 不支持 TLS 1.2，
// 访问 https 会 12175 SECURE_FAILURE；WinINet 走系统 SChannel（Win7 可完成 TLS 1.2），
// 且 InternetOpen(INTERNET_OPEN_TYPE_PRECONFIG) 默认遵循系统/IE 代理与直连配置。
//
// 与 xy_os_net.cpp 分开维护（下载 vs RPC 请求）；两者都只包含 wininet.h，不要混入
// winhttp.h（两者有重复定义）。
// 回环地址（127.0.0.1/localhost/::1）强制直连（INTERNET_OPEN_TYPE_DIRECT），避免用户设置了
// 系统代理时把本机 RPC 绕到代理上；非回环地址走 PRECONFIG 遵循系统代理。
#define XY_MODULE_OS
#define XYL_SHARED_BUILD

#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <cwchar>
#include <string>
#include <vector>

#include <windows.h>
#include <wininet.h>

#include "xy_os.h"

namespace {

const int kDefaultTimeoutMs = 15000;
const int kConnectTimeoutCapMs = 30000;
const size_t kMaxResponseBytes = 32u * 1024u * 1024u;

void WriteErr(char* err, size_t cap, const char* text) {
  if (err == nullptr || cap == 0) {
    return;
  }
  if (text == nullptr) {
    err[0] = '\0';
    return;
  }
  std::snprintf(err, cap, "%s", text);
}

std::string LastErrorText(DWORD code) {
  wchar_t* buffer = nullptr;
  const DWORD n = FormatMessageW(
      FORMAT_MESSAGE_ALLOCATE_BUFFER | FORMAT_MESSAGE_FROM_SYSTEM |
          FORMAT_MESSAGE_IGNORE_INSERTS,
      nullptr, code, 0, reinterpret_cast<LPWSTR>(&buffer), 0, nullptr);
  std::string out;
  if (n > 0 && buffer != nullptr) {
    const int need = WideCharToMultiByte(CP_UTF8, 0, buffer, static_cast<int>(n),
                                        nullptr, 0, nullptr, nullptr);
    if (need > 0) {
      out.resize(static_cast<size_t>(need));
      WideCharToMultiByte(CP_UTF8, 0, buffer, static_cast<int>(n), &out[0], need,
                          nullptr, nullptr);
    }
    LocalFree(buffer);
  }
  while (!out.empty() && (out.back() == '\n' || out.back() == '\r' ||
                          out.back() == ' ')) {
    out.pop_back();
  }
  if (out.empty()) {
    out = "error " + std::to_string(static_cast<long>(code));
  }
  return out;
}

std::wstring Utf8ToWide(const char* s) {
  if (s == nullptr) {
    return std::wstring();
  }
  const int need = MultiByteToWideChar(CP_UTF8, 0, s, -1, nullptr, 0);
  if (need <= 0) {
    return std::wstring();
  }
  std::wstring out(static_cast<size_t>(need - 1), L'\0');
  MultiByteToWideChar(CP_UTF8, 0, s, -1, &out[0], need);
  return out;
}

struct WinInetHandle {
  HINTERNET h = nullptr;
  ~WinInetHandle() {
    if (h != nullptr) {
      InternetCloseHandle(h);
    }
  }
  WinInetHandle() = default;
  WinInetHandle(const WinInetHandle&) = delete;
  WinInetHandle& operator=(const WinInetHandle&) = delete;
};

// 是否回环主机（回环强制直连，避免系统代理把本机 RPC 绕走）。
bool IsLoopbackHost(const std::wstring& host) {
  if (host.empty()) {
    return false;
  }
  wchar_t lowered[512] = {};
  const int n = static_cast<int>(host.size());
  if (n <= 0 || n >= static_cast<int>(_countof(lowered))) {
    return false;
  }
  for (int i = 0; i < n; ++i) {
    wchar_t c = host[static_cast<size_t>(i)];
    if (c >= L'A' && c <= L'Z') {
      c = static_cast<wchar_t>(c - L'A' + L'a');
    }
    lowered[i] = c;
  }
  if (wcscmp(lowered, L"localhost") == 0 || wcscmp(lowered, L"::1") == 0 ||
      wcscmp(lowered, L"[::1]") == 0) {
    return true;
  }
  // 127.0.0.0/8
  if (wcsncmp(lowered, L"127.", 4) == 0) {
    return true;
  }
  return false;
}

// 给请求句柄设三档超时（建连收口 30s；总时限由调用侧在读取循环里兜底）。
void ApplyInetTimeouts(HINTERNET request, int timeout_ms) {
  int connect_ms = 0;
  int send_ms = 0;
  int recv_ms = 0;
  if (timeout_ms <= 0) {
    connect_ms = kDefaultTimeoutMs;
    send_ms = kDefaultTimeoutMs;
    recv_ms = kDefaultTimeoutMs;
  } else {
    connect_ms =
        timeout_ms < kConnectTimeoutCapMs ? timeout_ms : kConnectTimeoutCapMs;
    send_ms = timeout_ms;
    recv_ms = timeout_ms;
  }
  const struct {
    DWORD option;
    int value;
  } items[] = {
      {INTERNET_OPTION_CONNECT_TIMEOUT, connect_ms},
      {INTERNET_OPTION_SEND_TIMEOUT, send_ms},
      {INTERNET_OPTION_RECEIVE_TIMEOUT, recv_ms},
  };
  for (size_t i = 0; i < sizeof(items) / sizeof(items[0]); ++i) {
    DWORD value = static_cast<DWORD>(items[i].value);
    InternetSetOptionW(request, items[i].option, &value, sizeof(value));
  }
}

// 证书/TLS 错误的可读提示（码值取自 wininet.h / WinINet 文档；不依赖新 SDK 才有的宏）。
const char* CertErrorHint(DWORD code) {
  switch (code) {
    case 12045:  // ERROR_INTERNET_INVALID_CA
      return "服务器证书的颁发机构不受信任（自签证书需安装到“受信任的根证书颁发机构”，或给服务端换受信任证书）";
    case 12038:  // ERROR_INTERNET_SEC_CERT_CN_INVALID
      return "服务器证书与访问的主机名不匹配";
    case 12037:  // ERROR_INTERNET_SEC_CERT_DATE_INVALID
      return "服务器证书已过期或尚未生效";
    case 12055:  // ERROR_INTERNET_SEC_CERT_ERRORS
      return "服务器证书校验失败";
    case 12056:  // ERROR_INTERNET_SEC_CERT_NO_REV
    case 12057:  // ERROR_INTERNET_SEC_CERT_REV_FAILED
      return "无法确认服务器证书的吊销状态";
    case 12062:  // ERROR_INTERNET_SEC_CERT_WEAK_SIGNATURE
      return "服务器证书使用了弱签名算法";
    case 12170:  // ERROR_INTERNET_SEC_CERT_REVOKED
      return "服务器证书已被吊销";
    case 12175:  // ERROR_INTERNET_SECURE_FAILURE
      return "TLS 握手失败（服务端协议/密码套件与本机不兼容，或证书不受信任）";
    default:
      return nullptr;
  }
}

// 把 WinINet 错误码转成可读文案：证书类给出明确原因与处理建议。
std::string DescribeInetError(DWORD code) {
  const char* hint = CertErrorHint(code);
  if (hint != nullptr) {
    return std::string("TLS/证书错误: ") + hint + "（WinINet " +
           std::to_string(static_cast<long>(code)) + ": " + LastErrorText(code) +
           "）";
  }
  if (code == ERROR_INTERNET_TIMEOUT) {
    return "请求超时（WinINet " + std::to_string(static_cast<long>(code)) +
           "：" + LastErrorText(code) + "）";
  }
  if (code == ERROR_INTERNET_NAME_NOT_RESOLVED) {
    return "无法解析服务器主机名（WinINet " +
           std::to_string(static_cast<long>(code)) + "：" + LastErrorText(code) +
           "）";
  }
  if (code == ERROR_INTERNET_CANNOT_CONNECT ||
      code == ERROR_INTERNET_CONNECTION_ABORTED) {
    return "无法连接服务器（WinINet " +
           std::to_string(static_cast<long>(code)) + "：" + LastErrorText(code) +
           "）";
  }
  if (code == ERROR_INTERNET_PROXY_SERVER_UNREACHABLE ||
      code == ERROR_INTERNET_BAD_AUTO_PROXY_SCRIPT) {
    return "系统代理不可达或自动代理配置无效（WinINet " +
           std::to_string(static_cast<long>(code)) + "：" + LastErrorText(code) +
           "）";
  }
  return "request failed: " + LastErrorText(code);
}

bool TotalTimeoutExpired(ULONGLONG start_tick, int timeout_ms) {
  const ULONGLONG budget = static_cast<ULONGLONG>(
      timeout_ms > 0 ? timeout_ms : kDefaultTimeoutMs);
  return GetTickCount64() - start_tick > budget;
}

std::string TimeoutMessage(ULONGLONG start_tick) {
  const unsigned long long elapsed =
      static_cast<unsigned long long>(GetTickCount64() - start_tick);
  return "request timeout after " + std::to_string(elapsed) + "ms";
}

}  // namespace

extern "C" {

bool xyos_http_request(const char* url, const char* method, const char* body,
                       const char* extra_headers, int timeout_ms,
                       int* out_status, char** out_body, size_t* out_body_len,
                       char* err, size_t err_cap) {
  if (url == nullptr || out_status == nullptr || out_body == nullptr ||
      out_body_len == nullptr) {
    WriteErr(err, err_cap, "invalid argument");
    return false;
  }
  *out_status = 0;
  *out_body = nullptr;
  *out_body_len = 0;

  const std::wstring wurl = Utf8ToWide(url);
  if (wurl.empty()) {
    WriteErr(err, err_cap, "invalid url");
    return false;
  }
  const ULONGLONG start_tick = GetTickCount64();

  // 解析 URL（WinINet 的 URL_COMPONENTS 与 WinHTTP 同名但布局不同，不能混用）。
  wchar_t host_buf[512] = {};
  wchar_t path_buf[4096] = {};
  wchar_t extra_buf[4096] = {};
  URL_COMPONENTS uc = {};
  uc.dwStructSize = sizeof(uc);
  uc.dwHostNameLength = static_cast<DWORD>(_countof(host_buf));
  uc.lpszHostName = host_buf;
  uc.dwUrlPathLength = static_cast<DWORD>(_countof(path_buf));
  uc.lpszUrlPath = path_buf;
  uc.dwExtraInfoLength = static_cast<DWORD>(_countof(extra_buf));
  uc.lpszExtraInfo = extra_buf;

  if (!InternetCrackUrlW(wurl.c_str(), static_cast<DWORD>(wurl.size()), 0, &uc)) {
    const std::string msg =
        "InternetCrackUrl failed: " + LastErrorText(GetLastError()) + "（" + url +
        "）";
    WriteErr(err, err_cap, msg.c_str());
    return false;
  }
  if (uc.nScheme != INTERNET_SCHEME_HTTP && uc.nScheme != INTERNET_SCHEME_HTTPS) {
    WriteErr(err, err_cap, "unsupported url scheme (only http/https)");
    return false;
  }

  std::wstring whost(host_buf, uc.dwHostNameLength);
  std::wstring target(path_buf, uc.dwUrlPathLength);
  if (uc.dwExtraInfoLength > 0) {
    target.append(extra_buf, uc.dwExtraInfoLength);
  }
  if (target.empty()) {
    target = L"/";
  }
  if (whost.empty()) {
    WriteErr(err, err_cap, "invalid url: empty host");
    return false;
  }

  const bool is_https = (uc.nScheme == INTERNET_SCHEME_HTTPS);
  const bool loopback = IsLoopbackHost(whost);

  WinInetHandle session;
  session.h = InternetOpenW(
      L"XYL/0.1",
      loopback ? INTERNET_OPEN_TYPE_DIRECT : INTERNET_OPEN_TYPE_PRECONFIG,
      nullptr, nullptr, 0);
  if (session.h == nullptr) {
    const std::string msg =
        "InternetOpen failed: " + LastErrorText(GetLastError());
    WriteErr(err, err_cap, msg.c_str());
    return false;
  }

  WinInetHandle connect;
  connect.h = InternetConnectW(session.h, whost.c_str(), uc.nPort, nullptr,
                               nullptr, INTERNET_SERVICE_HTTP, 0, 0);
  if (connect.h == nullptr) {
    const std::string msg =
        "InternetConnect failed: " + LastErrorText(GetLastError());
    WriteErr(err, err_cap, msg.c_str());
    return false;
  }

  const std::wstring wmethod =
      Utf8ToWide(method != nullptr && method[0] != '\0' ? method : "GET");
  const DWORD flags = INTERNET_FLAG_RELOAD | INTERNET_FLAG_NO_CACHE_WRITE |
                      INTERNET_FLAG_NO_UI | INTERNET_FLAG_NO_AUTH |
                      INTERNET_FLAG_NO_COOKIES |
                      INTERNET_FLAG_NO_AUTO_REDIRECT |
                      (is_https ? INTERNET_FLAG_SECURE : 0);
  WinInetHandle request;
  request.h = HttpOpenRequestW(connect.h,
                               wmethod.empty() ? L"GET" : wmethod.c_str(),
                               target.c_str(), nullptr, nullptr, nullptr, flags,
                               0);
  if (request.h == nullptr) {
    const std::string msg =
        "HttpOpenRequest failed: " + LastErrorText(GetLastError());
    WriteErr(err, err_cap, msg.c_str());
    return false;
  }
  ApplyInetTimeouts(request.h, timeout_ms);

  std::wstring wheaders;
  if (extra_headers != nullptr && extra_headers[0] != '\0') {
    wheaders = Utf8ToWide(extra_headers);
    // WinINet 要求头部以 CRLF 分隔；调用方通常已带末尾 CRLF，这里兜底补一个。
    if (!wheaders.empty() && wheaders.back() != L'\n') {
      wheaders += L"\r\n";
    }
  }

  const DWORD body_len =
      body != nullptr ? static_cast<DWORD>(strlen(body)) : 0;
  const BOOL sent = HttpSendRequestW(
      request.h,
      wheaders.empty() ? nullptr : wheaders.c_str(),
      wheaders.empty() ? 0 : static_cast<DWORD>(wheaders.size()),
      body != nullptr ? static_cast<LPVOID>(const_cast<char*>(body)) : nullptr,
      body_len);
  if (!sent) {
    const DWORD code = GetLastError();
    // 服务端对 401 不带 WWW-Authenticate 时，WinINet 可能把响应报成
    // ERROR_INTERNET_LOGIN_FAILURE；若此刻能取到状态码，说明响应其实已到达，
    // 继续走正常的状态/正文读取（RPC 需要拿到 401 的 JSON 正文）。
    DWORD probe = 0;
    DWORD probe_size = sizeof(probe);
    const bool state_available =
        HttpQueryInfoW(request.h, HTTP_QUERY_STATUS_CODE | HTTP_QUERY_FLAG_NUMBER,
                       &probe, &probe_size, nullptr) &&
        probe >= 100 && probe <= 599;
    if (code != ERROR_INTERNET_LOGIN_FAILURE || !state_available) {
      const std::string msg = DescribeInetError(code);
      WriteErr(err, err_cap, msg.c_str());
      return false;
    }
  }

  DWORD status = 0;
  DWORD status_size = sizeof(status);
  if (!HttpQueryInfoW(request.h,
                      HTTP_QUERY_STATUS_CODE | HTTP_QUERY_FLAG_NUMBER, &status,
                      &status_size, nullptr)) {
    const std::string msg =
        "HttpQueryInfo(status) failed: " + LastErrorText(GetLastError());
    WriteErr(err, err_cap, msg.c_str());
    return false;
  }
  *out_status = static_cast<int>(status);

  std::string body_out;
  std::vector<char> buffer(16384);
  for (;;) {
    // 三档超时挡不住慢速续传；按总时限硬中止。
    if (TotalTimeoutExpired(start_tick, timeout_ms)) {
      const std::string msg = TimeoutMessage(start_tick);
      WriteErr(err, err_cap, msg.c_str());
      return false;
    }
    DWORD read = 0;
    if (!InternetReadFile(request.h, buffer.data(),
                          static_cast<DWORD>(buffer.size()), &read)) {
      const DWORD code = GetLastError();
      const std::string msg =
          "read failed: " + DescribeInetError(code);
      WriteErr(err, err_cap, msg.c_str());
      return false;
    }
    if (read == 0) {
      break;
    }
    body_out.append(buffer.data(), read);
    if (body_out.size() > kMaxResponseBytes) {
      WriteErr(err, err_cap, "response exceeds 32MB limit");
      return false;
    }
  }

  char* out = static_cast<char*>(std::malloc(body_out.size() + 1));
  if (out == nullptr) {
    WriteErr(err, err_cap, "out of memory");
    return false;
  }
  if (!body_out.empty()) {
    memcpy(out, body_out.data(), body_out.size());
  }
  out[body_out.size()] = '\0';
  *out_body = out;
  *out_body_len = body_out.size();
  return true;
}

}  // extern "C"
