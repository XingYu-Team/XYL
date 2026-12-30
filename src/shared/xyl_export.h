// XYL · 跨模块导出/导入宏
//
// 规则：
//   1. 每个模块在自身编译时定义 XY_MODULE_<NAME>，其余情况按"导入"处理。
//   2. 导出整个类时把 <MOD>_API 写在 class 后面，例如 class XYOS_API Foo。
//   3. /MT 静态 CRT：每个 DLL 有独立堆，禁止跨边界传递由对方释放的对象。
//      跨模块字符串一律用 XY::String（header-only，拷贝在调用方堆上分配）。
#pragma once

#if defined(XYL_SHARED_BUILD)
#  define XY_EXPORT __declspec(dllexport)
#  define XY_IMPORT __declspec(dllimport)
#else
#  define XY_EXPORT
#  define XY_IMPORT
#endif

// ---- API.OS.dll ----
#if defined(XY_MODULE_OS)
#  define XYOS_API XY_EXPORT
#else
#  define XYOS_API XY_IMPORT
#endif

// ---- XingYu.Logger.dll ----
#if defined(XY_MODULE_LOGGER)
#  define XYLOGGER_API XY_EXPORT
#else
#  define XYLOGGER_API XY_IMPORT
#endif

// ---- XingYu.Core.dll ----
#if defined(XY_MODULE_CORE)
#  define XYCORE_API XY_EXPORT
#else
#  define XYCORE_API XY_IMPORT
#endif

// ---- XingYu.CEF.API.dll ----
#if defined(XY_MODULE_CEF)
#  define XYCEF_API XY_EXPORT
#else
#  define XYCEF_API XY_IMPORT
#endif

// ---- XingYu.Main.dll ----
#if defined(XY_MODULE_MAIN)
#  define XYMAIN_API XY_EXPORT
#else
#  define XYMAIN_API XY_IMPORT
#endif
