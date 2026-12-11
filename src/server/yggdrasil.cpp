// yggdrasil.cpp —— Yggdrasil API 实现
// 职责：见 yggdrasil.h。所有路径均在根路径下（无 /api/v1/ 前缀），
// 且响应体为 Yggdrasil 原生 JSON，不套 docs/API.md 的统一信封。
//
// 规范参考：https://yushijinhun.github.io/authlib-injector/zh/
//             Yggdrasil-服务端技术规范.html
#include "yggdrasil.h"

#include <cstddef>
#include <string>
#include <utility>

#include "auth.h"
#include "common.h"
#include "hash.h"
#include "json.h"

namespace xyl {
namespace {

const char* kImplementationName = "xyl-server";
const char* kImplementationVersion = "0.1.0";
const char* kServerName = "XYL";

// 进服会话有效期（秒）
const int64_t kSessionTtlSec = 30;
// /api/profiles/minecraft 单次最多查询的名字数
const size_t kMaxProfileQuery = 10;

// ---- 响应工具（Yggdrasil 原生格式，不走统一信封）----

void SetRawJson(HttpResponse& resp, int status, std::string body) {
  resp.status = status;
  resp.contentType = "application/json; charset=utf-8";
  resp.body = std::move(body);
}

void SetNoContent(HttpResponse& resp) {
  resp.status = 204;
  resp.contentType = "application/json; charset=utf-8";
  resp.body.clear();
}

// 规范错误体：{"error":"ForbiddenOperationException","errorMessage":"Invalid token."}
void SetYggError(HttpResponse& resp, int status, const std::string& error,
                 const std::string& message) {
  SetRawJson(resp, status, "{\"error\":\"" + JsonEscape(error) + "\",\"errorMessage\":\"" +
                               JsonEscape(message) + "\"}");
}

void SetInvalidToken(HttpResponse& resp) {
  SetYggError(resp, 403, "ForbiddenOperationException", "Invalid token.");
}

void SetInvalidCredentials(HttpResponse& resp) {
  SetYggError(resp, 403, "ForbiddenOperationException",
              "Invalid credentials. Invalid username or password.");
}

void SetIllegalArgument(HttpResponse& resp, const std::string& message) {
  SetYggError(resp, 400, "IllegalArgumentException", message);
}

void SetMethodNotAllowed(HttpResponse& resp, const std::string& path) {
  SetYggError(resp, 405, "MethodNotAllowedException", "不支持的请求方法: " + path);
}

// ---- 小工具 ----

// 角色信息（Yggdrasil profile 对象）
std::string ProfileJson(const std::string& name) {
  return "{\"id\":\"" + StripUuidDashes(OfflinePlayerUuid(name)) + "\",\"name\":\"" +
         JsonEscape(name) + "\",\"properties\":[]}";
}

// 解析请求体为 JSON 对象；失败返回 false
bool ParseBodyObject(const HttpRequest& req, JsonPtr& root) {
  if (req.body.empty()) return false;
  std::string err;
  if (!JsonParse(req.body, root, err)) return false;
  return root != nullptr && root->IsObject();
}

bool GetBoolMember(const JsonValue& obj, const char* key, bool def) {
  const JsonPtr* p = obj.Find(key);
  if (p == nullptr || !*p) return def;
  if ((*p)->type == JsonType::Bool) return (*p)->boolean;
  return def;
}

// 从 query string（不含 '?'）中取参数，值做百分号解码
std::string QueryParam(const std::string& query, const std::string& key) {
  size_t pos = 0;
  while (pos <= query.size()) {
    size_t amp = query.find('&', pos);
    if (amp == std::string::npos) amp = query.size();
    const std::string pair = query.substr(pos, amp - pos);
    const size_t eq = pair.find('=');
    if (eq != std::string::npos && pair.compare(0, eq, key) == 0 && eq == key.size()) {
      return PercentDecode(pair.substr(eq + 1));
    }
    if (amp >= query.size()) break;
    pos = amp + 1;
  }
  return std::string();
}

}  // namespace

// ------------------------------------------------------------------
// 路由分派
// ------------------------------------------------------------------
bool YggdrasilService::Handle(const HttpRequest& req, HttpResponse& resp) {
  const std::string& p = req.path;

  // authlib-injector 启动时第一件事：拉元数据
  if (p == "/") {
    HandleMetadata(req, resp);
    return true;
  }

  if (p == "/authserver/authenticate") {
    HandleAuthenticate(req, resp);
    return true;
  }
  if (p == "/authserver/refresh") {
    HandleRefresh(req, resp);
    return true;
  }
  if (p == "/authserver/validate") {
    HandleValidate(req, resp);
    return true;
  }
  if (p == "/authserver/invalidate") {
    HandleInvalidate(req, resp);
    return true;
  }
  if (p == "/authserver/signout") {
    HandleSignout(req, resp);
    return true;
  }
  if (p == "/sessionserver/session/minecraft/join") {
    HandleJoin(req, resp);
    return true;
  }
  if (p == "/sessionserver/session/minecraft/hasJoined") {
    HandleHasJoined(req, resp);
    return true;
  }
  if (p == "/api/profiles/minecraft") {
    HandleProfilesByNames(req, resp);
    return true;
  }

  static const std::string kProfilePrefix = "/sessionserver/session/minecraft/profile/";
  if (StartsWith(p, kProfilePrefix)) {
    std::string uuid = p.substr(kProfilePrefix.size());
    // 只接受单段 UUID；带多余路径的按"角色不存在"处理
    if (uuid.find('/') != std::string::npos) {
      SetNoContent(resp);
      return true;
    }
    HandleProfile(req, uuid, resp);
    return true;
  }

  return false;
}

// ------------------------------------------------------------------
// 1) GET / —— 元数据
// ------------------------------------------------------------------
void YggdrasilService::HandleMetadata(const HttpRequest& req, HttpResponse& resp) {
  if (req.method != "GET") {
    SetMethodNotAllowed(resp, req.method + " " + req.path);
    return;
  }
  // feature.non_email_login=true：允许用角色名登录（我们的账号即角色名）
  // 不输出 signaturePublickey（不做属性签名，规范允许省略）
  std::string body = "{\"meta\":{";
  body += "\"serverName\":\"" + JsonEscape(kServerName) + "\",";
  body += "\"implementationName\":\"" + JsonEscape(kImplementationName) + "\",";
  body += "\"implementationVersion\":\"" + JsonEscape(kImplementationVersion) + "\",";
  body += "\"feature.non_email_login\":true";
  body += "},\"skinDomains\":[\"*\"]}";
  SetRawJson(resp, 200, body);
}

// ------------------------------------------------------------------
// 2) POST /authserver/authenticate
// ------------------------------------------------------------------
void YggdrasilService::HandleAuthenticate(const HttpRequest& req, HttpResponse& resp) {
  if (req.method != "POST") {
    SetMethodNotAllowed(resp, req.method + " " + req.path);
    return;
  }
  JsonPtr root;
  if (!ParseBodyObject(req, root)) {
    SetIllegalArgument(resp, "请求体不是合法 JSON 对象");
    return;
  }
  std::string username;
  std::string password;
  if (!root->GetString("username", username) || !root->GetString("password", password)) {
    SetIllegalArgument(resp, "缺少字符串字段 username 或 password");
    return;
  }
  std::string clientToken;
  const bool hasClientToken = root->GetString("clientToken", clientToken) && !clientToken.empty();
  const bool requestUser = GetBoolMember(*root, "requestUser", false);

  // agent 字段仅作兼容接收（我们不区分 Minecraft/Scrolls）
  if (auth_ == nullptr) {
    SetYggError(resp, 500, "InternalServerError", "服务端未初始化账号服务");
    return;
  }

  const LoginResult lr = auth_->Login(username, password);
  if (!lr.ok) {
    if (lr.badCredentials || lr.badRequest) {
      SetInvalidCredentials(resp);
    } else {
      SetYggError(resp, 500, "InternalServerError",
                  lr.message.empty() ? "服务端内部错误" : lr.message);
    }
    return;
  }

  const std::string ct = hasClientToken ? clientToken : RandomHex(16);
  std::string body = TokenPayload(lr.username, lr.token, ct, true, requestUser);
  SetRawJson(resp, 200, body);
}

// ------------------------------------------------------------------
// 3) POST /authserver/refresh
// ------------------------------------------------------------------
void YggdrasilService::HandleRefresh(const HttpRequest& req, HttpResponse& resp) {
  if (req.method != "POST") {
    SetMethodNotAllowed(resp, req.method + " " + req.path);
    return;
  }
  JsonPtr root;
  if (!ParseBodyObject(req, root)) {
    SetIllegalArgument(resp, "请求体不是合法 JSON 对象");
    return;
  }
  std::string accessToken;
  if (!root->GetString("accessToken", accessToken) || accessToken.empty()) {
    SetIllegalArgument(resp, "缺少字符串字段 accessToken");
    return;
  }
  std::string clientToken;
  const bool hasClientToken = root->GetString("clientToken", clientToken) && !clientToken.empty();
  const bool requestUser = GetBoolMember(*root, "requestUser", false);

  // 先从共享令牌表确认归属，再吊销旧令牌、换发新令牌
  std::string username;
  {
    TokenInfo info;
    if (auth_ == nullptr || !auth_->Lookup(accessToken, info)) {
      SetInvalidToken(resp);
      return;
    }
    username = info.username;
  }
  if (username.empty()) {
    SetInvalidToken(resp);
    return;
  }

  std::string newToken;
  TokenInfo issued;
  if (auth_ == nullptr || !auth_->IssueTokenFor(username, newToken, issued)) {
    SetInvalidToken(resp);
    return;
  }
  auth_->Logout(accessToken);  // 旧令牌吊销

  const std::string ct = hasClientToken ? clientToken : RandomHex(16);
  std::string body = TokenPayload(username, newToken, ct, false, requestUser);
  SetRawJson(resp, 200, body);
}

// ------------------------------------------------------------------
// 4) validate / invalidate / signout
// ------------------------------------------------------------------
void YggdrasilService::HandleValidate(const HttpRequest& req, HttpResponse& resp) {
  if (req.method != "POST") {
    SetMethodNotAllowed(resp, req.method + " " + req.path);
    return;
  }
  JsonPtr root;
  if (!ParseBodyObject(req, root)) {
    SetIllegalArgument(resp, "请求体不是合法 JSON 对象");
    return;
  }
  std::string accessToken;
  if (!root->GetString("accessToken", accessToken) || accessToken.empty()) {
    SetIllegalArgument(resp, "缺少字符串字段 accessToken");
    return;
  }
  TokenInfo info;
  if (auth_ == nullptr || !auth_->Lookup(accessToken, info)) {
    SetInvalidToken(resp);
    return;
  }
  SetNoContent(resp);
}

void YggdrasilService::HandleInvalidate(const HttpRequest& req, HttpResponse& resp) {
  if (req.method != "POST") {
    SetMethodNotAllowed(resp, req.method + " " + req.path);
    return;
  }
  // 规范：invalidate 永远 204，无论令牌是否存在
  JsonPtr root;
  std::string accessToken;
  if (ParseBodyObject(req, root) && root->GetString("accessToken", accessToken) &&
      !accessToken.empty() && auth_ != nullptr) {
    auth_->Logout(accessToken);
  }
  SetNoContent(resp);
}

void YggdrasilService::HandleSignout(const HttpRequest& req, HttpResponse& resp) {
  if (req.method != "POST") {
    SetMethodNotAllowed(resp, req.method + " " + req.path);
    return;
  }
  JsonPtr root;
  if (!ParseBodyObject(req, root)) {
    SetIllegalArgument(resp, "请求体不是合法 JSON 对象");
    return;
  }
  std::string username;
  std::string password;
  if (!root->GetString("username", username) || !root->GetString("password", password)) {
    SetIllegalArgument(resp, "缺少字符串字段 username 或 password");
    return;
  }
  if (auth_ == nullptr || !auth_->VerifyCredentials(username, password)) {
    SetInvalidCredentials(resp);
    return;
  }
  auth_->RevokeAllForUser(username);
  SetNoContent(resp);
}

// ------------------------------------------------------------------
// 5) GET /sessionserver/session/minecraft/profile/{uuid}
// ------------------------------------------------------------------
void YggdrasilService::HandleProfile(const HttpRequest& req, const std::string& uuid,
                                     HttpResponse& resp) {
  if (req.method != "GET") {
    SetMethodNotAllowed(resp, req.method + " " + req.path);
    return;
  }
  // unsigned 参数无需处理：我们从不签名属性（properties 恒为空数组）
  std::string name;
  if (auth_ == nullptr || !auth_->FindUsernameByUuid(uuid, name)) {
    // 规范：角色不存在返回 204（不是 404）
    SetNoContent(resp);
    return;
  }
  SetRawJson(resp, 200, ProfileJson(name));
}

// ------------------------------------------------------------------
// 6) 进服会话 join / hasJoined
// ------------------------------------------------------------------
void YggdrasilService::HandleJoin(const HttpRequest& req, HttpResponse& resp) {
  if (req.method != "POST") {
    SetMethodNotAllowed(resp, req.method + " " + req.path);
    return;
  }
  JsonPtr root;
  if (!ParseBodyObject(req, root)) {
    SetIllegalArgument(resp, "请求体不是合法 JSON 对象");
    return;
  }
  std::string accessToken;
  std::string selectedProfile;
  std::string serverId;
  if (!root->GetString("accessToken", accessToken) || accessToken.empty() ||
      !root->GetString("selectedProfile", selectedProfile) || selectedProfile.empty() ||
      !root->GetString("serverId", serverId) || serverId.empty()) {
    SetIllegalArgument(resp, "缺少 accessToken / selectedProfile / serverId");
    return;
  }

  TokenInfo info;
  if (auth_ == nullptr || !auth_->Lookup(accessToken, info)) {
    SetInvalidToken(resp);
    return;
  }
  if (StripUuidDashes(selectedProfile) != StripUuidDashes(info.uuid)) {
    SetInvalidToken(resp);
    return;
  }

  const int64_t now = (int64_t)NowUnixSeconds();
  {
    std::lock_guard<std::mutex> guard(mutex_);
    PurgeSessionsLocked(now);
    Session s;
    s.accessToken = accessToken;
    s.profile = StripUuidDashes(info.uuid);
    s.expiresAt = now + kSessionTtlSec;
    sessions_[serverId] = s;
  }
  SetNoContent(resp);
}

void YggdrasilService::HandleHasJoined(const HttpRequest& req, HttpResponse& resp) {
  if (req.method != "GET") {
    SetMethodNotAllowed(resp, req.method + " " + req.path);
    return;
  }
  const std::string username = QueryParam(req.query, "username");
  const std::string serverId = QueryParam(req.query, "serverId");
  // ip 参数仅按规范接收，不做绑定校验（本机联调场景下客户端与服务端同机）
  if (username.empty() || serverId.empty()) {
    SetNoContent(resp);
    return;
  }

  const int64_t now = (int64_t)NowUnixSeconds();
  Session found;
  bool hit = false;
  {
    std::lock_guard<std::mutex> guard(mutex_);
    PurgeSessionsLocked(now);
    auto it = sessions_.find(serverId);
    if (it != sessions_.end()) {
      found = it->second;
      hit = true;
      sessions_.erase(it);  // 一次性使用
    }
  }
  if (!hit) {
    SetNoContent(resp);
    return;
  }
  if (found.profile != StripUuidDashes(OfflinePlayerUuid(username))) {
    SetNoContent(resp);
    return;
  }
  SetRawJson(resp, 200, ProfileJson(username));
}

// ------------------------------------------------------------------
// 7) POST /api/profiles/minecraft
// ------------------------------------------------------------------
void YggdrasilService::HandleProfilesByNames(const HttpRequest& req, HttpResponse& resp) {
  if (req.method != "POST") {
    SetMethodNotAllowed(resp, req.method + " " + req.path);
    return;
  }
  JsonPtr root;
  std::string err;
  if (req.body.empty() || !JsonParse(req.body, root, err) || !root ||
      root->type != JsonType::Array) {
    SetIllegalArgument(resp, "请求体必须是字符串数组");
    return;
  }
  if (root->items.size() > kMaxProfileQuery) {
    SetIllegalArgument(resp, "一次最多查询 10 个名字");
    return;
  }
  if (auth_ == nullptr) {
    SetRawJson(resp, 200, "[]");
    return;
  }

  std::string body = "[";
  bool first = true;
  for (const auto& item : root->items) {
    if (!item || !item->IsString()) continue;
    if (!auth_->UserExists(item->str)) continue;  // 不存在的名字不返回
    if (!first) body += ",";
    first = false;
    body += "{\"id\":\"" + StripUuidDashes(OfflinePlayerUuid(item->str)) + "\",\"name\":\"" +
            JsonEscape(item->str) + "\"}";
  }
  body += "]";
  SetRawJson(resp, 200, body);
}

// ------------------------------------------------------------------
// 内部
// ------------------------------------------------------------------
std::string YggdrasilService::TokenPayload(const std::string& username,
                                          const std::string& accessToken,
                                          const std::string& clientToken, bool withAvailable,
                                          bool withUser) const {
  const std::string id = StripUuidDashes(OfflinePlayerUuid(username));
  const std::string profile = "{\"id\":\"" + id + "\",\"name\":\"" + JsonEscape(username) + "\"}";
  std::string body = "{\"accessToken\":\"" + JsonEscape(accessToken) + "\",";
  body += "\"clientToken\":\"" + JsonEscape(clientToken) + "\",";
  if (withAvailable) body += "\"availableProfiles\":[" + profile + "],";
  body += "\"selectedProfile\":" + profile;
  if (withUser) body += ",\"user\":{\"id\":\"" + id + "\",\"properties\":[]}";
  body += "}";
  return body;
}

void YggdrasilService::PurgeSessionsLocked(int64_t now) {
  for (auto it = sessions_.begin(); it != sessions_.end();) {
    if (it->second.expiresAt <= now) {
      it = sessions_.erase(it);
    } else {
      ++it;
    }
  }
}

}  // namespace xyl
