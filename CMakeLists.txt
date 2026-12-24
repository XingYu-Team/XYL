cmake_minimum_required(VERSION 3.19)

project(XYL VERSION 0.1.0 LANGUAGES C CXX)

# 单配置生成器（Ninja）下的默认构建类型。CEF 109 的 Debug/libcef.lib 缺失，
# 因此本项目只支持 Release / RelWithDebInfo。
if(NOT CMAKE_BUILD_TYPE)
  set(CMAKE_BUILD_TYPE Release CACHE STRING "Build type" FORCE)
endif()

# ---- CEF 定位 ----------------------------------------------------------
set(CEF_ROOT "${CMAKE_CURRENT_SOURCE_DIR}/CEF-109-Windows64" CACHE PATH "CEF binary distribution root")

if(NOT IS_DIRECTORY "${CEF_ROOT}/cmake")
  message(FATAL_ERROR "CEF_ROOT 无效: ${CEF_ROOT}")
endif()
if(NOT EXISTS "${CEF_ROOT}/Release/libcef.lib")
  message(FATAL_ERROR "缺少 ${CEF_ROOT}/Release/libcef.lib，无法链接 CEF")
endif()

# 不使用 CEF 沙箱：省掉 cef_sandbox.lib 与 manifest 注入，简化最小链路。
set(USE_SANDBOX OFF CACHE BOOL "Enable CEF sandbox" FORCE)

set(CMAKE_MODULE_PATH ${CMAKE_MODULE_PATH} "${CEF_ROOT}/cmake")
find_package(CEF REQUIRED)

# 所有可执行文件统一输出到 build/out，CEF 运行时文件也复制到此处。
set(CMAKE_RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/out")

# CEF 的 wrapper 与 libcef 全量使用静态 CRT（/MT），本项目必须保持一致，
# 否则跨静态库边界传递 STL 对象会出现运行期崩溃。
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded" CACHE STRING "MSVC runtime" FORCE)

# 允许单独构建某一端，便于并行开发时互不阻塞。
# 旧 C++ 服务端（src/server，0.1.0）已 deprecated：v2 服务端在 XingYu-Launcher-Server/
# （.NET 10，产物 XingYu-Launcher-Server/build/out/xyl_server.exe 0.2.0）。
# 默认不再构建旧服务端；仅在显式 -DXYL_BUILD_SERVER=ON 时才构建（会打印 deprecation 警告）。
option(XYL_BUILD_SERVER "Build the deprecated legacy C++ server (0.1.0); the v2 server is XingYu-Launcher-Server" OFF)
option(XYL_BUILD_CLIENT "Build the XYL client (requires CEF)" ON)

if(XYL_BUILD_SERVER)
  message(WARNING "XYL_BUILD_SERVER=ON: building the deprecated legacy C++ server (0.1.0). The supported server is XingYu-Launcher-Server/build/out/xyl_server.exe (v0.2.0).")
  add_subdirectory(src/server)
endif()
if(XYL_BUILD_CLIENT)
  # 拆分后的模块：按依赖顺序
  add_subdirectory(src/api)
  add_subdirectory(src/logger)
  add_subdirectory(src/core)
  add_subdirectory(src/cef)
  add_subdirectory(src/main)
  add_subdirectory(src/client)
endif()

PRINT_CEF_CONFIG()
