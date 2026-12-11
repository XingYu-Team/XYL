// meta.h —— 版本元数据代理（服务端代理 Mojang）
// 职责：
//   · GET /api/v1/meta/versions：拉取上游 manifest，缓存 10 分钟，重写每个版本的 url
//     为本服务地址，只保留最近 40 条，latest 原样透传。
//   · GET /api/v1/meta/version/{id}：按 id 从缓存 manifest 找上游 url，拉取原文后永久缓存，
//     包成 {"ok":true,"data":<上游原文>}。
//   · 上游失败（连不上/非 200/超时）→ 502 UPSTREAM_ERROR。
#pragma once

#include <cstdint>
#include <mutex>
#include <string>

namespace xyl {

struct MetaResponse {
  int status = 200;  // 200 / 404 / 502
  std::string body;  // 已是完整信封 JSON（version 详情里 data 内嵌上游原文）
};

class MetaService {
 public:
  MetaService(std::string cacheDir, std::string baseUrl, std::string manifestUrl);

  MetaResponse GetVersions();
  MetaResponse GetVersion(const std::string& id);

  const std::string& baseUrl() const { return baseUrl_; }

 private:
  // 取 manifest 原文（内存缓存 → 文件缓存(未过期) → 上游）。失败返回 false 并填 err。
  bool EnsureManifestLocked(std::string& raw, std::string& err);
  bool ReadOrFetchVersionLocked(const std::string& id, std::string& raw, std::string& errCode,
                                std::string& errMsg);

  std::string cacheDir_;
  std::string baseUrl_;
  std::string manifestUrl_;
  int64_t ttlSeconds_ = 600;

  mutable std::mutex mutex_;      // 保护以下缓存状态与文件访问
  std::string manifestRaw_;
  int64_t manifestFetchedAt_ = 0;
  bool manifestValid_ = false;
};

// 纯函数：把 manifest 原文重写为下游格式（供 unit 级手工验证）。
bool RewriteVersionManifest(const std::string& raw, const std::string& baseUrl, size_t keep,
                            std::string& out, std::string& err);

// 纯函数：在 manifest 原文里按 id 查上游 url。
bool FindVersionUrlById(const std::string& raw, const std::string& id, std::string& url);

// 版本 id 是否安全（防止路径穿越）
bool IsSafeVersionId(const std::string& id);

}  // namespace xyl
