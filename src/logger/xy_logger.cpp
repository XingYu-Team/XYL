// XYL · XingYu.Logger.dll 实现（C++ 流式 IO）
//
// 关于字符集的选择（有实测依据，别改成 wcout）：
//   std::wcout 在默认 "C" locale 下无法把宽字符转换到窄流，**中文会被静默丢弃**
//   （实测：wcout << L"wide-cjk-中文" 只写出了 "wide-cjk-"）。
//   本项目内部字符串统一 UTF-8，因此坚持用 std::cout 直接写 UTF-8 字节；
//   控制台若需正常显示中文，由宿主设置代码页（chcp 65001），而不是换 wcout。
#define XY_MODULE_LOGGER
#define XYL_SHARED_BUILD

#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <string>

#include <windows.h>

#include "../api/xy_os_client.h"
#include "xy_logger.h"

namespace {

CRITICAL_SECTION g_lock;
bool g_lock_ready = false;
std::ofstream g_file;
int g_min_level = XY::Log::kInfo;
bool g_console_mirror = true;
bool g_initialized = false;

const char* LevelName(int level) {
  switch (level) {
    case XY::Log::kDebug: return "DEBUG";
    case XY::Log::kInfo: return "INFO";
    case XY::Log::kWarn: return "WARN";
    case XY::Log::kError: return "ERROR";
    default: return "LOG";
  }
}

void FormatTimestamp(char* buf, size_t cap) {
  SYSTEMTIME st;
  GetLocalTime(&st);
  std::snprintf(buf, cap, "%04d-%02d-%02d %02d:%02d:%02d.%03d",
                static_cast<int>(st.wYear), static_cast<int>(st.wMonth),
                static_cast<int>(st.wDay), static_cast<int>(st.wHour),
                static_cast<int>(st.wMinute), static_cast<int>(st.wSecond),
                static_cast<int>(st.wMilliseconds));
}

// <exe>/XYLData/Config/logs/xyl.log（ConfigDir 会自动创建父目录）
std::string LogFilePath() {
  const std::string cfg = XY::OS::ConfigDir();
  if (cfg.empty()) {
    return std::string();
  }
  const std::string dir = XY::OS::JoinPath(cfg, "logs");
  XY::OS::EnsureDir(dir);
  return XY::OS::JoinPath(dir, "xyl.log");
}

// —— 日志轮转（只在 Init 的启动阶段做一次）——
//
// 背景：xyl.log 以 std::ios::app 打开，此前没有任何大小判断，长期运行会无限
// 增长（用户排查问题时日志常见几十甚至上百 MB）。策略取最简的一种：
//   1. 只在 Init 里、打开 ofstream **之前**检查一次大小；
//   2. 超过阈值就轮转，且只保留 1 份历史文件 xyl.log.1，不做多级轮转；
//   3. 运行期不滚动 —— Write 是热路径，不在里面加 stat / Move 与竞争，
//      单份 8 MB 的粒度对排查问题足够。
const std::uintmax_t kRotateThresholdBytes = 8ull * 1024ull * 1024ull;  // 8 MB
const char kRotateSuffix[] = ".1";  // xyl.log -> xyl.log.1

// UTF-8 -> 宽字符，与 ConsoleWriteUtf8 里同一套做法（CP_UTF8 + MultiByteToWideChar），
// 保证 exe 位于中文目录时路径不丢字。
std::wstring ToWide(const std::string& utf8) {
  if (utf8.empty()) {
    return std::wstring();
  }
  const int need = MultiByteToWideChar(CP_UTF8, 0, utf8.c_str(), -1, nullptr, 0);
  if (need <= 0) {
    return std::wstring();
  }
  std::wstring wide(static_cast<size_t>(need), L'\0');
  MultiByteToWideChar(CP_UTF8, 0, utf8.c_str(), -1, &wide[0], need);
  wide.resize(static_cast<size_t>(need - 1));
  return wide;
}

// 取文件大小；文件不存在或读不到属性时返回 false（首启动就是这条路径）。
bool QueryFileSize(const std::wstring& wide_path, std::uintmax_t* size) {
  if (wide_path.empty() || size == nullptr) {
    return false;
  }
  WIN32_FILE_ATTRIBUTE_DATA fad = {};
  if (!GetFileAttributesExW(wide_path.c_str(), GetFileExInfoStandard, &fad)) {
    return false;
  }
  *size = static_cast<std::uintmax_t>(
      (static_cast<unsigned long long>(fad.nFileSizeHigh) << 32) |
      static_cast<unsigned long long>(fad.nFileSizeLow));
  return true;
}

struct RotateResult {
  bool attempted = false;   // 是否触发过轮转（决定要不要记一行提示）
  bool rotated = false;     // 是否真正完成轮转
  std::uintmax_t old_size = 0;
  DWORD error = 0;          // 失败时的 GetLastError
};

// 启动轮转：xyl.log 超过阈值时，删旧 xyl.log.1 -> 改名 xyl.log 为 xyl.log.1。
// 任何失败都只回填 error 交由调用方记一行，绝不 throw / abort。
RotateResult RotateIfNeeded(const std::string& path) {
  RotateResult r;
  const std::wstring cur = ToWide(path);
  std::uintmax_t size = 0;
  if (!QueryFileSize(cur, &size)) {
    return r;  // 还没有日志文件（或读不到属性）：无需轮转
  }
  if (size <= kRotateThresholdBytes) {
    return r;
  }
  r.attempted = true;
  r.old_size = size;

  const std::wstring prev = ToWide(path + kRotateSuffix);
  if (prev.empty()) {
    r.error = ERROR_INVALID_NAME;
    return r;
  }

  // 1) 先删掉已有历史文件：MoveFileW 在目标已存在时会失败。
  //    “文件不存在”是正常情况，不算失败。
  if (!DeleteFileW(prev.c_str())) {
    const DWORD err = GetLastError();
    if (err != ERROR_FILE_NOT_FOUND) {
      r.error = err;
      return r;
    }
  }

  // 2) 同目录改名 xyl.log -> xyl.log.1。被占用或无权限时这里失败。
  if (!MoveFileW(cur.c_str(), prev.c_str())) {
    r.error = GetLastError();
    return r;
  }

  r.rotated = true;
  return r;
}

// 控制台输出策略（本机实测约束，勿轻易改动）：
//   1. 本机 `chcp 65001` 有缺陷：切到 UTF-8 代码页后连 `echo !` 都报
//      "The system cannot write to the specified device."，中文更无法输出。
//   2. 因此不能靠 chcp 65001 让控制台显示 UTF-8。
//   3. 而留在 936 代码页时直接写 UTF-8 字节会乱码。
//   结论：目标**是真实控制台**时走 WriteConsoleW（宽字符，绕过代码页、Unicode 直出）；
//        目标**被重定向**（管道/文件）时写 UTF-8 字节，保证日志采集与工具链正常。
void ConsoleWriteUtf8(const char* utf8) {
  HANDLE handle = GetStdHandle(STD_OUTPUT_HANDLE);
  DWORD mode = 0;
  if (handle != nullptr && handle != INVALID_HANDLE_VALUE &&
      GetConsoleMode(handle, &mode)) {
    const int need = MultiByteToWideChar(CP_UTF8, 0, utf8, -1, nullptr, 0);
    if (need > 0) {
      std::wstring wide(static_cast<size_t>(need), L'\0');
      MultiByteToWideChar(CP_UTF8, 0, utf8, -1, &wide[0], need);
      wide.resize(static_cast<size_t>(need - 1));
      wide += L"\r\n";  // Unicode 直写时 LF 不足以换行
      DWORD written = 0;
      WriteConsoleW(handle, wide.c_str(), static_cast<DWORD>(wide.size()),
                    &written, nullptr);
      return;
    }
  }
  // 重定向场景：保持 UTF-8 字节
  std::cout << utf8 << '\n';
}

}  // namespace

