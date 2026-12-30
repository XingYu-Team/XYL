/* PluginKit - plugin.ini scanning / parsing implementation. */

#include "plugin_manifest.h"

#include <windows.h>

#include <algorithm>
#include <map>
#include <string>
#include <vector>

#include "pk_ini.h"
#include "pk_log.h"
#include "pk_platform.h"

namespace pk {
namespace mgr {

namespace {

struct RawEntry {
  std::string section;
  std::string key;
  std::string value;
};

/* Minimal line scanner used as a fallback for the [config] / [deps] sections
 * and to enumerate the keys that are actually present in the file (pk::Ini
 * does not expose which section a key came from). */
void ScanLines(const std::string& text, std::vector<RawEntry>* out) {
  std::string section;
  size_t i = 0;
  const size_t n = text.size();

  /* skip UTF-8 BOM */
  if (n >= 3 && (unsigned char)text[0] == 0xEF &&
      (unsigned char)text[1] == 0xBB && (unsigned char)text[2] == 0xBF) {
    i = 3;
  }

  while (i < n) {
    size_t eol = text.find('\n', i);
    if (eol == std::string::npos) eol = n;
    std::string line = text.substr(i, eol - i);
    i = eol + 1;

    /* trim */
    size_t b = 0, e = line.size();
    while (b < e && (line[b] == ' ' || line[b] == '\t' || line[b] == '\r')) ++b;
    while (e > b && (line[e - 1] == ' ' || line[e - 1] == '\t' || line[e - 1] == '\r')) --e;
    line = line.substr(b, e - b);
    if (line.empty()) continue;
    if (line[0] == '#' || line[0] == ';') continue;

    if (line[0] == '[') {
      size_t close = line.find(']');
      if (close != std::string::npos) {
        std::string s = line.substr(1, close - 1);
        section = pk::LowerAscii(pk::Trim(s));
      }
      continue;
    }

    size_t eq = line.find('=');
    if (eq == std::string::npos) continue;
    RawEntry e2;
    e2.section = section;
    e2.key = pk::LowerAscii(pk::Trim(line.substr(0, eq)));
    e2.value = pk::Trim(line.substr(eq + 1));
    if (e2.key.empty()) continue;
    out->push_back(e2);
  }
}

std::string FindInSection(const std::vector<RawEntry>& entries,
                          const std::string& section,
                          const std::string& key) {
  for (size_t i = 0; i < entries.size(); ++i) {
    if (entries[i].section == section && entries[i].key == key) return entries[i].value;
  }
  return std::string();
}

/* Split a dependency list written as "a, b;c". */
std::vector<std::string> SplitList(const std::string& s) {
  std::vector<std::string> out;
  std::string cur;
  for (size_t i = 0; i < s.size(); ++i) {
    char c = s[i];
    if (c == ',' || c == ';' || c == ' ' || c == '\t') {
      if (!cur.empty()) {
        out.push_back(pk::LowerAscii(cur));
        cur.clear();
      }
      continue;
    }
    cur.push_back(c);
  }
  if (!cur.empty()) out.push_back(pk::LowerAscii(cur));
  return out;
}

/* Absolute path for a possibly relative one (the file need not exist yet).
 * Paths handed to pkhost.exe must be absolute: the host runs with the plugin
 * directory as its working directory, so a relative --plugin would be resolved
 * against that directory and end up duplicated. */
std::string AbsPath(const std::string& p) {
  if (p.empty()) return p;
  const std::wstring w = pk::WideFromUtf8(p);
  DWORD need = GetFullPathNameW(w.c_str(), 0, NULL, NULL);
  if (need == 0) return p;
  std::vector<wchar_t> buf((size_t)need + 1, L'\0');
  const DWORD got = GetFullPathNameW(w.c_str(), need + 1, &buf[0], NULL);
  if (got == 0) return p;
  return pk::Utf8FromWide(&buf[0]);
}

bool ListSubdirs(const std::string& dir, std::vector<std::string>* names) {  const std::string pattern = pk::JoinPath(dir, "*");
  WIN32_FIND_DATAW fd;
  HANDLE h = FindFirstFileW(pk::WideFromUtf8(pattern).c_str(), &fd);
  if (h == INVALID_HANDLE_VALUE) return false;
  do {
    if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0) continue;
    const wchar_t* nm = fd.cFileName;
    if (nm[0] == L'\0') continue;
    if (nm[0] == L'.' && nm[1] == L'\0') continue;
    if (nm[0] == L'.' && nm[1] == L'.' && nm[2] == L'\0') continue;
    names->push_back(pk::Utf8FromWide(nm));
  } while (FindNextFileW(h, &fd) != FALSE);
  FindClose(h);
  return true;
}

bool ContainsCef(const std::vector<std::string>& tokens) {
  for (size_t i = 0; i < tokens.size(); ++i) {
    if (tokens[i] == "cef") return true;
  }
  return false;
}

} /* namespace */

PluginManifest::PluginManifest()
    : requiresCef(false),
      autoStart(true),
      priority(100),
      restart("on-fail"),
      maxRestarts(3),
      restartWindowMs(60000),
      dllExists(false) {}

bool LoadManifest(const std::string& pluginDir,
                  const std::string& dirName,
                  PluginManifest* out,
                  std::string* err) {
  if (out == NULL) return false;
  const std::string dirPath = AbsPath(pk::JoinPath(pluginDir, dirName));
  const std::string iniPath = pk::JoinPath(dirPath, "plugin.ini");

  std::string text;
  if (!pk::ReadFileAll(iniPath, &text)) {
    if (err) *err = "无法读取 " + iniPath;
    return false;
  }

  pk::Ini ini;
  const bool iniOk = ini.parse(text);

  std::vector<RawEntry> raw;
  ScanLines(text, &raw);

  PluginManifest m;
  m.dirName = dirName;
  m.dirPath = dirPath;
  m.iniPath = iniPath;

  /* id / name / version / dll */
  m.id = iniOk ? ini.get("id") : FindInSection(raw, std::string(), "id");
  if (m.id.empty()) m.id = FindInSection(raw, std::string(), "id");
  if (m.id.empty()) m.id = dirName;
  m.id = pk::LowerAscii(pk::Trim(m.id));

  m.name = iniOk ? ini.get("name") : std::string();
  if (m.name.empty()) m.name = m.id;
  m.name = pk::Trim(m.name);

  m.version = iniOk ? ini.get("version") : std::string();
  if (m.version.empty()) m.version = FindInSection(raw, std::string(), "version");

  m.dllName = iniOk ? ini.get("dll") : std::string();
  if (m.dllName.empty()) m.dllName = FindInSection(raw, std::string(), "dll");
  if (m.dllName.empty()) m.dllName = m.id + ".dll";
  m.dllName = pk::Trim(m.dllName);
  m.dllPath = pk::JoinPath(dirPath, m.dllName);
  m.dllExists = pk::FileExists(m.dllPath);

  m.requires = iniOk ? ini.get("requires") : std::string();
  if (m.requires.empty()) m.requires = FindInSection(raw, std::string(), "requires");
  m.requires = pk::Trim(m.requires);
  m.requiresCef = ContainsCef(SplitList(m.requires));

  m.env = iniOk ? ini.get("env") : std::string();
  if (m.env.empty()) m.env = FindInSection(raw, std::string(), "env");

  m.autoStart = iniOk ? ini.getBool("auto_start", true) : true;
  m.priority = (int)(iniOk ? ini.getInt("priority", 100) : 100);
  m.maxRestarts = (int)(iniOk ? ini.getInt("max_restarts", 3) : 3);
  if (m.maxRestarts < 0) m.maxRestarts = 0;

  /* 重启预算的时间窗。0 = 永不自动重置（老行为）；负值按 0 处理。 */
  m.restartWindowMs = (int)(iniOk ? ini.getInt("restart_window_ms", 60000) : 60000);
  if (m.restartWindowMs < 0) m.restartWindowMs = 0;

  m.restart = pk::LowerAscii(iniOk ? ini.get("restart") : std::string());
  if (m.restart.empty()) m.restart = FindInSection(raw, std::string(), "restart");
  m.restart = pk::LowerAscii(pk::Trim(m.restart));
  if (m.restart != "off" && m.restart != "on-fail" && m.restart != "always") {
    if (!m.restart.empty() && m.restart != "on-fail") {
      if (err) *err = "未知的重启策略 '" + m.restart + "'，改用 on-fail";
    }
    m.restart = "on-fail";
  }

  /* [deps] requires_plugins */
  std::string deps;
  if (iniOk && ini.has("deps/requires_plugins")) {
    deps = ini.get("deps/requires_plugins");
  } else {
    deps = FindInSection(raw, "deps", "requires_plugins");
  }
  m.requiresPlugins = SplitList(pk::Trim(deps));

  /* [config] * -- the whole section goes to the host as the config map */
  for (size_t i = 0; i < raw.size(); ++i) {
    if (raw[i].section != "config") continue;
    std::string value = raw[i].value;
    if (iniOk) {
      const std::string q = "config/" + raw[i].key;
      if (ini.has(q)) value = ini.get(q);
    }
    m.config[raw[i].key] = value;
  }

  /* [sandbox] * -- SPEC.md 14.2.  Parsed with the same raw-line scanner so a
   * manifest pk::Ini rejected still yields a sandbox section. */
  {
    std::vector<SandboxRawEntry> sbRaw;
    sbRaw.reserve(raw.size());
    for (size_t i = 0; i < raw.size(); ++i) {
      if (raw[i].section != "sandbox") continue;
      SandboxRawEntry e;
      e.section = raw[i].section;
      e.key = raw[i].key;
      e.value = raw[i].value;
      sbRaw.push_back(e);
    }
    SandboxSettingsFromIni(iniOk, ini, &sbRaw, &m.sandbox);
    if (m.sandbox.enabled) {
      pk::LogI("插件 '%s': 沙箱已启用 (mode=%s audit_only=%d job_max_procs=%d)",
               m.id.c_str(), m.sandbox.whitelist ? "whitelist" : "blacklist",
               m.sandbox.auditOnly ? 1 : 0, m.sandbox.jobMaxProcs);
    }
  }

  *out = m;
  return true;
}

bool ScanPluginDir(const std::string& pluginDir,
                   std::vector<PluginManifest>* out,
                   std::vector<std::string>* warnings) {
  if (out == NULL) return false;
  out->clear();

  if (!pk::DirExists(pluginDir)) {
    if (warnings) warnings->push_back("插件目录不存在：" + pluginDir);
    return false;
  }

  std::vector<std::string> names;
  if (!ListSubdirs(pluginDir, &names)) {
    if (warnings) warnings->push_back("无法枚举插件目录 " + pluginDir);
    return false;
  }
  std::sort(names.begin(), names.end());

  for (size_t i = 0; i < names.size(); ++i) {
    const std::string iniPath = pk::JoinPath(pk::JoinPath(pluginDir, names[i]), "plugin.ini");
    if (!pk::FileExists(iniPath)) continue; /* not a plugin directory */

    PluginManifest m;
    std::string err;
    if (!LoadManifest(pluginDir, names[i], &m, &err)) {
      if (warnings) warnings->push_back("跳过 " + names[i] + ": " + err);
      continue;
    }
    if (!err.empty() && warnings) warnings->push_back(names[i] + ": " + err);
    if (!m.dllExists && warnings) {
      warnings->push_back("plugin '" + m.id + "': 未找到 dll，路径为 " + m.dllPath);
    }
    out->push_back(m);
  }
  return true;
}

std::vector<size_t> StartOrderOf(const std::vector<PluginManifest>& plugins,
                                 std::vector<std::string>* warnings) {
  std::vector<size_t> order;
  const size_t n = plugins.size();
  if (n == 0) return order;

  /* base ordering: priority ascending, then id ascending */
  std::vector<size_t> base;
  for (size_t i = 0; i < n; ++i) base.push_back(i);
  for (size_t i = 1; i < base.size(); ++i) { /* insertion sort: tiny n */
    size_t cur = base[i];
    size_t j = i;
    while (j > 0) {
      const PluginManifest& a = plugins[base[j - 1]];
      const PluginManifest& b = plugins[cur];
      bool swapIt = (a.priority > b.priority) ||
                    (a.priority == b.priority && a.id > b.id);
      if (!swapIt) break;
      base[j] = base[j - 1];
      --j;
    }
    base[j] = cur;
  }

  std::map<std::string, size_t> byId;
  for (size_t i = 0; i < n; ++i) byId[plugins[i].id] = i;

  std::vector<bool> emitted(n, false);
  size_t remaining = n;
  while (remaining > 0) {
    bool progress = false;
    for (size_t bi = 0; bi < base.size(); ++bi) {
      const size_t idx = base[bi];
      if (emitted[idx]) continue;
      const PluginManifest& m = plugins[idx];

      bool ready = true;
      for (size_t d = 0; d < m.requiresPlugins.size(); ++d) {
        const std::string& dep = m.requiresPlugins[d];
        if (dep == m.id) continue;
        std::map<std::string, size_t>::const_iterator it = byId.find(dep);
        if (it == byId.end()) continue; /* missing dependency: not fatal */
        if (!emitted[it->second]) {
          ready = false;
          break;
        }
      }
      if (!ready) continue;

      emitted[idx] = true;
      order.push_back(idx);
      --remaining;
      progress = true;
      break; /* restart the sweep so dependencies keep the lead */
    }

    if (!progress) {
      /* dependency cycle: fall back to plain priority order and warn */
      if (warnings) {
        warnings->push_back("待启动插件之间存在依赖环；"
                            " 改用 priority 顺序启动");
      }
      for (size_t bi = 0; bi < base.size(); ++bi) {
        const size_t idx = base[bi];
        if (emitted[idx]) continue;
        emitted[idx] = true;
        order.push_back(idx);
        --remaining;
      }
    }
  }
  return order;
}

} /* namespace mgr */
} /* namespace pk */
