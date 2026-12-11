// http.cpp —— 手写 HTTP/1.1 子集服务端实现
// 职责：见 http.h。所有 socket 错误都在本文件内消化，不让异常逃逸。
#include "http.h"

#include <winsock2.h>
#include <ws2tcpip.h>

#include <chrono>
#include <cstring>
#include <new>

#include "common.h"

namespace xyl {
namespace {

const int kRecvTimeoutMs = 15000;
const int kSendTimeoutMs = 15000;
const size_t kMaxHeaderBytes = 32 * 1024;

std::string SockErrText(int code) {
  switch (code) {
    case WSAECONNRESET: return "WSAECONNRESET";
    case WSAECONNABORTED: return "WSAECONNABORTED";
    case WSAETIMEDOUT: return "WSAETIMEDOUT";
    case WSAENOTSOCK: return "WSAENOTSOCK";
    case WSAEWOULDBLOCK: return "WSAEWOULDBLOCK";
    default: return "code=" + std::to_string(code);
  }
}

// 判断该 socket 错误是否属于"对端正常关闭"范畴，不需要打错误日志。
bool IsBenignSocketError(int code) {
  return code == WSAECONNRESET || code == WSAECONNABORTED || code == WSAETIMEDOUT ||
         code == WSAENOTSOCK || code == WSAESHUTDOWN;
}

bool SendAll(SOCKET s, const char* data, size_t len, int& err) {
  size_t sent = 0;
  while (sent < len) {
    int chunk = (int)((len - sent) > 65536 ? 65536 : (len - sent));
    int n = ::send(s, data + sent, chunk, 0);
    if (n == SOCKET_ERROR) {
      err = ::WSAGetLastError();
      return false;
    }
    if (n == 0) {
      err = WSAECONNRESET;
      return false;
    }
    sent += (size_t)n;
  }
  return true;
}

std::string BuildResponseBytes(const HttpResponse& resp) {
  std::string out;
  out.reserve(resp.body.size() + 512);
  out += "HTTP/1.1 " + std::to_string(resp.status) + " " + ReasonPhrase(resp.status) + "\r\n";
  out += "Date: " + HttpDateNow() + "\r\n";
  const bool bodyless = (resp.status == 204 || resp.status == 304);
  if (!bodyless) out += "Content-Type: " + resp.contentType + "\r\n";
  out += "Content-Length: " + std::to_string(resp.body.size()) + "\r\n";
  out += "Connection: close\r\n";
  // 契约 0 节：所有响应统一附加 CORS
  out += "Access-Control-Allow-Origin: *\r\n";
  out += "Access-Control-Allow-Headers: Content-Type, Authorization\r\n";
  out += "Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n";
  for (const auto& h : resp.extraHeaders) {
    out += h.first + ": " + h.second + "\r\n";
  }
  out += "\r\n";
  if (!bodyless) out += resp.body;
  return out;
}

// 在返回"请求体过大/不支持"的错误前，把对端还在路上的数据排空。
// 否则我们 close 时接收缓冲非空，TCP 会发 RST，把已发的 400 响应冲掉，客户端只看到连接被重置。
void DrainSocket(SOCKET s, size_t maxBytes) {
  int oldTimeout = 0;
  int optLen = (int)sizeof(oldTimeout);
  if (::getsockopt(s, SOL_SOCKET, SO_RCVTIMEO, (char*)&oldTimeout, &optLen) != 0) {
    oldTimeout = kRecvTimeoutMs;
  }
  int quickTimeout = 300;
  ::setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, (const char*)&quickTimeout, sizeof(quickTimeout));
  char buf[8192];
  size_t drained = 0;
  while (drained < maxBytes) {
    int n = ::recv(s, buf, (int)sizeof(buf), 0);
    if (n <= 0) break;
    drained += (size_t)n;
  }
  ::setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, (const char*)&oldTimeout, sizeof(oldTimeout));
}

