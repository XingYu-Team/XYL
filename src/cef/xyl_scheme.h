// XYL 客户端 · xyl-app:// 自定义 scheme 的资源处理器。
//
// URL 规则：xyl-app://<任意 host>/<相对路径>
// 一律映射到 <exe>\XYLData\WebUI 目录，例如
//   xyl-app://ui/index.html  ->  <exe>\XYLData\WebUI\index.html
// host 段仅作为逻辑标记（仍固定用 ui），不参与路径拼接，避免出现 WebUI/WebUI 这类歧义。
#pragma once

#include "include/cef_scheme.h"

namespace xyl {

// 创建用于 CefRegisterSchemeHandlerFactory 的工厂对象。
CefRefPtr<CefSchemeHandlerFactory> CreateAppSchemeFactory();

// 注册 scheme 并安装工厂。必须在 CefInitialize 之后、创建浏览器之前调用。
bool InstallAppScheme();

}  // namespace xyl
