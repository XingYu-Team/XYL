// XYL 客户端 · 页面与 native 之间的 RPC 通道。
//
// 页面侧调用（由 cef_message_router 注入）：
//   window.xylRpc({ request: JSON字符串, onSuccess: fn, onFailure: fn })
// request 形如：
//   {"path":"/api/v1/auth/login","method":"POST","body":{"username":"a","password":"b"}}
// native 侧把 path 拼到服务端 base url 上发起 HTTP，把服务端原始响应正文
// 通过 onSuccess 回给页面；页面自行解析 { ok, data, error } 信封。
#pragma once

#include <memory>

#include "include/wrapper/cef_message_router.h"

namespace xyl {

// 创建 RPC 处理器。注意 Handler 不是引用计数对象，由调用方以 unique_ptr 持有；
// 加入 router 后不可提前释放（router 内部只保存裸指针）。
std::unique_ptr<CefMessageRouterBrowserSide::Handler> CreateRpcHandler();

// 构造 message router 配置（js 函数名固定为 xylRpc / xylRpcCancel）。
CefMessageRouterConfig MakeRouterConfig();

}  // namespace xyl