// 读一个完整请求（头 + Content-Length 正文）。返回 false 表示连接不可用或请求畸形。
// errStatus: 0 = 无需响应（对端关闭）；>0 = 应以该状态码回错误。
bool ReadRequest(SOCKET s, HttpRequest& req, int& errStatus, std::string& errDetail) {
  errStatus = 0;
  std::string buf;
  size_t headerEnd = std::string::npos;
  char tmp[8192];
  for (;;) {
    headerEnd = buf.find("\r\n\r\n");
    if (headerEnd != std::string::npos) break;
    if (buf.size() > kMaxHeaderBytes) {
      errStatus = 400;
      errDetail = "请求头过大";
      return false;
    }
    int n = ::recv(s, tmp, (int)sizeof(tmp), 0);
    if (n == SOCKET_ERROR) {
      int e = ::WSAGetLastError();
      if (!IsBenignSocketError(e)) {
        errDetail = "recv 失败 " + SockErrText(e);
        errStatus = 500;
        return false;
      }
      return false;  // 正常关闭 / 超时，静默
    }
    if (n == 0) return false;  // 对端关闭
    buf.append(tmp, (size_t)n);
  }

  const std::string head = buf.substr(0, headerEnd);
  const size_t lineEnd = head.find("\r\n");
  const std::string requestLine = (lineEnd == std::string::npos) ? head : head.substr(0, lineEnd);
  size_t sp1 = requestLine.find(' ');
  size_t sp2 = (sp1 == std::string::npos) ? std::string::npos : requestLine.find(' ', sp1 + 1);
  if (sp1 == std::string::npos || sp2 == std::string::npos) {
    errStatus = 400;
    errDetail = "请求行格式非法";
    return false;
  }
  req.method = requestLine.substr(0, sp1);
  std::string target = requestLine.substr(sp1 + 1, sp2 - sp1 - 1);
  req.version = requestLine.substr(sp2 + 1);
  if (req.method.empty() || target.empty() || req.version.compare(0, 5, "HTTP/") != 0) {
    errStatus = 400;
    errDetail = "请求行格式非法";
    return false;
  }
  req.rawPath = target;
  size_t qpos = target.find('?');
  if (qpos == std::string::npos) {
    req.path = PercentDecode(target);
    req.query.clear();
  } else {
    req.path = PercentDecode(target.substr(0, qpos));
    req.query = target.substr(qpos + 1);
  }

  // 头解析
  size_t pos = (lineEnd == std::string::npos) ? head.size() : lineEnd + 2;
  while (pos < head.size()) {
    size_t eol = head.find("\r\n", pos);
    std::string line = head.substr(pos, (eol == std::string::npos ? head.size() : eol) - pos);
    pos = (eol == std::string::npos) ? head.size() : eol + 2;
    if (line.empty()) continue;
    size_t colon = line.find(':');
    if (colon == std::string::npos) continue;
    std::string key = ToLowerAscii(TrimAscii(line.substr(0, colon)));
    std::string val = TrimAscii(line.substr(colon + 1));
    if (!key.empty()) req.headers.emplace_back(std::move(key), std::move(val));
  }

  // 正文长度
  long long contentLength = 0;
  std::string clRaw = req.GetHeader("content-length");
  if (!clRaw.empty()) {
    bool digits = true;
    for (char c : clRaw) {
      if (c < '0' || c > '9') {
        digits = false;
        break;
      }
    }
    if (!digits) {
      errStatus = 400;
      errDetail = "Content-Length 非法";
      return false;
    }
    if (clRaw.size() > 12) {
      errStatus = 400;
      errDetail = "Content-Length 过大";
      return false;
    }
    contentLength = std::atoll(clRaw.c_str());
  }
  if (contentLength > (long long)kMaxRequestBody) {
    DrainSocket(s, 512 * 1024);
    errStatus = 400;
    errDetail = "请求体超过 64KB 上限";
    return false;
  }
  if (!req.GetHeader("transfer-encoding").empty()) {
    DrainSocket(s, 64 * 1024);
    errStatus = 400;
    errDetail = "不支持 chunked 上传";
    return false;
  }

  const size_t bodyStart = headerEnd + 4;
  req.body = buf.substr(bodyStart);
  while ((long long)req.body.size() < contentLength) {
    int n = ::recv(s, tmp, (int)sizeof(tmp), 0);
    if (n == SOCKET_ERROR) {
      int e = ::WSAGetLastError();
      if (!IsBenignSocketError(e)) {
        errDetail = "recv body 失败 " + SockErrText(e);
        errStatus = 500;
        return false;
      }
      return false;
    }
    if (n == 0) break;
    req.body.append(tmp, (size_t)n);
    if (req.body.size() > (size_t)contentLength + kMaxRequestBody) {
      errStatus = 400;
      errDetail = "请求体超出声明长度";
      return false;
    }
  }
  if ((long long)req.body.size() < contentLength) {
    errStatus = 400;
    errDetail = "请求体不完整";
    return false;
  }
  if ((long long)req.body.size() > contentLength) {
    req.body.resize((size_t)contentLength);
  }
  return true;
}

}  // namespace

