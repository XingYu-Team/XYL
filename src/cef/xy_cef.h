// XYL · XingYu.CEF.API.dll —— 对外边界（纯 C，不跨 DLL 传 CEF C++ 类型）
//
// 生命周期约定（务必按此顺序，CEF 有自己的硬约束）：
//   void* app = xycef_create_app();
//   // 子进程分流必须在 Initialize 之前，且由 exe 自己完成
//   int code = CefExecuteProcess(main_args, (CefApp*)app, nullptr);
//   if (code >= 0) return code;              // 子进程在此退出
//   xycef_initialize(hInstance, chromiumDataDir, "zh-CN");
//   xycef_create_main_browser(hwnd, "xyl-app://ui/index.html");
//   CefRunMessageLoop();                     // 仍由 exe 驱动
//   xycef_shutdown();
#pragma once

#include "../shared/xyl_export.h"

extern "C" {

// 创建 CefApp 对象（内部已 AddRef），返回裸指针供 CefExecuteProcess 使用
XYCEF_API void* xycef_create_app();
// 释放 create_app 持有的那份引用（Initialize 之后可释放）
XYCEF_API void xycef_release_app(void* app);

// 子进程分流（内部调 CefExecuteProcess）。
// 返回值 >= 0 表示当前进程是 CEF 子进程，调用方应立即以该值退出。
XYCEF_API int xycef_execute_process(void* hinstance);

// 运行 CEF 消息循环（内部 CefRunMessageLoop），直到 xycef_quit_message_loop
// 被调用。注意 CefRunMessageLoop **只认 CefQuitMessageLoop，不理会
// PostQuitMessage / WM_QUIT**，所以关闭流程必须显式调下面这个函数，
// 否则窗口销毁了消息循环仍在空转，进程永远退不出去。
XYCEF_API void xycef_run_message_loop();
XYCEF_API void xycef_quit_message_loop();

// 初始化 CEF（内部调用 CefInitialize，使用 create_app 创建的对象）
XYCEF_API bool xycef_initialize(void* hinstance,
                                const char* chromium_data_dir,
                                const char* locale);

// 关闭 CEF（内部调用 CefShutdown）
XYCEF_API void xycef_shutdown();

// ---- 本地命令分发 ----
// 外部处理器只拿到纯 C 参数与一个 respond 回调，**完全不接触 CEF 类型**，
// 从而让业务层（XingYu.Main）不必链接 CEF。
//
// respond(ctx, 1, json)  -> 回调页面 onSuccess
// respond(ctx, 0, msg)   -> 回调页面 onFailure
// 处理器必须**同步**调用一次 respond（异步工作请在 respond 之后再启动）。
typedef void (*XyCefRespondFn)(void* ctx, int ok, const char* text);
typedef int (*XyCefLocalCommandFn)(const char* path, const char* body,
                                   void* user, XyCefRespondFn respond,
                                   void* respond_ctx);

// 注册外部处理器（启动器业务，如 /xyl/launch）。
// CEF 模块自己会先处理窗口控制类命令；未命中才转给这里。
XYCEF_API void xycef_set_local_command_handler(XyCefLocalCommandFn fn,
                                               void* user);

// ---- RPC 会话 ----
// 清空 RPC 层缓存的服务端 token（切换服务端地址后调用；登出由 RPC 层自行清理）。
// 不影响页面 localStorage，页面会话与重登提示由 UI 负责。
XYCEF_API void xycef_clear_rpc_token();

// ---- 浏览器 ----
// 在 CEF UI 线程调用；parent_hwnd 是主窗口句柄（用于 CefWindowInfo::SetAsChild）
XYCEF_API bool xycef_create_main_browser(void* parent_hwnd, const char* url);
XYCEF_API bool xycef_has_browser();
XYCEF_API void xycef_close_browser();

// 在页面中执行 JS
XYCEF_API void xycef_execute_in_page(const char* js);
// 推送一行日志到页面（内部转成 window.xylLog(...)）
XYCEF_API void xycef_push_log(const char* line);

// ---- 布局 ----
// 浏览器子窗口句柄（未创建时返回 null）
XYCEF_API void* xycef_child_window();
// 通知 CEF 尺寸已变化（MoveWindow 之后必须调用，否则画面不跟随）
XYCEF_API void xycef_notify_resize();

// ---- 设备查询 ----
XYCEF_API void* xycef_parent_window();

}  // extern "C"
