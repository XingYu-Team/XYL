/* XYL - umbrella header for the plugin-visible C ABI (API.OS + XingYu.Core).
 *
 * First version exposes only API.OS (xyos_*) and XingYu.Core (xyjson_*);
 * XingYu.CEF.API / XingYu.Main are not part of the plugin C ABI, and logging
 * keeps going through the host log service (PluginKit).
 */
#ifndef XYL_C_API_H
#define XYL_C_API_H

#include "xyl_os_c_api.h"
#include "xyl_json_c_api.h"

#endif /* XYL_C_API_H */
