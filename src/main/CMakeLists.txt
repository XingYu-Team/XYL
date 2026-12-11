# XY.Main.dll —— 业务编排（主窗口 / CEF 启动 / 启动器 / MC 依赖与启动）
add_library(XY.Main SHARED
  xy_main.cpp
  xyl_command.cpp
  xyl_launch.cpp
  xyl_mc.cpp
)

target_compile_features(XY.Main PRIVATE cxx_std_17)

set_target_properties(XY.Main PROPERTIES
  MSVC_RUNTIME_LIBRARY "MultiThreaded"
  OUTPUT_NAME "XY.Main"
)

target_compile_definitions(XY.Main PRIVATE
  UNICODE _UNICODE
  NOMINMAX
  WIN32_LEAN_AND_MEAN
  _WIN32_WINNT=0x0601
  WINVER=0x0601
)

target_compile_options(XY.Main PRIVATE
  /utf-8
  /W4
  /wd4100 /wd4127 /wd4244 /wd4324 /wd4512 /wd4701 /wd4702 /wd4996
)

# xyl_common.h / xyl_hash.h / xyl_net.h / xyl_http.h / xyl_log.h 仍放在 src/client
target_include_directories(XY.Main PRIVATE
  ${CMAKE_CURRENT_SOURCE_DIR}/../client
)

target_link_libraries(XY.Main PRIVATE
  API.OS
  XY.Logger
  XY.Core
  XY.CEF.API
  ws2_32.lib
  winhttp.lib
  wininet.lib
)
