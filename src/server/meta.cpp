// meta.cpp —— 版本元数据代理实现
// 职责：见 meta.h。上游大 JSON 一律原文字节透传，仅做三件事：
//   1) 扫描定位 versions 数组并裁剪到最近 40 条；
//   2) 把每个条目的 url 字段替换为本服务地址；
//   3) 其余字段（含 latest）原文字节透传。
#include "meta.h"

#include "common.h"
#include "json.h"
#include "upstream.h"

namespace xyl {
namespace {

// 保留上限。原先为 40 条，导致 1.20.1 等较旧版本从列表中消失、
// 客户端无法在下拉框里选中（详情接口仍可取，但 UI 无从选择）。
// 改为基本不裁剪，交给客户端自行筛选。
const size_t kKeepVersions = 5000;
const size_t kMaxManifestBytes = 8 * 1024 * 1024;
const size_t kMaxVersionBytes = 8 * 1024 * 1024;

// 版本 id 只允许出现在 URL 路径段里，做最小百分号编码
std::string EncodePathSegment(const std::string& s) {
  static const char* kHex = "0123456789ABCDEF";
  std::string out;
  out.reserve(s.size());
  for (unsigned char c : s) {
    bool safe = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ||
                c == '-' || c == '_' || c == '.' || c == '~';
    if (safe) {
      out.push_back((char)c);
    } else {
      out.push_back('%');
      out.push_back(kHex[c >> 4]);
      out.push_back(kHex[c & 0x0f]);
    }
  }
  return out;
}

MetaResponse MakeError(int status, const std::string& code, const std::string& msg) {
  MetaResponse r;
  r.status = status;
  r.body = "{\"ok\":false,\"error\":{\"code\":\"" + JsonEscape(code) + "\",\"message\":\"" +
           JsonEscape(msg) + "\"}}";
  return r;
}

// 重写单个版本条目：把 "url" 的值替换为 baseUrl + "/api/v1/meta/version/" + id
bool RewriteOneEntry(const std::string& elem, const std::string& baseUrl, std::string& out) {
  size_t objStart = jscan::SkipWs(elem, 0);
  if (objStart >= elem.size() || elem[objStart] != '{') return false;
  size_t idS = 0, idE = 0, urlS = 0, urlE = 0;
  bool idIsStr = false, urlIsStr = false;
  if (!jscan::FindKeyRange(elem, objStart, "id", idS, idE, &idIsStr) || !idIsStr) return false;
  if (idE < idS + 2) return false;
  std::string id = elem.substr(idS + 1, idE - idS - 2);
  if (id.empty()) return false;
  if (!jscan::FindKeyRange(elem, objStart, "url", urlS, urlE, &urlIsStr) || !urlIsStr) return false;

  out.reserve(elem.size() + 64);
  out.append(elem, 0, urlS);
  out += "\"";
  out += baseUrl;
  out += "/api/v1/meta/version/";
  out += EncodePathSegment(id);
  out += "\"";
  out.append(elem, urlE, std::string::npos);
  return true;
}

}  // namespace

bool IsSafeVersionId(const std::string& id) {
  if (id.empty() || id.size() > 64) return false;
  for (char c : id) {
    bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ||
              c == '.' || c == '-' || c == '_' || c == '+';
    if (!ok) return false;
  }
  return true;
}

bool RewriteVersionManifest(const std::string& raw, const std::string& baseUrl, size_t keep,
                            std::string& out, std::string& err) {
  out.clear();
  err.clear();
  size_t root = jscan::SkipWs(raw, 0);
  // 容忍 BOM
  if (raw.size() >= 3 && (unsigned char)raw[0] == 0xEF && (unsigned char)raw[1] == 0xBB &&
      (unsigned char)raw[2] == 0xBF) {
    root = jscan::SkipWs(raw, 3);
  }
  if (root >= raw.size() || raw[root] != '{') {
    err = "上游 manifest 根节点不是对象";
    return false;
  }
  std::vector<jscan::Member> members;
  if (!jscan::ScanObjectMembers(raw, root, members)) {
    err = "上游 manifest 顶层扫描失败";
    return false;
  }

  out += "{";
  bool firstMember = true;
  bool sawVersions = false;
  for (const auto& m : members) {
    if (!firstMember) out += ",";
    firstMember = false;
    out += m.keyRaw;
    out += ":";
    if (m.key != "versions") {
      // latest 以及任何未知字段：原文透传
      out.append(raw, m.valStart, m.valEnd - m.valStart);
      continue;
    }
    if (raw[m.valStart] != '[') {
      err = "上游 manifest 的 versions 不是数组";
      out.clear();
      return false;
    }
    // 逐元素扫描，取前 keep 条并重写 url
    out += "[";
    size_t idx = m.valStart + 1;
    size_t kept = 0;
    bool firstElem = true;
    for (;;) {
      idx = jscan::SkipWs(raw, idx);
      if (idx >= raw.size()) {
        err = "上游 manifest 的 versions 数组未闭合";
        out.clear();
        return false;
      }
      if (raw[idx] == ']') break;
      size_t vEnd = jscan::SkipValue(raw, idx);
      if (vEnd == std::string::npos) {
        err = "上游 manifest 的版本条目扫描失败";
        out.clear();
        return false;
      }
      if (kept < keep) {
        const std::string elem = raw.substr(idx, vEnd - idx);
        std::string rewritten;
        if (!RewriteOneEntry(elem, baseUrl, rewritten)) {
          rewritten = elem;  // 结构异常则原样透传该条目
        }
        if (!firstElem) out += ",";
        firstElem = false;
        out += rewritten;
        ++kept;
      }
      idx = jscan::SkipWs(raw, vEnd);
      if (idx < raw.size() && raw[idx] == ',') {
        ++idx;
        continue;
      }
      if (idx < raw.size() && raw[idx] == ']') break;
      err = "上游 manifest 的 versions 数组分隔符非法";
      out.clear();
      return false;
    }
    out += "]";
    sawVersions = true;
  }
  out += "}";
  if (!sawVersions) {
    err = "上游 manifest 缺少 versions 数组";
    out.clear();
    return false;
  }
  return true;
}

bool FindVersionUrlById(const std::string& raw, const std::string& id, std::string& url) {
  url.clear();
  size_t root = jscan::SkipWs(raw, 0);
  if (raw.size() >= 3 && (unsigned char)raw[0] == 0xEF && (unsigned char)raw[1] == 0xBB &&
      (unsigned char)raw[2] == 0xBF) {
    root = jscan::SkipWs(raw, 3);
  }
  if (root >= raw.size() || raw[root] != '{') return false;
  std::vector<jscan::Member> members;
  if (!jscan::ScanObjectMembers(raw, root, members)) return false;
  size_t arrStart = std::string::npos;
  for (const auto& m : members) {
    if (m.key == "versions" && raw[m.valStart] == '[') {
      arrStart = m.valStart;
      break;
    }
  }
  if (arrStart == std::string::npos) return false;
  std::vector<std::pair<size_t, size_t>> elems;
  if (!jscan::ScanArrayElements(raw, arrStart, elems)) return false;
  for (const auto& e : elems) {
    size_t idS = 0, idE = 0, uS = 0, uE = 0;
    bool idIsStr = false, uIsStr = false;
    if (!jscan::FindKeyRange(raw, e.first, "id", idS, idE, &idIsStr) || !idIsStr) continue;
    if (idE < idS + 2) continue;
    if (raw.compare(idS + 1, idE - idS - 2, id) != 0) continue;
    if (!jscan::FindKeyRange(raw, e.first, "url", uS, uE, &uIsStr) || !uIsStr) continue;
    if (uE < uS + 2) continue;
    url = raw.substr(uS + 1, uE - uS - 2);
    return !url.empty();
  }
  return false;
}

MetaService::MetaService(std::string cacheDir, std::string baseUrl, std::string manifestUrl)
    : cacheDir_(std::move(cacheDir)), baseUrl_(std::move(baseUrl)),
      manifestUrl_(std::move(manifestUrl)) {
  EnsureDirectory(cacheDir_);
}

bool MetaService::EnsureManifestLocked(std::string& raw, std::string& err) {
  const int64_t now = (int64_t)NowUnixSeconds();
  // 1) 内存缓存
  if (manifestValid_ && now - manifestFetchedAt_ >= 0 && now - manifestFetchedAt_ < ttlSeconds_) {
    raw = manifestRaw_;
    return true;
  }
  // 2) 文件缓存（未过期）
  const std::string path = JoinPath(cacheDir_, "version_manifest.json");
  const int64_t mtime = FileMTimeUnix(path);
  if (mtime > 0 && now - mtime >= 0 && now - mtime < ttlSeconds_) {
    std::string fileRaw;
    if (ReadFileBytes(path, fileRaw) && !fileRaw.empty()) {
      manifestRaw_ = fileRaw;
      manifestFetchedAt_ = mtime;
      manifestValid_ = true;
      raw = manifestRaw_;
      LogInfo("manifest 命中文件缓存（" + std::to_string((long long)(now - mtime)) + "s 前）");
      return true;
    }
  }
  // 3) 上游
  UpstreamResult up = HttpGetUrl(manifestUrl_, 30000, kMaxManifestBytes, true);
  if (!up.ok) {
    err = "拉取上游 manifest 失败: " + up.error;
    manifestValid_ = false;
    return false;
  }
  if (up.body.empty()) {
    err = "上游 manifest 正文为空";
    manifestValid_ = false;
    return false;
  }
  manifestRaw_ = up.body;
  manifestFetchedAt_ = (int64_t)NowUnixSeconds();
  manifestValid_ = true;
  raw = manifestRaw_;
  if (!WriteFileAtomic(path, up.body)) {
    LogWarn("写入 manifest 缓存失败: " + path);
  } else {
    LogInfo("manifest 已刷新并缓存 " + std::to_string((unsigned long long)up.body.size()) + " 字节");
  }
  return true;
}

MetaResponse MetaService::GetVersions() {
  std::lock_guard<std::mutex> guard(mutex_);
  std::string raw;
  std::string err;
  if (!EnsureManifestLocked(raw, err)) {
    LogError(err);
    return MakeError(502, "UPSTREAM_ERROR", err);
  }
  std::string rewritten;
  if (!RewriteVersionManifest(raw, baseUrl_, kKeepVersions, rewritten, err)) {
    LogError("manifest 重写失败: " + err);
    return MakeError(502, "UPSTREAM_ERROR", "上游元数据格式异常: " + err);
  }
  MetaResponse r;
  r.status = 200;
  r.body = "{\"ok\":true,\"data\":" + rewritten + "}";
  return r;
}

bool MetaService::ReadOrFetchVersionLocked(const std::string& id, std::string& raw,
                                           std::string& errCode, std::string& errMsg) {
  const std::string path = JoinPath(cacheDir_, "version_" + id + ".json");
  // 永久缓存优先：命中即不回源
  if (FileExists(path)) {
    std::string cached;
    if (ReadFileBytes(path, cached) && !cached.empty()) {
      raw = cached;
      return true;
    }
    LogWarn("版本缓存读取失败，回源: " + path);
  }

  std::string manifest;
  std::string merr;
  if (!EnsureManifestLocked(manifest, merr)) {
    errCode = "UPSTREAM_ERROR";
    errMsg = merr;
    return false;
  }
  std::string upstreamUrl;
  if (!FindVersionUrlById(manifest, id, upstreamUrl)) {
    errCode = "NOT_FOUND";
    errMsg = "版本不存在: " + id;
    return false;
  }
  if (upstreamUrl.compare(0, 8, "https://") != 0 && upstreamUrl.compare(0, 7, "http://") != 0) {
    errCode = "UPSTREAM_ERROR";
    errMsg = "上游版本条目不是 http(s) 地址";
    return false;
  }
  UpstreamResult up = HttpGetUrl(upstreamUrl, 30000, kMaxVersionBytes, true);
  if (!up.ok) {
    errCode = "UPSTREAM_ERROR";
    errMsg = "拉取版本 " + id + " 失败: " + up.error;
    return false;
  }
  if (up.body.empty()) {
    errCode = "UPSTREAM_ERROR";
    errMsg = "版本 " + id + " 上游正文为空";
    return false;
  }
  if (!WriteFileAtomic(path, up.body)) {
    LogWarn("写入版本缓存失败: " + path);
  } else {
    LogInfo("版本 " + id + " 已缓存 " + std::to_string((unsigned long long)up.body.size()) + " 字节");
  }
  raw = std::move(up.body);
  return true;
}

MetaResponse MetaService::GetVersion(const std::string& id) {
  if (!IsSafeVersionId(id)) {
    return MakeError(404, "NOT_FOUND", "版本 id 非法: " + id);
  }
  std::lock_guard<std::mutex> guard(mutex_);
  std::string raw;
  std::string errCode;
  std::string errMsg;
  if (!ReadOrFetchVersionLocked(id, raw, errCode, errMsg)) {
    if (errCode == "NOT_FOUND") return MakeError(404, "NOT_FOUND", errMsg);
    LogError(errMsg);
    return MakeError(502, "UPSTREAM_ERROR", errMsg);
  }
  MetaResponse r;
  r.status = 200;
  r.body = "{\"ok\":true,\"data\":" + raw + "}";
  return r;
}

}  // namespace xyl
