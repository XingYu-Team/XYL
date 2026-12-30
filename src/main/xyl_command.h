// XYL 客户端 · 启动器业务命令（/xyl/launch）
//
// 本模块属于业务层，**不接触任何 CEF 类型**：日志推送用 xycef_push_log，
// 命令响应走 XingYu.CEF.API 提供的 respond 回调。这样 XingYu.Main 无需链接 CEF。
#pragma once

#include "../cef/xy_cef.h"

// /xyl/launch 处理器，供 xycef_set_local_command_handler 注册。
extern "C" int xyl_launch_command(const char* path, const char* body, void* user,
                                  XyCefRespondFn respond, void* respond_ctx);
