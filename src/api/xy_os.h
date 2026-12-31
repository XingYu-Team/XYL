// XYL · API.OS.dll —— 纯 C 导出边界（薄包装）
//
// 权威声明已迁至 sdk/plugin/include/xyl_os_c_api.h（插件可直接包含，自带头文件级
// dllimport 回退）。本头只做两件事：
//   1. 先包含 xyl_export.h，让 API.OS 自身构建得到 XYOS_API=__declspec(dllexport)，
//      其它原生模块得到 dllimport/空（保持原有 /MT 静态 CRT 跨 DLL 约束语义）；
//   2. 再包含权威公共头，避免两份声明漂移。
#pragma once

#include "../shared/xyl_export.h"
#include "../../sdk/plugin/include/xyl_os_c_api.h"
