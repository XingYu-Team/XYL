/* PluginKit - platform helpers (UTF-8 in, Win32 at the edges).
 * Frozen contract: do not modify.
 */
#ifndef PK_PLATFORM_H
#define PK_PLATFORM_H

#include <stdint.h>
#include <stddef.h>
#include <stdarg.h>
#include <string>
#include <vector>

namespace pk {

/* ---- strings ---- */
std::string  Utf8FromWide(const wchar_t* w);
std::wstring WideFromUtf8(const std::string& utf8);
std::string  FormatV(const char* fmt, va_list ap);      /* printf-style, UTF-8 out */
std::string  LastErrorText(uint32_t err);
uint32_t     LastError();

/* ---- paths (all UTF-8, backslash separated) ---- */
std::string JoinPath(const std::string& a, const std::string& b);
std::string ExeDirectory();                             /* trailing backslash */
std::string ExePath();
std::string DirName(const std::string& path);           /* trailing backslash or "" */
std::string BaseName(const std::string& path);
std::string StripExt(const std::string& path);
std::string LowerAscii(const std::string& s);
std::string Trim(const std::string& s);
bool        StrEqNoCase(const std::string& a, const std::string& b);
std::vector<std::string> SplitString(const std::string& s, char sep);

/* ---- files ---- */
bool FileExists(const std::string& utf8Path);
bool DirExists(const std::string& utf8Path);
bool MakeDirs(const std::string& utf8Path);             /* recursive, ok if exists */
bool ReadFileAll(const std::string& utf8Path, std::string* out);
bool WriteFileAll(const std::string& utf8Path, const void* data, size_t len);

/* ---- process ---- */
uint32_t    CurrentPid();
uint64_t    TickMs();
uint64_t    UnixTimeMs();
std::string IsoTimeNow();                               /* 2026-12-01T12:00:00.123 (local) */
std::string CurrentProcessPath();
uint32_t    OsMajorMinor();                             /* 0x0601 for Win7 */
bool        IsWow64();

} /* namespace pk */

#endif /* PK_PLATFORM_H */
