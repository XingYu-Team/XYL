#include "xyl_rpc.h"

#include <windows.h>

#include <string>
#include <utility>
#include <vector>

#include "include/cef_browser.h"
#include "include/cef_frame.h"
#include "xy_cef_internal.h"
#include "xyl_common.h"
#include "xyl_http.h"

namespace xyl {
namespace {

const int kHttpTimeoutMs = 15000;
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

std::string ServerBase() {
  // 统一走 API.OS：环境变量 XYL_SERVER > XYLData/Config/server.txt > 默认
  return XY::OS::ServerBase();
}

class RpcHandler : public CefMessageRouterBrowserSide::Handler {
 public:
  bool OnQuery(CefRefPtr<CefBrowser> browser,
               CefRefPtr<CefFrame> frame,
               int64 query_id,
               const CefString& request,
               bool persistent,
               CefRefPtr<Callback> callback) override {
    (void)browser;
    (void)frame;
    (void)query_id;
    (void)persistent;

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

    std::vector<std::pair<std::string, std::string>> headers;
    headers.emplace_back("Content-Type", "application/json; charset=utf-8");
    headers.emplace_back("Accept", "application/json");
    if (!token_.empty()) {
      headers.emplace_back("Authorization", "Bearer " + token_);
    }

    if (method != "GET" && method != "HEAD" && body.empty()) {
      body = "{}";
    }

    const HttpResult result =
        HttpRequest(url, method, body, headers, kHttpTimeoutMs);

    if (!result.error.empty()) {
      callback->Failure(-2, CefString(result.error));
      return true;
    }

    // 登录成功时记住 token，后续请求自动携带。
    if (path == "/api/v1/auth/login" && result.status == 200) {
      std::string t;
      if (FindNestedString(result.body, "token", t)) {
        token_ = t;
      }
    }
    if (path == "/api/v1/auth/logout") {
      token_.clear();
    }

    // 服务端原始响应正文原样交回页面，由页面按 { ok, data, error } 解析。
    callback->Success(CefString(result.body));
    return true;
  }

 private:
  std::string token_;
};

}  // namespace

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
