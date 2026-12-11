// XYL · XY.CEF.API.dll 实现
//
// 硬约束（见 docs/CLIENT-LAYOUT.md）：
//   1. 本 DLL 是唯一链接 libcef_dll_wrapper 的模块；业务层不接触 CEF。
//   2. CefExecuteProcess / CefRunMessageLoop 仍由 exe 负责（子进程靠 exe 启动），
//      本模块只负责 CefInitialize/Shutdown 与浏览器生命周期。
//   3. 跨 DLL 不传 CEF C++ 类型：对外一律 void*/const char*，回调走函数指针。
#define XY_MODULE_CEF
#define XYL_SHARED_BUILD

#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <string>

#include <windows.h>

#include "include/cef_app.h"
#include "include/cef_browser.h"
#include "include/cef_frame.h"
#include "include/cef_scheme.h"
#include "include/wrapper/cef_message_router.h"

#include "../logger/xy_logger.h"
#include "xyl_app.h"
#include "xyl_client.h"
#include "xy_cef.h"
#include "xy_cef_internal.h"

// 本 DLL 内部使用的日志格式化实现。
// 注意：它不导出（无 XYCEF_API），因此与 exe 中的同名实现互不干扰；
// 将来 XY.Main 也独立成 DLL 时，应把该函数上移到 XY.Logger 统一提供。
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
    if (g_client) {
      CefRefPtr<CefBrowser> browser = g_client->GetBrowser();
      if (browser) {
        browser->GetHost()->CloseBrowser(false);
      }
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

  return CefInitialize(main_args, settings, g_app.get(), nullptr);
}

void xycef_shutdown() {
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
    browser->GetHost()->CloseBrowser(false);
  }
}

void xycef_execute_in_page(const char* js) {
  if (!g_client || js == nullptr) {
    return;
  }
  CefRefPtr<CefBrowser> browser = g_client->GetBrowser();
  if (!browser) {
    return;
  }
  CefRefPtr<CefFrame> frame = browser->GetMainFrame();
  if (frame) {
    frame->ExecuteJavaScript(CefString(js), CefString("xyl://internal"), 0);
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
