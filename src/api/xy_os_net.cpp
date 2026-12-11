// XYL · API.OS.dll —— 网络：WinINet（https 下载）
//
// 注意：wininet.h 与 winhttp.h 存在重复定义（URL_COMPONENTS、INTERNET_SCHEME_*
// 等），**不能放在同一个编译单元**。因此 WinINet 实现在本文件，
// WinHTTP 实现见 xy_os_http.cpp。
//
// 为什么用 WinINet 下载：本机 Windows 7 SP1 的 winhttp.dll(6.1.7600) 不支持
// TLS 1.2，访问任何 https 都会 12175 SECURE_FAILURE；WinINet 走系统 SChannel，
// 可以正常 https。
#define XY_MODULE_OS
#define XYL_SHARED_BUILD

#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>
#include <vector>

#include <windows.h>
#include <wininet.h>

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

struct WinInetHandle {
  HINTERNET h = nullptr;
  ~WinInetHandle() {
    if (h != nullptr) {
      InternetCloseHandle(h);
    }
  }
};

HINTERNET InetOpenUrl(HINTERNET session, const std::string& url) {
  const std::wstring wurl = Utf8ToWide(url.c_str());
  if (wurl.empty()) {
    return nullptr;
  }
  const DWORD flags =
      INTERNET_FLAG_RELOAD | INTERNET_FLAG_NO_CACHE_WRITE | INTERNET_FLAG_NO_UI;
  return InternetOpenUrlW(session, wurl.c_str(), nullptr, 0, flags, 0);
}

}  // namespace

extern "C" {

bool xyos_fetch_string(const char* url, int timeout_ms, char** out_str,
                       size_t* out_len, char* err, size_t err_cap) {
  if (out_str == nullptr || out_len == nullptr || url == nullptr) {
    WriteErr(err, err_cap, "invalid argument");
    return false;
  }
  *out_str = nullptr;
  *out_len = 0;
  (void)timeout_ms;

  WinInetHandle session;
  session.h = InternetOpenW(L"XYL/0.1", INTERNET_OPEN_TYPE_PRECONFIG, nullptr,
                            nullptr, 0);
  if (session.h == nullptr) {
    WriteErr(err, err_cap, "InternetOpen failed");
    return false;
  }
  WinInetHandle request;
  request.h = InetOpenUrl(session.h, url);
  if (request.h == nullptr) {
    const std::string msg =
        "InternetOpenUrl failed: " + LastErrorText(GetLastError());
    WriteErr(err, err_cap, msg.c_str());
    return false;
  }

  std::string body;
  std::vector<char> buffer(16384);
  for (;;) {
    DWORD read = 0;
    if (!InternetReadFile(request.h, buffer.data(),
                          static_cast<DWORD>(buffer.size()), &read)) {
      const std::string msg =
          "InternetReadFile failed: " + LastErrorText(GetLastError());
      WriteErr(err, err_cap, msg.c_str());
      return false;
    }
    if (read == 0) {
      break;
    }
    body.append(buffer.data(), read);
    if (body.size() > (32u * 1024u * 1024u)) {
      WriteErr(err, err_cap, "response exceeds 32MB limit");
      return false;
    }
  }

  char* out = static_cast<char*>(std::malloc(body.size() + 1));
  if (out == nullptr) {
    WriteErr(err, err_cap, "out of memory");
    return false;
  }
  if (!body.empty()) {
    memcpy(out, body.data(), body.size());
  }
  out[body.size()] = '\0';
  *out_str = out;
  *out_len = body.size();
  return true;
}

bool xyos_download_file(const char* url, const char* dest, int timeout_ms,
                        long long* out_bytes, char* err, size_t err_cap) {
  if (url == nullptr || dest == nullptr) {
    WriteErr(err, err_cap, "invalid argument");
    return false;
  }
  if (out_bytes != nullptr) {
    *out_bytes = 0;
  }
  (void)timeout_ms;

  WinInetHandle session;
  session.h = InternetOpenW(L"XYL/0.1", INTERNET_OPEN_TYPE_PRECONFIG, nullptr,
                            nullptr, 0);
  if (session.h == nullptr) {
    WriteErr(err, err_cap, "InternetOpen failed");
    return false;
  }
  WinInetHandle request;
  request.h = InetOpenUrl(session.h, url);
  if (request.h == nullptr) {
    const std::string msg =
        "InternetOpenUrl failed: " + LastErrorText(GetLastError());
    WriteErr(err, err_cap, msg.c_str());
    return false;
  }

  const std::wstring wdest = Utf8ToWide(dest);
  HANDLE file = CreateFileW(wdest.c_str(), GENERIC_WRITE, 0, nullptr,
                            CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
  if (file == INVALID_HANDLE_VALUE) {
    WriteErr(err, err_cap, "cannot create destination file");
    return false;
  }

  bool ok = false;
  long long total = 0;
  std::vector<char> buffer(65536);
  for (;;) {
    DWORD read = 0;
    if (!InternetReadFile(request.h, buffer.data(),
                          static_cast<DWORD>(buffer.size()), &read)) {
      const std::string msg =
          "InternetReadFile failed: " + LastErrorText(GetLastError());
      WriteErr(err, err_cap, msg.c_str());
      break;
    }
    if (read == 0) {
      ok = true;
      break;
    }
    DWORD written = 0;
    if (!WriteFile(file, buffer.data(), read, &written, nullptr) ||
        written != read) {
      WriteErr(err, err_cap, "write file failed");
      break;
    }
    total += static_cast<long long>(read);
  }
  CloseHandle(file);
  if (!ok) {
    DeleteFileW(wdest.c_str());
    return false;
  }
  if (out_bytes != nullptr) {
    *out_bytes = total;
  }
  return true;
}

}  // extern "C"
