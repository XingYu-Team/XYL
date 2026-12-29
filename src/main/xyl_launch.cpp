#include "xyl_launch.h"

#include <cstdio>
#include <string>
#include <vector>

#include "../cef/xy_cef.h"      // xycef_execute_in_page / xycef_push_log（纯 C 边界）
#include "../core/xy_core.h"
#include "../logger/xy_logger.h"
#include "xyl_common.h"
#include "xyl_hash.h"
#include "xyl_net.h"

namespace xyl {
namespace {

const int kDownloadTimeoutMs = 600000;  // 单文件 10 分钟

// 体积与 index 一致时，是否仍读盘算一次 sha1。
// 取舍：assets objects 动辄数千个、总量几百 MB，全量 sha1 会让启动多花数秒到
// 十几秒；而断电/强杀留下的半截文件体积几乎必然与 index 不符，体积比对已经
// 挡得住绝大多数情况。故默认关闭；要"宁可慢也不放过坏文件"时改成 true。
const bool kVerifyAssetSha1OnSizeMatch = false;

// 递归创建目录；已存在视为成功。
bool EnsureDir(const std::string& path) {
  if (path.empty()) {
    return false;
  }
  const std::wstring wpath = Utf8ToWide(path);
  const DWORD attr = GetFileAttributesW(wpath.c_str());
  if (attr != INVALID_FILE_ATTRIBUTES && (attr & FILE_ATTRIBUTE_DIRECTORY)) {
    return true;
  }
  const size_t pos = path.find_last_of("/\\");
  if (pos != std::string::npos && pos > 1) {
    EnsureDir(path.substr(0, pos));
  }
  if (CreateDirectoryW(wpath.c_str(), nullptr)) {
    return true;
  }
  return GetLastError() == ERROR_ALREADY_EXISTS;
}

std::string ParentDir(const std::string& path) {
  const size_t pos = path.find_last_of("/\\");
  if (pos == std::string::npos) {
    return std::string();
  }
  return path.substr(0, pos);
}

bool FileExists(const std::string& path) {
  const std::wstring wpath = Utf8ToWide(path);
  const DWORD attr = GetFileAttributesW(wpath.c_str());
  return attr != INVALID_FILE_ATTRIBUTES && !(attr & FILE_ATTRIBUTE_DIRECTORY);
}

// 文件字节数；-1 表示不存在或读不到元数据。
// 用 GetFileAttributesExW 而不是 CreateFile+GetFileSizeEx：只查元数据，
// 不开句柄、不占共享锁，几千次调用也只是几次目录查询的开销。
// 返回 -1 而不是 0，是为了让调用方区分"没有这个文件"与"这是个 0 字节文件"
// （0 字节对象在 index 里几乎不存在，但语义上必须能分辨）。
long long FileSizeBytes(const std::string& path) {
  const std::wstring wpath = Utf8ToWide(path);
  WIN32_FILE_ATTRIBUTE_DATA info = {};
  if (!GetFileAttributesExW(wpath.c_str(), GetFileExInfoStandard, &info)) {
    return -1;
  }
  if ((info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0) {
    return -1;
  }
  return (static_cast<long long>(info.nFileSizeHigh) << 32) |
         static_cast<long long>(info.nFileSizeLow);
}

// 删除单个文件；文件本来就不存在、或被别的进程短暂占用都算"尽力而为"。
// 用途：把体积不符 / sha1 不符 / 下载失败的半截对象清掉，避免下一次启动
// 继续把它当成就绪。删不掉也不阻断流程——下一轮的体积比对仍会判它不合格。
void DeleteFileQuiet(const std::string& path) {
  const std::wstring wpath = Utf8ToWide(path);
  if (DeleteFileW(wpath.c_str())) {
    return;
  }
  const DWORD err = GetLastError();
  if (err == ERROR_FILE_NOT_FOUND || err == ERROR_PATH_NOT_FOUND) {
    return;
  }
  XY::Log::Write(XY::Log::kWarn, "launch",
                 ("删除损坏的 asset 对象失败: " + path + "，GetLastError=" +
                  std::to_string(static_cast<unsigned long>(err)))
                     .c_str(),
                 false);
}

// ---------------------------- 客户端启动设置（client.json） ----------------------------
//
// 磁盘位置与 xyl_command.cpp 的 /xyl/settings/* 是**同一份文件**：
//   <exe目录>\XYLData\Config\client.json
// 那边负责写入与字段校验，这里只读启动需要的三项：memoryMb / jvmArgs / width+height。
// 铁律：这里任何一步失败（文件缺失、JSON 坏掉、字段类型不对）都**静默回落默认值**，
// 绝不向调用方报错——设置坏了只是内存回到 2048M，绝不能让游戏启动不了。

const char kClientConfigName[] = "client.json";

const int kMemoryDefaultMb = 2048;
const int kMemoryMinMb = 512;
const int kMemoryMaxMb = 16384;
const int kMemoryStepMb = 256;
const int kWidthDefault = 854;
const int kHeightDefault = 480;
const int kWidthMin = 640;
const int kWidthMax = 3840;
const int kHeightMin = 480;
const int kHeightMax = 2160;

// 与 /xyl/settings/set 的校验口径保持一致：最多 20 条、单条 <=200 字符
const std::size_t kJvmArgsLimit = 20;
const std::size_t kJvmArgMaxLen = 200;

struct BootSettings {
  int memory_mb = kMemoryDefaultMb;
  std::vector<std::string> jvm_args;
  int width = kWidthDefault;
  int height = kHeightDefault;
};

int ClampInt(long long value, int lo, int hi) {
  if (value < static_cast<long long>(lo)) {
    return lo;
  }
  if (value > static_cast<long long>(hi)) {
    return hi;
  }
  return static_cast<int>(value);
}

// 内存统一夹到 [512,16384] 并按 256 取整（就近取整，写入侧口径相同）。
int NormalizeMemoryMb(long long value) {
  long long mb = value;
  if (mb < kMemoryMinMb) {
    mb = kMemoryMinMb;
  }
  if (mb > kMemoryMaxMb) {
    mb = kMemoryMaxMb;
  }
  mb = ((mb + kMemoryStepMb / 2) / kMemoryStepMb) * kMemoryStepMb;
  return ClampInt(mb, kMemoryMinMb, kMemoryMaxMb);
}

// -Xms 取 memoryMb 的一半，向下取整到 256 的整数倍（2048 -> 1024，512 -> 256）。
int HalfMemoryMb(int memory_mb) {
  const int half = memory_mb / 2;
  const int floored = (half / kMemoryStepMb) * kMemoryStepMb;
  return floored > 0 ? floored : kMemoryStepMb;
}

bool IsSpaceChar(char c) {
  return c == ' ' || c == '\t' || c == '\r' || c == '\n';
}

std::string TrimSpace(const std::string& in) {
  std::size_t begin = 0;
  std::size_t end = in.size();
  while (begin < end && IsSpaceChar(in[begin])) {
    ++begin;
  }
  while (end > begin && IsSpaceChar(in[end - 1])) {
    --end;
  }
  return in.substr(begin, end - begin);
}

std::string ClientConfigPath() {
  const std::string dir = XY::OS::ConfigDir();  // 复用助手：不存在时会被创建
  if (dir.empty()) {
    return std::string();
  }
  return JoinPath(dir, kClientConfigName);
}

// 读 client.json 里启动相关的三个字段。返回 false 表示"没读到可用设置"，
// 调用方无条件使用 out 里的默认值即可。
bool LoadBootSettings(BootSettings& out) {
  out = BootSettings();
  const std::string path = ClientConfigPath();
  if (path.empty()) {
    return false;
  }

  std::vector<char> raw;
  if (!ReadFileBytes(path, raw) || raw.empty()) {
    return false;
  }
  const std::string text(raw.begin(), raw.end());

  char parse_err[256] = {};
  void* root = xyjson_parse(text.c_str(), parse_err, sizeof(parse_err));
  if (root == nullptr) {
    // 文件损坏：只在日志里留一行痕迹，不阻断启动
    XY::Log::Write(XY::Log::kWarn, "launch",
                   ("client.json 解析失败，使用默认设置: " +
                    std::string(parse_err))
                       .c_str(),
                   false);
    return false;
  }
  if (xyjson_type(root) != 5) {
    xyjson_free(root);
    return false;
  }

  int ok = 0;
  const long long memory = xyjson_get_int(root, "memoryMb", &ok);
  if (ok != 0) {
    out.memory_mb = NormalizeMemoryMb(memory);
  }

  const long long width = xyjson_get_int(root, "width", &ok);
  if (ok != 0) {
    out.width = ClampInt(width, kWidthMin, kWidthMax);
  }
  const long long height = xyjson_get_int(root, "height", &ok);
  if (ok != 0) {
    out.height = ClampInt(height, kHeightMin, kHeightMax);
  }

  // jvmArgs：非字符串元素直接跳过（写入侧已校验，这里只做防御）
  void* args = xyjson_find(root, "jvmArgs");
  if (args != nullptr && xyjson_type(args) == 4) {
    const int count = xyjson_size(args);
    for (int i = 0; i < count && out.jvm_args.size() < kJvmArgsLimit; ++i) {
      void* item = xyjson_at(args, i);
      if (item == nullptr || xyjson_type(item) != 3) {
        continue;
      }
      std::vector<char> buf(4096, '\0');
      std::size_t len = 0;
      if (!xyjson_string_value(item, buf.data(), buf.size(), &len)) {
        continue;
      }
      const std::string arg = TrimSpace(std::string(buf.data(), len));
      if (arg.empty() || arg.size() > kJvmArgMaxLen) {
        continue;
      }
      out.jvm_args.push_back(arg);
    }
  }

  xyjson_free(root);
  return true;
}

// 删除字符串里所有残留的 ${xxx}，避免把未替换的占位符当参数传给 java。
std::string StripResidualPlaceholders(const std::string& s) {
  std::string out;
  out.reserve(s.size());
  size_t i = 0;
  while (i < s.size()) {
    if (s[i] == '$' && i + 1 < s.size() && s[i + 1] == '{') {
      const size_t close = s.find('}', i + 2);
      if (close != std::string::npos) {
        i = close + 1;
        continue;
      }
    }
    out.push_back(s[i]);
    ++i;
  }
  return out;
}

// 命令行参数引用：含空格或为空时用双引号包起来。
std::string QuoteArg(const std::string& arg) {
  if (arg.empty()) {
    return "\"\"";
  }
  if (arg.find(' ') == std::string::npos && arg.find('\t') == std::string::npos) {
    return arg;
  }
  std::string out = "\"";
  for (char c : arg) {
    if (c == '"') {
      out += "\\\"";
    } else {
      out += c;
    }
  }
  out += "\"";
  return out;
}

// 子进程输出读取线程的上下文。
struct PipeReader {
  HANDLE pipe = nullptr;
  LogSink log;
};

DWORD WINAPI PipeReaderThread(LPVOID param) {
  PipeReader* reader = static_cast<PipeReader*>(param);
  std::string pending;
  std::vector<char> buffer(4096);
  for (;;) {
    DWORD read = 0;
    if (!ReadFile(reader->pipe, buffer.data(),
                  static_cast<DWORD>(buffer.size()), &read, nullptr) ||
        read == 0) {
      break;
    }
    pending.append(buffer.data(), read);
    size_t pos = 0;
    while ((pos = pending.find('\n')) != std::string::npos) {
      std::string line = pending.substr(0, pos);
      pending.erase(0, pos + 1);
      while (!line.empty() && (line.back() == '\r' || line.back() == ' ')) {
        line.pop_back();
      }
      if (!line.empty()) {
        reader->log(line);
      }
    }
  }
  while (!pending.empty() && (pending.back() == '\r' || pending.back() == '\n')) {
    pending.pop_back();
  }
  if (!pending.empty()) {
    reader->log(pending);
  }

  CloseHandle(reader->pipe);
  delete reader;
  return 0;
}

// 进程退出监控线程的上下文。
// hProcess 的所有权在这里：**只有本结构的监控线程会 CloseHandle 它**，
// PipeReaderThread 只管管道句柄，两者不碰同一个句柄。
struct ProcessWatcher {
  HANDLE process = nullptr;
  DWORD process_id = 0;
  LogSink log;  // 拷贝一份，避免调用方栈帧销毁后闭包悬空
};

// 把退出码格式化成 "0xC0000005" 形式（面板和 JS 都按十六进制展示）。
std::string HexExitCode(DWORD code) {
  char buf[16] = {};
  std::snprintf(buf, sizeof(buf), "0x%08lX",
                static_cast<unsigned long>(code));
  return std::string(buf);
}

// 常见退出码的中文解释；未知退出码返回空串（调用方只给十六进制）。
// 注意：Win32 异常码（0xC00000xx）以 DWORD 形式出现在 GetExitCodeProcess 里，
// 面板上常以 -1073741819 这样的有符号十进制显示，两者是同一个值。
const char* ExitCodeText(DWORD code) {
  switch (code) {
    case 0u: return "正常退出";
    case 1u: return "一般错误";
    case 2u: return "文件未找到或命令行用法错误";
    case 3u: return "系统找不到指定路径";
    case 0x80000003u: return "断点异常（BREAKPOINT）";
    case 0xC0000005u: return "访问冲突（ACCESS_VIOLATION）";
    case 0xC0000006u: return "页错误（IN_PAGE_ERROR）";
    case 0xC0000017u: return "内存不足（NO_MEMORY）";
    case 0xC000001Du: return "非法指令（ILLEGAL_INSTRUCTION）";
    case 0xC00000FDu: return "栈溢出（STACK_OVERFLOW）";
    case 0xC0000135u: return "缺少 DLL（DLL_NOT_FOUND）";
    case 0xC0000139u: return "DLL 入口点缺失（ENTRYPOINT_NOT_FOUND）";
    case 0xC0000142u: return "DLL 初始化失败（DLL_INIT_FAILED）";
    case 0xC0000409u: return "栈缓冲区溢出（STACK_BUFFER_OVERRUN）";
    default: return "";
  }
}

// 进程退出监控线程。
// 用 WaitForSingleObject(INFINITE) 阻塞等待，既不忙等，也能正确处理
// "进程刚 CreateProcess 就退出" 与 "进程跑几个小时" 两种情况：
// 前者立即返回，后者一直挂在等待上，不占 CPU。
// 收尾顺序：写日志 -> 推页面 -> 关闭进程句柄 -> 释放上下文。
DWORD WINAPI ProcessWaitThread(LPVOID param) {
  ProcessWatcher* watcher = static_cast<ProcessWatcher*>(param);
  const HANDLE process = watcher->process;
  const DWORD pid = watcher->process_id;
  const LogSink log = watcher->log;

  std::string text;
  DWORD exit_code = 0;
  bool exited = false;

  const DWORD wait = WaitForSingleObject(process, INFINITE);
  if (wait == WAIT_OBJECT_0) {
    if (GetExitCodeProcess(process, &exit_code)) {
      exited = true;
    } else {
      const DWORD err = GetLastError();
      text = "读取游戏进程退出码失败 (pid=" + std::to_string(pid) +
             ")，GetLastError=" +
             std::to_string(static_cast<unsigned long>(err));
    }
  } else if (wait == WAIT_FAILED) {
    const DWORD err = GetLastError();
    text = "等待游戏进程退出失败 (pid=" + std::to_string(pid) +
           ")，GetLastError=" +
           std::to_string(static_cast<unsigned long>(err));
  } else {
    // 用的是 INFINITE，理论上不会出现 WAIT_TIMEOUT / WAIT_ABANDONED
    text = "等待游戏进程返回意外结果 (pid=" + std::to_string(pid) +
           ")，Wait=" + std::to_string(static_cast<unsigned long>(wait));
  }

  if (exited) {
    const char* const desc = ExitCodeText(exit_code);
    text = "游戏进程已退出，退出码 " + HexExitCode(exit_code) + "（十进制 " +
           std::to_string(static_cast<int>(exit_code)) + "）";
    if (desc[0] != '\0') {
      text += "，";
      text += desc;
    }
  }

  // 1) 落盘 + 控制台镜像：即使页面没在监听，也能从日志文件里查到退出码。
  XY::Log::Write(exited ? XY::Log::kWarn : XY::Log::kError, "launch",
                 text.c_str(), true);
  // 2) 走既有日志通道推给页面（xyl_command.cpp 传入的 sink 就是 this）。
  if (log) {
    log(text);
  }
  // 3) 结构化事件：页面若实现了 window.__xylGameExit 就能直接拿到退出码；
  //    没实现时 `&&` 短路成空语句，不会抛异常、不会污染控制台。
  if (exited) {
    std::string js = "window.__xylGameExit && window.__xylGameExit(";
    js += "{\"code\":";
    js += std::to_string(static_cast<int>(exit_code));
    js += ",\"text\":\"";
    js += HexExitCode(exit_code);
    js += "\"";
    const char* const desc = ExitCodeText(exit_code);
    if (desc[0] != '\0') {
      js += ",\"desc\":\"";
      js += desc;
      js += "\"";
    }
    js += "});";
    xycef_execute_in_page(js.c_str());
  }

  // 句柄只在这里关闭：无论等待成功与否都释放，避免泄漏。
  CloseHandle(process);
  delete watcher;
  return 0;
}

// ---------------------------- 下载进度上报（A5） ----------------------------
// 页面接口（w09 负责显示；native 只上报，页面未实现该函数时 && 短路为空语句）：
//   window.__xylDownloadProgress && window.__xylDownloadProgress({
//     active: true|false,      // false = 本轮依赖下载全部结束
//     stage: "client"|"libraries"|"assetIndex"|"assets",
//     file: "client.jar",      // 当前文件（assets 聚合进度时为空串）
//     unit: "bytes"|"files",   // received/total 的单位
//     received: n, total: n,   // 当前文件字节数 / 阶段内文件数（unit=files）
//     percent: 0..100|-1,      // -1 = total 未知
//     index: n, count: n       // 阶段内序号/总数（0 = 未知）
//   });
// 回调可能来自进度泵线程（xyl_net.h），xycef_execute_in_page 内部排队到 UI 线程。
struct DownloadProgressContext {
  std::string stage;
  std::string file;
  int index = 0;
  int count = 0;
};
DownloadProgressContext g_download_ctx;

std::string JsonEscapeText(const std::string& in) {
  std::string out;
  out.reserve(in.size() + 8);
  for (size_t i = 0; i < in.size(); ++i) {
    const unsigned char c = static_cast<unsigned char>(in[i]);
    switch (c) {
      case '\\': out += "\\\\"; break;
      case '"': out += "\\\""; break;
      case '\b': out += "\\b"; break;
      case '\f': out += "\\f"; break;
      case '\n': out += "\\n"; break;
      case '\r': out += "\\r"; break;
      case '\t': out += "\\t"; break;
      default:
        if (c < 0x20) {
          char buf[8] = {};
          std::snprintf(buf, sizeof(buf), "\\u%04x", static_cast<unsigned>(c));
          out += buf;
        } else {
          out.push_back(static_cast<char>(c));
        }
    }
  }
  return out;
}

void EmitDownloadProgressEvent(const char* unit, int64_t received,
                               int64_t total, int percent) {
  const DownloadProgressContext& c = g_download_ctx;
  std::string js =
      "window.__xylDownloadProgress && window.__xylDownloadProgress({";
  js += "\"active\":true";
  js += ",\"stage\":\"" + JsonEscapeText(c.stage) + "\"";
  js += ",\"file\":\"" + JsonEscapeText(c.file) + "\"";
  js += ",\"unit\":\"";
  js += unit;
  js += "\"";
  js += ",\"received\":" + std::to_string(received);
  js += ",\"total\":" + std::to_string(total);
  js += ",\"percent\":" + std::to_string(percent);
  js += ",\"index\":" + std::to_string(c.index);
  js += ",\"count\":" + std::to_string(c.count);
  js += "});";
  xycef_execute_in_page(js.c_str());
}

// DownloadToFile 的进度回调（字节级；上报节流由 xyl_net.h 的进度泵负责）。
void OnDownloadProgress(int64_t received, int64_t total) {
  int percent = -1;
  if (total > 0) {
    long long p = received * 100 / total;
    if (p < 0) p = 0;
    if (p > 100) p = 100;
    percent = static_cast<int>(p);
  }
  EmitDownloadProgressEvent("bytes", received, total, percent);
}

void SetDownloadContext(const char* stage, const std::string& file, int index,
                        int count) {
  g_download_ctx.stage = stage != nullptr ? stage : "";
  g_download_ctx.file = file;
  g_download_ctx.index = index;
  g_download_ctx.count = count;
}

// assets 对象数量多且多数很小：不做逐文件字节进度，按「已处理对象数」聚合上报
// （由调用方每 25 个 / 结束时调用；单文件重试仍由 DownloadToFile 内部完成）。
void EmitAssetCountProgress(int done, int total) {
  const int percent = total > 0 ? done * 100 / total : -1;
  g_download_ctx.stage = "assets";
  g_download_ctx.file.clear();
  g_download_ctx.index = done;
  g_download_ctx.count = total;
  EmitDownloadProgressEvent("files", done, total, percent);
}

void EmitDownloadIdle() {
  g_download_ctx = DownloadProgressContext();
  xycef_execute_in_page(
      "window.__xylDownloadProgress && window.__xylDownloadProgress({\"active\":false});");
}

// EnsureGameFiles 的任何返回路径都发一次 active:false。
struct DownloadIdleGuard {
  ~DownloadIdleGuard() { EmitDownloadIdle(); }
};

}  // namespace

// 下载 asset index 里登记的全部 objects。
// 目录规则：objects/<hash 前两位>/<hash>；下载源为 resources.download.minecraft.net。
// 这些对象包含字体、贴图、音效等，缺失会导致游戏在渲染阶段直接抛 NoSuchFileException。
//
// 复用判定（本函数的核心改动）：
//   老实现只看 FileExists。而 xyos_download_file 是 CREATE_ALWAYS 直写目标、
//   失败才 DeleteFileW，进程被强杀/断电时根本走不到删除分支，于是半截文件
//   永久留在磁盘上并被当成就绪，直到渲染期才炸——本机还复现不出来。
//   现在改为"文件存在 **且** 体积与 index 的 size 一致"才算就绪；体积不符或
//   （可选的）sha1 不符一律删掉重下。sha1 见 kVerifyAssetSha1OnSizeMatch。
bool EnsureAssetObjects(const std::string& index_file,
                        const std::string& objects_root,
                        const LogSink& log,
                        std::string& error) {
  error.clear();
  // R3-N2：进入 assets 前若已取消，直接结束（不读 index、不下载）。
  if (IsDownloadCancelled()) {
    error = "已取消下载";
    return false;
  }
  std::vector<char> raw;
  if (!ReadFileBytes(index_file, raw)) {
    error = "读取 asset index 失败: " + index_file;
    return false;
  }

  char parse_err[256] = {};
  const std::string text(raw.begin(), raw.end());
  void* root = xyjson_parse(text.c_str(), parse_err, sizeof(parse_err));
  if (root == nullptr) {
    error = std::string("asset index 解析失败: ") + parse_err;
    return false;
  }
  void* objects = xyjson_find(root, "objects");
  if (objects == nullptr) {
    error = "asset index 缺少 objects";
    xyjson_free(root);
    return false;
  }

  const int total = xyjson_size(objects);
  log("asset objects 共 " + std::to_string(total) + " 个");
  EmitAssetCountProgress(0, total);

  size_t reused = 0;
  size_t downloaded = 0;
  size_t failed = 0;
  size_t size_mismatch = 0;  // 体积不符 -> 删掉重下
  size_t sha1_failed = 0;    // 体积未知或显式开启校验时 sha1 不符 -> 删掉重下
  int index = 0;
  EnsureDir(objects_root);
  // 注意：objects 是借用指针，必须等循环结束后才 xyjson_free(root)
  for (int i = 0; i < total; ++i) {
    ++index;
    // R3-N2：每处理一个对象前检查取消；取消即停止后续对象并释放 index DOM。
    if (IsDownloadCancelled()) {
      error = "已取消下载";
      xyjson_free(root);
      return false;
    }
    // 聚合进度：每 25 个对象上报一次（不逐文件刷 UI；单文件重试在 DownloadToFile 内）。
    if ((index % 25) == 1) {
      EmitAssetCountProgress(index - 1, total);
    }
    std::vector<char> keybuf(1024, '\0');
    size_t key_len = 0;
    if (!xyjson_key_at(objects, i, keybuf.data(), keybuf.size(), &key_len)) {
      continue;
    }
    void* obj = xyjson_find(objects, keybuf.data());
    if (obj == nullptr) {
      continue;
    }
    std::vector<char> hashbuf(256, '\0');
    size_t hash_len = 0;
    if (!xyjson_get_string(obj, "hash", hashbuf.data(), hashbuf.size(),
                           &hash_len)) {
      continue;
    }
    const std::string hash(hashbuf.data(), hash_len);
    if (hash.size() < 2) {
      continue;
    }
    const std::string prefix = hash.substr(0, 2);
    const std::string dest = JoinPath(JoinPath(objects_root, prefix), hash);

    // ---- 复用判定：存在 **且** 体积与 index 一致 ----
    // index 里每个对象形如 {"hash":"<40位>","size":<字节数>}，size 是权威体积。
    int size_known = 0;
    const long long expect_size = xyjson_get_int(obj, "size", &size_known);
    const long long actual_size = FileSizeBytes(dest);

    bool reuse = false;
    if (actual_size < 0) {
      // 文件不存在（或元数据读不到）：直接走下载
    } else if (size_known != 0 && actual_size != expect_size) {
      // 体积不符：典型半截文件，删掉重下
      ++size_mismatch;
      log("assets 体积不符，重新下载 " + hash + "（磁盘 " +
          std::to_string(actual_size) + " / 应为 " +
          std::to_string(expect_size) + "）");
      DeleteFileQuiet(dest);
    } else if (size_known != 0 && !kVerifyAssetSha1OnSizeMatch) {
      // 体积一致且未开启严格校验：跳过 sha1（见文件头常量处的取舍说明）
      reuse = true;
    } else {
      // 体积未知，或已开启 kVerifyAssetSha1OnSizeMatch：只能真读一遍算 sha1
      const std::string actual_sha1 = Sha1FileHex(dest);
      if (!actual_sha1.empty() && actual_sha1 == hash) {
        reuse = true;
      } else {
        ++sha1_failed;
        log("assets sha1 校验失败，重新下载 " + hash);
        DeleteFileQuiet(dest);
      }
    }
    if (reuse) {
      ++reused;
      continue;
    }

    EnsureDir(JoinPath(objects_root, prefix));
    const std::string url =
        "https://resources.download.minecraft.net/" + prefix + "/" + hash;
    const DownloadResult r =
        DownloadToFile(url, dest, kDownloadTimeoutMs, nullptr);
    if (!r.ok) {
      // 关键：失败路径上目标位置可能已经存在半截文件（CREATE_ALWAYS 已截断
      // 并写入了一部分），必须删掉，否则下次启动它会被体积比对之外的路径漏过。
      DeleteFileQuiet(dest);
      if (r.cancelled || IsDownloadCancelled()) {
        // R3-N2：取消不是网络失败，不计入 failed、不继续后续对象。
        error = "已取消下载";
        xyjson_free(root);
        return false;
      }
      ++failed;
      log("资源下载失败 " + hash + ": " + r.error);
      if (failed > 30) {
        error = "资源下载失败过多，中止";
        xyjson_free(root);
        return false;
      }
      continue;
    }
    // 下载成功后再算一次 sha1：网络截断、代理篡改、磁盘写坏都只在这里暴露。
    // 这一步只发生在"真的下过"的文件上，不影响常态启动耗时。
    if (Sha1FileHex(dest) != hash) {
      ++failed;
      log("资源 sha1 校验失败（已删除，下次启动重试）" + hash);
      DeleteFileQuiet(dest);
      if (failed > 30) {
        error = "资源校验失败过多，中止";
        xyjson_free(root);
        return false;
      }
      continue;
    }
    ++downloaded;
    if ((index % 200) == 0) {
      log("assets 进度 " + std::to_string(index) + "/" + std::to_string(total));
    }
  }

  xyjson_free(root);
  EmitAssetCountProgress(total, total);
  log("assets 就绪：复用 " + std::to_string(reused) + "，体积不符重下 " +
      std::to_string(size_mismatch) + "，sha1 失败重下 " +
      std::to_string(sha1_failed) + "，新下载 " +
      std::to_string(downloaded) + "，失败 " + std::to_string(failed));
  return true;
}

// 游戏数据根目录：<exe目录>/.minecraft
// （与主流启动器一致，便于直接复用已有存档/资源）
// 注意：xyl_launch.h 里 GameRoot 的注释写的是 "<exe目录>/mc"，那是过期描述，
// 与本文件实现不一致；此处以 .cpp 为准，.h 的注释需要维护者另行修正。
std::string GameRoot() { return JoinPath(ExeDir(), ".minecraft"); }

bool EnsureGameFiles(const LaunchOptions& opt,
                     const McVersion& ver,
                     const LogSink& log,
                     std::string& error) {
  error.clear();
  // 任何返回路径（成功/失败）都会在离开函数时上报 active:false。
  DownloadIdleGuard download_idle_guard;
  if (IsDownloadCancelled()) {
    error = "已取消下载";
    return false;
  }
  const std::string root = GameRoot();
  const std::string library_root = JoinPath(root, "libraries");
  const std::string version_dir = JoinPath(JoinPath(root, "versions"), ver.id);
  const std::string assets_dir = JoinPath(root, "assets");
  const std::string index_dir = JoinPath(assets_dir, "indexes");

  if (!EnsureDir(library_root) || !EnsureDir(version_dir) ||
      !EnsureDir(index_dir)) {
    error = "无法创建 MC 数据目录: " + root;
    return false;
  }

  // ---- client.jar ----
  const std::string client_jar = JoinPath(version_dir, "client.jar");
  const std::string existing_sha1 =
      FileExists(client_jar) ? Sha1FileHex(client_jar) : std::string();
  if (existing_sha1 != ver.client_sha1) {
    log("下载 client.jar (" + std::to_string(ver.client_size / (1024 * 1024)) +
        " MB)…");
    SetDownloadContext("client", "client.jar", 0, 0);
    const DownloadResult r =
        DownloadToFile(ver.client_url, client_jar, kDownloadTimeoutMs,
                       &OnDownloadProgress, ver.client_size);
    if (!r.ok) {
      error = r.cancelled || IsDownloadCancelled()
                  ? std::string("已取消下载")
                  : ("下载 client.jar 失败: " + r.error);
      return false;
    }
    if (Sha1FileHex(client_jar) != ver.client_sha1) {
      error = "client.jar sha1 校验失败";
      return false;
    }
    log("client.jar 完成");
  } else {
    log("client.jar 已存在且校验通过");
  }

  // ---- libraries ----
  int reused = 0;
  int downloaded = 0;
  for (const auto& lib : ver.libraries) {
    if (IsDownloadCancelled()) {
      error = "已取消下载";
      return false;
    }
    const std::string path = JoinPath(library_root, lib.path);
    if (FileExists(path) && Sha1FileHex(path) == lib.sha1) {
      ++reused;
      continue;
    }
    EnsureDir(ParentDir(path));
    SetDownloadContext("libraries", lib.name, downloaded + 1, 0);
    const DownloadResult r =
        DownloadToFile(lib.url, path, kDownloadTimeoutMs, &OnDownloadProgress,
                       lib.size);
    if (!r.ok) {
      error = r.cancelled || IsDownloadCancelled()
                  ? std::string("已取消下载")
                  : ("下载库失败 " + lib.name + ": " + r.error);
      return false;
    }
    ++downloaded;
    if ((downloaded % 10) == 0) {
      log("已下载 " + std::to_string(downloaded) + " 个库…");
    }
  }
  log("libraries 就绪：复用 " + std::to_string(reused) + " 个，新下载 " +
      std::to_string(downloaded) + " 个");

  // ---- asset index ----
  const std::string index_file =
      JoinPath(index_dir, ver.assets_id + ".json");
  if (!FileExists(index_file) && !ver.asset_index_url.empty()) {
    SetDownloadContext("assetIndex", ver.assets_id + ".json", 0, 0);
    const DownloadResult r =
        DownloadToFile(ver.asset_index_url, index_file, kDownloadTimeoutMs,
                       &OnDownloadProgress, ver.asset_index_size);
    if (!r.ok) {
      error = r.cancelled || IsDownloadCancelled()
                  ? std::string("已取消下载")
                  : ("下载 asset index 失败: " + r.error);
      return false;
    }
    log("asset index 完成");
  }

  // ---- assets objects ----
  // 字体、贴图、音效都在这里；缺失会让游戏在渲染阶段抛 NoSuchFileException。
  const std::string objects_root = JoinPath(assets_dir, "objects");
  if (!EnsureAssetObjects(index_file, objects_root, log, error)) {
    return false;
  }

  // ---- natives 目录（1.19+ 由 LWJGL 运行时自动解压，这里只需目录存在）----
  const std::string natives = JoinPath(version_dir, "natives");
  if (!EnsureDir(natives)) {
    error = "无法创建 natives 目录";
    return false;
  }

  (void)opt;
  return true;
}

std::string BuildArguments(const LaunchOptions& opt, const McVersion& ver) {
  const std::string root = GameRoot();
  const std::string library_root = JoinPath(root, "libraries");
  const std::string version_dir = JoinPath(JoinPath(root, "versions"), ver.id);
  const std::string assets_dir = JoinPath(root, "assets");
  const std::string natives_dir = JoinPath(version_dir, "natives");

  // classpath：client.jar 在最前，随后是所有库
  std::string classpath = JoinPath(version_dir, "client.jar");
  for (const auto& lib : ver.libraries) {
    classpath += ";";
    classpath += JoinPath(library_root, lib.path);
  }

  // 用户在"版本设置"里的覆盖项。读不到就是默认值（2048M / 854x480），不会失败。
  // 注意签名是 bool LoadBootSettings(BootSettings&)：出参式返回，
  // 返回值只表达"是否读到了文件"，这里刻意忽略（两种情况都用 out 里的值）。
  BootSettings boot;
  LoadBootSettings(boot);

  // 分辨率优先级：LaunchOptions 里显式给了就用它（目前没有调用方赋值），
  // 否则用设置里的值，最后兜底到设置默认的 854x480。
  // 注意：旧实现 opt.width=0 时这里填的是空串，导致 arguments.game 里的
  // "--width ${resolution_width}" 被替换成空参数直接丢掉，游戏拿到的
  // 是"--width --height"这种错位参数；现在统一填真实数值。
  const int resolution_width = opt.width > 0 ? opt.width : boot.width;
  const int resolution_height = opt.height > 0 ? opt.height : boot.height;

  std::vector<std::pair<std::string, std::string>> vars;
  vars.emplace_back("auth_player_name", opt.username);
  vars.emplace_back("version_name", ver.id);
  vars.emplace_back("game_directory", opt.game_dir);
  vars.emplace_back("assets_root", assets_dir);
  vars.emplace_back("assets_index_name", ver.assets_id);
  vars.emplace_back("auth_uuid", opt.uuid);
  vars.emplace_back("auth_access_token", opt.access_token);
  vars.emplace_back("auth_session", opt.access_token);
  // 离线模式下这两个值无实际意义，但占位符不能留空：空值会让
  // --clientId / --xuid 变成"有标志无参数"，导致 java 解析后续参数错位。
  vars.emplace_back("clientid", "0");
  vars.emplace_back("auth_xuid", "0");
  vars.emplace_back("user_type", "legacy");
  vars.emplace_back("version_type", "release");
  vars.emplace_back("natives_directory", natives_dir);
  vars.emplace_back("launcher_name", "XYL");
  vars.emplace_back("launcher_version", "0.1.0");
  vars.emplace_back("classpath", classpath);
  vars.emplace_back("resolution_width", std::to_string(resolution_width));
  vars.emplace_back("resolution_height", std::to_string(resolution_height));

  std::string args;

  // ---- 用户覆盖项：必须排在所有 jvm_template 参数之前、紧跟 java 可执行文件 ----
  // 最终命令行形如：
  //   java.exe -Xmx2048M -Xms1024M [jvmArgs...] [authlib-injector] [jvm_template 原有参数]
  //            -cp <cp> <主类> [游戏参数]
  // jvm_template 里的参数（-XX:+UseG1GC / -Djava.library.path 等）是版本自带的合理
  // 默认值，只做"前面加"，绝不删除或改写。
  auto append_override = [&args](const std::string& raw) {
    if (raw.empty()) {
      return;
    }
    if (!args.empty()) {
      args += " ";
    }
    args += QuoteArg(raw);
  };

  const int memory_mb = boot.memory_mb;
  const int memory_xms = HalfMemoryMb(memory_mb);
  append_override("-Xmx" + std::to_string(memory_mb) + "M");
  append_override("-Xms" + std::to_string(memory_xms) + "M");
  for (const std::string& extra : boot.jvm_args) {
    append_override(extra);
  }

  {
    // 只写一行 DEBUG：便于玩家反馈 OOM 时确认内存到底注入了多少。
    const std::string line = "注入 JVM 覆盖参数: -Xmx" +
                             std::to_string(memory_mb) + "M -Xms" +
                             std::to_string(memory_xms) + "M，自定义 " +
                             std::to_string(boot.jvm_args.size()) +
                             " 条，分辨率 " + std::to_string(resolution_width) +
                             "x" + std::to_string(resolution_height);
    XY::Log::Write(XY::Log::kDebug, "launch", line.c_str(), false);
  }

  // authlib-injector 必须作为 jvm 参数注入，且要排在 -cp / 主类之前。
  // 它会在 premain 阶段改写 authlib 的字节码，把认证地址指向我们的服务端。
  // 路径：<exe>\XYLData\Tools\authlib-injector.jar（新布局；游戏根 .minecraft 仍在 exe 同级）。
  if (!opt.auth_server_url.empty()) {
    const std::string agent_jar = JoinPath(XY::OS::ToolsDir(), "authlib-injector.jar");
    if (FileExists(agent_jar)) {
      // 注意：这里必须自己补分隔空格。append_override 只在它自己被调用时加空格，
      // 直接 args += 追加会粘到上一个参数尾部（曾导致 "-Xms1024M-javaagent:..."，
      // JVM 报 Invalid initial heap size 并拒绝启动）。
      if (!args.empty()) {
        args += " ";
      }
      args += QuoteArg("-javaagent:" + agent_jar + "=" + opt.auth_server_url);
      args += " ";
    }
  }

  auto append = [&args](const std::string& raw) {
    const std::string clean = StripResidualPlaceholders(raw);
    if (clean.empty()) {
      return;
    }
    if (!args.empty()) {
      args += " ";
    }
    args += QuoteArg(clean);
  };

  for (const auto& tpl : ver.jvm_template) {
    append(SubstitutePlaceholders(tpl, vars));
  }
  args += " ";
  args += ver.main_class;
  for (const auto& tpl : ver.game_template) {
    append(SubstitutePlaceholders(tpl, vars));
  }
  // 一键进服：仅当 join_server 非空时，在 game 参数末尾追加 --server/--port。
  // 追加在模板参数之后，不改变既有参数顺序/占位符/注入逻辑；不传时行为完全不变。
  if (!opt.join_server.empty()) {
    args += " --server " + QuoteArg(opt.join_server);
    args += " --port " + std::to_string(opt.join_port > 0 ? opt.join_port : 25565);
  }
  return args;
}

bool LaunchGame(const LaunchOptions& opt,
                const McVersion& ver,
                const LogSink& log,
                std::string& error) {
  error.clear();
  if (opt.java_exe.empty() || !FileExists(opt.java_exe)) {
    error = "找不到 java 可执行文件: " + opt.java_exe;
    return false;
  }
  if (!EnsureDir(opt.game_dir)) {
    error = "无法创建实例目录: " + opt.game_dir;
    return false;
  }

  SECURITY_ATTRIBUTES sa = {};
  sa.nLength = sizeof(sa);
  sa.bInheritHandle = TRUE;
  HANDLE read_pipe = nullptr;
  HANDLE write_pipe = nullptr;
  if (!CreatePipe(&read_pipe, &write_pipe, &sa, 0)) {
    error = "CreatePipe 失败";
    return false;
  }
  SetHandleInformation(read_pipe, HANDLE_FLAG_INHERIT, 0);

  STARTUPINFOW si = {};
  si.cb = sizeof(si);
  si.dwFlags = STARTF_USESTDHANDLES | STARTF_USESHOWWINDOW;
  si.wShowWindow = SW_HIDE;
  si.hStdOutput = write_pipe;
  si.hStdError = write_pipe;
  si.hStdInput = nullptr;

  const std::string args = BuildArguments(opt, ver);
  const std::wstring cmdline =
      Utf8ToWide("\"" + opt.java_exe + "\" " + args);
  std::vector<wchar_t> mutable_cmd(cmdline.begin(), cmdline.end());
  mutable_cmd.push_back(L'\0');
  const std::wstring wjava = Utf8ToWide(opt.java_exe);
  const std::wstring wdir = Utf8ToWide(opt.game_dir);

  PROCESS_INFORMATION pi = {};
  const BOOL ok = CreateProcessW(
      wjava.c_str(), mutable_cmd.data(), nullptr, nullptr, TRUE,
      CREATE_NO_WINDOW, nullptr, wdir.c_str(), &si, &pi);

  CloseHandle(write_pipe);

  if (!ok) {
    const DWORD code = GetLastError();
    CloseHandle(read_pipe);
    error = "CreateProcess 失败，错误码 " +
            std::to_string(static_cast<long>(code));
    return false;
  }

  // 进程句柄不再在这里关闭：所有权移交给监控线程（ProcessWaitThread），
  // 由它 WaitForSingleObject 后关闭。PipeReaderThread 只持有管道句柄，
  // 两条线程不会 CloseHandle 同一个句柄。
  // hThread 创建后就没用了，在本线程立即关闭（不涉及游戏进程生命周期）。
  CloseHandle(pi.hThread);

  // 输出读取线程：只负责 read_pipe（EOF 时自己关闭），与进程句柄无关。
  PipeReader* reader = new PipeReader();
  reader->pipe = read_pipe;
  reader->log = log;  // 拷贝一份，避免调用方栈帧销毁后悬空
  HANDLE thread = CreateThread(nullptr, 0, PipeReaderThread, reader, 0, nullptr);
  if (thread != nullptr) {
    CloseHandle(thread);
  } else {
    CloseHandle(read_pipe);
    delete reader;
  }

  ProcessWatcher* watcher = new ProcessWatcher();
  watcher->process = pi.hProcess;
  watcher->process_id = pi.dwProcessId;
  watcher->log = log;  // 拷贝一份，避免调用方栈帧销毁后悬空
  HANDLE wait_thread =
      CreateThread(nullptr, 0, ProcessWaitThread, watcher, 0, nullptr);
  if (wait_thread != nullptr) {
    CloseHandle(wait_thread);
  } else {
    // 没有监控线程 = 没有别的持有者了，只能在本线程关闭句柄。
    // 只关句柄，不终止游戏进程：游戏仍会正常跑，只是面板看不到退出码。
    const DWORD err = GetLastError();
    CloseHandle(pi.hProcess);
    delete watcher;
    log("退出监控线程创建失败，面板将看不到退出码，GetLastError=" +
        std::to_string(static_cast<unsigned long>(err)));
  }

  return true;
}

}  // namespace xyl
