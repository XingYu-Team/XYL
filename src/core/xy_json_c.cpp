// XYL · XingYu.Core.dll —— JSON C 接口实现
//
// 所有权模型：
//   xyjson_parse 产出的根节点由本模块的保活表（map）持有，调用方拿到的
//   void* 实际是 JsonValue*；xyjson_free 时从保活表移除并随之释放整棵树。
//   find/at 返回的指针借用父节点，不做二次持有 —— 父句柄释放后即失效。
#define XY_MODULE_CORE
#define XYL_SHARED_BUILD

#include <cstdio>
#include <cstring>
#include <map>
#include <mutex>

#include "xy_core.h"
#include "xy_json.h"

namespace {

std::mutex g_lock;
std::map<const xyl::JsonValue*, xyl::JsonPtr> g_roots;

xyl::JsonValue* As(const void* p) {
  return static_cast<xyl::JsonValue*>(const_cast<void*>(p));
}

bool CopyOut(const std::string& s, char* buf, size_t cap, size_t* out_len) {
  if (buf == nullptr || cap == 0) {
    return false;
  }
  if (s.size() + 1 > cap) {
    return false;
  }
  if (!s.empty()) {
    memcpy(buf, s.data(), s.size());
  }
  buf[s.size()] = '\0';
  if (out_len != nullptr) {
    *out_len = s.size();
  }
  return true;
}

void WriteErr(char* err, size_t cap, const std::string& text) {
  if (err == nullptr || cap == 0) {
    return;
  }
  std::snprintf(err, cap, "%s", text.c_str());
}

}  // namespace

extern "C" {

int xyjson_abi_version(void) { return XYL_JSON_C_ABI_VERSION; }

void* xyjson_parse(const char* text, char* err, size_t err_cap) {
  if (text == nullptr) {
    WriteErr(err, err_cap, "null input");
    return nullptr;
  }
  xyl::JsonPtr root;
  std::string e;
  if (!xyl::JsonParse(std::string(text), root, e)) {
    WriteErr(err, err_cap, e);
    return nullptr;
  }
  const xyl::JsonValue* raw = root.get();
  {
    std::lock_guard<std::mutex> guard(g_lock);
    g_roots[raw] = std::move(root);
  }
  return const_cast<xyl::JsonValue*>(raw);
}

void xyjson_free(void* node) {
  if (node == nullptr) {
    return;
  }
  std::lock_guard<std::mutex> guard(g_lock);
  const auto it = g_roots.find(As(node));
  if (it != g_roots.end()) {
    g_roots.erase(it);  // 最后一个引用释放整棵树
  }
}

int xyjson_type(void* node) {
  if (node == nullptr) {
    return 0;
  }
  switch (As(node)->type) {
    case xyl::JsonType::Null: return 0;
    case xyl::JsonType::Bool: return 1;
    case xyl::JsonType::Number: return 2;
    case xyl::JsonType::String: return 3;
    case xyl::JsonType::Array: return 4;
    case xyl::JsonType::Object: return 5;
    default: return 0;
  }
}

void* xyjson_find(void* object, const char* key) {
  if (object == nullptr || key == nullptr) {
    return nullptr;
  }
  const xyl::JsonPtr* found = As(object)->Find(std::string(key));
  if (found == nullptr || !(*found)) {
    return nullptr;
  }
  return const_cast<xyl::JsonValue*>(found->get());
}

int xyjson_has(void* object, const char* key) {
  return xyjson_find(object, key) != nullptr ? 1 : 0;
}

int xyjson_get_string(void* object, const char* key, char* buf, size_t cap,
                      size_t* out_len) {
  if (object == nullptr || key == nullptr) {
    return 0;
  }
  std::string value;
  if (!As(object)->GetString(std::string(key), value)) {
    return 0;
  }
  return CopyOut(value, buf, cap, out_len) ? 1 : 0;
}

long long xyjson_get_int(void* object, const char* key, int* ok) {
  if (ok != nullptr) {
    *ok = 0;
  }
  if (object == nullptr || key == nullptr) {
    return 0;
  }
  long long value = 0;
  if (!As(object)->GetInt(std::string(key), value)) {
    return 0;
  }
  if (ok != nullptr) {
    *ok = 1;
  }
  return value;
}

int xyjson_size(void* node) {
  if (node == nullptr) {
    return 0;
  }
  const xyl::JsonValue* v = As(node);
  // 数组返回元素数；对象返回成员数（asset index 的 "objects" 是对象，
  // 曾因只处理数组而静默返回 0，导致 assets 被判定为空）。
  if (v->type == xyl::JsonType::Array) {
    return static_cast<int>(v->items.size());
  }
  if (v->type == xyl::JsonType::Object) {
    return static_cast<int>(v->members.size());
  }
  return 0;
}

void* xyjson_at(void* array, int index) {
  if (array == nullptr || index < 0) {
    return nullptr;
  }
  xyl::JsonValue* arr = As(array);
  if (arr->type != xyl::JsonType::Array) {
    return nullptr;
  }
  const size_t i = static_cast<size_t>(index);
  if (i >= arr->items.size() || !arr->items[i]) {
    return nullptr;
  }
  return const_cast<xyl::JsonValue*>(arr->items[i].get());
}

int xyjson_string_value(void* node, char* buf, size_t cap, size_t* out_len) {
  if (node == nullptr) {
    return 0;
  }
  xyl::JsonValue* v = As(node);
  if (v->type != xyl::JsonType::String) {
    return 0;
  }
  return CopyOut(v->str, buf, cap, out_len) ? 1 : 0;
}

int xyjson_key_at(void* object, int index, char* buf, size_t cap,
                  size_t* out_len) {
  if (object == nullptr || index < 0) {
    return 0;
  }
  xyl::JsonValue* obj = As(object);
  if (obj->type != xyl::JsonType::Object) {
    return 0;
  }
  const size_t i = static_cast<size_t>(index);
  if (i >= obj->members.size()) {
    return 0;
  }
  return CopyOut(obj->members[i].first, buf, cap, out_len) ? 1 : 0;
}

}  // extern "C"
