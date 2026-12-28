// XYL · XingYu.CEF.API.dll 实现
//
// 硬约束（见 docs/CLIENT-LAYOUT.md）：
//   1. 本 DLL 是唯一链接 libcef_dll_wrapper 的模块；业务层不接触 CEF。
//   2. CefExecuteProcess / CefRunMessageLoop 仍由 exe 负责（子进程靠 exe 启动），
//      本模块只负责 CefInitialize/Shutdown 与浏览器生命周期。
//   3. 跨 DLL 不传 CEF C++ 类型：对外一律 void*/const char*，回调走函数指针。
#define XY_MODULE_CEF
#define XYL_SHARED_BUILD

#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <string>
#include <utility>
#include <vector>

#include <windows.h>

#include "include/cef_app.h"
#include "include/cef_browser.h"
#include "include/cef_frame.h"
#include "include/cef_scheme.h"
#include "include/cef_task.h"
#include "include/wrapper/cef_message_router.h"

#include "../logger/xy_logger.h"
#include "xyl_common.h"
#include "xyl_app.h"
#include "xyl_client.h"
#include "xy_cef.h"
#include "xy_cef_internal.h"

// 本 DLL 内部使用的日志格式化实现。
// 注意：它不导出（无 XYCEF_API），因此与 exe 中的同名实现互不干扰；
// 将来 XingYu.Main 也独立成 DLL 时，应把该函数上移到 XingYu.Logger 统一提供。
namespace xyl {
void LogFormat(const char* fmt, ...) {
  char buf[2048] = {};
  va_list ap;
  va_start(ap, fmt);
  vsnprintf(buf, sizeof(buf) - 1, fmt, ap);
  va_end(ap);
  size_t len = 0;
  while (buf[len] != '\0') {
    ++len;
  }
  while (len > 0 && (buf[len - 1] == '\n' || buf[len - 1] == '\r')) {
    buf[--len] = '\0';
  }
  XY::Log::Write(XY::Log::kInfo, "", buf, true);
}
}  // namespace xyl

namespace {

CefRefPtr<xyl::XylApp> g_app;
CefRefPtr<xyl::XylClient> g_client;
void* g_parent_hwnd = nullptr;
XyCefLocalCommandFn g_local_fn = nullptr;
void* g_local_user = nullptr;

void* g_app_raw = nullptr;  // create_app 交出去的那份引用

// 关停标志。CefShutdown 之后 TID_UI 任务队列已不存在，任何再排队的执行请求
// 都必须直接丢弃；置位与检查都用原子量，因为调用方全是普通线程。
std::atomic<bool> g_shutting_down{false};

// 把一次 ExecuteJavaScript 请求从任意线程搬到 UI 线程执行的任务对象。
//
// 为什么必须回 UI 线程：CEF 契约规定 CefBrowser / CefFrame 的这类调用只能在
// 浏览器进程的 UI 线程发起。而本函数的调用方（xyl_launch.cpp 的 PipeReaderThread、
// ProcessWaitThread，以及 RpcHandler 的 std::thread）都是原生线程，直接在那里调
// frame->ExecuteJavaScript 属于未定义行为，长局必崩。
//
// 持有方式：任务自己持有 CefRefPtr<CefBrowser> 和 js 的拷贝，完全不依赖全局
// g_client。这样即使排队期间用户关窗、或 xycef_shutdown 把 g_client 置空，
// 任务手里这份引用依然有效，不会读到悬空对象。
class XyExecJsTask : public CefTask {
 public:
  XyExecJsTask(CefRefPtr<CefBrowser> browser, std::string js)
      : browser_(browser), js_(std::move(js)) {}

  ~XyExecJsTask() override {}

  void Execute() override {
    // 只会由 CEF 在 UI 线程回调，这里取 frame 才是安全的。
    if (!browser_) {
      return;
    }
    CefRefPtr<CefFrame> frame = browser_->GetMainFrame();
    if (frame) {
      frame->ExecuteJavaScript(CefString(js_), CefString("xyl://internal"), 0);
    }
  }

 private:
  CefRefPtr<CefBrowser> browser_;
  const std::string js_;

