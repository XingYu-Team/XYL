# XingYu.Core.dll —— 与平台无关的核心库（JSON DOM + C 接口）
# 注意：本模块不依赖任何其他 XY 模块，也不链接 Windows 库。
add_library(XingYu.Core SHARED
  xy_json.cpp
  xy_json_c.cpp
)

target_compile_features(XingYu.Core PRIVATE cxx_std_17)

set_target_properties(XingYu.Core PROPERTIES
  MSVC_RUNTIME_LIBRARY "MultiThreaded"
  OUTPUT_NAME "XingYu.Core"
  RUNTIME_OUTPUT_DIRECTORY "${XYL_BIN_DIR}"
)

target_compile_definitions(XingYu.Core PRIVATE
  UNICODE _UNICODE
  NOMINMAX
  WIN32_LEAN_AND_MEAN
  _WIN32_WINNT=0x0601
  WINVER=0x0601
)

target_compile_options(XingYu.Core PRIVATE
  /utf-8
  /W4
  /wd4100 /wd4127 /wd4244 /wd4324 /wd4512 /wd4701 /wd4702 /wd4996
)
