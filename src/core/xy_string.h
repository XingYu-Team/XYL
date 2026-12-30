// XYL · XY::String —— 跨模块字符串的唯一载体。
//
// 为什么是 header-only（不放进 XingYu.Core.dll 导出）：
//   /MT 静态 CRT 让每个 DLL 各持一份堆。若 String 作为"导出类"由 A.dll 构造、
//   B.dll 析构，就会用 B 的堆去释放 A 分配的内存，直接堆损坏。
//   把它做成 header-only 后，每个模块都有一份**完全相同**的内联实现：
//   按值传递时拷贝构造在**调用方**的堆上完成，析构也在调用方，天然安全。
//
// 因此规则是：可以按值或 const& 传递 XY::String，但不要跨模块长期持有
// 对方构造的对象的指针。
#pragma once

#include <cstddef>
#include <string>
#include <utility>

namespace XY {

class String {
 public:
  static constexpr std::size_t npos = static_cast<std::size_t>(-1);

  String() = default;
  String(const char* utf8) : s_(utf8 != nullptr ? utf8 : "") {}
  String(const char* utf8, std::size_t len)
      : s_(utf8 != nullptr ? std::string(utf8, len) : std::string()) {}
  String(const std::string& s) : s_(s) {}
  String(std::string&& s) noexcept : s_(std::move(s)) {}

  String(const String&) = default;
  String(String&&) noexcept = default;
  String& operator=(const String&) = default;
  String& operator=(String&&) noexcept = default;
  String& operator=(const char* utf8) {
    s_ = (utf8 != nullptr ? utf8 : "");
    return *this;
  }
  ~String() = default;

  // ---- 读取 ----
  const char* c_str() const { return s_.c_str(); }
  const char* data() const { return s_.data(); }
  std::size_t size() const { return s_.size(); }
  bool empty() const { return s_.empty(); }
  char operator[](std::size_t i) const { return s_[i]; }

  // ---- 修改 ----
  void clear() { s_.clear(); }
  String& append(const String& other) {
    s_ += other.s_;
    return *this;
  }
  String& append(const char* utf8) {
    if (utf8 != nullptr) {
      s_ += utf8;
    }
    return *this;
  }
  String& operator+=(const String& other) { return append(other); }
  String& operator+=(const char* utf8) { return append(utf8); }
  String& operator+=(char c) {
    s_ += c;
    return *this;
  }

  // ---- 比较 ----
  bool operator==(const String& other) const { return s_ == other.s_; }
  bool operator!=(const String& other) const { return s_ != other.s_; }
  bool operator<(const String& other) const { return s_ < other.s_; }

  // ---- 常用操作 ----
  String Substr(std::size_t pos, std::size_t len = npos) const {
    return String(s_.substr(pos, len));
  }
  // 未找到返回 -1
  int IndexOf(const String& needle) const {
    const std::size_t p = s_.find(needle.s_);
    return p == std::string::npos ? -1 : static_cast<int>(p);
  }
  bool StartsWith(const String& prefix) const {
    return s_.size() >= prefix.s_.size() &&
           s_.compare(0, prefix.s_.size(), prefix.s_) == 0;
  }
  bool EndsWith(const String& suffix) const {
    return s_.size() >= suffix.s_.size() &&
           s_.compare(s_.size() - suffix.s_.size(), suffix.s_.size(),
                      suffix.s_) == 0;
  }
  String ToLower() const {
    std::string t = s_;
    for (char& c : t) {
      if (c >= 'A' && c <= 'Z') {
        c = static_cast<char>(c - 'A' + 'a');
      }
    }
    return String(std::move(t));
  }

  // ---- 与 std 互操作（仅在**同一模块内**使用；跨模块请按值传 String） ----
  const std::string& ToStd() const { return s_; }
  std::string& MutableStd() { return s_; }
  static String FromStd(const std::string& s) { return String(s); }

 private:
  std::string s_;
};

inline String operator+(const String& a, const String& b) {
  String r(a);
  r += b;
  return r;
}
inline String operator+(const String& a, const char* b) {
  String r(a);
  r += b;
  return r;
}
inline String operator+(const char* a, const String& b) {
  String r(a);
  r += b;
  return r;
}

}  // namespace XY