  IMPLEMENT_REFCOUNTING(XyExecJsTask);
};

// respond 回调的上下文（栈上，仅在一次同步分发期间有效）
struct RespondContext {
  CefRefPtr<CefMessageRouterBrowserSide::Callback> callback;
};

void RespondImpl(void* ctx, int ok, const char* text) {
  auto* rc = static_cast<RespondContext*>(ctx);
  if (rc == nullptr || !rc->callback) {
    return;
  }
  const CefString value(text != nullptr ? text : "");
  if (ok != 0) {
    rc->callback->Success(value);
  } else {
    rc->callback->Failure(-1, value);
  }
}

// 把 CefString 转成 UTF-8 的 std::string（仅本 DLL 内用）
std::string ToUtf8(const CefString& s) { return s.ToString(); }

// 当前进程可执行文件绝对路径（XYL.exe）；供 CEF 子进程启动路径使用。
std::string CurrentExePath() {
  std::vector<wchar_t> buf(4096, L'\0');
  const DWORD n = ::GetModuleFileNameW(nullptr, buf.data(),
                                       static_cast<DWORD>(buf.size()));
  if (n == 0 || static_cast<DWORD>(n) >= buf.size()) {
    return std::string();
  }
  return xyl::WideToUtf8(std::wstring(buf.data(), n));
}

}  // namespace

namespace XyCefInternal {

void SetParentWindow(void* hwnd) { g_parent_hwnd = hwnd; }

void* ParentWindow() { return g_parent_hwnd; }

bool HandleWindowCommand(const char* path, void* callback) {
  if (path == nullptr || callback == nullptr) {
    return false;
  }
  auto* cb = static_cast<CefMessageRouterBrowserSide::Callback*>(callback);
  HWND hwnd = static_cast<HWND>(g_parent_hwnd);
  const std::string p(path);

  auto respond = [cb](const char* json) {
    cb->Success(CefString(json != nullptr ? json : "{\"ok\":true}"));
  };

  if (p == "/xyl/window/drag") {
    respond("{\"ok\":true,\"data\":{\"action\":\"drag\"}}");
    if (hwnd != nullptr) {
      // 借用系统拖动循环；会阻塞到用户松开鼠标，故先回响应
      ReleaseCapture();
      (void)SendMessageW(hwnd, WM_NCLBUTTONDOWN, HTCAPTION, 0);
    }
    return true;
  }
  if (p == "/xyl/window/minimize") {
    if (hwnd != nullptr) {
      ShowWindow(hwnd, SW_MINIMIZE);
    }
    respond("{\"ok\":true,\"data\":{\"action\":\"minimize\"}}");
    return true;
  }
  if (p == "/xyl/window/maximize") {
    if (hwnd != nullptr) {
      if (IsZoomed(hwnd) != 0) {
        ShowWindow(hwnd, SW_RESTORE);
      } else {
        ShowWindow(hwnd, SW_MAXIMIZE);
      }
    }
    const bool maximized = (hwnd != nullptr) && (IsZoomed(hwnd) != 0);
    respond(maximized ? "{\"ok\":true,\"data\":{\"maximized\":true}}"
                      : "{\"ok\":true,\"data\":{\"maximized\":false}}");
    return true;
  }
  if (p == "/xyl/window/close") {
    respond("{\"ok\":true,\"data\":{\"action\":\"close\"}}");
    // 不在此处直接关浏览器，而是把系统关闭消息投给宿主窗口，
    // 收敛到宿主 WndProc(WM_CLOSE) -> HostRequestClose 这一条链：
    // 它负责立即销毁宿主窗口 + CefQuitMessageLoop 停掉 CEF 消息循环。
    // 此前 UI 按钮路径只调 CloseBrowser(异步)，OnBeforeClose 触发时机不可靠，
    // 而 CefRunMessageLoop 只认 CefQuitMessageLoop（不认 PostQuitMessage/WM_QUIT），
    // 结果就是点了没反应、只能 taskkill。
    if (hwnd != nullptr) {
      ::PostMessageW(hwnd, WM_CLOSE, 0, 0);
    }
    return true;
  }
  if (p == "/xyl/window/state") {
    const bool maximized = (hwnd != nullptr) && (IsZoomed(hwnd) != 0);
    respond(maximized ? "{\"ok\":true,\"data\":{\"maximized\":true}}"
                      : "{\"ok\":true,\"data\":{\"maximized\":false}}");
    return true;
  }
  return false;
}

int DispatchExternalCommand(const char* path, const char* body, void* browser,
                            void* callback) {
  (void)browser;
  if (g_local_fn == nullptr || callback == nullptr) {
    return 0;
  }
  RespondContext ctx;
  ctx.callback = static_cast<CefMessageRouterBrowserSide::Callback*>(callback);
  return g_local_fn(path != nullptr ? path : "", body != nullptr ? body : "",
                    g_local_user, &RespondImpl, &ctx);
}

}  // namespace XyCefInternal

