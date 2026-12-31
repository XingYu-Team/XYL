/* XYL - stable C ABI of API.OS.dll (paths, files, hashes, HTTP, config).
 *
 * Authoritative declaration of every xyos_* export.  This header is
 * self-contained and C-compatible (C11 / C++11+): plugins include it directly;
 * src/api/xy_os.h is only a thin wrapper that lets the API.OS build (and other
 * native modules) pick dllexport/dllimport through src/shared/xyl_export.h.
 *
 * Import macro: unless the includer already defined XYOS_API (the DLL build
 * does, via xyl_export.h), it falls back to __declspec(dllimport) on Windows.
 *
 * Cross-DLL rules (/MT static CRT): never pass STL objects.  Outputs go either
 * into a caller-provided buffer or into memory allocated by this module and
 * released with xyos_free() (same heap).
 */
#ifndef XYL_OS_C_API_H
#define XYL_OS_C_API_H

#include <stddef.h>

#ifndef __cplusplus
#include <stdbool.h>
#endif

#ifndef XYOS_API
#  if defined(_WIN32) || defined(_WIN64)
#    define XYOS_API __declspec(dllimport)
#  else
#    define XYOS_API
#  endif
#endif

#ifdef __cplusplus
extern "C" {
#endif

/* ABI version of this header / the exported xyos_* symbol set. */
#define XYL_OS_C_ABI_VERSION 1
XYOS_API int xyos_abi_version(void);

/* ---------------- lifecycle ---------------- */
/* Reserved for future global initialization (e.g. WinINet handle pools). */
XYOS_API bool xyos_init(void);
XYOS_API void xyos_shutdown(void);

/* Free a buffer allocated by this module. */
XYOS_API void xyos_free(void* p);

/* ---------------- text encoding ---------------- */
/* Returns true on success; out_len may be null.  Buffer too small -> false. */
XYOS_API bool xyos_wide_to_utf8(const wchar_t* w, char* buf, size_t cap,
                                size_t* out_len);
XYOS_API bool xyos_utf8_to_wide(const char* s, wchar_t* buf, size_t cap,
                                size_t* out_len);

/* ---------------- paths ----------------
 * All data directories below are relative to the XYL root.  The root is
 * resolved on every call, in this order:
 *   1) environment variable XYL_ROOT_DIR (set by XingYu.Main);
 *   2) API.OS's own module path, when it ends in
 *      "\XYLData\bin\API.OS.dll" -> remove two directory levels;
 *   3) otherwise the directory of the current process executable.
 * xyos_exe_dir() returns that resolved root (not the physical host exe dir).
 */
XYOS_API bool xyos_exe_dir(char* buf, size_t cap, size_t* out_len);
/* <root>/XYLData/Config  (auto-created) */
XYOS_API bool xyos_config_dir(char* buf, size_t cap, size_t* out_len);
/* <root>/XYLData/Chromium  (auto-created, CEF user-data-dir; best-effort
 * rename migration from the legacy ChromiumData name; failure is non-fatal) */
XYOS_API bool xyos_chromium_data_dir(char* buf, size_t cap, size_t* out_len);
/* <root>/XYLData/bin  (runtime DLLs + CEF runtime; auto-created) */
XYOS_API bool xyos_bin_dir(char* buf, size_t cap, size_t* out_len);
/* <root>/XYLData/WebUI  (frontend static files; auto-created) */
XYOS_API bool xyos_webui_dir(char* buf, size_t cap, size_t* out_len);
/* <root>/XYLData/Tools  (external tools such as authlib-injector.jar; auto-created) */
XYOS_API bool xyos_tools_dir(char* buf, size_t cap, size_t* out_len);
XYOS_API bool xyos_join(const char* a, const char* b, char* buf, size_t cap,
                        size_t* out_len);
XYOS_API bool xyos_ensure_dir(const char* path);

/* MIME type for a lowercase extension (returns a static string; do not free). */
XYOS_API const char* xyos_mime_for_ext(const char* ext_lower);

/* ---------------- config: server base ---------------- */
/* Priority: env XYL_SERVER > <root>/XYLData/Config/server.txt > http://127.0.0.1:7010 */
XYOS_API bool xyos_server_base(char* buf, size_t cap, size_t* out_len);
/* Write <root>/XYLData/Config/server.txt (accepts http/https only). */
XYOS_API bool xyos_set_server_base(const char* base);

/* ---------------- files ---------------- */
/* Read a whole file; on success *out_data is allocated by this module and must
 * be released with xyos_free(). */
XYOS_API bool xyos_read_file(const char* path, unsigned char** out_data,
                             size_t* out_len);
/* Overwrite a whole file (does not create missing parent directories; callers
 * should xyos_ensure_dir first). */
XYOS_API bool xyos_write_file(const char* path, const void* data, size_t len);
XYOS_API bool xyos_file_exists(const char* path);

/* ---------------- hashes ---------------- */
/* Hex digest into buf (capacity: sha1=40+1, sha256=64+1 bytes). */
XYOS_API bool xyos_sha1_hex(const void* data, size_t len, char* buf, size_t cap);
XYOS_API bool xyos_sha1_file_hex(const char* path, char* buf, size_t cap);
XYOS_API bool xyos_sha256_hex(const void* data, size_t len, char* buf,
                              size_t cap);

/* ---------------- network: WinINet (https; WinHTTP is unusable on Win7 TLS 1.2) ---------------- */
/* On success *out_str is allocated by this module and must be released with
 * xyos_free(). */
XYOS_API bool xyos_fetch_string(const char* url, int timeout_ms, char** out_str,
                                size_t* out_len, char* err, size_t err_cap);

XYOS_API bool xyos_download_file(const char* url, const char* dest,
                                 int timeout_ms, long long* out_bytes, char* err,
                                 size_t err_cap);
/* Register/clear the download-cancel flag address (called by the launcher;
 * pass NULL to stop polling it).  The flag is a volatile long read with
 * interlocked semantics; 0 = normal, non-zero = cancel requested. */
XYOS_API void xyos_download_set_cancel(volatile long* flag);

/* ---------------- network: WinINet HTTP request (RPC; https + system proxy) ---------------- */
/* extra_headers looks like "K: V\r\nK2: V2"; may be null.
 * On success *out_body is allocated by this module and must be released with
 * xyos_free(). */
XYOS_API bool xyos_http_request(const char* url, const char* method,
                                const char* body, const char* extra_headers,
                                int timeout_ms, int* out_status,
                                char** out_body, size_t* out_body_len, char* err,
                                size_t err_cap);

#ifdef __cplusplus
}
#endif

#endif /* XYL_OS_C_API_H */
