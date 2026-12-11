// XYL 客户端 · 摘要工具（转发层，实现已迁至 API.OS.dll）
#pragma once

#include <string>

#include "../api/xy_os_client.h"

namespace xyl {

inline std::string Sha1Hex(const void* data, size_t len) {
  return XY::OS::Sha1Hex(data, len);
}

inline std::string Sha1FileHex(const std::string& path) {
  return XY::OS::Sha1FileHex(path);
}

inline std::string Sha256Hex(const void* data, size_t len) {
  return XY::OS::Sha256Hex(data, len);
}

}  // namespace xyl
