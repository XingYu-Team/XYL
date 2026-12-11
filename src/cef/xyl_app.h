// XYL 客户端 · CefApp 实现：注册 xyl-app 自定义 scheme，
// 并在浏览器进程 / 渲染进程分别装配 message router。
#pragma once

#include "include/cef_app.h"
#include "include/cef_browser_process_handler.h"
#include "include/cef_render_process_handler.h"
#include "include/wrapper/cef_message_router.h"

namespace xyl {

// 渲染进程侧处理器：只负责把 message router 挂到 V8 上下文上。
class XylRenderProcessHandler : public CefRenderProcessHandler {
 public:
  XylRenderProcessHandler();

  void OnContextCreated(CefRefPtr<CefBrowser> browser,
                        CefRefPtr<CefFrame> frame,
                        CefRefPtr<CefV8Context> context) override;
  void OnContextReleased(CefRefPtr<CefBrowser> browser,
                         CefRefPtr<CefFrame> frame,
                         CefRefPtr<CefV8Context> context) override;
  bool OnProcessMessageReceived(CefRefPtr<CefBrowser> browser,
                                CefRefPtr<CefFrame> frame,
                                CefProcessId source_process,
                                CefRefPtr<CefProcessMessage> message) override;

 private:
  ~XylRenderProcessHandler() override;

  CefRefPtr<CefMessageRouterRendererSide> router_;

  IMPLEMENT_REFCOUNTING(XylRenderProcessHandler);
  DISALLOW_COPY_AND_ASSIGN(XylRenderProcessHandler);
};

class XylApp : public CefApp, public CefBrowserProcessHandler {
 public:
  XylApp();

  // CefApp
  void OnBeforeCommandLineProcessing(
      const CefString& process_type,
      CefRefPtr<CefCommandLine> command_line) override;
  void OnRegisterCustomSchemes(CefRawPtr<CefSchemeRegistrar> registrar) override;
  CefRefPtr<CefBrowserProcessHandler> GetBrowserProcessHandler() override {
    return this;
  }
  CefRefPtr<CefRenderProcessHandler> GetRenderProcessHandler() override;

  // CefBrowserProcessHandler
  void OnContextInitialized() override;

 private:
  ~XylApp() override;

  CefRefPtr<XylRenderProcessHandler> render_handler_;

  IMPLEMENT_REFCOUNTING(XylApp);
  DISALLOW_COPY_AND_ASSIGN(XylApp);
};

}  // namespace xyl
