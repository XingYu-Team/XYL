// XYL 客户端 · 网络下载（转发层，实现已迁至 API.OS.dll 的 WinINet 部分）
// A5：进度回调由本地文件大小轮询驱动（DLL 的下载导出没有进度参数，接口层不改）；
//     单文件失败自动重试（指数退避），不做断点续传/并发。
// R3-N2：下载取消——全局取消标志（客户端置位，API.OS 的 WinINet 循环检查并尽快中止）；
//         取消后删半截文件、不重试、不启动后续下载。
#pragma once

#include <windows.h>

#include <atomic>
#include <chrono>
#include <cstdint>
#include <string>
#include <thread>

#include "../api/xy_os_client.h"

namespace xyl {

struct DownloadResult {
  bool ok = false;
  int64_t bytes = 0;
  std::string error;
  int attempts = 0;  // 实际尝试次数（含重试；成功时为最后一次尝试序号）
  bool cancelled = false;  // R3-N2：因用户取消而中止（非网络失败）
};

// 单文件最大尝试次数：首次 + 2 次重试。
const int kDownloadMaxAttempts = 3;

// R3-N2：下载取消标志（0=正常，1=请求取消）。跨线程用 Interlocked 读写；
// API.OS.dll 的 WinINet 循环通过 xyos_download_set_cancel 注册的地址只读检查。
inline volatile long g_download_cancel = 0;

inline void RequestDownloadCancel() { ::InterlockedExchange(&g_download_cancel, 1); }
inline void ResetDownloadCancel() { ::InterlockedExchange(&g_download_cancel, 0); }
inline bool IsDownloadCancelled() {
  return ::InterlockedCompareExchange(&g_download_cancel, 0, 0) != 0;
}

// API.OS.dll 导出（定义在 src/api/xy_os_net.cpp；客户端只声明，避免改公共头）。
extern "C" XYOS_API void xyos_download_set_cancel(volatile long* flag);

// 进度回调：received=已写入目标文件的字节数（轮询得到），total=预期总字节
// （调用方不知道时为 0）。同一时刻只会有一个下载在本进程内进行（启动串行下载）。
using DownloadProgress = void (*)(int64_t received, int64_t total);

namespace detail {

// 取目标文件当前大小；不存在/不可读返回 -1。
inline long long QueryFileSize(const std::string& path) {
  const std::wstring wpath = XY::OS::Utf8ToWide(path);
  if (wpath.empty()) {
    return -1;
  }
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

// 进度泵：后台线程每 80ms 查看一次目标文件大小，文件大小有变化且距上次上报
// 已满 200ms 才回调一次（节流，最多约 5 次/秒）；下载结束时 Stop 并 join。
class ProgressPump {
 public:
  ProgressPump(const std::string& path, DownloadProgress cb, int64_t total)
      : path_(path), cb_(cb), total_(total > 0 ? total : 0) {}

  ~ProgressPump() { Stop(); }

  // 立即回调一次 (0,total) 作为起点，再起后台轮询线程。
  void Start() {
    if (cb_ == nullptr) {
      return;
    }
    cb_(0, total_);
    last_report_ms_ = NowMs();
    stop_.store(false);
    thread_ = std::thread([this]() { Loop(); });
  }

  void Stop() {
    stop_.store(true);
    if (thread_.joinable()) {
      thread_.join();
    }
  }

 private:
  static long long NowMs() {
    return static_cast<long long>(
        std::chrono::duration_cast<std::chrono::milliseconds>(
            std::chrono::steady_clock::now().time_since_epoch())
            .count());
  }

  void Loop() {
    long long last_sent = -1;
    while (!stop_.load()) {
      std::this_thread::sleep_for(std::chrono::milliseconds(80));
      if (stop_.load()) {
        break;
      }
      long long size = QueryFileSize(path_);
      if (size < 0) {
        size = 0;
      }
      const long long now = NowMs();
      if (size != last_sent && now - last_report_ms_ >= 200) {
        last_sent = size;
        last_report_ms_ = now;
        cb_(size, total_);
      }
    }
  }

  std::string path_;
  DownloadProgress cb_ = nullptr;
  int64_t total_ = 0;
  std::atomic<bool> stop_{true};
  std::thread thread_;
  long long last_report_ms_ = 0;
};

// 单次尝试：起进度泵 → 调 DLL 阻塞下载 → 停泵 → 成功时补一次最终进度。
inline DownloadResult DownloadOnce(const std::string& url,
                                   const std::string& dest_path,
                                   int timeout_ms,
                                   DownloadProgress progress,
                                   int64_t expected_total) {
  DownloadResult out;
  const int64_t total = expected_total > 0 ? expected_total : 0;
  ProgressPump pump(dest_path, progress, total);
  pump.Start();
  const XY::OS::DownloadResult r =
      XY::OS::DownloadToFile(url, dest_path, timeout_ms);
  pump.Stop();
  out.ok = r.ok;
  out.bytes = static_cast<int64_t>(r.bytes);
  out.error = r.error;
  if (out.ok && progress != nullptr) {
    // 成功收尾：total 已知时给满进度；未知时用实际字节数兜底（percent 视为 100）。
    progress(out.bytes, total > 0 ? total : out.bytes);
  }
  return out;
}

// 删除下载失败/取消留下的半截目标文件（尽力而为）。
inline void DeletePartialFile(const std::string& path) {
  const std::wstring wpath = XY::OS::Utf8ToWide(path);
  if (!wpath.empty()) {
    ::DeleteFileW(wpath.c_str());
  }
}

}  // namespace detail

// 下载到文件（带进度与重试）。
// 失败自动重试 kDownloadMaxAttempts-1 次，退避 500ms、1000ms（指数退避）；
// 每次重试前回调 (0,total) 让 UI 重置该文件进度；最终失败信息带「可重试」提示。
// expected_total：预期总字节（0=未知；已知时用于百分比与完成值）。
// R3-N2：任意时刻取消 → 尽快返回 cancelled=true（error=已取消下载）、删半截文件、不再重试。
inline DownloadResult DownloadToFile(const std::string& url,
                                     const std::string& dest_path,
                                     int timeout_ms,
                                     DownloadProgress progress,
                                     int64_t expected_total = 0) {
  DownloadResult out;
  // 把取消标志地址交给 API.OS（每次调用都设，确保 DLL 侧拿到当前进程的地址）。
  xyos_download_set_cancel(&g_download_cancel);
  for (int attempt = 1; attempt <= kDownloadMaxAttempts; ++attempt) {
    if (IsDownloadCancelled()) {
      detail::DeletePartialFile(dest_path);
      out = DownloadResult();
      out.cancelled = true;
      out.error = "已取消下载";
      return out;
    }
    out = detail::DownloadOnce(url, dest_path, timeout_ms, progress,
                               expected_total);
    out.attempts = attempt;
    if (out.ok) {
      return out;
    }
    if (IsDownloadCancelled()) {
      detail::DeletePartialFile(dest_path);
      out.cancelled = true;
      out.error = "已取消下载";
      return out;
    }
    if (attempt < kDownloadMaxAttempts) {
      if (progress != nullptr) {
        progress(0, expected_total > 0 ? expected_total : 0);
      }
      const int backoff_ms = 500 << (attempt - 1);  // 500ms、1000ms
      // 退避等待可被取消打断（每 50ms 检查一次），避免用户点了取消还要等满。
      for (int waited = 0; waited < backoff_ms && !IsDownloadCancelled();
           waited += 50) {
        std::this_thread::sleep_for(std::chrono::milliseconds(50));
      }
      if (IsDownloadCancelled()) {
        detail::DeletePartialFile(dest_path);
        out.cancelled = true;
        out.error = "已取消下载";
        return out;
      }
    }
  }
  if (!out.error.empty()) {
    out.error += "；";
  }
  out.error += "已自动重试 " + std::to_string(kDownloadMaxAttempts - 1) +
               " 次仍失败，请检查网络后重试";
  return out;
}

inline bool FetchToString(const std::string& url, int timeout_ms,
                          std::string& out, std::string& error) {
  return XY::OS::FetchToString(url, timeout_ms, out, error);
}

}  // namespace xyl
