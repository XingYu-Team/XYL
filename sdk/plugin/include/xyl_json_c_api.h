/* XYL - stable C ABI of XingYu.Core.dll (JSON DOM C API).
 *
 * Authoritative declaration of every xyjson_* export.  Self-contained and
 * C-compatible; include it directly from plugins or use src/core/xy_core.h
 * (thin wrapper that decides XYCORE_API through src/shared/xyl_export.h).
 *
 * Import macro: unless the includer already defined XYCORE_API, it falls back
 * to __declspec(dllimport) on Windows.
 *
 * Handle ownership: xyjson_parse returns an owning handle that must be freed
 * with xyjson_free; xyjson_find / xyjson_at return borrowed pointers valid only
 * while the owning root handle is alive (do not free them).
 */
#ifndef XYL_JSON_C_API_H
#define XYL_JSON_C_API_H

#include <stddef.h>

#ifndef XYCORE_API
#  if defined(_WIN32) || defined(_WIN64)
#    define XYCORE_API __declspec(dllimport)
#  else
#    define XYCORE_API
#  endif
#endif

#ifdef __cplusplus
extern "C" {
#endif

/* ABI version of this header / the exported xyjson_* symbol set. */
#define XYL_JSON_C_ABI_VERSION 1
XYCORE_API int xyjson_abi_version(void);

/* ---------------- JSON ---------------- */
/* Parse a whole UTF-8 JSON document.  Returns null and writes err on failure. */
XYCORE_API void* xyjson_parse(const char* text, char* err, size_t err_cap);
/* Free a handle returned by xyjson_parse (do not pass borrowed pointers). */
XYCORE_API void xyjson_free(void* node);

/* Type: 0=null 1=bool 2=number 3=string 4=array 5=object */
XYCORE_API int xyjson_type(void* node);

/* Object member access (borrowed). */
XYCORE_API void* xyjson_find(void* object, const char* key);
XYCORE_API int xyjson_has(void* object, const char* key);
/* Read an object's string member (UTF-8); returns 1 on success. */
XYCORE_API int xyjson_get_string(void* object, const char* key, char* buf,
                                 size_t cap, size_t* out_len);
/* Read an object's integer member; *ok reports success. */
XYCORE_API long long xyjson_get_int(void* object, const char* key, int* ok);

/* Array access (borrowed). */
XYCORE_API int xyjson_size(void* array);
XYCORE_API void* xyjson_at(void* array, int index);

/* Object key iteration: write the index-th key name; returns 1 on success,
 * 0 when out of range. */
XYCORE_API int xyjson_key_at(void* object, int index, char* buf, size_t cap,
                             size_t* out_len);

/* Read the value of a string node; returns 1 on success. */
XYCORE_API int xyjson_string_value(void* node, char* buf, size_t cap,
                                   size_t* out_len);

#ifdef __cplusplus
}
#endif

#endif /* XYL_JSON_C_API_H */
