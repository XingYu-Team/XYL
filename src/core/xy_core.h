// XYL · XingYu.Core.dll 对外接口
//
// 跨 DLL 铁律：不传 STL 对象，不要求调用方释放本模块内部结构。
// JSON 的句柄统一是 `void*`（内部即 JsonValue*）：
//   - xyjson_parse 返回**拥有型**句柄，必须 xyjson_free
//   - xyjson_find / xyjson_at 返回**借用型**指针，随根句柄一起失效，不要 free
#pragma once

#include <stddef.h>

#include "../shared/xyl_export.h"

extern "C" {

// ---------------- JSON ----------------
// 解析整段 UTF-8 JSON。失败返回 null 并写 err。
XYCORE_API void* xyjson_parse(const char* text, char* err, size_t err_cap);
// 释放 xyjson_parse 返回的句柄（借用型指针不要传进来）
XYCORE_API void xyjson_free(void* node);

// 类型：0=null 1=bool 2=number 3=string 4=array 5=object
XYCORE_API int xyjson_type(void* node);

// 对象成员访问（借用型）
XYCORE_API void* xyjson_find(void* object, const char* key);
XYCORE_API int xyjson_has(void* object, const char* key);
// 取对象里的字符串成员（UTF-8）；成功返回 1
XYCORE_API int xyjson_get_string(void* object, const char* key, char* buf,
                                 size_t cap, size_t* out_len);
// 取对象里的整数成员；ok 返回是否成功
XYCORE_API long long xyjson_get_int(void* object, const char* key, int* ok);

// 数组访问（借用型）
XYCORE_API int xyjson_size(void* array);
XYCORE_API void* xyjson_at(void* array, int index);

// 对象键遍历：取第 index 个键名，成功返回 1；越界返回 0
XYCORE_API int xyjson_key_at(void* object, int index, char* buf, size_t cap,
                             size_t* out_len);

// 直接把「字符串节点」的值取出来；成功返回 1
XYCORE_API int xyjson_string_value(void* node, char* buf, size_t cap,
                                   size_t* out_len);

}  // extern "C"
