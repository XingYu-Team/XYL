#include "xyl_rpc.h"

#include <windows.h>

#include <atomic>
#include <cstdint>
#include <map>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <utility>
#include <vector>

#include "include/cef_browser.h"
#include "include/cef_frame.h"
#include "include/cef_task.h"
#include "xy_cef_internal.h"
#include "xyl_common.h"
#include "xyl_http.h"
#include "../logger/xy_logger.h"

namespace xyl {
namespace {

// 一次转发请求在 UI 侧最多等待多久。
// 注意：这是「UI 侧等待上限」（页面拿到 Failure 的时限），不是服务端处理上限；
// 请求实际在后台线程执行，卡住也不会再阻塞 UI 线程。
// 取值 5000：健康检查/登录这类本机服务端请求正常在毫秒级返回，5 秒足够区分
// 「服务端没起」与「服务端慢」，同时显著缩短启动时的假死窗口。
const int kHttpTimeoutMs = 5000;
const char kDefaultServerBase[] = "http://127.0.0.1:7010";

bool IsSpace(char c) {
  return c == ' ' || c == '\t' || c == '\r' || c == '\n';
}

// s[i] == '"'，返回结束引号之后的位置；失败返回 npos。
size_t SkipString(const std::string& s, size_t i) {
  ++i;
  while (i < s.size()) {
    const char c = s[i];
    if (c == '\\') {
      i += 2;
      continue;
    }
    if (c == '"') {
      return i + 1;
    }
    ++i;
  }
  return std::string::npos;
}

// s[i] 为 '{' 或 '['，返回配对闭合之后的位置。
size_t SkipComposite(const std::string& s, size_t i) {
  int depth = 0;
  while (i < s.size()) {
    const char c = s[i];
    if (c == '"') {
      const size_t e = SkipString(s, i);
      if (e == std::string::npos) {
        return std::string::npos;
      }
      i = e;
      continue;
    }
    if (c == '{' || c == '[') {
      ++depth;
    } else if (c == '}' || c == ']') {
      --depth;
      if (depth == 0) {
        return i + 1;
      }
    }
    ++i;
  }
  return std::string::npos;
}

std::string Unescape(const std::string& s) {
  std::string out;
  out.reserve(s.size());
  for (size_t i = 0; i < s.size(); ++i) {
    if (s[i] != '\\') {
      out += s[i];
      continue;
    }
    if (i + 1 >= s.size()) {
      break;
    }
    const char c = s[++i];
    switch (c) {
      case 'n': out += '\n'; break;
      case 't': out += '\t'; break;
      case 'r': out += '\r'; break;
      case 'b': out += '\b'; break;
      case 'f': out += '\f'; break;
      case '"': out += '"'; break;
      case '\\': out += '\\'; break;
      case '/': out += '/'; break;
      case 'u':
        // 本协议不产生 \uXXXX，遇到时整体跳过，避免破坏后续解析。
        if (i + 4 < s.size()) {
          i += 4;
        }
        break;
      default:
        out += c;
        break;
    }
  }
  return out;
}

// 在顶层对象中查找 key 的值。is_string 表示值是否为 JSON 字符串。
bool FindField(const std::string& json,
               const std::string& key,
               std::string& raw,
               bool& is_string) {
  size_t i = json.find('{');
  if (i == std::string::npos) {
    return false;
  }
  ++i;
  while (i < json.size()) {
    while (i < json.size() && IsSpace(json[i])) {
      ++i;
    }
    if (i >= json.size() || json[i] == '}') {
      return false;
    }
    if (json[i] != '"') {
      return false;
    }
    const size_t key_end = SkipString(json, i);
    if (key_end == std::string::npos) {
      return false;
    }
    const std::string k = json.substr(i + 1, key_end - i - 2);
    i = key_end;
    while (i < json.size() && IsSpace(json[i])) {
      ++i;
    }
    if (i >= json.size() || json[i] != ':') {
      return false;
    }
    ++i;
    while (i < json.size() && IsSpace(json[i])) {
      ++i;
    }
    if (i >= json.size()) {
      return false;
    }

    const size_t val_begin = i;
    size_t val_end = std::string::npos;
    bool is_str = false;
    if (json[i] == '"') {
      val_end = SkipString(json, i);
      is_str = true;
    } else if (json[i] == '{' || json[i] == '[') {
      val_end = SkipComposite(json, i);
    } else {
      size_t j = i;
      while (j < json.size() && json[j] != ',' && json[j] != '}' &&
             !IsSpace(json[j])) {
        ++j;
      }
      val_end = j;
    }
    if (val_end == std::string::npos) {
      return false;
    }

    if (k == key) {
      if (is_str) {
        raw = Unescape(json.substr(val_begin + 1, val_end - val_begin - 2));
      } else {
        raw = json.substr(val_begin, val_end - val_begin);
      }
      is_string = is_str;
      return true;
    }

    i = val_end;
    while (i < json.size() && IsSpace(json[i])) {
      ++i;
    }
    if (i < json.size() && json[i] == ',') {
      ++i;
    }
  }
  return false;
}

// 在整段 JSON 里找 "key":"value" 形式并返回值（用于取嵌套的 token）。
bool FindNestedString(const std::string& json,
                      const std::string& key,
                      std::string& out) {
  const std::string marker = "\"" + key + "\":\"";
  const size_t p = json.find(marker);
  if (p == std::string::npos) {
    return false;
  }
  size_t i = p + marker.size();
  const size_t begin = i;
  while (i < json.size()) {
    if (json[i] == '\\') {
      i += 2;
      continue;
    }
    if (json[i] == '"') {
      out = Unescape(json.substr(begin, i - begin));
      return true;
    }
    ++i;
  }
  return false;
}

// 服务端地址规范化（R2）：去首尾空白/末尾 '/'；若用户粘的是
// ".../api/yggdrasil"（可带尾斜杠），剥离该后缀——RPC 要拿服务端根地址拼
// "/api/v1/..."。即使 API.OS 的读取层已规范化，这里再做一次兜底（旧 API.OS.dll
// 或环境变量注入的地址也能正确工作）。
std::string NormalizeServerBase(const std::string& raw) {
  std::string s = raw;
  size_t begin = 0;
  while (begin < s.size() && IsSpace(s[begin])) {
    ++begin;
  }
  size_t end = s.size();
  while (end > begin && IsSpace(s[end - 1])) {
    --end;
  }
  s = s.substr(begin, end - begin);
  while (!s.empty() && s.back() == '/') {
    s.pop_back();
  }
  const std::string suffix = "/api/yggdrasil";
  for (;;) {
    if (s.size() < suffix.size()) {
      break;
    }
    std::string tail = s.substr(s.size() - suffix.size());
    for (size_t i = 0; i < tail.size(); ++i) {
      if (tail[i] >= 'A' && tail[i] <= 'Z') {
        tail[i] = static_cast<char>(tail[i] - 'A' + 'a');
      }
    }
    if (tail != suffix) {
      break;
    }
    s.erase(s.size() - suffix.size());
    while (!s.empty() && s.back() == '/') {
      s.pop_back();
    }
  }
  return s;
}

std::string ServerBase() {
  // 统一走 API.OS：环境变量 XYL_SERVER > XYLData/Config/server.txt > 默认。
  // 返回值恒为服务端根地址（不含 /api/yggdrasil 后缀），RPC 再拼 /api/v1/...。
  return NormalizeServerBase(XY::OS::ServerBase());
}

// 单次转发请求的共享状态。
//   callback：只在 UI 线程读写（创建于 OnQuery，注销于完成/取消/退出）。
//   canceled：UI 线程置位，后台线程只读。
struct PendingQuery {
  CefRefPtr<CefMessageRouterBrowserSide::Callback> callback;
  std::atomic<bool> canceled{false};
};

// handler 与后台任务共享的内核状态（handler 析构后任务仍能安全访问）。
// pending 只按 UI 线程所有权访问：OnQuery / OnQueryCanceled / 完成任务的
// Execute 都在 UI 线程；后台线程只读 stopping 与 PendingQuery::canceled。
// token 与 token_epoch 由 token_mutex 保护：切换服务端时 ClearRpcToken()
// 可能来自其它调用路径，且旧服务端的迟到响应不得回写/清掉新 token。
struct RpcCore {
  std::mutex token_mutex;
  std::string token;
  std::uint64_t token_epoch = 0;  // ClearRpcToken 递增；请求在发起时记下 epoch
  std::map<int64, std::shared_ptr<PendingQuery>> pending;
  std::atomic<bool> stopping{false};
};

// 活跃 RpcCore 注册表：切换服务端地址时 ClearRpcToken() 要清掉所有会话的 token。
// 只保存 weak_ptr，不影响 handler/在途任务的生命周期。
std::mutex g_rpc_core_registry_mutex;
std::vector<std::weak_ptr<RpcCore>> g_rpc_core_registry;

void RegisterRpcCore(const std::shared_ptr<RpcCore>& core) {
  std::lock_guard<std::mutex> lock(g_rpc_core_registry_mutex);
  for (auto it = g_rpc_core_registry.begin(); it != g_rpc_core_registry.end();) {
    if (it->expired()) {
      it = g_rpc_core_registry.erase(it);
    } else {
      ++it;
    }
  }
  g_rpc_core_registry.push_back(core);
}

void UnregisterRpcCore(const RpcCore* core) {
  std::lock_guard<std::mutex> lock(g_rpc_core_registry_mutex);
  for (auto it = g_rpc_core_registry.begin(); it != g_rpc_core_registry.end();) {
    auto locked = it->lock();
    if (!locked || locked.get() == core) {
      it = g_rpc_core_registry.erase(it);
    } else {
      ++it;
    }
  }
}

// 后台线程做完 HTTP 后，回到 UI 线程收尾：注销 pending、更新 token、
// 并且只调用一次回调（CEF 契约：一个 Callback 只能 Success/Failure 一次）。
class RpcDoneTask : public CefTask {
 public:
  RpcDoneTask(std::shared_ptr<RpcCore> core,
              int64 query_id,
              std::shared_ptr<PendingQuery> query,
              const std::string& path,
              int status,
              std::string body,
              std::string error,
              std::uint64_t token_epoch)
      : core_(std::move(core)),
        query_id_(query_id),
        query_(std::move(query)),
        path_(path),
        status_(status),
        body_(std::move(body)),
        error_(std::move(error)),
        token_epoch_(token_epoch) {}

