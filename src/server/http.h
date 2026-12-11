// http.h —— 手写 HTTP/1.1 子集服务端（Winsock2）
// 职责：监听、accept、单连接一线程、解析请求行/头/Content-Length 正文、
//       构造带 Content-Length + Connection: close + CORS 的响应。
// 明确不支持：keep-alive、chunked 上传、HTTP/2、pipelining。
#pragma once

#include <atomic>
#include <condition_variable>
#include <cstdint>
#include <functional>
#include <mutex>
#include <string>
#include <thread>
#include <utility>
#include <vector>

namespace xyl {

// 请求体上限 64KB（契约外约束由指令给出）
const size_t kMaxRequestBody = 64 * 1024;
// 响应体上限 8MB
const size_t kMaxResponseBody = 8 * 1024 * 1024;

struct HttpRequest {
  std::string method;
  std::string path;   // 已百分号解码、不含 query
  std::string rawPath; // 原始路径（含 query），仅用于日志
  std::string query;  // 不含 '?'
  std::string version;
  std::vector<std::pair<std::string, std::string>> headers;  // key 已转小写
  std::string body;

  // 按小写 key 取头部值；不存在返回空串
  std::string GetHeader(const std::string& lowerName) const;
};

struct HttpResponse {
  int status = 200;
  std::string contentType = "application/json; charset=utf-8";
  std::string body;
  std::vector<std::pair<std::string, std::string>> extraHeaders;
};

// 统一错误/成功信封（契约 0 节）
void SetJsonError(HttpResponse& resp, int status, const std::string& code, const std::string& message);
void SetJsonOk(HttpResponse& resp, const std::string& dataJson);

const char* ReasonPhrase(int status);

class HttpServer {
 public:
  // 处理器签名：必须线程安全，返回值通过 resp 传出
  using Handler = std::function<void(const HttpRequest&, HttpResponse&)>;

  HttpServer() = default;
  ~HttpServer();

  HttpServer(const HttpServer&) = delete;
  HttpServer& operator=(const HttpServer&) = delete;

  // 阻塞式创建监听并启动 accept 线程；成功返回 true。
  bool Start(const std::string& bindAddr, uint16_t port, Handler handler);
  // 停止监听并等待在途连接收尾（最多约 3 秒）。
  void Stop();

  bool running() const { return running_.load(); }
  uint16_t port() const { return port_; }
  const std::string& bindAddr() const { return bindAddr_; }

 private:
  void AcceptLoopProc();
  void HandleConnectionProc(uintptr_t sock);

  uintptr_t listenSock_ = ~(uintptr_t)0;  // INVALID_SOCKET，用 uintptr_t 避免头文件污染
  std::thread acceptThread_;
  std::atomic<bool> running_{false};
  Handler handler_;
  std::string bindAddr_;
  uint16_t port_ = 0;

  std::mutex connMutex_;
  std::condition_variable connCv_;
  int activeConns_ = 0;
};

}  // namespace xyl
