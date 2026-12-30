// XYL · API.OS.dll —— 网络：WinINet（https 下载）
//
// 注意：wininet.h 与 winhttp.h 存在重复定义（URL_COMPONENTS、INTERNET_SCHEME_*
// 等），**不能放在同一个编译单元**。本文件只包含 wininet.h；RPC 用的 WinINet
// HTTP 请求实现见 xy_os_http.cpp（同样只包含 wininet.h）。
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

// R3-N2：下载取消标志（客户端传入地址；0=继续，非 0=请求取消）。
// 跨 DLL 只传 volatile long*，不传 STL；客户端用 InterlockedExchange 写、本模块只读。
volatile long* g_download_cancel = nullptr;

inline bool DownloadCancelRequested() {
  return g_download_cancel != nullptr && *g_download_cancel != 0;
}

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

// 证书/TLS 错误给可读提示（与 xy_os_http.cpp 同一套码值；元数据/下载走 https 失败时用户能看到原因）。
const char* CertErrorHint(DWORD code) {
  switch (code) {
    case 12045: return "服务器证书的颁发机构不受信任（自签证书需安装到“受信任的根证书颁发机构”，或给服务端换受信任证书）";
    case 12038: return "服务器证书与访问的主机名不匹配";
    case 12037: return "服务器证书已过期或尚未生效";
    case 12055: return "服务器证书校验失败";
    case 12056:
    case 12057: return "无法确认服务器证书的吊销状态";
    case 12062: return "服务器证书使用了弱签名算法";
    case 12170: return "服务器证书已被吊销";
    case 12175: return "TLS 握手失败（服务端协议/密码套件与本机不兼容，或证书不受信任）";
    default: return nullptr;
  }
}