std::string HttpRequest::GetHeader(const std::string& lowerName) const {
  for (const auto& h : headers) {
    if (h.first == lowerName) return h.second;
  }
  return std::string();
}

void SetJsonError(HttpResponse& resp, int status, const std::string& code,
                  const std::string& message) {
  resp.status = status;
  resp.contentType = "application/json; charset=utf-8";
  resp.body = "{\"ok\":false,\"error\":{\"code\":\"" + JsonEscape(code) + "\",\"message\":\"" +
              JsonEscape(message) + "\"}}";
}

void SetJsonOk(HttpResponse& resp, const std::string& dataJson) {
  resp.status = 200;
  resp.contentType = "application/json; charset=utf-8";
  resp.body = "{\"ok\":true,\"data\":" + dataJson + "}";
}

const char* ReasonPhrase(int status) {
  switch (status) {
    case 200: return "OK";
    case 204: return "No Content";
    case 400: return "Bad Request";
    case 401: return "Unauthorized";
    case 403: return "Forbidden";
    case 404: return "Not Found";
    case 405: return "Method Not Allowed";
    case 500: return "Internal Server Error";
    case 502: return "Bad Gateway";
    default: return "Unknown";
  }
}

HttpServer::~HttpServer() { Stop(); }

bool HttpServer::Start(const std::string& bindAddr, uint16_t port, Handler handler) {
  if (running_.load()) return false;
  handler_ = std::move(handler);
  bindAddr_ = bindAddr;
  port_ = port;

  WSADATA wsa;
  int wr = ::WSAStartup(MAKEWORD(2, 2), &wsa);
  if (wr != 0) {
    LogError("WSAStartup 失败 " + SockErrText(wr));
    return false;
  }

  SOCKET ls = ::socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
  if (ls == INVALID_SOCKET) {
    LogError("socket() 失败 " + SockErrText(::WSAGetLastError()));
    ::WSACleanup();
    return false;
  }
  BOOL reuse = TRUE;
  ::setsockopt(ls, SOL_SOCKET, SO_REUSEADDR, (const char*)&reuse, sizeof(reuse));

  sockaddr_in addr;
  std::memset(&addr, 0, sizeof(addr));
  addr.sin_family = AF_INET;
  addr.sin_port = ::htons(port);
  std::string host = (bindAddr.empty() || bindAddr == "0.0.0.0" || bindAddr == "::")
                         ? std::string("127.0.0.1")
                         : bindAddr;
  if (::inet_pton(AF_INET, host.c_str(), &addr.sin_addr) != 1) {
    LogError("bind 地址非法: " + bindAddr);
    ::closesocket(ls);
    ::WSACleanup();
    return false;
  }
  if (::bind(ls, (sockaddr*)&addr, sizeof(addr)) == SOCKET_ERROR) {
    LogError("bind 失败 " + SockErrText(::WSAGetLastError()) + " 地址=" + host + ":" +
             std::to_string(port));
    ::closesocket(ls);
    ::WSACleanup();
    return false;
  }
  if (::listen(ls, 64) == SOCKET_ERROR) {
    LogError("listen 失败 " + SockErrText(::WSAGetLastError()));
    ::closesocket(ls);
    ::WSACleanup();
    return false;
  }

  listenSock_ = (uintptr_t)ls;
  running_.store(true);
  acceptThread_ = std::thread([this]() { AcceptLoopProc(); });
  LogInfo("HTTP 服务已监听 " + host + ":" + std::to_string(port));
  return true;
}

void HttpServer::Stop() {
  if (!running_.exchange(false)) {
    // 即使未 running 也确保资源释放
    if (acceptThread_.joinable()) acceptThread_.join();
    return;
  }
  SOCKET ls = (SOCKET)listenSock_;
  if (ls != INVALID_SOCKET) {
    ::shutdown(ls, SD_BOTH);
    ::closesocket(ls);
    listenSock_ = ~(uintptr_t)0;
  }
  if (acceptThread_.joinable()) acceptThread_.join();

  // 等待在途连接收尾
  std::unique_lock<std::mutex> lock(connMutex_);
  connCv_.wait_for(lock, std::chrono::seconds(3), [this]() { return activeConns_ == 0; });
  lock.unlock();
  ::WSACleanup();
}