namespace XY::Log {

bool Init() {
  if (!g_lock_ready) {
    InitializeCriticalSection(&g_lock);
    g_lock_ready = true;
  }
  EnterCriticalSection(&g_lock);
  if (!g_initialized) {
    const std::string path = LogFilePath();
    if (!path.empty()) {
      // 顺序很关键：先在**锁内**检查并轮转，再打开 ofstream。
      // 文件还停在旧名字上改名最干净，也不会有两边同时写同一个文件的窗口。
      const RotateResult rot = RotateIfNeeded(path);
      // 用 filesystem::u8path 正确处理 UTF-8 路径（exe 可能位于中文目录）
      try {
        g_file.open(std::filesystem::u8path(path), std::ios::app);
      } catch (...) {
        // 路径转换失败时退化为不写文件，仅控制台输出
      }
      // 轮转结果只记一行（成功一条 / 失败一条），不抛不中断启动。
      // 这里直接复用 Write：它会给出行内标准前缀（时间戳/级别），格式与普通日志一致；
      // 同一线程重入 CRITICAL_SECTION 是允许的（Win32 临界区可重入）。
      if (rot.rotated) {
        char msg[192] = {};
        std::snprintf(msg, sizeof(msg),
                      "日志已轮转，上一份见 xyl.log.1（原大小 %llu 字节）",
                      static_cast<unsigned long long>(rot.old_size));
        Write(kWarn, "Logger", msg, true);
      } else if (rot.attempted) {
        char msg[192] = {};
        std::snprintf(msg, sizeof(msg),
                      "日志轮转失败（Win32 错误码 %lu），继续使用现有日志文件",
                      static_cast<unsigned long>(rot.error));
        Write(kWarn, "Logger", msg, true);
      }
    }
    g_initialized = true;
  }
  const bool ok = g_file.is_open();
  LeaveCriticalSection(&g_lock);
  return ok;
}

void Shutdown() {
  if (!g_lock_ready) {
    return;
  }
  EnterCriticalSection(&g_lock);
  if (g_file.is_open()) {
    g_file.flush();
    g_file.close();
  }
  g_initialized = false;
  LeaveCriticalSection(&g_lock);
}

void SetMinLevel(int level) { g_min_level = level; }

void SetConsoleMirror(bool on) { g_console_mirror = on; }

void Write(int level, const char* tag, const char* text, bool flush) {
  if (level < g_min_level) {
    return;
  }
  char ts[64] = {};
  FormatTimestamp(ts, sizeof(ts));

  if (!g_lock_ready) {
    InitializeCriticalSection(&g_lock);
    g_lock_ready = true;
  }
  EnterCriticalSection(&g_lock);

  const char* t = (tag != nullptr) ? tag : "";
  const char* m = (text != nullptr) ? text : "";
  const bool need_flush = flush || level >= kWarn;

  if (g_file.is_open()) {
    if (t[0] == '\0') {
      g_file << '[' << ts << "] [" << LevelName(level) << "] " << m << '\n';
    } else {
      g_file << '[' << ts << "] [" << LevelName(level) << "] [" << t << "] "
             << m << '\n';
    }
    if (need_flush) {
      g_file.flush();
    }
  }

  if (g_console_mirror) {
    // 保留原有可观测性：端到端验证依赖 stdout 里的这些行。
    // tag 为空时原样输出 text，便于旧调用点平滑迁移。
    if (t[0] == '\0') {
      ConsoleWriteUtf8(m);
    } else {
      const std::string line = "[" + std::string(t) + "] " + m;
      ConsoleWriteUtf8(line.c_str());
    }
    if (need_flush) {
      std::cout.flush();
    }
  }

  LeaveCriticalSection(&g_lock);
}

void Writef(const char* fmt, ...) {
  char buf[2048] = {};
  va_list ap;
  va_start(ap, fmt);
  vsnprintf(buf, sizeof(buf) - 1, fmt, ap);
  va_end(ap);
  // 调用点的格式串普遍自带 '\n'，这里去掉行尾换行，避免日志里出现空行
  // （Write 会统一补行尾）；与旧拷贝版本的裁剪规则完全一致。
  size_t len = 0;
  while (buf[len] != '\0') {
    ++len;
  }
  while (len > 0 && (buf[len - 1] == '\n' || buf[len - 1] == '\r')) {
    buf[--len] = '\0';
  }
  Write(kInfo, "", buf, true);
}

}  // namespace XY::Log
