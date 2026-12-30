/* PluginKit host process - declarations shared by the split host sources.
 *
 * host_service.cpp (services table + host plumbing), host_config.cpp (config
 * and the persistent kv store) and host_rpc.cpp (rpc / events / tasks) are
 * three translation units that together fill in PkHostServicesV1.  Everything
 * they need to see across a translation unit boundary lives here; nothing here
 * belongs to the frozen plugin ABI and nothing here may be used outside
 * src\host\.
 */
#ifndef PKHOST_HOST_INTERNAL_H
#define PKHOST_HOST_INTERNAL_H

#include <stdint.h>

#include <string>

#include "host_context.h"
#include "plugin_api.h"

namespace pkhost {

/* static_cast<HostContext*>(void*) shortcut used by every service callback. */
HostContext* C(void* ctx);

/* ------------------------------------------------------------------ */
/* host_service.cpp - logging, identity, sleep                          */
/* ------------------------------------------------------------------ */
void SvcLog(void* ctx, int32_t level, const char* msg);
void SvcRequestShutdown(void* ctx, int32_t exitCode);
const char* SvcHostVersion(void* ctx);
uint32_t SvcHostPid(void* ctx);
void SvcSleepMs(void* ctx, uint32_t ms);

/* ------------------------------------------------------------------ */
/* host_config.cpp - config_get / config_set and the kv store           */
/* ------------------------------------------------------------------ */
int32_t SvcConfigGet(void* ctx, const char* key, char* buf, uint32_t bufLen,
                     uint32_t* outLenNeeded);
int32_t SvcConfigSet(void* ctx, const char* key, const char* value);

int32_t SvcKvGet(void* ctx, const char* key, char* buf, uint32_t bufLen,
                 uint32_t* outLenNeeded);
int32_t SvcKvSet(void* ctx, const char* key, const char* value);
int32_t SvcKvDelete(void* ctx, const char* key);

/* ------------------------------------------------------------------ */
/* host_rpc.cpp - rpc_call, handler registration, event bus, post_task  */
/* ------------------------------------------------------------------ */
int32_t SvcRpcCall(void* ctx, const char* target, const char* method,
                   const uint8_t* in, uint32_t inLen, uint8_t** out, uint32_t* outLen);
void SvcFreeMem(void* ctx, void* p);
int32_t SvcSetRpcHandler(void* ctx, PkRpcFnV1 fn, void* user);
int32_t SvcSetEventHandler(void* ctx, PkEventFnV1 fn, void* user);
int32_t SvcPublish(void* ctx, const char* topic, const uint8_t* payload, uint32_t len);
int32_t SvcSubscribe(void* ctx, const char* topic);
int32_t SvcUnsubscribe(void* ctx, const char* topic);
int32_t SvcPostTask(void* ctx, uint32_t taskId, const uint8_t* payload, uint32_t len);

} /* namespace pkhost */

#endif /* PKHOST_HOST_INTERNAL_H */
