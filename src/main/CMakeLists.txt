# XingYu.Main.dll —— 业务编排（主窗口 / CEF 启动 / 启动器 / MC 依赖与启动）
add_library(XingYu.Main SHARED
  xy_main.cpp
  xyl_command.cpp
  xyl_launch.cpp
  xyl_mc.cpp
  xyl_servers.cpp
  xyl_plugin_host.cpp
  xyl_plugin_command.cpp
)

target_compile_features(XingYu.Main PRIVATE cxx_std_17)

set_target_properties(XingYu.Main PROPERTIES
  MSVC_RUNTIME_LIBRARY "MultiThreaded"
  OUTPUT_NAME "XingYu.Main"
  RUNTIME_OUTPUT_DIRECTORY "${XYL_BIN_DIR}"
)

target_compile_definitions(XingYu.Main PRIVATE
  UNICODE _UNICODE
  NOMINMAX
  WIN32_LEAN_AND_MEAN
  _WIN32_WINNT=0x0601
  WINVER=0x0601
)

target_compile_options(XingYu.Main PRIVATE
  /utf-8
  /W4
  /wd4100 /wd4127 /wd4244 /wd4324 /wd4512 /wd4701 /wd4702 /wd4996
)

# xyl_common.h / xyl_hash.h / xyl_net.h / xyl_http.h 仍放在 src/client
target_include_directories(XingYu.Main PRIVATE
  ${CMAKE_CURRENT_SOURCE_DIR}/../client
  # PluginKit 公共头（pk_embed.h 等）；与 XingYu.Plugin.System 使用同一套 SDK。
  ${CMAKE_CURRENT_SOURCE_DIR}/../../sdk/plugin/include
)

target_link_libraries(XingYu.Main PRIVATE
  API.OS
  XingYu.Logger
  XingYu.Core
  XingYu.CEF.API
  # PluginKit 嵌入运行时（实现 sdk/plugin/include/pk_embed.h 的 PkEmbed* C ABI）
  XingYu.Plugin.System
  ws2_32.lib
  winhttp.lib
  wininet.lib
)
