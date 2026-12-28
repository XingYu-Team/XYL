# API.OS.dll —— 纯 Win32 封装（路径/文件/摘要/WinINet/WinHTTP）
# 不依赖任何其他 XY 模块。
add_library(API.OS SHARED
  xy_os_path.cpp
  xy_os_crypto.cpp
  xy_os_net.cpp
  xy_os_http.cpp
  xy_os_config.cpp
)

target_compile_features(API.OS PRIVATE cxx_std_17)

set_target_properties(API.OS PROPERTIES
  MSVC_RUNTIME_LIBRARY "MultiThreaded"
  OUTPUT_NAME "API.OS"
  RUNTIME_OUTPUT_DIRECTORY "${XYL_BIN_DIR}"
)

target_compile_definitions(API.OS PRIVATE
  UNICODE _UNICODE
  NOMINMAX
  WIN32_LEAN_AND_MEAN
  _WIN32_WINNT=0x0601
  WINVER=0x0601
)

target_compile_options(API.OS PRIVATE
  /utf-8
  /W4
  /wd4100 /wd4127 /wd4244 /wd4324 /wd4512 /wd4701 /wd4702 /wd4996
)

target_link_libraries(API.OS PRIVATE
  ws2_32.lib
  winhttp.lib
  wininet.lib
  advapi32.lib
)