extern "C" {

void* xycef_create_app() {
  if (!g_app) {
    g_app = new xyl::XylApp();
  }
  g_app->AddRef();
  g_app_raw = static_cast<CefApp*>(g_app.get());
  return g_app_raw;
}

void xycef_release_app(void* app) {
  if (app != nullptr && app == g_app_raw) {
    static_cast<CefApp*>(app)->Release();
    g_app_raw = nullptr;
  }
}

int xycef_execute_process(void* hinstance) {
  if (!g_app) {
    g_app = new xyl::XylApp();
  }
  CefMainArgs main_args(static_cast<HINSTANCE>(hinstance));
  // 按值传入（CefExecuteProcess 内部自行 AddRef/Release）
  return CefExecuteProcess(main_args, g_app.get(), nullptr);
}

void xycef_run_message_loop() { CefRunMessageLoop(); }

bool xycef_initialize(void* hinstance, const char* chromium_data_dir,
                      const char* locale) {
  if (!g_app) {
    g_app = new xyl::XylApp();
  }
  // 允许 initialize/shutdown 成对重入（例如重启渲染进程）：初始化时复位关停标志。
  g_shutting_down.store(false);

  CefMainArgs main_args(static_cast<HINSTANCE>(hinstance));

  CefSettings settings;
  settings.no_sandbox = true;
  settings.multi_threaded_message_loop = false;
  settings.log_severity = LOGSEVERITY_WARNING;
  if (locale != nullptr) {
    CefString(&settings.locale).FromString(locale);
  }
  if (chromium_data_dir != nullptr) {
    CefString(&settings.cache_path).FromString(chromium_data_dir);
    const std::string logs = std::string(chromium_data_dir) + "\\..\\Config\\cef.log";
    CefString(&settings.log_file).FromString(logs);
  }

  // 新布局（XYLData/bin）：CEF 运行时资源（*.pak / icudtl.dat / locales）不在 exe 目录下，
  // 必须显式给出资源目录与 locales 目录；否则渲染/初始化阶段找不到资源（页面黑屏或加载失败）。
  const std::string bin_dir = XY::OS::BinDir();
  if (!bin_dir.empty()) {
    CefString(&settings.resources_dir_path).FromString(bin_dir);
    CefString(&settings.locales_dir_path).FromString(bin_dir + "\\locales");
  }

  // CEF 子进程（--type=gpu / renderer / utility）会重新启动浏览器进程可执行文件；
  // 显式给出 XYL.exe 的绝对路径，避免依赖默认的"主 exe 同名"推断。
  const std::string exe_path = CurrentExePath();
  if (!exe_path.empty()) {
    CefString(&settings.browser_subprocess_path).FromString(exe_path);
  }

  return CefInitialize(main_args, settings, g_app.get(), nullptr);
}

void xycef_shutdown() {
  // 先置标志再 CefShutdown：置位之后所有执行请求一律丢弃，
  // 绝不把任务排进一个已经（或正在）停止的 TID_UI 队列。
  g_shutting_down.store(true);
  CefShutdown();
  g_client = nullptr;
  g_app = nullptr;
}

void xycef_set_local_command_handler(XyCefLocalCommandFn fn, void* user) {
  g_local_fn = fn;
  g_local_user = user;
}

bool xycef_create_main_browser(void* parent_hwnd, const char* url) {
  if (parent_hwnd == nullptr) {
    return false;
  }
  XyCefInternal::SetParentWindow(parent_hwnd);

  if (!g_client) {
    g_client = new xyl::XylClient();
  }

  HWND hwnd = static_cast<HWND>(parent_hwnd);
  RECT rc = {};
  GetClientRect(hwnd, &rc);
  int width = rc.right - rc.left;
  int height = rc.bottom - rc.top;
  if (width <= 0) {
    width = 1080;
  }
  if (height <= 0) {
    height = 680;
  }

  CefWindowInfo window_info;
  window_info.SetAsChild(hwnd, CefRect(0, 0, width, height));

  CefBrowserSettings browser_settings;
  CefString start_url;
  start_url.FromString(url != nullptr ? url : "xyl-app://ui/index.html");

  return CefBrowserHost::CreateBrowser(window_info, g_client, start_url,
                                       browser_settings, nullptr, nullptr);
}

bool xycef_has_browser() {
  return g_client && g_client->GetBrowser() != nullptr;
}

void xycef_close_browser() {
  if (!g_client) {
    return;
  }
  CefRefPtr<CefBrowser> browser = g_client->GetBrowser();
  if (browser) {
    // force_close = true：不等页面 beforeunload 直接进关闭流程。
    // 启动器 UI 没有 beforeunload 钩子，等它只会徒增"点了没反应"的窗口期。
    browser->GetHost()->CloseBrowser(true);
  }
}

void xycef_quit_message_loop() { CefQuitMessageLoop(); }

void xycef_execute_in_page(const char* js) {
  // 入参空指针保护：调用方（日志推送等）可能传入 nullptr。
  if (js == nullptr) {
    return;
  }
  // 关停之后到达的请求直接丢弃：消息循环已停，排队不会被执行，
  // 还可能在 CEF 内部已析构的队列上触发断言。
  if (g_shutting_down.load()) {
    return;
  }
  if (!g_client) {
    return;
  }
  CefRefPtr<CefBrowser> browser = g_client->GetBrowser();
  if (!browser) {
    return;
  }

  // 先拷贝成 std::string：js 指向调用方的缓冲区，异步执行时早已失效。
  const std::string code(js);

  if (CefCurrentlyOn(TID_UI)) {
    // 已经在 UI 线程：直接执行，省掉一次排队往返，日志实时性更好。
    CefRefPtr<CefFrame> frame = browser->GetMainFrame();
    if (frame) {
      frame->ExecuteJavaScript(CefString(code), CefString("xyl://internal"), 0);
    }
    return;
  }

  // 其余线程（PipeReaderThread / ProcessWaitThread / RpcHandler 的 std::thread）
  // 一律派发到 UI 线程，本函数自身不再触碰任何 CefBrowser/CefFrame 方法。
  CefRefPtr<XyExecJsTask> task = new XyExecJsTask(browser, code);
  if (!CefPostTask(TID_UI, task)) {
    // 消息循环已停止：只记一行告警，本线程不做任何补救性的 CEF 调用。
    xyl::LogFormat(
        "[cef] WARN CefPostTask(TID_UI) 失败，丢弃一次 ExecuteJavaScript\n");
  }
}

void xycef_push_log(const char* line) {
  if (line == nullptr) {
    return;
  }
  // 转成 JS 字符串字面量后调用页面 window.xylLog
  std::string js = "window.xylLog && window.xylLog(";
  js += '"';
  for (const char* p = line; *p != '\0'; ++p) {
    const unsigned char c = static_cast<unsigned char>(*p);
    switch (c) {
      case '\\': js += "\\\\"; break;
      case '"': js += "\\\""; break;
      case '\n': js += "\\n"; break;
      case '\r': js += "\\r"; break;
      case '\t': js += "\\t"; break;
      default:
        if (c < 0x20) {
          char buf[8] = {};
          std::snprintf(buf, sizeof(buf), "\\u%04x", c);
          js += buf;
        } else {
          js += static_cast<char>(c);
        }
        break;
    }
  }
  js += "\");";
  xycef_execute_in_page(js.c_str());
}

void* xycef_parent_window() { return g_parent_hwnd; }

void* xycef_child_window() {
  if (!g_client) {
    return nullptr;
  }
  CefRefPtr<CefBrowser> browser = g_client->GetBrowser();
  if (!browser) {
    return nullptr;
  }
  return browser->GetHost()->GetWindowHandle();
}

void xycef_notify_resize() {
  if (!g_client) {
    return;
  }
  CefRefPtr<CefBrowser> browser = g_client->GetBrowser();
  if (browser) {
    browser->GetHost()->WasResized();
  }
}

}  // extern "C"
