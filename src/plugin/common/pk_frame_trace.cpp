/* PluginKit - frame diagnostics: the frame type -> name table behind every
 * "FT_<NAME>" that log and trace lines print.
 *
 * Split (verbatim move) from the former single src/common/pk_frame.cpp: no
 * logic and no log text was changed.
 */

#include "pk_frame.h"

#include <stdint.h>

namespace pk {

/* ------------------------------------------------------------------- naming */

const char* FrameTypeName(uint32_t type) {
  switch (type) {
    case FT_HELLO:        return "HELLO";
    case FT_HELLO_ACK:    return "HELLO_ACK";
    case FT_STATE:        return "STATE";
    case FT_LOG:          return "LOG";
    case FT_EVENT:        return "EVENT";
    case FT_EVENT_FWD:    return "EVENT_FWD";
    case FT_EVENT_SUB:    return "EVENT_SUB";
    case FT_RPC_REQ:      return "RPC_REQ";
    case FT_RPC_RESP:     return "RPC_RESP";
    case FT_RPC_IN:       return "RPC_IN";
    case FT_RPC_OUT:      return "RPC_OUT";
    case FT_PING:         return "PING";
    case FT_PONG:         return "PONG";
    case FT_SHUTDOWN:     return "SHUTDOWN";
    case FT_SHUTDOWN_ACK: return "SHUTDOWN_ACK";
    case FT_TASK:         return "TASK";
    default:              return "UNKNOWN";
  }
}

} /* namespace pk */