  ~RpcDoneTask() override {}

  void Execute() override {
    // 只会在 UI 线程执行。
    core_->pending.erase(query_id_);

    if (!query_ || !query_->callback) {
      // 已被取消：契约要求 OnQueryCanceled 之后不再持有、也不再调用回调。
      return;
    }
    if (query_->canceled.load() || core_->stopping.load()) {
      // 排队期间又被取消或进程要退出了：在本线程放掉唯一持有的引用即退出，
      // 不再调用 Success/Failure（CEF 明确禁止在取消后调用）。
      query_->callback = nullptr;
      XY::Log::Writef("[rpc] 放弃迟到响应 query=%lld path=%s\n",
                     static_cast<long long>(query_id_), path_.c_str());
      return;
    }

    if (!error_.empty()) {
      // 网络层错误（含超时、连接被拒）：必须回 Failure，
      // 否则页面侧的 promise 会永久挂住。
      query_->callback->Failure(-2, CefString(error_));
      query_->callback = nullptr;
      return;
    }

    // 登录成功时记住 token；切换服务端（token_epoch 变化）后，旧服务端的
    // 迟到响应不得回写或清掉新 token。
    std::string path = path_;
    const size_t query_pos = path.find('?');
    if (query_pos != std::string::npos) {
      path.erase(query_pos);
    }
    {
      std::lock_guard<std::mutex> lock(core_->token_mutex);
      if (token_epoch_ == core_->token_epoch) {
        if (path == "/api/v1/auth/login" && status_ == 200) {
          std::string t;
          if (FindNestedString(body_, "token", t) && !t.empty()) {
            core_->token = t;
          }
        }
        // A1：Yggdrasil 登录/刷新成功后同样把 accessToken 同步到 RPC token，
        // 后续 /api/v1/* 请求即可自动带 Authorization: Bearer（UI 用 /api/yggdrasil/... 登录）。
        if (status_ == 200 &&
            (path == "/api/yggdrasil/authserver/authenticate" ||
             path == "/api/yggdrasil/authserver/refresh")) {
          std::string t;
          bool is_string = false;
          if (FindField(body_, "accessToken", t, is_string) && is_string &&
              !t.empty()) {
            core_->token = t;
          }
        }
        // 退出清理：/api/v1/auth/logout（旧路径，维持原语义：无论状态码都清本地 token）；
        // Yggdrasil invalidate/signout/logout 仅在成功（2xx）时清。
        const bool ygg_logout =
            path == "/api/yggdrasil/authserver/invalidate" ||
            path == "/api/yggdrasil/authserver/signout" ||
            path == "/api/yggdrasil/authserver/logout";
        const bool ygg_logout_ok =
            ygg_logout && status_ >= 200 && status_ < 300;
        if (path == "/api/v1/auth/logout" || ygg_logout_ok) {
          core_->token.clear();
        }
      }
    }

    // 服务端原始响应正文原样交回页面，由页面按 { ok, data, error } 解析。
    query_->callback->Success(CefString(body_));
    query_->callback = nullptr;
  }

