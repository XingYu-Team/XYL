// common.cpp —— 通用基础工具实现
// 职责：见 common.h。仅依赖 Win32 + 标准库，不引入任何第三方库。
#include "common.h"

#include <windows.h>

#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>

namespace xyl {
namespace {

std::mutex g_logMutex;

// 日志同时追加到 exe 目录下的 server.log：stdout 被重定向或不可用时（例如被宿主
// 当成后台进程启动）仍能留证。文件超过 4MB 时自动重置，避免无限增长。
void AppendLogFileLocked(const std::string& line) {
  static std::string path;
  static bool inited = false;
  if (!inited) {
    inited = true;
    std::string dir = ExeDirectory();
    if (!dir.empty()) path = JoinPath(dir, "server.log");
  }
  if (path.empty()) return;
  std::wstring w = Utf8ToWide(path);
  if (w.empty()) return;
  WIN32_FILE_ATTRIBUTE_DATA fad;
  if (::GetFileAttributesExW(w.c_str(), GetFileExInfoStandard, &fad)) {
    ULARGE_INTEGER sz;
    sz.LowPart = fad.nFileSizeLow;
    sz.HighPart = fad.nFileSizeHigh;
    if (sz.QuadPart > 4ULL * 1024ULL * 1024ULL) {
      ::DeleteFileW(w.c_str());
    }
  }
  HANDLE h = ::CreateFileW(w.c_str(), FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr,
                           OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
  if (h == INVALID_HANDLE_VALUE) return;
  DWORD wrote = 0;
  ::WriteFile(h, line.data(), (DWORD)line.size(), &wrote, nullptr);
  ::CloseHandle(h);
}

// 统一日志输出：时间戳 + 级别 + 正文，单次 fwrite 保证不与其他线程交错。
void LogRaw(const char* level, const std::string& msg) {
  std::string line = "[" + NowStamp() + "] " + level + " " + msg + "\n";
  std::lock_guard<std::mutex> guard(g_logMutex);
  std::fwrite(line.data(), 1, line.size(), stdout);
  std::fflush(stdout);
  AppendLogFileLocked(line);
}

}  // namespace

std::wstring Utf8ToWide(const std::string& s) {
  if (s.empty()) return std::wstring();
  int need = ::MultiByteToWideChar(CP_UTF8, 0, s.data(), (int)s.size(), nullptr, 0);
  if (need <= 0) return std::wstring();
  std::wstring out((size_t)need, L'\0');
  ::MultiByteToWideChar(CP_UTF8, 0, s.data(), (int)s.size(), &out[0], need);
  return out;
}

std::string WideToUtf8(const std::wstring& s) {
  if (s.empty()) return std::string();
  int need = ::WideCharToMultiByte(CP_UTF8, 0, s.data(), (int)s.size(), nullptr, 0, nullptr, nullptr);
  if (need <= 0) return std::string();
  std::string out((size_t)need, '\0');
  ::WideCharToMultiByte(CP_UTF8, 0, s.data(), (int)s.size(), &out[0], need, nullptr, nullptr);
  return out;
}

uint64_t NowUnixSeconds() {
  FILETIME ft;
  ::GetSystemTimeAsFileTime(&ft);
  ULARGE_INTEGER v;
  v.LowPart = ft.dwLowDateTime;
  v.HighPart = ft.dwHighDateTime;
  // FILETIME 起点 1601-01-01，单位 100ns；减去 1970 到 1601 的偏移。
  const uint64_t kEpochDiff100ns = 116444736000000000ULL;
  if (v.QuadPart < kEpochDiff100ns) return 0;
  return (v.QuadPart - kEpochDiff100ns) / 10000000ULL;
}

std::string NowStamp() {
  SYSTEMTIME st;
  ::GetLocalTime(&st);
  char buf[40];
  std::snprintf(buf, sizeof(buf), "%04d-%02d-%02d %02d:%02d:%02d", (int)st.wYear, (int)st.wMonth,
                (int)st.wDay, (int)st.wHour, (int)st.wMinute, (int)st.wSecond);
  return std::string(buf);
}

std::string HttpDateNow() {
  static const char* kWd[] = {"Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"};
  static const char* kMon[] = {"Jan", "Feb", "Mar", "Apr", "May", "Jun",
                               "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"};
  SYSTEMTIME st;
  ::GetSystemTime(&st);
  char buf[64];
  std::snprintf(buf, sizeof(buf), "%s, %02d %s %04d %02d:%02d:%02d GMT", kWd[st.wDayOfWeek & 7],
                (int)st.wDay, kMon[(st.wMonth - 1) & 15], (int)st.wYear, (int)st.wHour,
                (int)st.wMinute, (int)st.wSecond);
  return std::string(buf);
}

void LogInfo(const std::string& msg) { LogRaw("INFO ", msg); }
void LogWarn(const std::string& msg) { LogRaw("WARN ", msg); }
void LogError(const std::string& msg) { LogRaw("ERROR", msg); }

void LogAccess(const std::string& method, const std::string& path, int status, long long ms) {
  LogRaw("ACCESS", method + " " + path + " " + std::to_string(status) + " " + std::to_string(ms) + "ms");
}

std::string ExeDirectory() {
  std::wstring buf(MAX_PATH, L'\0');
  for (;;) {
    DWORD n = ::GetModuleFileNameW(nullptr, &buf[0], (DWORD)buf.size());
    if (n == 0) return std::string();
    if (n < buf.size() - 1) {
      buf.resize(n);
      break;
    }
    buf.resize(buf.size() * 2);
  }
  size_t slash = buf.find_last_of(L"\\/");
  if (slash == std::wstring::npos) return std::string();
  return WideToUtf8(buf.substr(0, slash + 1));
}

std::string JoinPath(const std::string& dir, const std::string& name) {
  if (dir.empty()) return name;
  char last = dir[dir.size() - 1];
  if (last == '\\' || last == '/') return dir + name;
  return dir + "\\" + name;
}

std::string ParentDirectory(const std::string& path) {
  size_t slash = path.find_last_of("\\/");
  if (slash == std::string::npos) return std::string();
  return path.substr(0, slash);
}

bool EnsureDirectory(const std::string& path) {
  std::wstring w = Utf8ToWide(path);
  if (w.empty()) return false;
  if (::CreateDirectoryW(w.c_str(), nullptr)) return true;
  return ::GetLastError() == ERROR_ALREADY_EXISTS;
}

bool FileExists(const std::string& path) {
  std::wstring w = Utf8ToWide(path);
  if (w.empty()) return false;
  DWORD attr = ::GetFileAttributesW(w.c_str());
  return attr != INVALID_FILE_ATTRIBUTES && (attr & FILE_ATTRIBUTE_DIRECTORY) == 0;
}

bool ReadFileBytes(const std::string& path, std::string& out) {
  out.clear();
  std::wstring w = Utf8ToWide(path);
  if (w.empty()) return false;
  HANDLE h = ::CreateFileW(w.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr,
                           OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
  if (h == INVALID_HANDLE_VALUE) return false;
  LARGE_INTEGER size;
  if (!::GetFileSizeEx(h, &size) || size.QuadPart < 0) {
    ::CloseHandle(h);
    return false;
  }
  out.resize((size_t)size.QuadPart);
  size_t offset = 0;
  while (offset < out.size()) {
    DWORD chunk = (DWORD)((out.size() - offset) > 65536 ? 65536 : (out.size() - offset));
    DWORD got = 0;
    if (!::ReadFile(h, &out[offset], chunk, &got, nullptr) || got == 0) {
      ::CloseHandle(h);
      out.clear();
      return false;
    }
    offset += got;
  }
  ::CloseHandle(h);
  return true;
}

bool WriteFileAtomic(const std::string& path, const std::string& data) {
  std::string tmp = path + ".tmp";
  std::wstring wtmp = Utf8ToWide(tmp);
  std::wstring wdst = Utf8ToWide(path);
  if (wtmp.empty() || wdst.empty()) return false;
  HANDLE h = ::CreateFileW(wtmp.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS,
                           FILE_ATTRIBUTE_NORMAL, nullptr);
  if (h == INVALID_HANDLE_VALUE) return false;
  size_t offset = 0;
  bool ok = true;
  while (offset < data.size()) {
    DWORD chunk = (DWORD)((data.size() - offset) > 65536 ? 65536 : (data.size() - offset));
    DWORD wrote = 0;
    if (!::WriteFile(h, data.data() + offset, chunk, &wrote, nullptr) || wrote == 0) {
      ok = false;
      break;
    }
    offset += wrote;
  }
  ::CloseHandle(h);
  if (!ok) {
    ::DeleteFileW(wtmp.c_str());
    return false;
  }
  if (!::MoveFileExW(wtmp.c_str(), wdst.c_str(), MOVEFILE_REPLACE_EXISTING)) {
    ::DeleteFileW(wtmp.c_str());
    return false;
  }
  return true;
}

int64_t FileMTimeUnix(const std::string& path) {
  std::wstring w = Utf8ToWide(path);
  if (w.empty()) return -1;
  WIN32_FILE_ATTRIBUTE_DATA fad;
  if (!::GetFileAttributesExW(w.c_str(), GetFileExInfoStandard, &fad)) return -1;
  ULARGE_INTEGER v;
  v.LowPart = fad.ftLastWriteTime.dwLowDateTime;
  v.HighPart = fad.ftLastWriteTime.dwHighDateTime;
  const uint64_t kEpochDiff100ns = 116444736000000000ULL;
  if (v.QuadPart < kEpochDiff100ns) return 0;
  return (int64_t)((v.QuadPart - kEpochDiff100ns) / 10000000ULL);
}

std::string ToLowerAscii(std::string s) {
  for (char& c : s) {
    if (c >= 'A' && c <= 'Z') c = (char)(c - 'A' + 'a');
  }
  return s;
}

std::string TrimAscii(const std::string& s) {
  size_t b = 0;
  size_t e = s.size();
  while (b < e && (s[b] == ' ' || s[b] == '\t' || s[b] == '\r' || s[b] == '\n')) ++b;
  while (e > b && (s[e - 1] == ' ' || s[e - 1] == '\t' || s[e - 1] == '\r' || s[e - 1] == '\n')) --e;
  return s.substr(b, e - b);
}

bool StartsWith(const std::string& s, const std::string& prefix) {
  return s.size() >= prefix.size() && s.compare(0, prefix.size(), prefix) == 0;
}

bool EndsWith(const std::string& s, const std::string& suffix) {
  return s.size() >= suffix.size() && s.compare(s.size() - suffix.size(), suffix.size(), suffix) == 0;
}

bool StartsWithNoCase(const std::string& s, const std::string& prefix) {
  if (s.size() < prefix.size()) return false;
  for (size_t i = 0; i < prefix.size(); ++i) {
    char a = s[i];
    char b = prefix[i];
    if (a >= 'A' && a <= 'Z') a = (char)(a - 'A' + 'a');
    if (b >= 'A' && b <= 'Z') b = (char)(b - 'A' + 'a');
    if (a != b) return false;
  }
  return true;
}

std::string PercentDecode(const std::string& s) {
  std::string out;
  out.reserve(s.size());
  for (size_t i = 0; i < s.size(); ++i) {
    if (s[i] == '%' && i + 2 < s.size()) {
      auto hexval = [](char c) -> int {
        if (c >= '0' && c <= '9') return c - '0';
        if (c >= 'a' && c <= 'f') return c - 'a' + 10;
        if (c >= 'A' && c <= 'F') return c - 'A' + 10;
        return -1;
      };
      int hi = hexval(s[i + 1]);
      int lo = hexval(s[i + 2]);
      if (hi >= 0 && lo >= 0) {
        out.push_back((char)((hi << 4) | lo));
        i += 2;
        continue;
      }
    }
    out.push_back(s[i]);
  }
  return out;
}

std::string JsonEscape(const std::string& s) {
  std::string out;
  out.reserve(s.size() + 8);
  for (unsigned char c : s) {
    switch (c) {
      case '"': out += "\\\""; break;
      case '\\': out += "\\\\"; break;
      case '\n': out += "\\n"; break;
      case '\r': out += "\\r"; break;
      case '\t': out += "\\t"; break;
      case '\b': out += "\\b"; break;
      case '\f': out += "\\f"; break;
      default:
        if (c < 0x20) {
          char buf[8];
          std::snprintf(buf, sizeof(buf), "\\u%04x", (int)c);
          out += buf;
        } else {
          out.push_back((char)c);
        }
    }
  }
  return out;
}

std::string HexEncodeLower(const uint8_t* data, size_t len) {
  static const char* kHex = "0123456789abcdef";
  std::string out;
  out.resize(len * 2);
  for (size_t i = 0; i < len; ++i) {
    out[i * 2] = kHex[data[i] >> 4];
    out[i * 2 + 1] = kHex[data[i] & 0x0f];
  }
  return out;
}

bool ConstantTimeEquals(const std::string& a, const std::string& b) {
  if (a.size() != b.size()) return false;
  unsigned char diff = 0;
  for (size_t i = 0; i < a.size(); ++i) {
    diff |= (unsigned char)(a[i] ^ b[i]);
  }
  return diff == 0;
}

}  // namespace xyl
