// common.h —— 通用基础工具（无业务语义）
// 职责：日志、时间格式化、字符串处理、宽窄字符转换、文件读写、exe 目录定位。
// 所有路径对外一律使用 UTF-8 字符串，内部转宽字符调用 Win32 API。
#pragma once

#include <cstdint>
#include <string>

namespace xyl {

// ---- 编码转换 ----
std::wstring Utf8ToWide(const std::string& s);
std::string WideToUtf8(const std::wstring& s);

// ---- 时间 ----
uint64_t NowUnixSeconds();          // 当前 UTC 时间戳（秒）
std::string NowStamp();             // "2026-12-07 17:54:11" 本地时间
std::string HttpDateNow();          // RFC 1123 GMT，用于 Date 响应头

// ---- 日志（内部加锁，多线程安全）----
void LogInfo(const std::string& msg);
void LogWarn(const std::string& msg);
void LogError(const std::string& msg);
// 访问日志：一行一条，包含方法、路径、状态码、耗时
void LogAccess(const std::string& method, const std::string& path, int status, long long ms);

// ---- 路径与文件 ----
std::string ExeDirectory();                                  // 带尾反斜杠的 exe 所在目录（UTF-8）
std::string JoinPath(const std::string& dir, const std::string& name);
std::string ParentDirectory(const std::string& path);
bool EnsureDirectory(const std::string& path);
bool FileExists(const std::string& path);
bool ReadFileBytes(const std::string& path, std::string& out);          // 二进制读全文
bool WriteFileAtomic(const std::string& path, const std::string& data); // 先写 .tmp 再替换
int64_t FileMTimeUnix(const std::string& path);                         // 失败返回 -1

// ---- 字符串 ----
std::string ToLowerAscii(std::string s);
std::string TrimAscii(const std::string& s);
bool StartsWith(const std::string& s, const std::string& prefix);
bool EndsWith(const std::string& s, const std::string& suffix);
bool StartsWithNoCase(const std::string& s, const std::string& prefix);
std::string PercentDecode(const std::string& s);   // URL 路径百分号解码
std::string JsonEscape(const std::string& s);      // 生成 JSON 字符串字面量内容（不含引号）
std::string HexEncodeLower(const uint8_t* data, size_t len);
bool ConstantTimeEquals(const std::string& a, const std::string& b);

}  // namespace xyl
