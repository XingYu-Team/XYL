/* PluginKit - plugin ABI (C linkage).
 * Frozen contract: do not modify.
 *
 * A plugin is a DLL exporting pkPluginApiVersion / pkPluginQuery / pkPluginLoad /
 * pkPluginStart / pkPluginStop / pkPluginUnload.  Everything crossing the DLL
 * boundary uses this C ABI only.
 *
 * Lifetime: Load -> Start -> (Rpc/Task/Event)* -> Stop -> Unload.
 */
#ifndef PK_PLUGIN_API_H
#define PK_PLUGIN_API_H

#include <stdint.h>
#include "pk_status.h"

#ifdef __cplusplus
extern "C" {
#endif

#define PK_PLUGIN_API_VERSION  1u
#define PK_PLUGIN_ABI_MAGIC    0x31504B50u  /* 'PKP1' */

/* ------------------------------------------------------------------ */
/* Output buffer handed to an rpc handler. The plugin calls out->alloc()
 * to obtain a buffer for its reply and fills data/size. The host frees it. */
typedef struct PkOutBufV1 {
  void*    opaque;                              /* host owned, do not touch */
  void* (*alloc)(void* opaque, uint32_t bytes);
  uint8_t* data;
  uint32_t size;
  uint32_t reserved;
} PkOutBufV1;

/* Synchronous rpc handler registered by the plugin. `in` is valid only for the
 * duration of the call. Return PK_OK on success. */
typedef int32_t (*PkRpcFnV1)(void* user, const char* method,
                             const uint8_t* in, uint32_t inLen, PkOutBufV1* out);

/* Event handler for topics the plugin subscribed to. */
typedef int32_t (*PkEventFnV1)(void* user, const char* topic,
                               const uint8_t* payload, uint32_t len);

/* ------------------------------------------------------------------ */
/* Services provided BY the host TO the plugin. */
typedef struct PkHostServicesV1 {
  uint32_t struct_size;      /* sizeof(PkHostServicesV1) */
  uint32_t abi_version;      /* PK_PLUGIN_API_VERSION */
  void*    ctx;              /* opaque host context, pass back as first arg */

  /* logging: level is pk::LogLevel, message is UTF-8, NUL terminated */
  void     (*log)(void* ctx, int32_t level, const char* utf8Message);

  /* config: read-only values pushed by the manager (plugin.ini [config]).
   * Returns PK_OK and writes NUL terminated UTF-8 into buf (bufLen includes the
   * NUL). If buf is NULL or too small returns PK_E_NOMEM and sets *outLenNeeded
   * to the required size including NUL. */
  int32_t  (*config_get)(void* ctx, const char* key, char* buf, uint32_t bufLen, uint32_t* outLenNeeded);
  int32_t  (*config_set)(void* ctx, const char* key, const char* value);

  /* persistent key/value store, scoped to this plugin (JSON file on disk) */
  int32_t  (*kv_get)(void* ctx, const char* key, char* buf, uint32_t bufLen, uint32_t* outLenNeeded);
  int32_t  (*kv_set)(void* ctx, const char* key, const char* value);
  int32_t  (*kv_delete)(void* ctx, const char* key);

  /* call another plugin: target is a plugin id, method is free form.
   * On success *out points to host-allocated bytes, *outLen is their length,
   * release with free_mem. Either out or outLen may be NULL. */
  int32_t  (*rpc_call)(void* ctx, const char* target, const char* method,
                       const uint8_t* in, uint32_t inLen,
                       uint8_t** out, uint32_t* outLen);
  void     (*free_mem)(void* ctx, void* p);

  /* register handlers (call once, typically from pkPluginLoad) */
  int32_t  (*set_rpc_handler)(void* ctx, PkRpcFnV1 fn, void* user);
  int32_t  (*set_event_handler)(void* ctx, PkEventFnV1 fn, void* user);

  /* event bus: publish immediately (does not block), subscribe/unsubscribe by topic */
  int32_t  (*publish)(void* ctx, const char* topic, const uint8_t* payload, uint32_t len);
  int32_t  (*subscribe)(void* ctx, const char* topic);
  int32_t  (*unsubscribe)(void* ctx, const char* topic);

  /* enqueue a task on the plugin's worker thread; executed serially via
   * pkPluginTask(taskId, payload, len). Returns PK_OK when queued. */
  int32_t  (*post_task)(void* ctx, uint32_t taskId, const uint8_t* payload, uint32_t len);

  /* ask the host to shut this plugin's process down */
  void     (*request_shutdown)(void* ctx, int32_t exitCode);

  /* host identity */
  const char* (*host_version)(void* ctx);
  uint32_t    (*host_pid)(void* ctx);

  /* block the calling plugin thread for ms milliseconds (helper, no Win32
   * headers needed in the plugin) */
  void     (*sleep_ms)(void* ctx, uint32_t ms);
} PkHostServicesV1;

/* ------------------------------------------------------------------ */
/* Required exports. */
typedef uint32_t    (*PkFnApiVersionV1)(void);
typedef const char* (*PkFnQueryV1)(PkHostServicesV1* services);
typedef int32_t     (*PkFnLifecycleV1)(void);
typedef void        (*PkFnUnloadV1)(void);

/* Optional exports. */
typedef int32_t (*PkFnRpcDirectV1)(const char* method,
                                   const uint8_t* in, uint32_t inLen,
                                   uint8_t** out, uint32_t* outLen);
typedef int32_t (*PkFnTaskV1)(uint32_t taskId, const uint8_t* payload, uint32_t len);
typedef int32_t (*PkFnEventV1)(const char* topic, const uint8_t* payload, uint32_t len);

#ifdef __cplusplus
} /* extern "C" */
#endif

/* Export linkage. A plugin source file must define PK_PLUGIN_BUILD before
 * including this header so the symbols are emitted as dllexport. */
#if defined(_WIN32)
#  if defined(PK_PLUGIN_BUILD) && defined(__cplusplus)
#    define PK_PLUGIN_EXPORT extern "C" __declspec(dllexport)
#  elif defined(_WIN32)
#    define PK_PLUGIN_EXPORT extern __declspec(dllimport)
#  endif
#else
#  define PK_PLUGIN_EXPORT extern "C"
#endif

/* Paste this once in a plugin's entry translation unit (at namespace scope). */
#define PK_PLUGIN_EXPORTS_DECL \
  PK_PLUGIN_EXPORT uint32_t    pkPluginApiVersion(void); \
  PK_PLUGIN_EXPORT const char* pkPluginQuery(PkHostServicesV1* services); \
  PK_PLUGIN_EXPORT int32_t     pkPluginLoad(void); \
  PK_PLUGIN_EXPORT int32_t     pkPluginStart(void); \
  PK_PLUGIN_EXPORT int32_t     pkPluginStop(void); \
  PK_PLUGIN_EXPORT void        pkPluginUnload(void)

/* Define these in the plugin as: */
#define PK_PLUGIN_EXPORTS_IMPL \
  PK_PLUGIN_EXPORT uint32_t    pkPluginApiVersion(void) { return PK_PLUGIN_API_VERSION; }

#endif /* PK_PLUGIN_API_H */
