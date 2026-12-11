// auth.h —— 账号与令牌
// 职责：
//   · users.json 的加载/保存（存 salt + sha256(salt_hex+password)，绝不存明文）
//   · 登录语义：用户不存在自动注册；存在则校验密码
//   · 内存令牌表（进程重启即失效，符合契约"重启后失效即可"）
//   · 离线 UUID：Java UUID.nameUUIDFromBytes("OfflinePlayer:"+name)
#pragma once

#include <cstdint>
#include <map>
#include <mutex>
#include <string>

namespace xyl {

// 用户名/密码合法性（契约第 2 节）
bool IsValidUsername(const std::string& name);
bool IsValidPassword(const std::string& pw);

struct LoginResult {
  bool ok = false;
  bool badRequest = false;   // 参数不合法 → 400 BAD_REQUEST
  bool badCredentials = false;  // 用户名/密码错误 → 401 BAD_CREDENTIALS
  bool internalError = false;   // 落盘失败等 → 500 INTERNAL
  std::string message;
  std::string username;
  std::string uuid;
  std::string token;
  std::string accessToken;
};

struct TokenInfo {
  std::string username;
  std::string uuid;
  int64_t issuedAt = 0;
};

class AuthService {
 public:
  // usersFile：accounts.json 的绝对路径。文件不存在视为空库（不是错误）。
  bool Init(const std::string& usersFile, std::string& err);

  LoginResult Login(const std::string& username, const std::string& password);

  // 校验 token；成功填充 info
  bool Lookup(const std::string& token, TokenInfo& info) const;

  // 注销；返回该 token 之前是否存在
  bool Logout(const std::string& token);

  size_t UserCount() const;

  // ---------------- Yggdrasil 侧（与 /api/v1/auth/* 共用同一套账号与令牌表） ----------------

  // 为已存在用户签发新 token（不校验密码，调用方自行完成认证语义）。
  // 用户不存在返回 false。成功后 out 填充 username/uuid/issuedAt。
  bool IssueTokenFor(const std::string& username, std::string& tokenOut, TokenInfo& out);

  // 用户是否已注册
  bool UserExists(const std::string& username) const;

  // 校验密码但对不存在的用户返回 false（不自动注册，签名登出用）
  bool VerifyCredentials(const std::string& username, const std::string& password) const;

  // 吊销该用户全部 token，返回吊销数量（signout 用）
  size_t RevokeAllForUser(const std::string& username);

  // 由无符号/带符号 UUID 反查角色名（大小写与横线均不敏感）。找不到返回 false。
  bool FindUsernameByUuid(const std::string& uuid, std::string& username) const;

 private:
  bool LoadLocked(std::string& err);
  bool SaveLocked() const;

  struct Account {
    std::string saltHex;
    std::string hashHex;
    int64_t createdAt = 0;
  };

  std::string usersFile_;
  mutable std::mutex mutex_;
  std::map<std::string, Account> accounts_;
  std::map<std::string, TokenInfo> tokens_;
};

}  // namespace xyl
