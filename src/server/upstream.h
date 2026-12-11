// upstream.h —— Mojang 上游 HTTP(S) 拉取（WinHTTP）
// 职责：给定完整 URL 取回响应正文；负责超时、非 200 判定、错误文本。
// 说明：Windows 7 自带的 winhttp.dll(6.1.7600) 不支持 TLS 1.2，
//       访问https 上游会遇到 12175 SECURE_FAILURE；此时按调用方许可回退到 http 明文
//       （上游是公开只读元数据，不涉及凭据）。
#pragma once

#include <cstddef>
#include <string>

namespace xyl {

struct UpstreamResult {
  bool ok = false;      // 传输成功且 HTTP 200
  int httpStatus = 0;   // HTTP 状态码，0 表示未拿到响应
  std::string body;     // 响应正文（ok 时有效）
  std::string error;    // 失败原因（人类可读）
  bool usedPlainFallback = false;  // 是否走了 http 明文回退
};

// timeoutMs：连接/发送/接收超时；maxBytes：正文上限。
// allowPlainFallback：https 因 TLS 不可用失败时，是否允许改走 http 重试。
UpstreamResult HttpGetUrl(const std::string& url, int timeoutMs, size_t maxBytes,
                          bool allowPlainFallback);

}  // namespace xyl
