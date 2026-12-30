/* PluginKit - logging.  Frozen contract: do not modify. */
#ifndef PK_LOG_H
#define PK_LOG_H

#include <stdint.h>
#include <stddef.h>
#include <string>

namespace pk {

enum LogLevel {
  PKL_TRACE = 0,
  PKL_DEBUG = 1,
  PKL_INFO  = 2,
  PKL_WARN  = 3,
  PKL_ERROR = 4,
  PKL_FATAL = 5
};

/* Sink callback: `text` is NUL terminated UTF-8, valid only during the call. */
typedef void (*LogSinkFn)(void* user, int level, const char* text, uint64_t tickMs);

void SetLogSink(LogSinkFn fn, void* user);      /* replaces the primary sink */
void AddStderrSink();                           /* append builtin stderr sink */
void AddFileSink(const std::string& utf8Path);  /* append builtin file sink (append mode) */
void RemoveBuiltinSinks();
void ShutdownLog();                             /* flush + close file sinks */

void SetLogMinLevel(int level);
int  GetLogMinLevel();

void LogWrite(int level, const char* fmt, ...);
const char* LogLevelName(int level);
int LogLevelFromName(const char* name);

/* Convenience wrappers. */
void LogT(const char* fmt, ...);
void LogD(const char* fmt, ...);
void LogI(const char* fmt, ...);
void LogW(const char* fmt, ...);
void LogE(const char* fmt, ...);

} /* namespace pk */

#endif /* PK_LOG_H */
