// XYL 客户端 · CefClient 实现（窗口生命周期、控制台日志、消息路由分发）。
#pragma once

#include <cstdio>
#include <memory>

#include "include/cef_client.h"
#include "include/cef_life_span_handler.h"
#include "include/cef_display_handler.h"
#include "include/cef_load_handler.h"
#include "include/wrapper/cef_message_router.h"

namespace xyl {

class XylClient : public CefClient,
                  public CefLifeSpanHandler,
                  public CefDisplayHandler,
                  public CefLoadHandler {
 public:
  XylClient();

  // CefClient
  CefRefPtr<CefLifeSpanHandler> GetLifeSpanHandler() override {
    std::printf("[dbg] GetLifeSpanHandler called\n");
    std::fflush(stdout);
    return this;
  }
  CefRefPtr<CefDisplayHandler> GetDisplayHandler() override { return this; }
  CefRefPtr<CefLoadHandler> GetLoadHandler() override { return this; }
  bool OnProcessMessageReceived(CefRefPtr<CefBrowser> browser,
                                CefRefPtr<CefFrame> frame,
                                CefProcessId source_process,
                                CefRefPtr<CefProcessMessage> message) override;

  // CefLifeSpanHandler
  void OnAfterCreated(CefRefPtr<CefBrowser> browser) override;
  bool DoClose(CefRefPtr<CefBrowser> browser) override;
  void OnBeforeClose(CefRefPtr<CefBrowser> browser) override;

  // CefDisplayHandler
  bool OnConsoleMessage(CefRefPtr<CefBrowser> browser,
                        cef_log_severity_t level,
                        const CefString& message,
                        const CefString& source,
                        int line) override;

  // CefLoadHandler
  void OnLoadEnd(CefRefPtr<CefBrowser> browser,
                 CefRefPtr<CefFrame> frame,
                 int http_status_code) override;
  void OnLoadError(CefRefPtr<CefBrowser> browser,
                   CefRefPtr<CefFrame> frame,
                   ErrorCode error_code,
                   const CefString& error_text,
                   const CefString& failed_url) override;

  CefRefPtr<CefBrowser> GetBrowser() const { return browser_; }
  CefRefPtr<CefMessageRouterBrowserSide> GetRouter() const { return router_; }

 private:
  ~XylClient() override;

  CefRefPtr<CefBrowser> browser_;
  CefRefPtr<CefMessageRouterBrowserSide> router_;
  std::unique_ptr<CefMessageRouterBrowserSide::Handler> rpc_handler_;

  IMPLEMENT_REFCOUNTING(XylClient);
  DISALLOW_COPY_AND_ASSIGN(XylClient);
};

}  // namespace xyl
