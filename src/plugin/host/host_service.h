/* PluginKit host process - PkHostServicesV1 implementation.
 *
 * host_service.cpp implements every callback of the frozen plugin ABI and the
 * small amount of plumbing shared by main.cpp (state/log frames).
 */
#ifndef PKHOST_HOST_SERVICE_H
#define PKHOST_HOST_SERVICE_H

#include "host_context.h"
#include "plugin_api.h"

namespace pkhost {

/* Fill a fully populated PkHostServicesV1 (struct_size / abi_version / ctx). */
void BuildServices(PkHostServicesV1* out, HostContext* ctx);

/* Route pk::Log* output: builtin stderr sink (already installed by main.cpp)
 * plus FT_LOG frames once the pipe handshake completed. */
void InstallPipeLogSink();

} /* namespace pkhost */

#endif /* PKHOST_HOST_SERVICE_H */
