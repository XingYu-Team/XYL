# XingYu.CEF.API.dll —— CEF 封装（唯一链接 libcef_dll_wrapper 的模块）
add_library(XingYu.CEF.API SHARED
  xy_cef.cpp
  xyl_app.cpp
  xyl_client.cpp
  xyl_scheme.cpp
  xyl_rpc.cpp
)

target_compile_features(XingYu.CEF.API PRIVATE cxx_std_17)

set_target_properties(XingYu.CEF.API PROPERTIES
  MSVC_RUNTIME_LIBRARY "MultiThreaded"
  OUTPUT_NAME "XingYu.CEF.API"
  RUNTIME_OUTPUT_DIRECTORY "${XYL_BIN_DIR}"
)

# 沿用 CEF 官方要求的编译/链接选项（/std:c++17 /MT defines 等）
SET_LIBRARY_TARGET_PROPERTIES(XingYu.CEF.API)
target_compile_options(XingYu.CEF.API PRIVATE /utf-8)

# CEF wrapper 静态库（仅此模块链接）
add_subdirectory(${CEF_LIBCEF_DLL_WRAPPER_PATH} ${CMAKE_BINARY_DIR}/libcef_dll_wrapper)

target_include_directories(XingYu.CEF.API PRIVATE
  ${CMAKE_CURRENT_SOURCE_DIR}/../client
  # xyl_app.cpp includes xyl_host.h, which lives in src/main (B3: was a build.cmd INCLUDE workaround).
  ${CMAKE_CURRENT_SOURCE_DIR}/../main
)

target_link_libraries(XingYu.CEF.API PRIVATE
  API.OS
  XingYu.Logger
  libcef_dll_wrapper
  ${CEF_LIB_RELEASE}
  ${CEF_STANDARD_LIBS}
  winhttp.lib
  wininet.lib
)
