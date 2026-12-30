// XYL · API.OS.dll —— 纯 C 导出边界
//
// 设计约束（/MT 静态 CRT）：
//   跨 DLL 不传 STL 对象。所有接口要么写入**调用方提供的缓冲区**，
//   要么由本模块分配、必须用 xyos_free 释放（保证在同一堆上回收）。
#pragma once

#include <stddef.h>

#include "../shared/xyl_export.h"

extern "C" {

// ---------------- 生命周期 ----------------
// 预留：将来若有全局初始化（如 WinINet 句柄池）挂在这里
XYOS_API bool xyos_init();
XYOS_API void xyos_shutdown();

// 释放由本模块分配的缓冲区
XYOS_API void xyos_free(void* p);

// ---------------- 字符编码 ----------------
// 返回 true 成功；out_len 可为 null。缓冲不足返回 false。
XYOS_API bool xyos_wide_to_utf8(const wchar_t* w, char* buf, size_t cap,
                                size_t* out_len);
XYOS_API bool xyos_utf8_to_wide(const char* s, wchar_t* buf, size_t cap,
                                size_t* out_len);

// ---------------- 路径 ----------------
XYOS_API bool xyos_exe_dir(char* buf, size_t cap, size_t* out_len);
// <exe>/XYLData/Config  （会自动创建）
XYOS_API bool xyos_config_dir(char* buf, size_t cap, size_t* out_len);
// <exe>/XYLData/Chromium  （会自动创建，供 CEF user-data-dir 使用；
// 旧 ChromiumData 存在而 Chromium 不存在时 best-effort 改名迁移，失败不阻断）
XYOS_API bool xyos_chromium_data_dir(char* buf, size_t cap, size_t* out_len);
// <exe>/XYLData/bin  （运行库目录：XingYu.*.dll + CEF 运行时；会自动创建）
XYOS_API bool xyos_bin_dir(char* buf, size_t cap, size_t* out_len);
// <exe>/XYLData/WebUI  （前端静态资源；会自动创建）
XYOS_API bool xyos_webui_dir(char* buf, size_t cap, size_t* out_len);
// <exe>/XYLData/Tools  （外部工具，如 authlib-injector.jar；会自动创建）
XYOS_API bool xyos_tools_dir(char* buf, size_t cap, size_t* out_len);
XYOS_API bool xyos_join(const char* a, const char* b, char* buf, size_t cap,
                        size_t* out_len);
XYOS_API bool xyos_ensure_dir(const char* path);

// 按扩展名返回 MIME（返回**静态字符串**，不需要释放）
XYOS_API const char* xyos_mime_for_ext(const char* ext_lower);

// ---------------- 配置：服务端地址 ----------------
// 优先级：环境变量 XYL_SERVER > XYLData/Config/server.txt > http://127.0.0.1:7010
XYOS_API bool xyos_server_base(char* buf, size_t cap, size_t* out_len);
// 写入 XYLData/Config/server.txt（只接受 http/https 前缀）
XYOS_API bool xyos_set_server_base(const char* base);

// ---------------- 文件 ----------------
// 读取整个文件，成功时 *out_data 由本模块分配，必须 xyos_free
XYOS_API bool xyos_read_file(const char* path, unsigned char** out_data,
                             size_t* out_len);
// 覆盖写入整个文件（自动创建父目录不存在时不负责，调用方先 EnsureDir）
XYOS_API bool xyos_write_file(const char* path, const void* data, size_t len);
XYOS_API bool xyos_file_exists(const char* path);

// ---------------- 摘要 ----------------
// 输出到 buf 的十六进制串（sha1=40+1、sha256=64+1 字节容量）
XYOS_API bool xyos_sha1_hex(const void* data, size_t len, char* buf, size_t cap);
XYOS_API bool xyos_sha1_file_hex(const char* path, char* buf, size_t cap);
XYOS_API bool xyos_sha256_hex(const void* data, size_t len, char* buf,
                              size_t cap);

// ---------------- 网络：WinINet（支持 https，Win7 上 WinHTTP 不可用）---------
// 成功时 *out_str 由本模块分配，必须 xyos_free
XYOS_API bool xyos_fetch_string(const char* url, int timeout_ms, char** out_str,
                                size_t* out_len, char* err, size_t err_cap);

XYOS_API bool xyos_download_file(const char* url, const char* dest,
                                 int timeout_ms, long long* out_bytes, char* err,
                                 size_t err_cap);

// ---------------- 网络：WinINet HTTP 请求（RPC 用；https + 遵循系统代理）----------------
// extra_headers 形如 "K: V\r\nK2: V2"，可为 null。
// 成功时 *out_body 由本模块分配，必须 xyos_free。
XYOS_API bool xyos_http_request(const char* url, const char* method,
                                const char* body, const char* extra_headers,
                                int timeout_ms, int* out_status,
                                char** out_body, size_t* out_body_len, char* err,
                                size_t err_cap);

}  // extern "C"
