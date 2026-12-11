// yggdrasil.h —— Yggdrasil API（Minecraft 外置登录规范）实现
// 职责：
//   · 为 authlib-injector 提供元数据、认证、令牌、角色、进服会话等根路径接口；
//   · 与 /api/v1/auth/* 共用同一套账号库与内存令牌表（Client 登录拿到的 token
//     可直接作为 MC 的 --accessToken 使用）；
//   · 仅内存维护 "serverId → 待验证会话"，30 秒过期。
//
// 契约差异提醒：本模块的响应体是 Yggdrasil 原生 JSON（不套 {ok,data} 信封），
// 因此直接写 resp.body，不使用 SetJsonOk / SetJsonError。
#pragma once

#include <cstdint>
#include <map>
#include <mutex>
#include <string>

#include "http.h"

namespace xyl {

class AuthService;
struct TokenInfo;

class YggdrasilService {
 public:
  // 必须在调用 Handle 之前完成绑定（指向 AppContext 内的 AuthService）
  void Bind(AuthService* auth) { auth_ = auth; }

  // 若 req.path 命中 Yggdrasil 接口则处理并返回 true；否则返回 false 交由上层继续路由。
  bool Handle(const HttpRequest& req, HttpResponse& resp);

 private:
  // GET / —— authlib-injector 启动时第一件事
  void HandleMetadata(const HttpRequest& req, HttpResponse& resp);
  void HandleAuthenticate(const HttpRequest& req, HttpResponse& resp);
  void HandleRefresh(const HttpRequest& req, HttpResponse& resp);
  void HandleValidate(const HttpRequest& req, HttpResponse& resp);
  void HandleInvalidate(const HttpRequest& req, HttpResponse& resp);
  void HandleSignout(const HttpRequest& req, HttpResponse& resp);
  void HandleProfile(const HttpRequest& req, const std::string& uuid, HttpResponse& resp);
  void HandleJoin(const HttpRequest& req, HttpResponse& resp);
  void HandleHasJoined(const HttpRequest& req, HttpResponse& resp);
  void HandleProfilesByNames(const HttpRequest& req, HttpResponse& resp);

  // 组装 "accessToken/clientToken/[availableProfiles]/selectedProfile/[user]" 响应体
  std::string TokenPayload(const std::string& username, const std::string& accessToken,
                           const std::string& clientToken, bool withAvailable,
                           bool withUser) const;

  void PurgeSessionsLocked(int64_t now);

  struct Session {
    std::string accessToken;
    std::string profile;  // 无符号 UUID（小写）
    int64_t expiresAt = 0;
  };

  AuthService* auth_ = nullptr;
  mutable std::mutex mutex_;
  std::map<std::string, Session> sessions_;  // key = serverId
};

}  // namespace xyl
