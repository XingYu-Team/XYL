// XYL 客户端 · 基础工具（转发层）
//
// 实现已迁至 API.OS.dll。这里保留原有函数名，内部转调 XY::OS，
// 使上层业务代码无需改动。
#pragma once

#include <string>
#include <vector>

#include "../api/xy_os_client.h"

namespace xyl {

inline std::string WideToUtf8(const std::wstring& w) {
  return XY::OS::WideToUtf8(w);
}

inline std::wstring Utf8ToWide(const std::string& s) {
  return XY::OS::Utf8ToWide(s);
}

inline std::string ExeDir() { return XY::OS::ExeDir(); }

inline std::string JoinPath(const std::string& dir, const std::string& name) {
  return XY::OS::JoinPath(dir, name);
}

// 返回静态字符串，调用方不得释放
inline const char* MimeForExtension(const std::string& ext_lower) {
  return xyos_mime_for_ext(ext_lower.c_str());
}

inline bool ReadFileBytes(const std::string& path, std::vector<char>& out) {
  return XY::OS::ReadFileBytes(path, out);
}

}  // namespace xyl
