/* PluginKit - logging implementation.
 *
 * Thread safe, allocation-frugal, and above all non-throwing: a logging call
 * must never be able to take the process down.  Every sink invocation is
 * wrapped in try/catch(...) and the CRT calls are checked.
 *
 * Line format: "<local iso time> [<single letter level>] <text>"
 */

/* Keeps the CRT deprecation chatter quiet even when a caller does not pass
 * /D_CRT_SECURE_NO_WARNINGS (the root CMakeLists does).  Must precede every
 * header so that <stdio.h> sees it. */
#ifndef _CRT_SECURE_NO_WARNINGS
#define _CRT_SECURE_NO_WARNINGS 1
#endif

#include "pk_log.h"
#include "pk_platform.h"

#include <stdio.h>
#include <stdarg.h>
#include <wchar.h>

#include <string>
#include <vector>
#include <mutex>

namespace pk {

namespace {

/* Recursive so a sink that logs from inside a sink cannot self-deadlock. */
std::recursive_mutex g_mutex;

LogSinkFn g_primaryFn = NULL;
void* g_primaryUser = NULL;

struct BuiltinSink {
  int kind;   /* 0 = stderr, 1 = file */
  FILE* file; /* NULL for stderr */
};

std::vector<BuiltinSink> g_builtins;
int g_minLevel = PKL_INFO;

char LevelLetter(int level) {
  switch (level) {
    case PKL_TRACE: return 'T';
    case PKL_DEBUG: return 'D';
    case PKL_INFO:  return 'I';
    case PKL_WARN:  return 'W';
    case PKL_ERROR: return 'E';
    case PKL_FATAL: return 'F';
    default:        return '?';
  }
}

inline bool IsSpaceChar(char c) {
  return c == ' ' || c == '\t' || c == '\r' || c == '\n' || c == '\v' || c == '\f';
}

void WriteLineToFile(FILE* f, const std::string& line) {
  if (f == NULL) return;
  try {
    fwrite(line.data(), 1, line.size(), f);
    fputc('\n', f);
    fflush(f);
  } catch (...) {
    /* never propagate */
  }
}

void WriteLineToStderr(const std::string& line) {
  try {
    fwrite(line.data(), 1, line.size(), stderr);
    fputc('\n', stderr);
    fflush(stderr);
  } catch (...) {
  }
}

/* Core path: one formatting pass, then fan out to the sinks. */
void LogVA(int level, const char* fmt, va_list ap) {
  if (level < PKL_TRACE) level = PKL_TRACE;
  if (level > PKL_FATAL) level = PKL_FATAL;

  {
    std::lock_guard<std::recursive_mutex> lock(g_mutex);
    if (level < g_minLevel) return;
  }

  std::string text;
  if (fmt != NULL) text = FormatV(fmt, ap);

  std::string line;
  line.reserve(text.size() + 48);
  line.append(IsoTimeNow());
  line.append(" [");
  line.push_back(LevelLetter(level));
  line.append("] ");
  line.append(text);

  const uint64_t tick = TickMs();

  std::lock_guard<std::recursive_mutex> lock(g_mutex);

  if (g_primaryFn != NULL) {
    try {
      g_primaryFn(g_primaryUser, level, line.c_str(), tick);
    } catch (...) {
    }
  }

  for (size_t i = 0; i < g_builtins.size(); ++i) {
    if (g_builtins[i].kind == 0) {
      WriteLineToStderr(line);
    } else {
      WriteLineToFile(g_builtins[i].file, line);
    }
  }
}

} /* namespace */

/* -------------------------------------------------------------------- sinks */

void SetLogSink(LogSinkFn fn, void* user) {
  try {
    std::lock_guard<std::recursive_mutex> lock(g_mutex);
    g_primaryFn = fn;
    g_primaryUser = user;
  } catch (...) {
  }
}

void AddStderrSink() {
  try {
    std::lock_guard<std::recursive_mutex> lock(g_mutex);
    for (size_t i = 0; i < g_builtins.size(); ++i) {
      if (g_builtins[i].kind == 0) return; /* already present */
    }
    BuiltinSink s;
    s.kind = 0;
    s.file = NULL;
    g_builtins.push_back(s);
  } catch (...) {
  }
}

void AddFileSink(const std::string& utf8Path) {
  if (utf8Path.empty()) return;
  FILE* f = NULL;
  try {
    std::wstring w = WideFromUtf8(utf8Path);
    if (!w.empty()) f = _wfopen(w.c_str(), L"ab");
    if (f == NULL) f = fopen(utf8Path.c_str(), "ab");
  } catch (...) {
    f = NULL;
  }
  if (f == NULL) return;

  /* Log text is UTF-8 and contains Chinese.  Write a BOM when the file is
   * brand new so that Windows 7 Notepad (which does not sniff UTF-8) and other
   * ANSI-by-default viewers show the text correctly instead of mojibake.
   * Appending to an existing file leaves it untouched. */
  try {
    if (fseek(f, 0, SEEK_END) == 0 && ftell(f) == 0) {
      fwrite("\xEF\xBB\xBF", 1, 3, f);
      fflush(f);
    }
  } catch (...) {
  }

  try {
    std::lock_guard<std::recursive_mutex> lock(g_mutex);
    BuiltinSink s;
    s.kind = 1;
    s.file = f;
    g_builtins.push_back(s);
  } catch (...) {
    fclose(f);
  }
}

void RemoveBuiltinSinks() {
  try {
    std::lock_guard<std::recursive_mutex> lock(g_mutex);
    for (size_t i = 0; i < g_builtins.size(); ++i) {
      if (g_builtins[i].file != NULL) {
        try {
          fflush(g_builtins[i].file);
          fclose(g_builtins[i].file);
        } catch (...) {
        }
        g_builtins[i].file = NULL;
      }
    }
    g_builtins.clear();
  } catch (...) {
  }
}

void ShutdownLog() {
  try {
    std::lock_guard<std::recursive_mutex> lock(g_mutex);
    for (size_t i = 0; i < g_builtins.size(); ++i) {
      if (g_builtins[i].file != NULL) {
        try {
          fflush(g_builtins[i].file);
          fclose(g_builtins[i].file);
        } catch (...) {
        }
        g_builtins[i].file = NULL;
      }
    }
    g_builtins.clear();
    g_primaryFn = NULL;
    g_primaryUser = NULL;
  } catch (...) {
  }
}

/* -------------------------------------------------------------------- level */

void SetLogMinLevel(int level) {
  try {
    std::lock_guard<std::recursive_mutex> lock(g_mutex);
    g_minLevel = level;
  } catch (...) {
  }
}

int GetLogMinLevel() {
  try {
    std::lock_guard<std::recursive_mutex> lock(g_mutex);
    return g_minLevel;
  } catch (...) {
    return PKL_INFO;
  }
}

const char* LogLevelName(int level) {
  switch (level) {
    case PKL_TRACE: return "TRACE";
    case PKL_DEBUG: return "DEBUG";
    case PKL_INFO:  return "INFO";
    case PKL_WARN:  return "WARN";
    case PKL_ERROR: return "ERROR";
    case PKL_FATAL: return "FATAL";
    default:        return "UNKNOWN";
  }
}

int LogLevelFromName(const char* name) {
  if (name == NULL) return PKL_INFO;
  std::string s;
  for (const char* p = name; *p != '\0'; ++p) {
    char c = *p;
    if (c >= 'A' && c <= 'Z') c = (char)(c - 'A' + 'a');
    if (IsSpaceChar(c)) continue;
    s.push_back(c);
  }
  if (s.empty()) return PKL_INFO;
  if (s == "trace" || s == "t") return PKL_TRACE;
  if (s == "debug" || s == "d") return PKL_DEBUG;
  if (s == "info" || s == "i") return PKL_INFO;
  if (s == "warn" || s == "warning" || s == "w") return PKL_WARN;
  if (s == "error" || s == "err" || s == "e") return PKL_ERROR;
  if (s == "fatal" || s == "f") return PKL_FATAL;
  return PKL_INFO;
}

/* --------------------------------------------------------------------- write */

void LogWrite(int level, const char* fmt, ...) {
  try {
    va_list ap;
    va_start(ap, fmt);
    LogVA(level, fmt, ap);
    va_end(ap);
  } catch (...) {
    /* Logging must never throw out of here. */
  }
}

/* ------------------------------------------------------------- convenience */

void LogT(const char* fmt, ...) {
  try {
    va_list ap;
    va_start(ap, fmt);
    LogVA(PKL_TRACE, fmt, ap);
    va_end(ap);
  } catch (...) {
  }
}

void LogD(const char* fmt, ...) {
  try {
    va_list ap;
    va_start(ap, fmt);
    LogVA(PKL_DEBUG, fmt, ap);
    va_end(ap);
  } catch (...) {
  }
}

void LogI(const char* fmt, ...) {
  try {
    va_list ap;
    va_start(ap, fmt);
    LogVA(PKL_INFO, fmt, ap);
    va_end(ap);
  } catch (...) {
  }
}

void LogW(const char* fmt, ...) {
  try {
    va_list ap;
    va_start(ap, fmt);
    LogVA(PKL_WARN, fmt, ap);
    va_end(ap);
  } catch (...) {
  }
}

void LogE(const char* fmt, ...) {
  try {
    va_list ap;
    va_start(ap, fmt);
    LogVA(PKL_ERROR, fmt, ap);
    va_end(ap);
  } catch (...) {
  }
}

} /* namespace pk */
