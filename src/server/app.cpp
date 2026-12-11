// app.cpp —— 路由与服务装配实现
// 职责：见 app.h。所有路径/字段名/错误码严格按 docs/API.md 字面实现。
#include "app.h"

#include <windows.h>

#include <atomic>
#include <cstdio>
#include <memory>
#include <string>

#include "auth.h"
#include "common.h"
#include "http.h"
#include "json.h"
#include "meta.h"
#include "yggdrasil.h"

namespace xyl {
namespace {

const char* kServerVersion = "0.1.0";
const char* kManifestUrl = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";

std::atomic<bool> g_stopRequested{false};

BOOL WINAPI ConsoleCtrlHandler(DWORD ctrlType) {
  switch (ctrlType) {
    case CTRL_C_EVENT:
    case CTRL_BREAK_EVENT:
    case CTRL_CLOSE_EVENT:
    case CTRL_SHUTDOWN_EVENT:
    case CTRL_LOGOFF_EVENT:
      g_stopRequested.store(true);
      return TRUE;
    default:
      return FALSE;
  }
}

// 从 Authorization: Bearer <token> 取 token
bool ExtractBearer(const HttpRequest& req, std::string& token) {
  token.clear();
  const std::string h = req.GetHeader("authorization");
  if (h.empty()) return false;
  if (!StartsWithNoCase(h, "bearer ")) return false;
  token = TrimAscii(h.substr(7));
  return !token.empty();
}

// 所有路由共享的应用上下文
struct AppContext {
  AuthService auth;
  // Yggdrasil（外置登录）服务：与 auth 共用同一套账号库与令牌表
  YggdrasilService ygg;
  std::unique_ptr<MetaService> meta;
  std::string baseUrl;
  int64_t startedAt = 0;
};

bool MethodIs(const HttpRequest& req, const char* m) { return req.method == m; }

void HandleHealth(AppContext& ctx, const HttpRequest& req, HttpResponse& resp) {
  if (!MethodIs(req, "GET")) {
    SetJsonError(resp, 404, "NOT_FOUND", "路径不存在: " + req.method + " " + req.path);
    return;
  }
  const int64_t uptime = (int64_t)NowUnixSeconds() - ctx.startedAt;
  std::string data = "{\"server\":\"xyl\",\"version\":\"";
  data += kServerVersion;
  data += "\",\"uptimeSec\":";
  data += std::to_string(uptime >= 0 ? uptime : 0);
  data += "}";
  SetJsonOk(resp, data);
}

void HandleLogin(AppContext& ctx, const HttpRequest& req, HttpResponse& resp) {
  if (!MethodIs(req, "POST")) {
    SetJsonError(resp, 404, "NOT_FOUND", "路径不存在: " + req.method + " " + req.path);
    return;
  }
  JsonPtr root;
  std::string jerr;
  if (!JsonParse(req.body, root, jerr) || !root || !root->IsObject()) {
    SetJsonError(resp, 400, "BAD_REQUEST", "请求体不是合法 JSON 对象");
    return;
  }
  std::string username;
  std::string password;
  if (!root->GetString("username", username) || !root->GetString("password", password)) {
    SetJsonError(resp, 400, "BAD_REQUEST", "缺少字符串字段 username 或 password");
    return;
  }

  LoginResult lr = ctx.auth.Login(username, password);
  if (lr.ok) {
    std::string data = "{\"token\":\"" + lr.token + "\",\"uuid\":\"" + lr.uuid +
                       "\",\"username\":\"" + JsonEscape(lr.username) + "\",\"accessToken\":\"" +
                       lr.accessToken + "\",\"userType\":\"legacy\"}";
    SetJsonOk(resp, data);
    return;
  }
  if (lr.badRequest) {
    SetJsonError(resp, 400, "BAD_REQUEST", lr.message);
  } else if (lr.badCredentials) {
    SetJsonError(resp, 401, "BAD_CREDENTIALS", "用户名或密码错误");
  } else {
    SetJsonError(resp, 500, "INTERNAL", lr.message.empty() ? "服务端内部错误" : lr.message);
  }
}

void HandleMe(AppContext& ctx, const HttpRequest& req, HttpResponse& resp) {
  if (!MethodIs(req, "GET")) {
    SetJsonError(resp, 404, "NOT_FOUND", "路径不存在: " + req.method + " " + req.path);
    return;
  }
  std::string token;
  TokenInfo info;
  if (!ExtractBearer(req, token) || !ctx.auth.Lookup(token, info)) {
    SetJsonError(resp, 401, "UNAUTHORIZED", "token 缺失、格式错或已失效");
    return;
  }
  std::string data = "{\"username\":\"" + JsonEscape(info.username) + "\",\"uuid\":\"" + info.uuid +
                     "\",\"issuedAt\":" + std::to_string((long long)info.issuedAt) + "}";
  SetJsonOk(resp, data);
}

void HandleLogout(AppContext& ctx, const HttpRequest& req, HttpResponse& resp) {
  if (!MethodIs(req, "POST")) {
    SetJsonError(resp, 404, "NOT_FOUND", "路径不存在: " + req.method + " " + req.path);
    return;
  }
  std::string token;
  TokenInfo info;
  if (!ExtractBearer(req, token) || !ctx.auth.Lookup(token, info)) {
    SetJsonError(resp, 401, "UNAUTHORIZED", "token 缺失、格式错或已失效");
    return;
  }
  ctx.auth.Logout(token);
  SetJsonOk(resp, "{\"loggedOut\":true}");
}

void HandleMetaVersions(AppContext& ctx, const HttpRequest& req, HttpResponse& resp) {
  if (!MethodIs(req, "GET")) {
    SetJsonError(resp, 404, "NOT_FOUND", "路径不存在: " + req.method + " " + req.path);
    return;
  }
  MetaResponse mr = ctx.meta->GetVersions();
  resp.status = mr.status;
  resp.contentType = "application/json; charset=utf-8";
  resp.body = std::move(mr.body);
}

void HandleMetaVersion(AppContext& ctx, const HttpRequest& req, const std::string& id,
                       HttpResponse& resp) {
  if (!MethodIs(req, "GET")) {
    SetJsonError(resp, 404, "NOT_FOUND", "路径不存在: " + req.method + " " + req.path);
    return;
  }
  MetaResponse mr = ctx.meta->GetVersion(id);
  resp.status = mr.status;
  resp.contentType = "application/json; charset=utf-8";
  resp.body = std::move(mr.body);
}

void Route(AppContext& ctx, const HttpRequest& req, HttpResponse& resp) {
  const std::string& p = req.path;

  // Yggdrasil API：全部位于根路径（无 /api/v1 前缀），命中即返回
  if (ctx.ygg.Handle(req, resp)) return;

  if (p == "/api/v1/health") return HandleHealth(ctx, req, resp);
  if (p == "/api/v1/auth/login") return HandleLogin(ctx, req, resp);
  if (p == "/api/v1/auth/me") return HandleMe(ctx, req, resp);
  if (p == "/api/v1/auth/logout") return HandleLogout(ctx, req, resp);
  if (p == "/api/v1/meta/versions") return HandleMetaVersions(ctx, req, resp);

  static const std::string kVersionPrefix = "/api/v1/meta/version/";
  if (StartsWith(p, kVersionPrefix)) {
    const std::string id = p.substr(kVersionPrefix.size());
    if (id.empty() || id.find('/') != std::string::npos) {
      SetJsonError(resp, 404, "NOT_FOUND", "版本不存在: " + id);
      return;
    }
    return HandleMetaVersion(ctx, req, id, resp);
  }

  SetJsonError(resp, 404, "NOT_FOUND", "路径不存在: " + p);
}

}  // namespace

bool LoadServerConfig(const std::string& exeDir, ServerConfig& cfg, std::string& err) {
  err.clear();
  cfg.bind = "127.0.0.1";
  cfg.port = 7010;
  const std::string path = JoinPath(exeDir, "server.json");
  if (!FileExists(path)) {
    LogInfo("未找到 server.json，使用默认配置 127.0.0.1:7010");
    return true;
  }
  std::string text;
  if (!ReadFileBytes(path, text)) {
    err = "读取 server.json 失败";
    return false;
  }
  JsonPtr root;
  std::string jerr;
  if (!JsonParse(text, root, jerr) || !root || !root->IsObject()) {
    err = "server.json 不是合法 JSON 对象: " + jerr;
    return false;
  }
  long long port = 0;
  if (root->GetInt("port", port)) {
    if (port >= 1 && port <= 65535) {
      cfg.port = (uint16_t)port;
    } else {
      LogWarn("server.json 的 port 越界，回退默认 7010");
    }
  }
  std::string bind;
  if (root->GetString("bind", bind) && !bind.empty()) {
    cfg.bind = bind;
  }
  LogInfo("已加载 server.json: bind=" + cfg.bind + " port=" + std::to_string(cfg.port));
  return true;
}

int RunServer() {
  const std::string exeDir = ExeDirectory();
  if (exeDir.empty()) {
    LogError("无法定位 exe 所在目录");
    return 1;
  }
  LogInfo("运行目录: " + exeDir);

  ServerConfig cfg;
  std::string cfgerr;
  if (!LoadServerConfig(exeDir, cfg, cfgerr)) {
    LogWarn(cfgerr + "，改用默认配置继续");
    cfg.bind = "127.0.0.1";
    cfg.port = 7010;
  }

  const std::string cacheDir = JoinPath(exeDir, "cache");
  if (!EnsureDirectory(cacheDir)) {
    LogWarn("创建缓存目录失败（元数据缓存可能不可用）: " + cacheDir);
  }

  AppContext ctx;
  ctx.startedAt = (int64_t)NowUnixSeconds();
  // 下游重写用的地址：bind 为通配时回落到 127.0.0.1（与契约示例一致）
  const std::string rewriteHost =
      (cfg.bind.empty() || cfg.bind == "0.0.0.0" || cfg.bind == "::") ? std::string("127.0.0.1")
                                                                     : cfg.bind;
  ctx.baseUrl = "http://" + rewriteHost + ":" + std::to_string(cfg.port);
  ctx.meta = std::make_unique<MetaService>(cacheDir, ctx.baseUrl, kManifestUrl);

  std::string autherr;
  if (!ctx.auth.Init(JoinPath(exeDir, "users.json"), autherr)) {
    LogError("账号库初始化失败: " + autherr);
    return 1;
  }
  ctx.ygg.Bind(&ctx.auth);

  ::SetConsoleCtrlHandler(ConsoleCtrlHandler, TRUE);

  HttpServer server;
  if (!server.Start(cfg.bind, cfg.port, [&ctx](const HttpRequest& req, HttpResponse& resp) {
        Route(ctx, req, resp);
      })) {
    LogError("HTTP 服务启动失败（端口可能被占用）");
    return 1;
  }
  LogInfo("xyl_server 就绪，重写基址 " + ctx.baseUrl);

  while (!g_stopRequested.load()) {
    ::Sleep(100);
  }
  LogInfo("收到退出信号，正在关闭...");
  server.Stop();
  LogInfo("已退出");
  return 0;
}

}  // namespace xyl
