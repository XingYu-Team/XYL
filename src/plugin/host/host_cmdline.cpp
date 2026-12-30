/* PluginKit host process - command line parsing, validation and usage text.
 *
 * Moved verbatim out of main.cpp (SPEC.md section 9, step 1).  Nothing here
 * touches the pipe, the plugin or the message pump; the only side effect is the
 * DEBUG log line emitted for switches the host deliberately ignores.
 */
#include "host_cmdline.h"

#include <windows.h>

#include <cstdio>
#include <cstdlib>
#include <string>
#include <vector>

#include "pk_log.h"
#include "pk_platform.h"

namespace pkhost {

using namespace pk;

bool NeedsValue(const std::string& key) {
  return key == "plugin" || key == "id" || key == "pipe" || key == "session" ||
         key == "cef" || key == "parent-pid" || key == "config";
}

bool ParseArgs(int argc, wchar_t** argv, CmdLine* out, std::string* err) {
  for (int i = 1; i < argc; ++i) {
    const std::string arg = pk::Utf8FromWide(argv[i]);
    if (arg.size() < 3 || arg[0] != '-' || arg[1] != '-') continue; /* value or foreign */

    std::string key = arg.substr(2);
    std::string val;
    bool inlineVal = false;
    const size_t eq = key.find('=');
    if (eq != std::string::npos) {
      val = key.substr(eq + 1);
      key = key.substr(0, eq);
      inlineVal = true;
    }
    key = pk::LowerAscii(key);

    if (key == "help" || key == "h") {
      out->help = true;
      continue;
    }
    if (key == "verbose" || key == "v") {
      out->verbose = !inlineVal || (val != "0" && !pk::StrEqNoCase(val, "false"));
      continue;
    }
    if (key == "cef-single-process" || key == "cef-single") {
      out->compatSingleProcessFlag = !inlineVal || (val != "0" && !pk::StrEqNoCase(val, "false"));
      continue;
    }
    if (!NeedsValue(key)) {
      /* Unknown switch: almost certainly a browser-engine or OS switch
       * (--type=renderer, --lang=..., --no-sandbox ...).  We only speak the
       * PluginKit protocol, so anything we do not know is ignored here. */
      pk::LogD("忽略未知命令行开关 --%s", key.c_str());
      continue;
    }

    if (!inlineVal) {
      if (i + 1 >= argc) {
        if (err) *err = "--" + key + " requires a value";
        return false;
      }
      val = pk::Utf8FromWide(argv[++i]);
    }

    if (key == "plugin") {
      out->pluginPath = val;
    } else if (key == "id") {
      out->pluginId = val;
    } else if (key == "pipe") {
      out->pipeName = val;
    } else if (key == "session") {
      out->rawSession = val;
    } else if (key == "cef") {
      /* Compatibility only: the plugin owns CEF, not the host (SPEC 8.0). */
      out->compatEngineFlag = true;
    } else if (key == "parent-pid") {
      char* end = NULL;
      const unsigned long pid = strtoul(val.c_str(), &end, 10);
      if (end == val.c_str()) {
        if (err) *err = "--parent-pid expects a number, got '" + val + "'";
        return false;
      }
      out->parentPid = (uint32_t)pid;
    } else if (key == "config") {
      /* legacy/ignored: configuration always comes from the HELLO_ACK frame */
      pk::LogD("忽略 --config (配置由 HELLO_ACK 下发)");
    }
  }
  return true;
}

bool ValidateArgs(const CmdLine& cmd, std::string* err) {
  if (cmd.pluginPath.empty()) {
    if (err) *err = "missing required --plugin <dll>";
    return false;
  }
  if (cmd.pluginId.empty()) {
    if (err) *err = "missing required --id <pluginId>";
    return false;
  }
  if (cmd.pipeName.empty()) {
    if (err) *err = "missing required --pipe <pipeName>";
    return false;
  }
  return true;
}

std::string MakeAbsolute(const std::string& path) {
  if (path.empty()) return path;
  /* Already rooted (C:\... or \\server\share or \foo)? */
  if ((path.size() >= 2 && path[1] == ':') || (path.size() >= 2 && path[0] == '\\' && path[1] == '\\')) {
    return path;
  }
  const std::wstring w = pk::WideFromUtf8(path);
  std::vector<wchar_t> buf(MAX_PATH * 4, 0);
  for (;;) {
    const DWORD n = ::GetFullPathNameW(w.c_str(), (DWORD)buf.size(), &buf[0], NULL);
    if (n == 0) return path;
    if (n < buf.size()) break;
    buf.assign(n + 1, 0);
  }
  return pk::Utf8FromWide(&buf[0]);
}

void PrintUsage() {
  fprintf(stderr,
          "pkhost.exe --plugin <dll> --id <pluginId> --pipe <pipeName>\n"
          "           [--cef 0|1] [--session <name>] [--verbose] [--parent-pid <pid>]\n");
}

void FillHostOptions(const CmdLine& cmd, HostOptions* out) {
  if (!out) return;
  out->pluginId = cmd.pluginId;
  out->pipeName = cmd.pipeName;
  out->session = cmd.rawSession;
  out->verbose = cmd.verbose;
  out->parentPid = cmd.parentPid;
  out->dllPath = MakeAbsolute(cmd.pluginPath);
}

} /* namespace pkhost */