 private:
  std::shared_ptr<RpcCore> core_;
  const int64 query_id_;
  std::shared_ptr<PendingQuery> query_;
  const std::string path_;
  const int status_;
  const std::string body_;
  const std::string error_;
  const std::uint64_t token_epoch_;

  IMPLEMENT_REFCOUNTING(RpcDoneTask);
};

// 后台线程体：本文件里唯一的同步 HTTP 调用。
// 所有入参按值传入，互不共享可变状态，因此多个请求并发也不需要任何锁。
void RunHttpRequest(std::shared_ptr<RpcCore> core,
                    int64 query_id,
                    std::shared_ptr<PendingQuery> query,
                    std::string path,
                    std::string url,
                    std::string method,
                    std::string body,
                    std::vector<std::pair<std::string, std::string>> headers,
                    std::uint64_t token_epoch) {
  const HttpResult result =
      HttpRequest(url, method, body, headers, kHttpTimeoutMs);

  if (query->canceled.load() || core->stopping.load()) {
    // 已取消或正在退出：直接放弃，不回 UI 线程、不碰 callback。
    // 引用由 pending 表（UI 线程）或 handler 析构统一释放。
    return;
  }

  CefRefPtr<RpcDoneTask> task =
      new RpcDoneTask(core, query_id, query, path, result.status, result.body,
                      result.error, token_epoch);
  if (!CefPostTask(TID_UI, task)) {
    // 消息循环已停止（CefShutdown 之后）：无法回到 UI 线程。
    // 此处既不调用回调（CEF 要求 UI 线程并且可能已取消），
    // 也不在本线程释放 Callback（它仍可能被 pending 表持有），
    // 留待进程退出时随 RpcCore 一起回收。
    return;
  }
}

class RpcHandler : public CefMessageRouterBrowserSide::Handler {
 public:
  RpcHandler() { RegisterRpcCore(core_); }

