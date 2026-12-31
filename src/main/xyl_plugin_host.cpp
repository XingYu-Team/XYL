// xyl_plugin_host.cpp —— XingYu.Main 对 XingYu.Plugin.System.dll（PluginKit 嵌入 ABI）的生命周期封装。
// 运行参数：插件目录 <exe>\XYLData\Plugins；host_path 留空（与 XingYu.Plugin.System.dll 同目录的
// pkhost.exe）；session=xyl-<pid>；log_dir 空；enable_ctl=0；auto_start=1；rpc_timeout_ms=5000；
// log_min_level=PK_EMBED_LOG_INFO。启动前设置 XYL_PLUGIN_STATE_DIR 与 XYL_ROOT_DIR 供子进程继承。
// 线程模型：PkEmbed API 自身线程安全；g_mutex 只保护句柄状态与在途计数，list/call/load/unload/restart
// 可并发执行；stop 置 g_stopping 拒绝新操作并等待在途操作归零后才 Stop/Destroy；
// 回调只调用 XY::Log::Writef，绝不重入 PkEmbed（回调不取 g_mutex）。
#include "xyl_plugin_host.h"

#include <windows.h>

#include <condition_variable>
#include <cstdint>
#include <mutex>
#include <string>
#include <vector>

#include "pk_embed.h"

#include "../api/xy_os_client.h"
#include "../logger/xy_logger.h"

namespace xyl {
namespace {

std::mutex g_mutex;
std::condition_variable g_state_cv;
PkEmbed* g_handle = nullptr;
bool g_stopping = false;
int g_inflight = 0;

const uint32_t kRpcTimeoutMs = 5000;
const uint32_t kInitialBufferBytes = 16u * 1024u;
const uint32_t kMaxBufferBytes = 8u * 1024u * 1024u;  // 防止异常结果把宿主内存拖垮

void SetError(std::string* error, const std::string& msg) {
  if (error != nullptr) {
    *error = msg;
  }
}

// 把 PkEmbed* 的失败码 + LastError 翻成可读 error。
void SetEmbedFailure(const char* api, PkEmbed* handle, int32_t rc, std::string* error) {
  std::string msg = std::string(api) + " 失败（" + pk::StatusName(rc) + " " +
                    std::to_string(static_cast<int>(rc)) + "）";
  const char* last = (handle != nullptr) ? PkEmbedLastError(handle) : nullptr;
  if (last != nullptr && *last != '\0') {
    msg += "：";
    msg += last;
  }
  SetError(error, msg);
}

// 成功返回时把以 NUL 结尾的缓冲区转成 std::string；不依赖 out_need 的细节。
std::string BufferText(const std::vector<char>& buf, uint32_t need) {
  size_t n = 0;
  while (n < buf.size() && buf[n] != '\0') {
    ++n;
  }
  if (n == buf.size() && need > 0 && static_cast<size_t>(need) <= buf.size()) {
    // 成功时 out_need 为含结尾 NUL 的长度（兜底；正常情况下上面已找到 NUL）
    n = static_cast<size_t>(need) - 1;
  }
  return std::string(buf.data(), n);
}

// 以下两个 WithHandle 函数只要求 handle 有效（调用方持有 HandleLease），不要求持有 g_mutex；
// PkEmbed 的 List/Call 本身线程安全，允许并发。
bool ListWithHandle(PkEmbed* handle, std::string* flat_text, std::string* error) {
  uint32_t cap = kInitialBufferBytes;
  for (int attempt = 0; attempt < 4; ++attempt) {
    std::vector<char> buf(static_cast<size_t>(cap), '\0');
    uint32_t need = 0;
    const int32_t rc = PkEmbedList(handle, buf.data(), cap, &need);
    if (rc == PK_OK) {
      if (flat_text != nullptr) *flat_text = BufferText(buf, need);
      if (error != nullptr) error->clear();
      return true;
    }
    if (rc == PK_EMBED_NEED_BUFFER) {
      const uint32_t grow = (need > cap) ? need : (cap < kMaxBufferBytes / 2 ? cap * 2 : kMaxBufferBytes);
      if (grow <= cap || grow > kMaxBufferBytes) {
        SetError(error, "PkEmbedList 需要的缓冲区过大或长度异常（need=" + std::to_string(need) + "）");
        return false;
      }
      cap = grow;
      continue;
    }
    SetEmbedFailure("PkEmbedList", handle, rc, error);
    return false;
  }
  SetError(error, "PkEmbedList 缓冲区反复不足");
  return false;
}

bool CallWithHandle(PkEmbed* handle, const std::string& id, const std::string& method,
                    const std::string& args, std::string* out, std::string* error) {
  uint32_t cap = kInitialBufferBytes;
  for (int attempt = 0; attempt < 4; ++attempt) {
    std::vector<char> buf(static_cast<size_t>(cap), '\0');
    uint32_t need = 0;
    const int32_t rc = PkEmbedCall(handle, id.c_str(), method.c_str(), args.c_str(),
                                   buf.data(), cap, &need);
    if (rc == PK_OK) {
      if (out != nullptr) *out = BufferText(buf, need);
      if (error != nullptr) error->clear();
      return true;
    }
    if (rc == PK_EMBED_NEED_BUFFER) {
      const uint32_t grow = (need > cap) ? need : (cap < kMaxBufferBytes / 2 ? cap * 2 : kMaxBufferBytes);
      if (grow <= cap || grow > kMaxBufferBytes) {
        SetError(error, "PkEmbedCall 结果过大或长度异常（need=" + std::to_string(need) + "）");
        return false;
      }
      cap = grow;
      continue;
    }
    SetEmbedFailure("PkEmbedCall", handle, rc, error);
    return false;
  }
  SetError(error, "PkEmbedCall 缓冲区反复不足");
  return false;
}

// 一次 PkEmbed 操作的 RAII 租约：Acquire 时登记在途计数（stop 会等它归零）；
// 析构或显式 Release 时归还。只允许在 Acquire 成功后使用 get()。
class HandleLease {
 public:
  HandleLease() = default;
  ~HandleLease() { Release(); }
  HandleLease(const HandleLease&) = delete;
  HandleLease& operator=(const HandleLease&) = delete;

