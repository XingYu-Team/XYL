/* PluginKit host process - command line (SPEC.md section 9, step 1).
 *
 * Parsing is deliberately tolerant: the host only speaks the PluginKit
 * protocol, so switches it does not know (browser-engine or OS switches such as
 * --type=renderer, --lang=..., --no-sandbox ...) are ignored instead of being
 * rejected.  --cef / --cef-single-process are still parsed for command line
 * compatibility and then ignored: the host carries no browser engine at all
 * (SPEC 8.0), plugins initialise their own.
 */
#ifndef PKHOST_HOST_CMDLINE_H
#define PKHOST_HOST_CMDLINE_H

#include <stdint.h>

#include <string>

#include "host_context.h"

namespace pkhost {

/* ------------------------------------------------------------------ */
/* command line                                                        */
/* ------------------------------------------------------------------ */
struct CmdLine {
  std::string pluginPath;
  std::string pluginId;
  std::string pipeName;
  std::string rawSession;
  /* Accepted for compatibility only: the host no longer initialises CEF, so
   * these two switches are parsed, logged once at DEBUG and ignored. */
  bool compatEngineFlag;
  bool compatSingleProcessFlag;
  bool verbose;
  bool help;
  uint32_t parentPid;

  CmdLine()
      : compatEngineFlag(false),
        compatSingleProcessFlag(false),
        verbose(false),
        help(false),
        parentPid(0) {}
};

bool NeedsValue(const std::string& key);

bool ParseArgs(int argc, wchar_t** argv, CmdLine* out, std::string* err);

bool ValidateArgs(const CmdLine& cmd, std::string* err);

/* Relative --plugin paths are resolved against the current directory. */
std::string MakeAbsolute(const std::string& path);

/* Usage text, printed for --help and in the "bad command line" diagnostic. */
void PrintUsage();

/* Copy the parsed switches into the process wide HostOptions. */
void FillHostOptions(const CmdLine& cmd, HostOptions* out);

} /* namespace pkhost */

#endif /* PKHOST_HOST_CMDLINE_H */
