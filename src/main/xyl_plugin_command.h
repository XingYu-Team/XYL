// XYL 客户端 · 插件管理本地命令（/xyl/plugin/list、/xyl/plugin/job、/xyl/plugin/job/result）。
// 由 xyl_launch_command 在完成基础空指针检查后委派；不匹配的路径返回 0。
// 说明：不接触 CEF 类型（响应经 XingYu.CEF.API 的 respond 回调）；耗时调用全部交给 job worker。
#pragma once

#include "../cef/xy_cef.h"

extern "C" int xyl_plugin_command(const char* path, const char* body, void* user,
                                  XyCefRespondFn respond, void* respond_ctx);
