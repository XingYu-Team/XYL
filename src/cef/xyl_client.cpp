#include "xyl_client.h"

#include <windows.h>

#include <cstdio>

#include "include/cef_app.h"
#include "include/wrapper/cef_helpers.h"
#include "xyl_rpc.h"
#include "../logger/xy_logger.h"

namespace xyl {
namespace {

const char* SeverityName(cef_log_severity_t level) {
  switch (level) {
    case LOGSEVERITY_VERBOSE:
      return "verbose";
    case LOGSEVERITY_INFO:
      return "info";
    case LOGSEVERITY_WARNING:
      return "warn";
    case LOGSEVERITY_ERROR:
      return "error";
    case LOGSEVERITY_FATAL:
      return "fatal";
    default:
      return "log";
  }
}

}  // namespace

XylClient::XylClient() {
  XY::Log::Writef("[dbg] XylClient ctor\n");
  router_ = CefMessageRouterBrowserSide::Create(MakeRouterConfig());
  rpc_handler_ = CreateRpcHandler();
  if (!router_->AddHandler(rpc_handler_.get(), false)) {
    XY::Log::Writef("[warn] RPC handler registration failed (router=%p handler=%p)\n", (void*)router_.get(), (void*)rpc_handler_.get());
  }
}

XylClient::~XylClient() {
  if (router_ && rpc_handler_) {
    router_->RemoveHandler(rpc_handler_.get());
  }
}

bool XylClient::OnProcessMessageReceived(CefRefPtr<CefBrowser> browser,
                                         CefRefPtr<CefFrame> frame,
                                         CefProcessId source_process,
                                         CefRefPtr<CefProcessMessage> message) {
  CEF_REQUIRE_UI_THREAD();
  return router_->OnProcessMessageReceived(browser, frame, source_process,
                                           message);
}

void XylClient::OnAfterCreated(CefRefPtr<CefBrowser> browser) {
  CEF_REQUIRE_UI_THREAD();
  browser_ = browser;
  XY::Log::Writef("[ui] browser created\n");
}

bool XylClient::DoClose(CefRefPtr<CefBrowser> browser) {
  (void)browser;
  // 允许默认关闭流程继续。
  return false;
}

void XylClient::OnBeforeClose(CefRefPtr<CefBrowser> browser) {
  CEF_REQUIRE_UI_THREAD();
  if (browser_ && browser_->IsSame(browser)) {
    browser_ = nullptr;
  }
  if (router_) {
    router_->OnBeforeClose(browser);
  }
  // 让 CefRunMessageLoop() 返回；随后 CefShutdown 清理。
  CefQuitMessageLoop();
}

bool XylClient::OnConsoleMessage(CefRefPtr<CefBrowser> browser,
                                 cef_log_severity_t level,
                                 const CefString& message,
                                 const CefString& source,
                                 int line) {
  (void)browser;
  XY::Log::Writef("[js/%s] %s  (%s:%d)\n", SeverityName(level),
              message.ToString().c_str(), source.ToString().c_str(), line);
  return false;
}

void XylClient::OnLoadEnd(CefRefPtr<CefBrowser> browser,
                          CefRefPtr<CefFrame> frame,
                          int http_status_code) {
  (void)browser;
  (void)http_status_code;
  if (!frame || !frame->IsMain()) {
    return;
  }
  // 端到端自动验收：XYL_UI_AUTOTEST 存在时自动填表、登录并点击启动。
  wchar_t flag[16] = {};
  if (GetEnvironmentVariableW(L"XYL_UI_AUTOTEST", flag,
                              static_cast<DWORD>(_countof(flag))) == 0) {
    return;
  }
  // OnLoadEnd 可能因导航/重定向被调用多次；只注入一次，否则会重复启动 MC。
  static bool injected = false;
  if (injected) {
    return;
  }
  injected = true;
  static const char kAutoTestJs[] =
      "(function(){"
      "  var u=document.getElementById('username');"
      "  var p=document.getElementById('password');"
      "  if(!u||!p){console.log('XYL AUTOTEST no form');return;}"
      "  u.value='Steve'; p.value='pw123';"
      "  console.log('XYL AUTOTEST click login');"
      "  document.getElementById('loginBtn').click();"
      "  setTimeout(function(){"
      // 版本列表是 .version-item 行（不再是 <select>）
      "    var items=document.querySelectorAll('.version-item');"
      "    var target=null;"
      "    for(var i=0;i<items.length;i++){"
      "      if(items[i].dataset.id==='1.20.1'){target=items[i];break;}}"
      "    if(target){target.click();console.log('XYL AUTOTEST picked 1.20.1');}"
      "    else{console.log('XYL AUTOTEST version list empty ('+items.length+')');}"
      "    setTimeout(function(){"
      "      var b=document.getElementById('btnStart');"
      "      if(b){console.log('XYL AUTOTEST click start');b.click();}"
      "      else{console.log('XYL AUTOTEST no start button');}"
      "    }, 800);"
      "  }, 5000);"
      "})();";
  frame->ExecuteJavaScript(CefString(kAutoTestJs), frame->GetURL(), 0);
}

void XylClient::OnLoadError(CefRefPtr<CefBrowser> browser,
                            CefRefPtr<CefFrame> frame,
                            ErrorCode error_code,
                            const CefString& error_text,
                            const CefString& failed_url) {
  (void)browser;
  if (!frame->IsMain()) {
    return;
  }
  XY::Log::Writef("[ui] main frame load failed code=%d url=%s err=%s\n",
              static_cast<int>(error_code), failed_url.ToString().c_str(),
              error_text.ToString().c_str());
}

}  // namespace xyl