std::string DescribeOpenUrlError(const char* what, DWORD code) {
  const char* hint = CertErrorHint(code);
  if (hint != nullptr) {
    return std::string("TLS/证书错误: ") + hint + "（WinINet " +
           std::to_string(static_cast<long>(code)) + ": " + LastErrorText(code) +
           "）";
  }
  if (code == ERROR_INTERNET_TIMEOUT) {
    return std::string(what) + " failed: 请求超时（" + LastErrorText(code) + "）";
  }
  if (code == ERROR_INTERNET_NAME_NOT_RESOLVED) {
    return std::string(what) + " failed: 无法解析主机名（" + LastErrorText(code) + "）";
  }
  return std::string(what) + " failed: " + LastErrorText(code);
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

// ---------------- 超时 ----------------
//
// 本模块原先直接把 timeout_ms 丢掉，WinINet 侧等于"无限等"：对端半开 TCP、
// 或 IE 代理配置失效时，下载与拉版本清单永远不返回，启动器就永远停在
// "正在准备版本"，kDownloadTimeoutMs=600000 事实上不存在。
//
// WinINet 的超时是**三档独立的单次等待**（建连 / 发送 / 接收），语义是
// "这段时间内一个字节都没动"才算超时。它挡不住"慢速续传"——对端每几秒挤
// 几十字节，每档都还没到点，连接就能拖到天荒地老。所以除了给句柄设三档，
// 调用侧还必须自己拿 GetTickCount64() 记一个总时限，在读取循环里兜底中止。
const int kDefaultConnectTimeoutMs = 15000;
const int kDefaultTransferTimeoutMs = 30000;  // send / recv 的默认档
const int kDefaultTotalTimeoutMs = 600000;    // timeout_ms<=0 时的总时限
const int kConnectTimeoutCapMs = 30000;       // 建连单独收口，见下

// 调试输出一行 WARN。本模块不依赖 XingYu.Logger.dll（os 是底层模块，不能反过来
// 拉日志依赖），所以走 OutputDebugString：看不见也不影响下载，只在有人挂
// 调试器 / DebugView 时能看到"超时到底设上了没"。
void InetWarn(const std::string& text) {
  const std::wstring w = Utf8ToWide(text.c_str());
  if (!w.empty()) {
    OutputDebugStringW(w.c_str());
    OutputDebugStringW(L"\r\n");
  }
}

// 给**请求句柄**（不是 session）设三档超时。
//
// 取值策略：
//   timeout_ms <= 0  → 调用方没给预算，用保守默认（建连 15s、收/发 30s）；
//   否则             → 建连取 min(timeout_ms, 30s)，收发直接用 timeout_ms。
// 建连为什么单独收口：timeout_ms 可能是 600000 这种"整包下载预算"，拿它
// 当建连超时会让"目标 IP 完全不通"这种最常见故障白等十分钟。
//
// InternetSetOptionW 失败只记一行 WARN 然后继续：设不上超时最多是卡在
// 老行为上，没必要因此让整个下载失败——总时限那层还能兜住。
void ApplyInetTimeouts(HINTERNET request, int timeout_ms) {
  int connect_ms = 0;
  int send_ms = 0;
  int recv_ms = 0;
  if (timeout_ms <= 0) {
    connect_ms = kDefaultConnectTimeoutMs;
    send_ms = kDefaultTransferTimeoutMs;
    recv_ms = kDefaultTransferTimeoutMs;
  } else {
    connect_ms =
        timeout_ms < kConnectTimeoutCapMs ? timeout_ms : kConnectTimeoutCapMs;
    send_ms = timeout_ms;
    recv_ms = timeout_ms;
  }

  struct TimeoutOption {
    DWORD option;
    int value;
    const char* name;
  };
  const TimeoutOption items[] = {
      {INTERNET_OPTION_CONNECT_TIMEOUT, connect_ms, "CONNECT_TIMEOUT"},
      {INTERNET_OPTION_SEND_TIMEOUT, send_ms, "SEND_TIMEOUT"},
      {INTERNET_OPTION_RECEIVE_TIMEOUT, recv_ms, "RECEIVE_TIMEOUT"},
  };
  const size_t count = sizeof(items) / sizeof(items[0]);
  for (size_t i = 0; i < count; ++i) {
    DWORD value = static_cast<DWORD>(items[i].value);
    if (InternetSetOptionW(request, items[i].option, &value, sizeof(value)) !=
        FALSE) {
      continue;
    }
    const DWORD code = GetLastError();
    InetWarn(std::string("[WARN] InternetSetOptionW ") + items[i].name +
             " failed: " + LastErrorText(code));
  }
}

// 总时限：把 timeout_ms 当作"这次传输总共允许多久"。
// used_tick 是 GetTickCount64() 的起点（从 InternetOpen 之前就记，把建连、
// 代理解析、TLS 握手的时间一起算进去）。
// GetTickCount64 是单调递增的毫秒计数，没有 49.7 天回绕问题，做差即耗时。
bool TotalTimeoutExpired(ULONGLONG used_tick, int timeout_ms) {
  const ULONGLONG budget = static_cast<ULONGLONG>(
      timeout_ms > 0 ? timeout_ms : kDefaultTotalTimeoutMs);
  return GetTickCount64() - used_tick > budget;
}

// 统一的超时文案：调用方会把 err 原样写进日志，带上实际耗时才能区分
// "一开始就连不上"和"下到一半才卡住"。
std::string TimeoutMessage(const char* what, ULONGLONG start_tick) {
  const unsigned long long elapsed =
      static_cast<unsigned long long>(GetTickCount64() - start_tick);
  return std::string(what) + " timeout after " + std::to_string(elapsed) + "ms";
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
  // 起点放在最前面：建连、代理解析、TLS 握手都算在这份总预算里。
  const ULONGLONG start_tick = GetTickCount64();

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
        DescribeOpenUrlError("InternetOpenUrl", GetLastError());
    WriteErr(err, err_cap, msg.c_str());
    return false;
  }
  // 句柄一拿到就设三档超时（InternetOpenUrlW 内部已经发完请求，这里是最早
  // 能设的时机；仍早于任何 InternetReadFile）。
  ApplyInetTimeouts(request.h, timeout_ms);

  std::string body;
  std::vector<char> buffer(16384);
  for (;;) {
    // 三档超时挡不住慢速续传，这里按总时限硬中止。
    if (TotalTimeoutExpired(start_tick, timeout_ms)) {
      WriteErr(err, err_cap, TimeoutMessage("request", start_tick).c_str());
      return false;
    }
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

// R3-N2：设置/清除下载取消标志地址（客户端启动时调用；传 nullptr 表示不再检查取消）。
XYOS_API void xyos_download_set_cancel(volatile long* flag) {
  g_download_cancel = flag;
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
  if (DownloadCancelRequested()) {
    WriteErr(err, err_cap, "cancelled");
    return false;
  }
  // 起点放在最前面：建连、代理解析、TLS 握手都算在这份总预算里。
  const ULONGLONG start_tick = GetTickCount64();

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
    if (DownloadCancelRequested()) {
      WriteErr(err, err_cap, "cancelled");
      return false;
    }
    const std::string msg =
        DescribeOpenUrlError("InternetOpenUrl", GetLastError());
    WriteErr(err, err_cap, msg.c_str());
    return false;
  }
  // 与 xyos_fetch_string 保持一致：句柄一拿到就设三档超时。
  ApplyInetTimeouts(request.h, timeout_ms);
  if (DownloadCancelRequested()) {
    WriteErr(err, err_cap, "cancelled");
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
    // （取消检查在循环首；见下）
    // R3-N2：取消请求优先于超时判定；ok 保持 false，统一走下面的清理分支删半截文件。
    if (DownloadCancelRequested()) {
      WriteErr(err, err_cap, "cancelled");
      break;
    }
    // 三档超时挡不住慢速续传，这里按总时限硬中止；ok 仍为 false，
    // 下面的清理分支会删掉写了一半的目标文件，返回码语义与原来一致。
    if (TotalTimeoutExpired(start_tick, timeout_ms)) {
      WriteErr(err, err_cap, TimeoutMessage("download", start_tick).c_str());
      break;
    }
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