  bool Acquire(std::string* error) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (g_stopping) {
      SetError(error, "插件运行时正在停止");
      return false;
    }
    if (g_handle == nullptr) {
      SetError(error, "插件运行时未启动");
      return false;
    }
    handle_ = g_handle;
    ++g_inflight;
    return true;
  }

  void Release() {
    if (handle_ == nullptr) {
      return;
    }
    handle_ = nullptr;
    std::lock_guard<std::mutex> lock(g_mutex);
    --g_inflight;
    if (g_inflight == 0) {
      g_state_cv.notify_all();
    }
  }

  PkEmbed* get() const { return handle_; }

 private:
  PkEmbed* handle_ = nullptr;
};

bool RunIdOperation(const char* api, int32_t (*fn)(PkEmbed*, const char*),
                    const std::string& id, std::string* error) {
  if (error != nullptr) error->clear();
  if (id.empty()) {
    SetError(error, "插件 id 不能为空");
    return false;
  }
  HandleLease lease;
  if (!lease.Acquire(error)) {
    return false;
  }
  const int32_t rc = fn(lease.get(), id.c_str());
  if (rc != PK_OK) {
    SetEmbedFailure(api, lease.get(), rc, error);
    lease.Release();
    return false;
  }
  if (error != nullptr) error->clear();
  lease.Release();
  return true;
}

// ---------------- 回调（只投递 XY::Log::Writef，绝不重入 PkEmbed） ----------------

void OnEmbedLog(void* /*user*/, int level, const char* plugin_id, const char* text) {
  const char* level_text = "INFO";
  switch (level) {
    case PK_EMBED_LOG_TRACE: level_text = "TRACE"; break;
    case PK_EMBED_LOG_DEBUG: level_text = "DEBUG"; break;
    case PK_EMBED_LOG_INFO: level_text = "INFO"; break;
    case PK_EMBED_LOG_WARN: level_text = "WARN"; break;
    case PK_EMBED_LOG_ERROR: level_text = "ERROR"; break;
    case PK_EMBED_LOG_FATAL: level_text = "FATAL"; break;
    default: level_text = "INFO"; break;
  }
  XY::Log::Writef("[plugin] [%s] %s: %s\n", level_text,
                  (plugin_id != nullptr && *plugin_id != '\0') ? plugin_id : "host",
                  (text != nullptr) ? text : "");
}

void OnEmbedState(void* /*user*/, const char* plugin_id, const char* state, int32_t status) {
  XY::Log::Writef("[plugin] state %s: %s (status=%d)\n",
                  (plugin_id != nullptr) ? plugin_id : "",
                  (state != nullptr) ? state : "",
                  static_cast<int>(status));
}

void OnEmbedEvent(void* /*user*/, const char* plugin_id, const char* topic,
                  const char* payload_text) {
  XY::Log::Writef("[plugin] event %s: %s %s\n",
                  (plugin_id != nullptr) ? plugin_id : "",
                  (topic != nullptr) ? topic : "",
                  (payload_text != nullptr) ? payload_text : "");
}

}  // namespace

