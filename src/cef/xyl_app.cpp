#include "xyl_app.h"

#include <cstdio>

#include "include/cef_scheme.h"
#include "xyl_host.h"
#include "xyl_rpc.h"
#include "xyl_scheme.h"
#include "../logger/xy_logger.h"

namespace xyl {
namespace {

// 自定义 scheme 必须的位：
//   STANDARD(1) | SECURE(8) | CORS_ENABLED(16) | FETCH_ENABLED(64) = 89
const int kAppSchemeOptions = 1 | 8 | 16 | 64;

}  // namespace

// ---------------------------------------------------------------------------
// 渲染进程侧
// ---------------------------------------------------------------------------

XylRenderProcessHandler::XylRenderProcessHandler() {
  router_ = CefMessageRouterRendererSide::Create(MakeRouterConfig());
}

XylRenderProcessHandler::~XylRenderProcessHandler() = default;

void XylRenderProcessHandler::OnContextCreated(
    CefRefPtr<CefBrowser> browser,
    CefRefPtr<CefFrame> frame,
    CefRefPtr<CefV8Context> context) {
  router_->OnContextCreated(browser, frame, context);
}

void XylRenderProcessHandler::OnContextReleased(
    CefRefPtr<CefBrowser> browser,
    CefRefPtr<CefFrame> frame,
    CefRefPtr<CefV8Context> context) {
  router_->OnContextReleased(browser, frame, context);
}

bool XylRenderProcessHandler::OnProcessMessageReceived(
    CefRefPtr<CefBrowser> browser,
    CefRefPtr<CefFrame> frame,
    CefProcessId source_process,
    CefRefPtr<CefProcessMessage> message) {
  return router_->OnProcessMessageReceived(browser, frame, source_process,
                                           message);
}

// ---------------------------------------------------------------------------
// 浏览器进程侧
// ---------------------------------------------------------------------------

XylApp::XylApp() = default;

XylApp::~XylApp() = default;

void XylApp::OnBeforeCommandLineProcessing(
    const CefString& process_type,
    CefRefPtr<CefCommandLine> command_line) {
  // 启动器 UI 是静态页面，软件合成即可，换来两点好处：
  //   1) 在 Windows 7 与老显卡驱动上更稳定（避免 GPU 进程初始化失败）；
  //   2) 窗口内容可被 PrintWindow 抓取，便于自动化验证 UI。
  if (process_type.empty()) {
    command_line->AppendSwitch("disable-gpu");
    command_line->AppendSwitch("disable-gpu-compositing");
  }
}

void XylApp::OnRegisterCustomSchemes(CefRawPtr<CefSchemeRegistrar> registrar) {
  XY::Log::Writef("[dbg] OnRegisterCustomSchemes called registrar=%p\n",
              static_cast<const void*>(registrar));
  if (!registrar) {
    return;
  }
  const bool ok =
      registrar->AddCustomScheme(CefString("xyl-app"), kAppSchemeOptions);
  XY::Log::Writef("[dbg] AddCustomScheme(xyl-app, %d) = %s\n", kAppSchemeOptions,
              ok ? "TRUE" : "FALSE");
}

CefRefPtr<CefRenderProcessHandler> XylApp::GetRenderProcessHandler() {
  if (!render_handler_) {
    render_handler_ = new XylRenderProcessHandler();
  }
  return render_handler_;
}

void XylApp::OnContextInitialized() {
  // 注意：此回调发生在 CefInitialize 内部，此刻发出的异步 CreateBrowser
  // 任务不会被 CEF 的 UI 消息泵执行（实测 browser 永远不会创建，CEF 随后
  // 向主窗口发 WM_CLOSE）。因此这里只注册 scheme 工厂，窗口与浏览器统一
  // 由 wWinMain 在 CefInitialize 返回之后创建。
  if (!InstallAppScheme()) {
    XY::Log::Writef("[warn] xyl-app scheme factory registration failed\n");
  }
}

}  // namespace xyl