void HttpServer::AcceptLoopProc() {
  SOCKET ls = (SOCKET)listenSock_;
  while (running_.load()) {
    sockaddr_in peer;
    int peerLen = (int)sizeof(peer);
    SOCKET client = ::accept(ls, (sockaddr*)&peer, &peerLen);
    if (client == INVALID_SOCKET) {
      int e = ::WSAGetLastError();
      if (!running_.load()) break;
      if (e == WSAEINTR || e == WSAENOTSOCK) break;
      LogWarn("accept 失败 " + SockErrText(e));
      ::Sleep(20);
      continue;
    }
    {
      std::lock_guard<std::mutex> guard(connMutex_);
      ++activeConns_;
    }
    try {
      std::thread([this, client]() { HandleConnectionProc((uintptr_t)client); }).detach();
    } catch (const std::exception& ex) {
      LogError(std::string("创建连接线程失败: ") + ex.what());
      ::closesocket(client);
      std::lock_guard<std::mutex> guard(connMutex_);
      --activeConns_;
      connCv_.notify_all();
    }
  }
}

void HttpServer::HandleConnectionProc(uintptr_t sockArg) {
  SOCKET client = (SOCKET)sockArg;
  const auto t0 = std::chrono::steady_clock::now();
  std::string methodForLog = "-";
  std::string pathForLog = "-";
  int statusForLog = 0;

  try {
    int timeout = kRecvTimeoutMs;
    ::setsockopt(client, SOL_SOCKET, SO_RCVTIMEO, (const char*)&timeout, sizeof(timeout));
    timeout = kSendTimeoutMs;
    ::setsockopt(client, SOL_SOCKET, SO_SNDTIMEO, (const char*)&timeout, sizeof(timeout));
    // 关闭 Nagle：小响应立刻发出
    BOOL nodelay = TRUE;
    ::setsockopt(client, IPPROTO_TCP, TCP_NODELAY, (const char*)&nodelay, sizeof(nodelay));

    HttpRequest req;
    int errStatus = 0;
    std::string errDetail;
    HttpResponse resp;
    bool haveResponse = false;

    if (ReadRequest(client, req, errStatus, errDetail)) {
      methodForLog = req.method;
      pathForLog = req.rawPath;
      if (req.method == "OPTIONS") {
        // 契约 0 节：OPTIONS → 204 + CORS 头，无正文
        resp.status = 204;
        resp.body.clear();
      } else {
        try {
          handler_(req, resp);
        } catch (const std::exception& ex) {
          LogError(std::string("处理器抛出异常: ") + ex.what());
          SetJsonError(resp, 500, "INTERNAL", "服务端内部错误");
        } catch (...) {
          LogError("处理器抛出未知异常");
          SetJsonError(resp, 500, "INTERNAL", "服务端内部错误");
        }
      }
      if (resp.body.size() > kMaxResponseBody) {
        LogError("响应体超过 8MB 上限，已改写为 500");
        SetJsonError(resp, 500, "INTERNAL", "响应体超过 8MB 上限");
      }
      haveResponse = true;
    } else if (errStatus > 0) {
      methodForLog = req.method.empty() ? "-" : req.method;
      pathForLog = req.rawPath.empty() ? "-" : req.rawPath;
      LogWarn("请求被拒绝: " + errDetail);
      SetJsonError(resp, errStatus, errStatus == 400 ? "BAD_REQUEST" : "INTERNAL", errDetail);
      haveResponse = true;
    }

    if (haveResponse) {
      statusForLog = resp.status;
      std::string bytes = BuildResponseBytes(resp);
      int sendErr = 0;
      if (!SendAll(client, bytes.data(), bytes.size(), sendErr)) {
        if (!IsBenignSocketError(sendErr)) {
          LogWarn("响应发送失败 " + SockErrText(sendErr));
        }
      }
    }
  } catch (const std::exception& ex) {
    LogError(std::string("连接处理异常: ") + ex.what());
  } catch (...) {
    LogError("连接处理未知异常");
  }

  ::shutdown(client, SD_BOTH);
  ::closesocket(client);

  const auto ms = std::chrono::duration_cast<std::chrono::milliseconds>(
                      std::chrono::steady_clock::now() - t0)
                      .count();
  if (statusForLog > 0) {
    LogAccess(methodForLog, pathForLog, statusForLog, (long long)ms);
  }

  {
    std::lock_guard<std::mutex> guard(connMutex_);
    --activeConns_;
  }
  connCv_.notify_all();
}

}  // namespace xyl
