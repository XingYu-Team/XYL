// XYL · API.OS.dll —— 网络：WinHTTP（本机明文 http 服务端）
//
// 与 xy_os_net.cpp 分开的原因：winhttp.h 与 wininet.h 有重复定义
// （URL_COMPONENTS、INTERNET_SCHEME_* 等），不能放在同一编译单元。
#define XY_MODULE_OS
#define XYL_SHARED_BUILD

#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>
#include <vector>

#include <windows.h>
#include <winhttp.h>

#include "xy_os.h"

namespace {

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

  wchar_t host_buf[512] = {};
  wchar_t path_buf[2048] = {};
  wchar_t extra_buf[1024] = {};
  URL_COMPONENTS uc = {};
  uc.dwStructSize = sizeof(uc);
  uc.dwHostNameLength = static_cast<DWORD>(_countof(host_buf));
  uc.lpszHostName = host_buf;
  uc.dwUrlPathLength = static_cast<DWORD>(_countof(path_buf));
  uc.lpszUrlPath = path_buf;
  uc.dwExtraInfoLength = static_cast<DWORD>(_countof(extra_buf));
  uc.lpszExtraInfo = extra_buf;

  if (!WinHttpCrackUrl(wurl.c_str(), static_cast<DWORD>(wurl.size()), 0, &uc)) {
    WriteErr(err, err_cap, "WinHttpCrackUrl failed");
    return false;
  }

  std::wstring target(path_buf, uc.dwUrlPathLength);
  if (uc.dwExtraInfoLength > 0) {
    target.append(extra_buf, uc.dwExtraInfoLength);
  }
  if (target.empty()) {
    target = L"/";
  }

  std::wstring whost(host_buf, uc.dwHostNameLength);
  const DWORD flags =
      (uc.nScheme == INTERNET_SCHEME_HTTPS) ? WINHTTP_FLAG_SECURE : 0;

  HINTERNET session =
      WinHttpOpen(L"XYL/0.1", WINHTTP_ACCESS_TYPE_NO_PROXY,
                  WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
  if (session == nullptr) {
    WriteErr(err, err_cap, "WinHttpOpen failed");
    return false;
  }
  WinHttpSetTimeouts(session, timeout_ms, timeout_ms, timeout_ms, timeout_ms);

  HINTERNET connect = WinHttpConnect(session, whost.c_str(), uc.nPort, 0);
  if (connect == nullptr) {
    WinHttpCloseHandle(session);
    WriteErr(err, err_cap, "WinHttpConnect failed");
    return false;
  }

  const std::wstring wmethod = Utf8ToWide(method != nullptr ? method : "GET");
  HINTERNET request =
      WinHttpOpenRequest(connect, wmethod.empty() ? L"GET" : wmethod.c_str(),
                         target.c_str(), nullptr, WINHTTP_NO_REFERER,
                         WINHTTP_DEFAULT_ACCEPT_TYPES, flags);
  if (request == nullptr) {
    WinHttpCloseHandle(connect);
    WinHttpCloseHandle(session);
    WriteErr(err, err_cap, "WinHttpOpenRequest failed");
    return false;
  }

  std::wstring header_block;
  if (extra_headers != nullptr) {
    header_block = Utf8ToWide(extra_headers);
  }

  const DWORD body_len =
      body != nullptr ? static_cast<DWORD>(strlen(body)) : 0;
  BOOL ok = WinHttpSendRequest(
      request,
      header_block.empty() ? WINHTTP_NO_ADDITIONAL_HEADERS
                           : header_block.c_str(),
      header_block.empty() ? 0 : static_cast<DWORD>(header_block.size()),
      body != nullptr ? const_cast<char*>(body) : nullptr, body_len, body_len,
      0);
  if (ok) {
    ok = WinHttpReceiveResponse(request, nullptr);
  }
  if (!ok) {
    const std::string msg = "request failed: " + LastErrorText(GetLastError());
    WriteErr(err, err_cap, msg.c_str());
    WinHttpCloseHandle(request);
    WinHttpCloseHandle(connect);
    WinHttpCloseHandle(session);
    return false;
  }

  DWORD status = 0;
  DWORD status_size = sizeof(status);
  if (WinHttpQueryHeaders(request,
                          WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                          WINHTTP_HEADER_NAME_BY_INDEX, &status, &status_size,
                          WINHTTP_NO_HEADER_INDEX)) {
    *out_status = static_cast<int>(status);
  }

  std::string body_out;
  std::vector<char> buffer(16384);
  for (;;) {
    DWORD read = 0;
    if (!WinHttpReadData(request, buffer.data(),
                         static_cast<DWORD>(buffer.size()), &read)) {
      const std::string msg = "read failed: " + LastErrorText(GetLastError());
      WriteErr(err, err_cap, msg.c_str());
      WinHttpCloseHandle(request);
      WinHttpCloseHandle(connect);
      WinHttpCloseHandle(session);
      return false;
    }
    if (read == 0) {
      break;
    }
    body_out.append(buffer.data(), read);
    if (body_out.size() > (32u * 1024u * 1024u)) {
      WriteErr(err, err_cap, "response exceeds 32MB limit");
      WinHttpCloseHandle(request);
      WinHttpCloseHandle(connect);
      WinHttpCloseHandle(session);
      return false;
    }
  }

  WinHttpCloseHandle(request);
  WinHttpCloseHandle(connect);
  WinHttpCloseHandle(session);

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
