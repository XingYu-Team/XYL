/* PluginKit host - sandbox policy parsing (FT_HELLO_ACK `sandbox` map).
 *
 * SPEC 14.2: plugin.ini -> PluginManifest.sandbox -> HELLO_ACK "sandbox" map ->
 * SandboxPolicy here.  The IPC frame layout is untouched: the map rides along
 * next to the existing `config` map in FT_HELLO_ACK.
 */

#include <windows.h>

#include <stdlib.h>

#include <string>
#include <vector>

#include "pk_log.h"
#include "pk_platform.h"
#include "pk_sandbox.h"
#include "pk_value.h"

namespace pkhost {

namespace {

std::string TrimLocal(const std::string& s) {
  size_t b = 0;
  size_t e = s.size();
  while (b < e && (s[b] == ' ' || s[b] == '\t' || s[b] == '\r' || s[b] == '\n')) ++b;
  while (e > b && (s[e - 1] == ' ' || s[e - 1] == '\t' || s[e - 1] == '\r' || s[e - 1] == '\n')) --e;
  return s.substr(b, e - b);
}

std::string LowerLocal(const std::string& s) {
  std::string out(s);
  for (size_t i = 0; i < out.size(); ++i) {
    if (out[i] >= 'A' && out[i] <= 'Z') out[i] = (char)(out[i] - 'A' + 'a');
  }
  return out;
}

bool ParseBoolText(const std::string& raw, bool def) {
  const std::string v = LowerLocal(TrimLocal(raw));
  if (v.empty()) return def;
  if (v == "1" || v == "true" || v == "yes" || v == "on") return true;
  if (v == "0" || v == "false" || v == "no" || v == "off") return false;
  return def;
}

int ParseIntText(const std::string& raw, int def) {
  const std::string v = TrimLocal(raw);
  if (v.empty()) return def;
  const long n = strtol(v.c_str(), NULL, 10);
  if (n == 0 && v != "0") return def;
  return (int)n;
}

/* "a.exe;b.exe,c.exe" -> entries, trimmed, empties dropped. */
std::vector<std::string> SplitListText(const std::string& s) {
  std::vector<std::string> out;
  std::string cur;
  for (size_t i = 0; i < s.size(); ++i) {
    const char c = s[i];
    if (c == ';' || c == ',') {
      const std::string t = TrimLocal(cur);
      if (!t.empty()) out.push_back(t);
      cur.clear();
      continue;
    }
    cur.push_back(c);
  }
  const std::string t = TrimLocal(cur);
  if (!t.empty()) out.push_back(t);
  return out;
}

/* Replace <exeDir> and <id> (case insensitive) with the real values, then turn
 * '/' into '\'.  Done on UTF-8 so the result is ready for the policy struct;
 * the detours convert it once at install time. */
std::string ExpandSetting(const std::string& raw, const std::string& exeDir,
                          const std::string& pluginId) {
  std::string out = raw;
  struct Sub {
    const char* token;
    const std::string* value;
  };
  const std::string id = pluginId;
  Sub subs[2];
  subs[0].token = "<exedir>";
  subs[0].value = &exeDir;
  subs[1].token = "<id>";
  subs[1].value = &id;

  for (int s = 0; s < 2; ++s) {
    for (;;) {
      const std::string lowered = LowerLocal(out);
      const size_t at = lowered.find(subs[s].token);
      if (at == std::string::npos) break;
      out = out.substr(0, at) + *subs[s].value + out.substr(at + strlen(subs[s].token));
    }
  }
  for (size_t i = 0; i < out.size(); ++i) {
    if (out[i] == '/') out[i] = '\\';
  }
  return out;
}

std::string ValueAsText(const pk::Value& v, const char* key) {
  const pk::Value* f = v.find(key);
  if (f == NULL) return std::string();
  if (f->isString()) return f->asString();
  if (f->isInt()) {
    char buf[32];
    sprintf_s(buf, sizeof(buf), "%d", (int)f->asInt(0));
    return std::string(buf);
  }
  if (f->isBool()) return std::string(f->asBool(false) ? "1" : "0");
  return std::string();
}

} /* namespace */

SandboxPolicy::SandboxPolicy()
    : enabled(false),
      whitelist(false),
      auditOnly(false),
      failOpen(true),
      lowIntegrity(false),
      denyNet(false),
      jobMaxProcs(16),
      jobMaxMemMb(0) {}

SandboxPolicy DefaultSandboxPolicy() { return SandboxPolicy(); }

void SandboxPolicyFromValue(const pk::Value& v, const std::string& pluginId,
                            const std::string& exeDir, SandboxPolicy* out) {
  if (out == NULL) return;
  *out = SandboxPolicy();
  if (!v.isMap()) return; /* no sandbox map: sandbox stays off */

  out->pluginId = pluginId;
  out->exeDir = exeDir;
  out->enabled = ParseBoolText(ValueAsText(v, "enabled"), false);
  out->whitelist =
      (LowerLocal(TrimLocal(ValueAsText(v, "mode"))) == "whitelist");
  out->auditOnly = ParseBoolText(ValueAsText(v, "audit_only"), false);
  out->failOpen = ParseBoolText(ValueAsText(v, "fail_open"), true);
  out->lowIntegrity = ParseBoolText(ValueAsText(v, "low_integrity"), false);
  out->denyNet = ParseBoolText(ValueAsText(v, "deny_net"), false);
  out->jobMaxProcs = ParseIntText(ValueAsText(v, "job_max_procs"), 16);
  out->jobMaxMemMb = ParseIntText(ValueAsText(v, "job_max_mem_mb"), 0);

  const std::vector<std::string> procs = SplitListText(ValueAsText(v, "allow_process"));
  for (size_t i = 0; i < procs.size(); ++i) {
    out->allowProcess.push_back(LowerLocal(TrimLocal(procs[i])));
  }
  const std::vector<std::string> allow = SplitListText(ValueAsText(v, "write_allow"));
  for (size_t i = 0; i < allow.size(); ++i) {
    out->writeAllow.push_back(ExpandSetting(allow[i], exeDir, pluginId));
  }
}

std::string SandboxPolicySummary(const SandboxPolicy& p) {
  std::string s = "enabled=";
  s += p.enabled ? "1" : "0";
  s += " mode=";
  s += p.whitelist ? "whitelist" : "blacklist";
  s += " audit_only=";
  s += p.auditOnly ? "1" : "0";
  s += " fail_open=";
  s += p.failOpen ? "1" : "0";
  s += " deny_net=";
  s += p.denyNet ? "1" : "0";
  s += " allow_process=";
  for (size_t i = 0; i < p.allowProcess.size(); ++i) {
    if (i) s += ",";
    s += p.allowProcess[i];
  }
  s += " write_allow=";
  for (size_t i = 0; i < p.writeAllow.size(); ++i) {
    if (i) s += ",";
    s += p.writeAllow[i];
  }
  return s;
}

} /* namespace pkhost */
