/* PluginKit - manager internal helpers (header only, C++11, Win7 SP1+).
 *
 * Small shared pieces used by several manager translation units: the plugin
 * state enum + names, Windows command line quoting, and a compact one line
 * rendering of pk::Value used by the log path and by the ctl client.
 */
#ifndef PK_MGR_MANAGER_UTIL_H
#define PK_MGR_MANAGER_UTIL_H

#include <stdint.h>
#include <stdio.h>

#include <string>
#include <vector>

#include "pk_value.h"
#include "pk_status.h"

namespace pk {
namespace mgr {

/* ------------------------------------------------------------------ state */

enum PluginState {
  PS_DISCOVERED = 0,
  PS_SPAWNING,
  PS_CONNECTING,
  PS_HANDSHAKING,
  PS_LOADED,
  PS_READY,
  PS_STOPPING,
  PS_STOPPED,
  PS_FAILED
};

inline const char* StateName(PluginState s) {
  switch (s) {
    case PS_DISCOVERED:  return "discovered";
    case PS_SPAWNING:    return "spawning";
    case PS_CONNECTING:  return "connecting";
    case PS_HANDSHAKING: return "handshaking";
    case PS_LOADED:      return "loaded";
    case PS_READY:       return "ready";
    case PS_STOPPING:    return "stopping";
    case PS_STOPPED:     return "stopped";
    case PS_FAILED:      return "failed";
    default:             return "unknown";
  }
}

/* States in which the host process is alive and the pipe is usable. */
inline bool StateIsLive(PluginState s) {
  return s == PS_SPAWNING || s == PS_CONNECTING || s == PS_HANDSHAKING ||
         s == PS_LOADED || s == PS_READY || s == PS_STOPPING;
}

/* ------------------------------------------------------------------ text */

inline std::string ToDec(int64_t v) {
  char buf[32];
  sprintf_s(buf, sizeof(buf), "%lld", (long long)v);
  return std::string(buf);
}

inline std::string ToDecU(uint64_t v) {
  char buf[32];
  sprintf_s(buf, sizeof(buf), "%llu", (unsigned long long)v);
  return std::string(buf);
}

inline std::string ToDecD(double v) {
  char buf[64];
  sprintf_s(buf, sizeof(buf), "%g", v);
  return std::string(buf);
}

/* Quote a single argument for a Windows command line (CreateProcessW rules:
 * backslashes are only special in front of a quote; trailing backslashes must
 * be doubled when the argument ends up quoted). */
inline std::string QuoteCmdArg(const std::string& a) {
  bool needQuote = a.empty();
  for (size_t i = 0; i < a.size(); ++i) {
    char c = a[i];
    if (c == ' ' || c == '\t' || c == '"') {
      needQuote = true;
      break;
    }
  }
  if (!needQuote) return a;

  std::string out;
  out.push_back('"');
  size_t backslashes = 0;
  for (size_t i = 0; i < a.size(); ++i) {
    char c = a[i];
    if (c == '\\') {
      ++backslashes;
      continue;
    }
    if (c == '"') {
      out.append(backslashes * 2 + 1, '\\');
      out.push_back('"');
      backslashes = 0;
      continue;
    }
    out.append(backslashes, '\\');
    backslashes = 0;
    out.push_back(c);
  }
  out.append(backslashes * 2, '\\');
  out.push_back('"');
  return out;
}

/* One line rendering of a value; depth limited so payloads never explode. */
inline std::string ValueToShortString(const pk::Value& v, int depth) {
  switch (v.type()) {
    case pk::VT_NULL:
      return "null";
    case pk::VT_BOOL:
      return v.asBool() ? "true" : "false";
    case pk::VT_INT:
      return ToDec(v.asInt());
    case pk::VT_DOUBLE:
      return ToDecD(v.asDouble());
    case pk::VT_STRING:
      return v.asString();
    case pk::VT_BINARY: {
      const std::vector<uint8_t>& b = v.asBinary();
      return std::string("<binary ") + ToDecU((uint64_t)b.size()) + " bytes>";
    }
    case pk::VT_ARRAY: {
      if (depth <= 0) return "[...]";
      std::string out = "[";
      for (size_t i = 0; i < v.size(); ++i) {
        if (i) out += ", ";
        out += ValueToShortString(v.at(i), depth - 1);
      }
      out += "]";
      return out;
    }
    case pk::VT_MAP: {
      if (depth <= 0) return "{...}";
      std::string out = "{";
      std::vector<std::string> ks = v.keys();
      for (size_t i = 0; i < ks.size(); ++i) {
        if (i) out += ", ";
        const pk::Value* child = v.find(ks[i].c_str());
        out += ks[i];
        out += "=";
        out += child ? ValueToShortString(*child, depth - 1) : std::string("<null>");
      }
      out += "}";
      return out;
    }
    default:
      break;
  }
  return "<value>";
}

inline std::string ValueToShortString(const pk::Value& v) {
  return ValueToShortString(v, 2);
}

/* Binary payload -> printable text when it looks like UTF-8 text, else a hex
 * free placeholder. Used by the ctl client for `call` results. */
inline std::string BinaryToText(const std::vector<uint8_t>& b) {
  if (b.empty()) return std::string();
  bool printable = true;
  for (size_t i = 0; i < b.size(); ++i) {
    uint8_t c = b[i];
    if (c == 0) {
      printable = false;
      break;
    }
    if (c < 0x09 || (c > 0x0d && c < 0x20)) {
      printable = false;
      break;
    }
  }
  if (!printable) {
    return std::string("<binary ") + ToDecU((uint64_t)b.size()) + " bytes>";
  }
  return std::string(reinterpret_cast<const char*>(&b[0]), b.size());
}

} /* namespace mgr */
} /* namespace pk */

#endif /* PK_MGR_MANAGER_UTIL_H */