  bool OnQuery(CefRefPtr<CefBrowser> browser,
               CefRefPtr<CefFrame> frame,
               int64 query_id,
               const CefString& request,
               bool persistent,
               CefRefPtr<Callback> callback) override {
    (void)frame;
    (void)persistent;

    // 退出流程中不再接新请求，避免给浏览器端留下永远不回的 promise。
    if (core_->stopping.load()) {
      callback->Failure(-3, CefString("客户端正在关闭，拒绝新的 RPC 请求"));
      return true;
    }

    const std::string req = request.ToString();

    std::string path;
    bool is_string = false;
    if (!FindField(req, "path", path, is_string) || path.empty()) {
      callback->Failure(-1, CefString("RPC 请求缺少 path 字段"));
      return true;
    }

    std::string method = "GET";
    FindField(req, "method", method, is_string);
    if (method.empty()) {
      method = "GET";
    }

    std::string body;
    FindField(req, "body", body, is_string);

    // /xyl/* 是本地命令：窗口控制由本模块直接处理，
    // 其余（如 /xyl/launch）转交给业务层注册的处理器（依赖倒置）。
    // 这些命令不经过网络，保持同步执行，不要丢到线程里。
    if (path.rfind("/xyl/", 0) == 0) {
      if (XyCefInternal::HandleWindowCommand(path.c_str(), callback.get())) {
        return true;
      }
      if (XyCefInternal::DispatchExternalCommand(path.c_str(), body.c_str(),
                                                 browser.get(),
                                                 callback.get()) != 0) {
        return true;
      }
      callback->Failure(-404, CefString("未知本地命令: " + path));
      return true;
    }

    // 拼装服务端 URL。
    std::string url = ServerBase();
    if (!path.empty() && path[0] != '/') {
      url += '/';
    }
    url += path;

    // A2/R2：在发起请求的同一时刻抓取 token 与 epoch；切换服务端后迟到响应按
    // epoch 识别，不会回写或清掉新会话的 token。
    std::string bearer_token;
    std::uint64_t token_epoch = 0;
    {
      std::lock_guard<std::mutex> lock(core_->token_mutex);
      bearer_token = core_->token;
      token_epoch = core_->token_epoch;
    }

    std::vector<std::pair<std::string, std::string>> headers;
    headers.emplace_back("Content-Type", "application/json; charset=utf-8");
    headers.emplace_back("Accept", "application/json");
    if (!bearer_token.empty()) {
      headers.emplace_back("Authorization", "Bearer " + bearer_token);
    }

    if (method != "GET" && method != "HEAD" && body.empty()) {
      body = "{}";
    }

    // 阻塞的 HTTP 交给后台线程：UI 线程只登记状态后立刻返回，
    // 窗口不会再被同步请求冻住。
    auto query = std::make_shared<PendingQuery>();
    query->callback = callback;
    core_->pending[query_id] = query;

    std::thread worker(RunHttpRequest, core_, query_id, query, path, url, method,
                       body, headers, token_epoch);
    worker.detach();
    return true;
  }

