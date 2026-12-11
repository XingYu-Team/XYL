// json.h —— 最小 JSON 支持
// 职责：
//   1) 轻量 DOM 解析（只用于服务端自己的小对象：login 请求体、server.json、users.json）；
//   2) 原文扫描器（jscan_*）：对上游大 JSON 做结构化定位而不构建 DOM，
//      用于「透传原文 + 最小字符串替换 + 裁剪数组」，避免完整解析 Mojang manifest。
#pragma once

#include <cstddef>
#include <memory>
#include <string>
#include <utility>
#include <vector>

namespace xyl {

// ------------------------------------------------------------------
// 1) 轻量 DOM
// ------------------------------------------------------------------
enum class JsonType { Null, Bool, Number, String, Array, Object };

struct JsonValue;
using JsonPtr = std::shared_ptr<JsonValue>;

struct JsonValue {
  JsonType type = JsonType::Null;
  bool boolean = false;
  double number = 0.0;
  std::string str;                                       // 字符串值（UTF-8，已解转义）
  std::vector<JsonPtr> items;                            // 数组
  std::vector<std::pair<std::string, JsonPtr>> members;  // 对象（保持原顺序）

  bool IsObject() const { return type == JsonType::Object; }
  bool IsString() const { return type == JsonType::String; }
  bool IsNumber() const { return type == JsonType::Number; }
  // 取对象成员，不存在返回 nullptr
  const JsonPtr* Find(const std::string& key) const;
  // 取字符串成员，缺失或类型不符返回 false
  bool GetString(const std::string& key, std::string& out) const;
  // 取数字成员（整数语义），缺失或类型不符返回 false
  bool GetInt(const std::string& key, long long& out) const;
};

// 解析整段文本；失败返回 false 并填充 err。
bool JsonParse(const std::string& text, JsonPtr& out, std::string& err);

// ------------------------------------------------------------------
// 2) 原文扫描器（不构建 DOM，返回原文字节偏移）
// ------------------------------------------------------------------
namespace jscan {

size_t SkipWs(const std::string& s, size_t i);
// i 必须指向 '"'，返回该字符串之后（右引号之后）的位置；失败返回 npos。
size_t SkipString(const std::string& s, size_t i);
// 跳过一个完整值（对象/数组/字符串/数字/字面量），返回其结束位置（不含）；失败返回 npos。
size_t SkipValue(const std::string& s, size_t i);

struct Member {
  std::string keyRaw;    // 含引号的原始 key 切片，可直接回写
  std::string key;       // 解码后的 key（仅处理常见转义）
  size_t valStart = 0;   // 值原文起始
  size_t valEnd = 0;     // 值原文结束（不含）
};

// 遍历 objStart 指向的 '{' 所构成对象的第一层成员。
bool ScanObjectMembers(const std::string& s, size_t objStart, std::vector<Member>& out);

// 遍历 arrStart 指向的 '[' 所构成数组的第一层元素，返回每个元素的原文区间。
bool ScanArrayElements(const std::string& s, size_t arrStart,
                       std::vector<std::pair<size_t, size_t>>& out);

// 在 objStart 指向的对象里取某个键的原文区间（value 原文，不含前后空白）。
bool FindKeyRange(const std::string& s, size_t objStart, const std::string& key,
                  size_t& valStart, size_t& valEnd, bool* isString);

}  // namespace jscan

}  // namespace xyl
