/* PluginKit - plugin.ini discovery and parsing (manager side).
 *
 * Scans one level of subdirectories under --plugin-dir, reads
 * <dir>/<name>/plugin.ini with pk::Ini and produces a PluginManifest.
 */
#ifndef PK_MGR_PLUGIN_MANIFEST_H
#define PK_MGR_PLUGIN_MANIFEST_H

#include <stdint.h>

#include <map>
#include <string>
#include <vector>

#include "sandbox_proc.h"

namespace pk {
namespace mgr {

struct PluginManifest {
  std::string dirName;      /* subdirectory name under --plugin-dir */
  std::string dirPath;      /* absolute plugin directory */
  std::string iniPath;      /* <dirPath>\plugin.ini */
  std::string id;
  std::string name;
  std::string version;
  std::string dllName;      /* as written in the ini */
  std::string dllPath;      /* absolute */
  std::string requires;
  std::string env;          /* raw KEY=VALUE:KEY=VALUE list */
  bool        requiresCef;
  bool        autoStart;
  int         priority;
  std::string restart;      /* off | on-fail | always */
  int         maxRestarts;
  /* 重启预算的时间窗（毫秒，默认 60000，0 = 永不自动重置）。
   * 语义：距"本窗口第一次重启"超过这个时长，restarts 计数归零，
   * 于是"稳定跑了一段时间之后再崩"能重新获得完整的重试预算。
   * 只对带预算的策略（off / on-fail）有用；restart=always 不受预算约束。 */
  int         restartWindowMs;
  std::vector<std::string> requiresPlugins;
  std::map<std::string, std::string> config;
  /* [sandbox] section (SPEC.md 14.2).  Defaults to "completely off": when
   * enabled is false neither the A layer nor the B layer does anything and the
   * HELLO_ACK frame does not grow a `sandbox` map at all. */
  SandboxSettings sandbox;
  bool        dllExists;

  PluginManifest();
};

/* Scan <pluginDir> for one level of subdirectories containing plugin.ini.
 * Fills `out` sorted by the raw directory name; `warnings` gets human text
 * for skipped entries. Returns false only if the directory itself is unreadable. */
bool ScanPluginDir(const std::string& pluginDir,
                   std::vector<PluginManifest>* out,
                   std::vector<std::string>* warnings);

/* Load a single manifest from <pluginDir>\<dirName>\plugin.ini. */
bool LoadManifest(const std::string& pluginDir,
                  const std::string& dirName,
                  PluginManifest* out,
                  std::string* err);

/* Start order: dependency first, then priority ascending, then id ascending.
 * On a dependency cycle the remaining plugins are emitted in priority order and
 * a warning is appended. Returns indices into `plugins`. */
std::vector<size_t> StartOrderOf(const std::vector<PluginManifest>& plugins,
                                 std::vector<std::string>* warnings);

} /* namespace mgr */
} /* namespace pk */

#endif /* PK_MGR_PLUGIN_MANIFEST_H */
