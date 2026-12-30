// XYL · XingYu.Main.dll —— 业务编排入口
//
// 职责：主窗口（无边框）、CEF 启动编排、/xyl/launch 业务、MC 依赖准备与拉起。
// XYL.exe 只剩 wWinMain → xylmain_run，不含任何业务逻辑。
#pragma once

#include "../shared/xyl_export.h"

extern "C" {

// hinstance 是 HINSTANCE（以避免跨 DLL 暴露 Windows 类型）
// 返回进程退出码。
XYMAIN_API int xylmain_run(void* hinstance);

}  // extern "C"