bool plugin_host_start(std::string* error) {
  if (error != nullptr) error->clear();
  std::unique_lock<std::mutex> lock(g_mutex);
  if (g_stopping) {
    // 另一个 stop 正在进行：等它收尾后再决定是否新建（避免并发 start/stop 互相踩句柄）。
    g_state_cv.wait(lock, []() { return !g_stopping; });
  }
  if (g_handle != nullptr) {
    return true;  // 幂等：已启动
  }

  const std::string exe_dir = XY::OS::ExeDir();
  if (exe_dir.empty()) {
    SetError(error, "无法确定 XYL.exe 所在目录；插件运行时未启动");
    return false;
  }
  // 插件目录：<exe>\XYLData\Plugins（绝对路径；backslash 规范化；不自动创建，缺失只跳过）
  std::string plugin_dir = exe_dir;
  if (!plugin_dir.empty() && plugin_dir.back() != '\\' && plugin_dir.back() != '/') {
    plugin_dir += '\\';
  }
  plugin_dir += "XYLData\\Plugins";
  const std::wstring plugin_dir_w = XY::OS::Utf8ToWide(plugin_dir);
  const DWORD attr = plugin_dir_w.empty()
                         ? INVALID_FILE_ATTRIBUTES
                         : ::GetFileAttributesW(plugin_dir_w.c_str());
  if (attr == INVALID_FILE_ATTRIBUTES || (attr & FILE_ATTRIBUTE_DIRECTORY) == 0) {
    SetError(error, "插件目录不存在，跳过插件运行时: " + plugin_dir);
    return false;
  }

  // 先比对 ABI 版本（pk_embed.h 要求）；不一致就不要继续。
  const uint32_t api_version = PkEmbedApiVersion();
  if (api_version != PK_EMBED_API_VERSION) {
    SetError(error, "插件运行时 ABI 版本不兼容：期望 " +
                        std::to_string(static_cast<unsigned>(PK_EMBED_API_VERSION)) +
                        "，实际 " + std::to_string(static_cast<unsigned>(api_version)));
    return false;
  }

  // 会话名每进程唯一（不要用固定 "xyl"：多副本/多实例会共享管道与日志名）。
  const std::string session =
      "xyl-" + std::to_string(static_cast<unsigned long>(::GetCurrentProcessId()));

  // XYL 根目录：供插件里的 API.OS/Logger 解析 XYL 根（优先于按 pkhost.exe 目录推导）。
  // 必须在 PkEmbedCreate（auto_start 会拉起子进程）之前设置，pkhost 子进程继承环境变量。
  // 设置失败只 WARN 并继续，不阻断启动。
  {
    const std::wstring root_w = XY::OS::Utf8ToWide(exe_dir);
    if (root_w.empty() ||
        ::SetEnvironmentVariableW(L"XYL_ROOT_DIR", root_w.c_str()) == FALSE) {
      XY::Log::Warn("plugin", "设置 XYL_ROOT_DIR 失败；插件内路径可能无法解析 XYL 根");
    }
  }

  // 插件状态目录（kv 状态）通过环境变量传给 pkhost 子进程：<exe>\XYLData\Config\plugins。
  // 同样必须在 PkEmbedCreate 之前设置。设置失败只 WARN 并继续（状态回退默认位置）。
  {
    std::string state_dir = exe_dir;
    if (!state_dir.empty() && state_dir.back() != '\\' && state_dir.back() != '/') {
      state_dir += '\\';
    }
    state_dir += "XYLData\\Config\\plugins";
    const std::wstring state_dir_w = XY::OS::Utf8ToWide(state_dir);
    if (state_dir_w.empty() ||
        ::SetEnvironmentVariableW(L"XYL_PLUGIN_STATE_DIR", state_dir_w.c_str()) == FALSE) {
      XY::Log::Warn("plugin", "设置 XYL_PLUGIN_STATE_DIR 失败；插件状态将回退默认位置");
    }
  }

  PkEmbedConfigV1 cfg{};
  cfg.struct_size = sizeof(cfg);
  cfg.api_version = PK_EMBED_API_VERSION;
  cfg.plugin_dir = plugin_dir.c_str();
  cfg.host_path = "";  // 空 = 与 XingYu.Plugin.System.dll 同目录的 pkhost.exe
  cfg.session = session.c_str();
  cfg.log_dir = "";    // 不另落 pkmgr 日志；统一走 on_log → XY::Log
  cfg.enable_ctl = 0;
  cfg.auto_start = 1;
  cfg.rpc_timeout_ms = kRpcTimeoutMs;
  cfg.user = nullptr;
  cfg.on_log = &OnEmbedLog;
  cfg.on_state = &OnEmbedState;
  cfg.on_event = &OnEmbedEvent;
  cfg.log_min_level = PK_EMBED_LOG_INFO;

  char errbuf[1024] = {};
  PkEmbed* handle = nullptr;
  int32_t rc = PkEmbedCreate(&cfg, &handle, errbuf, sizeof(errbuf));
  if (rc != PK_OK) {
    std::string msg = "插件运行时创建失败（" + std::string(pk::StatusName(rc)) + " " +
                      std::to_string(static_cast<int>(rc)) + "）";
    if (errbuf[0] != '\0') {
      msg += "：";
      msg += errbuf;
    }
    SetError(error, msg);
    return false;
  }

  rc = PkEmbedStart(handle);
  if (rc != PK_OK) {
    std::string msg = "插件运行时启动失败（" + std::string(pk::StatusName(rc)) + " " +
                      std::to_string(static_cast<int>(rc)) + "）";
    const char* last = PkEmbedLastError(handle);
    if (last != nullptr && *last != '\0') {
      msg += "：";
      msg += last;
    }
    // Create 阶段 auto_start=1 可能已拉起 pkhost；启动失败也要回收，避免孤儿进程。
    PkEmbedDestroy(&handle);
    SetError(error, msg);
    return false;
  }

  g_handle = handle;
  XY::Log::Writef("[plugin] 插件运行时已启动（session=%s, dir=%s）\n",
                  session.c_str(), plugin_dir.c_str());
  return true;
}

