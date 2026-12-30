/* PluginKit - status codes.  Frozen contract: do not modify. */
#ifndef PK_STATUS_H
#define PK_STATUS_H

#ifdef __cplusplus
extern "C" {
#endif

typedef enum PkStatus {
  PK_OK            = 0,
  PK_E_INVALID_ARG = -1,
  PK_E_NOT_FOUND   = -2,
  PK_E_NO_TARGET   = -3,
  PK_E_TIMEOUT     = -4,
  PK_E_IO          = -5,
  PK_E_STATE       = -6,
  PK_E_UNSUPPORTED = -7,
  PK_E_NOMEM       = -8,
  PK_E_ABI         = -9,
  PK_E_LOAD        = -10,
  PK_E_ALREADY     = -11,
  PK_E_LIMIT       = -12,
  PK_E_INTERNAL    = -13
} PkStatus;

#ifdef __cplusplus
} /* extern "C" */
#endif

#ifdef __cplusplus
namespace pk {
inline const char* StatusName(int s) {
  switch (s) {
    case PK_OK:            return "OK";
    case PK_E_INVALID_ARG: return "INVALID_ARG";
    case PK_E_NOT_FOUND:   return "NOT_FOUND";
    case PK_E_NO_TARGET:   return "NO_TARGET";
    case PK_E_TIMEOUT:     return "TIMEOUT";
    case PK_E_IO:          return "IO";
    case PK_E_STATE:       return "STATE";
    case PK_E_UNSUPPORTED: return "UNSUPPORTED";
    case PK_E_NOMEM:       return "NOMEM";
    case PK_E_ABI:         return "ABI";
    case PK_E_LOAD:        return "LOAD";
    case PK_E_ALREADY:     return "ALREADY";
    case PK_E_LIMIT:       return "LIMIT";
    case PK_E_INTERNAL:    return "INTERNAL";
    default:               return "UNKNOWN";
  }
}
} /* namespace pk */
#endif

#endif /* PK_STATUS_H */
