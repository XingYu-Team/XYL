/* PluginKit - manager internal shared declarations (C++11, Win7 SP1+).
 *
 * Internal only: nothing outside src\manager includes this header, and it is
 * not part of the frozen contract in include\.  The public declarations stay in
 * manager.h and plugin_instance.h, which are unchanged by the split.
 */
#ifndef PK_MGR_MANAGER_INTERNAL_H
#define PK_MGR_MANAGER_INTERNAL_H

#include <stdint.h>

namespace pk {
namespace mgr {

/* Default wait for a ctl `call`.  Deliberately short: a wedged plugin gets no
 * benefit from a longer wait, and the calling connection thread is held for the
 * whole duration.  Overridable per call with timeout=<ms>. */
const uint32_t kRpcDefaultTimeoutMs = 5000;
const uint32_t kRpcTtlMs = 35000;
const uint32_t kStopTimeoutMs = 5000;

} /* namespace mgr */
} /* namespace pk */

#endif /* PK_MGR_MANAGER_INTERNAL_H */