void plugin_host_stop() {
  PkEmbed* handle = nullptr;
  {
    std::unique_lock<std::mutex> lock(g_mutex);
    if (g_handle == nullptr) {
      if (g_stopping) {
        // 另一个 stop 正在进行：等它结束后本调用才返回（幂等且不提前返回）。
        g_state_cv.wait(lock, []() { return !g_stopping; });
      }
      return;
    }
    g_stopping = true;  // 拒绝新操作（HandleLease::Acquire 会返回"正在停止"）
    // 等待所有在途 list/call/load/unload/restart 结束；期间不持锁，允许它们归还计数。
    g_state_cv.wait(lock, []() { return g_inflight == 0; });
    handle = g_handle;
    g_handle = nullptr;
  }

  // 显式 Stop(5000) + Destroy：正常退出随后走 TerminateProcess，不能依赖静态析构。
  const int32_t stop_rc = PkEmbedStop(handle, 5000);
  if (stop_rc != PK_OK) {
    const char* last = PkEmbedLastError(handle);
    XY::Log::Writef("[plugin] PkEmbedStop 返回 %s（%d）%s%s\n",
                    pk::StatusName(stop_rc), static_cast<int>(stop_rc),
                    (last != nullptr && *last != '\0') ? "：" : "",
                    (last != nullptr && *last != '\0') ? last : "");
  }
  // Destroy 内部会再 Stop(5000) 并释放；即使上面超时也安全（文档保证）。
  PkEmbedDestroy(&handle);
  XY::Log::Writef("[plugin] 插件运行时已停止\n");

  {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_stopping = false;
    g_state_cv.notify_all();
  }
}

bool plugin_host_is_started() {
  std::lock_guard<std::mutex> lock(g_mutex);
  if (g_handle == nullptr || g_stopping) {
    return false;
  }
  return PkEmbedIsStarted(g_handle) == 1;
}

bool plugin_host_list(std::string* flat_text, std::string* error) {
  if (flat_text != nullptr) flat_text->clear();
  if (error != nullptr) error->clear();
  HandleLease lease;
  if (!lease.Acquire(error)) {
    return false;
  }
  const bool ok = ListWithHandle(lease.get(), flat_text, error);
  lease.Release();
  return ok;
}

bool plugin_host_call(const std::string& id, const std::string& method,
                      const std::string& args, std::string* out, std::string* error) {
  if (out != nullptr) out->clear();
  if (error != nullptr) error->clear();
  if (id.empty()) {
    SetError(error, "插件 id 不能为空");
    return false;
  }
  if (method.empty()) {
    SetError(error, "插件方法 method 不能为空");
    return false;
  }
  HandleLease lease;
  if (!lease.Acquire(error)) {
    return false;
  }
  const bool ok = CallWithHandle(lease.get(), id, method, args, out, error);
  lease.Release();
  return ok;
}

bool plugin_host_load(const std::string& id, std::string* error) {
  return RunIdOperation("PkEmbedLoad", &PkEmbedLoad, id, error);
}

bool plugin_host_unload(const std::string& id, std::string* error) {
  return RunIdOperation("PkEmbedUnload", &PkEmbedUnload, id, error);
}

bool plugin_host_restart(const std::string& id, std::string* error) {
  return RunIdOperation("PkEmbedRestart", &PkEmbedRestart, id, error);
}

}  // namespace xyl
