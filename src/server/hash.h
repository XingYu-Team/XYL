// hash.h —— 摘要算法（自实现，零第三方库）
// 职责：MD5（离线 UUID）、SHA-256（密码存储）、随机字节（token）。
#pragma once

#include <cstdint>
#include <string>
#include <vector>

namespace xyl {

// 原始 MD5，输出 16 字节
void Md5Raw(const void* data, size_t len, uint8_t out[16]);
std::string Md5Hex(const std::string& data);

// 原始 SHA-256，输出 32 字节
void Sha256Raw(const void* data, size_t len, uint8_t out[32]);
std::string Sha256Hex(const std::string& data);

// Java UUID.nameUUIDFromBytes(("OfflinePlayer:" + name).getBytes(UTF_8))
// 返回 "8-4-4-4-12" 带横线小写形式。
std::string OfflinePlayerUuid(const std::string& username);

// 去掉 UUID 横线并转小写——Yggdrasil 对外一律使用无符号 UUID。
std::string StripUuidDashes(const std::string& uuid);

// 密码存储摘要：sha256_hex(salt_hex + password)
std::string PasswordHashHex(const std::string& saltHex, const std::string& password);

// 密码学无关但需要足够不可预测的随机字节（token / salt 用）
std::vector<uint8_t> RandomBytes(size_t n);
std::string RandomHex(size_t bytes);

}  // namespace xyl
