/* PluginKit host process - pipe handshake and orderly shutdown (SPEC.md 9).
 *
 * Step 3 (connect + HELLO / HELLO_ACK, 3 s timeout), the FT_STATE state
 * reporting helper and step 6 (pkPluginStop -> pkPluginUnload -> FreeLibrary
 * -> SHUTDOWN_ACK) live here.  Plugin loading and the message pump stay in
 * main.cpp; this file only knows the lifecycle order, never the frames that
 * belong to a running plugin.
 */
#ifndef PKHOST_HOST_LIFECYCLE_H
#define PKHOST_HOST_LIFECYCLE_H

#include "host_context.h"

namespace pkhost {

struct CmdLine;
class PluginLoader;

/* SPEC 9 step 3: connect to the manager's pipe and run HELLO / HELLO_ACK.
 * Returns 0 when the pipe is ready, otherwise the process exit code the caller
 * must return (3 = pipe could not be connected, 4 = handshake failed).  The
 * failure paths already closed the pipe and shut the log down. */
int ConnectAndHandshake(HostContext& ctx, const CmdLine& cmd);

/* SPEC 9 step 6: stop -> unload -> FreeLibrary followed by SHUTDOWN_ACK.
 * Safe when the plugin was never loaded (only SHUTDOWN_ACK is sent). */
void StopPluginAndAck(HostContext& ctx, PluginLoader& loader);

/* Release the pipe channel, if there is one. */
void ClosePipe(HostContext& ctx);

} /* namespace pkhost */

#endif /* PKHOST_HOST_LIFECYCLE_H */