  // 查询被取消时在 UI 线程回调（页面调 cancel、导航、浏览器销毁都会走到）。
  // 契约：此后不得再持有 Callback，也不得再调用 Success/Failure。
  void OnQueryCanceled(CefRefPtr<CefBrowser> browser,
                       CefRefPtr<CefFrame> frame,
                       int64 query_id) override {
    (void)browser;
    (void)frame;
    auto it = core_->pending.find(query_id);
    if (it == core_->pending.end()) {
      return;
    }
    it->second->canceled.store(true);
    // 立刻放掉 callback 引用；后台线程只持有 shared_ptr<PendingQuery>，
    // 不会碰这个已清空的字段。
    it->second->callback = nullptr;
    core_->pending.erase(it);
  }

 private:
  ~RpcHandler() override {
    UnregisterRpcCore(core_.get());
    // 退出：让仍在跑的后台线程看到 stopping 后直接放弃，不再回 UI 线程。
    core_->stopping.store(true);
    for (auto& kv : core_->pending) {
      kv.second->canceled.store(true);
      kv.second->callback = nullptr;
    }
    core_->pending.clear();
  }

  std::shared_ptr<RpcCore> core_ = std::make_shared<RpcCore>();
};

}  // namespace

// R2-A10：清空所有活跃 RPC 会话缓存的 token，并递增 epoch（切服后旧服务端的
// 迟到响应不会回写/清掉新 token）。登出场景已由 RpcDoneTask 就地清理；
// 该入口供 XingYu.Main 在 /xyl/config/set 检测到服务端地址变化后调用。
void ClearRpcToken() {
  std::vector<std::shared_ptr<RpcCore>> cores;
  {
    std::lock_guard<std::mutex> lock(g_rpc_core_registry_mutex);
    for (auto it = g_rpc_core_registry.begin(); it != g_rpc_core_registry.end();) {
      if (auto core = it->lock()) {
        cores.push_back(core);
        ++it;
      } else {
        it = g_rpc_core_registry.erase(it);
      }
    }
  }
  for (auto& core : cores) {
    std::lock_guard<std::mutex> lock(core->token_mutex);
    core->token.clear();
    ++core->token_epoch;
  }
}

CefMessageRouterConfig MakeRouterConfig() {
  CefMessageRouterConfig config;
  config.js_query_function = "xylRpc";
  config.js_cancel_function = "xylRpcCancel";
  return config;
}

std::unique_ptr<CefMessageRouterBrowserSide::Handler> CreateRpcHandler() {
  return std::unique_ptr<CefMessageRouterBrowserSide::Handler>(new RpcHandler());
}

}  // namespace xyl

// 纯 C 导出（声明见 xy_cef.h）：XingYu.Main 保存服务端地址后清 token，
// 避免业务层为了调用而 include xyl_rpc.h（该头引入 CEF 类型）。
extern "C" __declspec(dllexport) void xycef_clear_rpc_token() {
  xyl::ClearRpcToken();
}
