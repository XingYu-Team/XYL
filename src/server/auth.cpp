// auth.cpp —— 账号与令牌实现
// 职责：见 auth.h。users.json 采用 {"version":1,"users":{name:{salt,hash,createdAt}}}。
#include "auth.h"

#include "common.h"
#include "hash.h"
#include "json.h"

namespace xyl {
namespace {

// 用户名 3–16 位，仅 [A-Za-z0-9_]
bool CharOkUsername(char c) {
  return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_';
}

}  // namespace

bool IsValidUsername(const std::string& name) {
  if (name.size() < 3 || name.size() > 16) return false;
  for (char c : name) {
    if (!CharOkUsername(c)) return false;
  }
  return true;
}

bool IsValidPassword(const std::string& pw) { return pw.size() >= 1 && pw.size() <= 64; }

bool AuthService::Init(const std::string& usersFile, std::string& err) {
  std::lock_guard<std::mutex> guard(mutex_);
  usersFile_ = usersFile;
  accounts_.clear();
  tokens_.clear();
  if (!FileExists(usersFile_)) {
    LogInfo("账号库不存在，将从空库开始: " + usersFile_);
    return true;
  }
  return LoadLocked(err);
}

bool AuthService::LoadLocked(std::string& err) {
  std::string text;
  if (!ReadFileBytes(usersFile_, text)) {
    err = "读取账号库失败: " + usersFile_;
    return false;
  }
  if (TrimAscii(text).empty()) {
    err = "账号库为空文件: " + usersFile_;
    return false;
  }
  JsonPtr root;
  std::string jerr;
  if (!JsonParse(text, root, jerr) || !root || !root->IsObject()) {
    err = "账号库不是合法 JSON: " + jerr;
    return false;
  }
  const JsonPtr* users = root->Find("users");
  if (users == nullptr || !(*users)->IsObject()) {
    err = "账号库缺少 users 对象";
    return false;
  }
  for (const auto& kv : (*users)->members) {
    if (!kv.second || !kv.second->IsObject()) continue;
    Account acc;
    kv.second->GetString("salt", acc.saltHex);
    kv.second->GetString("hash", acc.hashHex);
    long long createdAt = 0;
    if (kv.second->GetInt("createdAt", createdAt)) acc.createdAt = createdAt;
    if (acc.saltHex.empty() || acc.hashHex.empty()) {
      LogWarn("跳过格式不完整的账号记录: " + kv.first);
      continue;
    }
    accounts_[kv.first] = acc;
  }
  LogInfo("已加载账号 " + std::to_string(accounts_.size()) + " 个");
  return true;
}

bool AuthService::SaveLocked() const {
  std::string out = "{\"version\":1,\"users\":{";
  bool first = true;
  for (const auto& kv : accounts_) {
    if (!first) out += ",";
    first = false;
    out += "\"" + JsonEscape(kv.first) + "\":{";
    out += "\"salt\":\"" + JsonEscape(kv.second.saltHex) + "\",";
    out += "\"hash\":\"" + JsonEscape(kv.second.hashHex) + "\",";
    out += "\"createdAt\":" + std::to_string((long long)kv.second.createdAt);
    out += "}";
  }
  out += "}}";
  std::string dir = ParentDirectory(usersFile_);
  if (!dir.empty()) EnsureDirectory(dir);
  if (!WriteFileAtomic(usersFile_, out)) {
    LogError("写入账号库失败: " + usersFile_);
    return false;
  }
  return true;
}

LoginResult AuthService::Login(const std::string& username, const std::string& password) {
  LoginResult r;
  r.username = username;

  if (!IsValidUsername(username)) {
    r.badRequest = true;
    r.message = "用户名需为 3-16 位，仅允许字母、数字和下划线";
    return r;
  }
  if (!IsValidPassword(password)) {
    r.badRequest = true;
    r.message = "密码长度需为 1-64 位";
    return r;
  }

  std::lock_guard<std::mutex> guard(mutex_);

  auto it = accounts_.find(username);
  if (it == accounts_.end()) {
    // 自动注册（离线模式语义）
    Account acc;
    acc.saltHex = RandomHex(16);  // 16 字节随机 → 32 位 hex
    acc.hashHex = PasswordHashHex(acc.saltHex, password);
    acc.createdAt = (int64_t)NowUnixSeconds();
    accounts_[username] = acc;
    if (!SaveLocked()) {
      accounts_.erase(username);
      r.internalError = true;
      r.message = "账号入库失败";
      return r;
    }
    LogInfo("自动注册新用户: " + username);
  } else {
    const std::string expect = PasswordHashHex(it->second.saltHex, password);
    if (!ConstantTimeEquals(expect, it->second.hashHex)) {
      r.badCredentials = true;
      r.message = "用户名或密码错误";
      return r;
    }
  }

  const std::string uuid = OfflinePlayerUuid(username);
  // 64 位小写 hex token（32 字节随机）
  const std::string token = RandomHex(32);
  TokenInfo info;
  info.username = username;
  info.uuid = uuid;
  info.issuedAt = (int64_t)NowUnixSeconds();
  tokens_[token] = info;

  r.ok = true;
  r.uuid = uuid;
  r.token = token;
  r.accessToken = token;
  return r;
}

bool AuthService::Lookup(const std::string& token, TokenInfo& info) const {
  if (token.empty()) return false;
  std::lock_guard<std::mutex> guard(mutex_);
  auto it = tokens_.find(token);
  if (it == tokens_.end()) return false;
  info = it->second;
  return true;
}

bool AuthService::Logout(const std::string& token) {
  std::lock_guard<std::mutex> guard(mutex_);
  return tokens_.erase(token) > 0;
}

size_t AuthService::UserCount() const {
  std::lock_guard<std::mutex> guard(mutex_);
  return accounts_.size();
}

// ---------------- Yggdrasil 侧 ----------------

bool AuthService::IssueTokenFor(const std::string& username, std::string& tokenOut,
                                TokenInfo& out) {
  tokenOut.clear();
  if (username.empty()) return false;
  std::lock_guard<std::mutex> guard(mutex_);
  if (accounts_.find(username) == accounts_.end()) return false;
  const std::string token = RandomHex(32);  // 64 位小写 hex
  TokenInfo info;
  info.username = username;
  info.uuid = OfflinePlayerUuid(username);
  info.issuedAt = (int64_t)NowUnixSeconds();
  tokens_[token] = info;
  tokenOut = token;
  out = info;
  return true;
}

bool AuthService::UserExists(const std::string& username) const {
  std::lock_guard<std::mutex> guard(mutex_);
  return accounts_.find(username) != accounts_.end();
}

bool AuthService::VerifyCredentials(const std::string& username, const std::string& password) const {
  if (!IsValidUsername(username) || !IsValidPassword(password)) return false;
  std::lock_guard<std::mutex> guard(mutex_);
  auto it = accounts_.find(username);
  if (it == accounts_.end()) return false;
  const std::string expect = PasswordHashHex(it->second.saltHex, password);
  return ConstantTimeEquals(expect, it->second.hashHex);
}

size_t AuthService::RevokeAllForUser(const std::string& username) {
  std::lock_guard<std::mutex> guard(mutex_);
  size_t n = 0;
  for (auto it = tokens_.begin(); it != tokens_.end();) {
    if (it->second.username == username) {
      it = tokens_.erase(it);
      ++n;
    } else {
      ++it;
    }
  }
  return n;
}

bool AuthService::FindUsernameByUuid(const std::string& uuid, std::string& username) const {
  const std::string want = StripUuidDashes(uuid);
  if (want.empty()) return false;
  std::lock_guard<std::mutex> guard(mutex_);
  for (const auto& kv : accounts_) {
    if (StripUuidDashes(OfflinePlayerUuid(kv.first)) == want) {
      username = kv.first;
      return true;
    }
  }
  return false;
}

}  // namespace xyl
