# XingYu.Logger.dll —— 分级日志（依赖 API.OS 定位配置目录）
add_library(XingYu.Logger SHARED
  xy_logger.cpp
)

target_compile_features(XingYu.Logger PRIVATE cxx_std_17)

set_target_properties(XingYu.Logger PROPERTIES
  MSVC_RUNTIME_LIBRARY "MultiThreaded"
  OUTPUT_NAME "XingYu.Logger"
  RUNTIME_OUTPUT_DIRECTORY "${XYL_BIN_DIR}"
)

target_compile_definitions(XingYu.Logger PRIVATE
  UNICODE _UNICODE
  NOMINMAX
  WIN32_LEAN_AND_MEAN
  _WIN32_WINNT=0x0601
  WINVER=0x0601
)

target_compile_options(XingYu.Logger PRIVATE
  /utf-8
  /W4
  /wd4100 /wd4127 /wd4244 /wd4324 /wd4512 /wd4701 /wd4702 /wd4996
)

target_link_libraries(XingYu.Logger PRIVATE API.OS)
