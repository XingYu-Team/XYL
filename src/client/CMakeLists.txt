# XYL.exe —— 极薄入口壳（运行时加载 XingYu.Main.dll）
#
# 新布局：XYL.exe 在 out 根；业务/CEF 运行库在 out\XYLData\bin。
# XYL.exe 不静态链接任何 XingYu/XY DLL 或 libcef.dll：wWinMain 里
# SetDllDirectoryW(<exe>\XYLData\bin) → LoadLibraryExW(XingYu.Main.dll) → xylmain_run。
# 业务逻辑、窗口、CEF 调用都在 XingYu.Main / XingYu.CEF.API 里，这里只有 wWinMain。

add_executable(xyl_client WIN32 main.cpp)

# 产物名按目标布局命名为 XYL.exe（留在 out 根目录）
set_target_properties(xyl_client PROPERTIES
  OUTPUT_NAME "XYL"
  RUNTIME_OUTPUT_DIRECTORY "${XYL_OUT_DIR}"
)

target_compile_features(xyl_client PRIVATE cxx_std_17)

set_target_properties(xyl_client PROPERTIES MSVC_RUNTIME_LIBRARY "MultiThreaded")

target_compile_definitions(xyl_client PRIVATE
  UNICODE _UNICODE
  NOMINMAX
  WIN32_LEAN_AND_MEAN
  _WIN32_WINNT=0x0601
  WINVER=0x0601
)

target_compile_options(xyl_client PRIVATE
  /utf-8
  /W4
  /wd4100 /wd4127 /wd4244 /wd4324 /wd4512 /wd4701 /wd4702 /wd4996
)

target_include_directories(xyl_client PRIVATE
  ${CMAKE_CURRENT_SOURCE_DIR}/../main
)

# 注意：这里刻意没有 target_link_libraries —— XYL.exe 不得静态依赖任何 XingYu/XY DLL
# 或 libcef.dll（运行时由 wWinMain 动态加载 XYLData\bin\XingYu.Main.dll）。
# add_dependencies 只表达构建顺序（保证 5 个 DLL 与布局目录/清理目标先完成），不产生链接依赖。
add_dependencies(xyl_client
  xyl_layout_dirs xyl_old_layout_cleanup
  API.OS XingYu.Logger XingYu.Core XingYu.CEF.API XingYu.Main)

# ---- CEF 运行时与资源复制到 XYLData/bin ----
# XingYu.CEF.API.dll 依赖 bin 下的 libcef.dll / locale paks 等；locales 目录落 bin/locales。
set(CEF_TARGET_OUT_DIR "${XYL_BIN_DIR}")

COPY_FILES(xyl_client "${CEF_BINARY_FILES}" "${CEF_BINARY_DIR_RELEASE}" "${CEF_TARGET_OUT_DIR}")
COPY_FILES(xyl_client "${CEF_RESOURCE_FILES}" "${CEF_RESOURCE_DIR}" "${CEF_TARGET_OUT_DIR}")

# ui 前端资源 → XYLData/WebUI：独立 ALL 目标，每次构建都同步；只改 ui 无需重新链接 XYL.exe。
add_custom_target(xyl_ui_sync ALL
  COMMAND ${CMAKE_COMMAND} -E copy_directory
          "${CMAKE_CURRENT_SOURCE_DIR}/../../ui"
          "${XYL_WEBUI_DIR}"
  COMMENT "同步 ui 前端资源到 XYLData/WebUI"
  VERBATIM)

# authlib-injector：运行时通过 -javaagent 改写 authlib，指向自有 Yggdrasil 服务端。
add_custom_command(TARGET xyl_client POST_BUILD
  COMMAND ${CMAKE_COMMAND} -E copy_if_different
          "${CMAKE_CURRENT_SOURCE_DIR}/../../third_party/authlib-injector.jar"
          "${XYL_TOOLS_DIR}/authlib-injector.jar"
  COMMENT "复制 authlib-injector.jar 到 XYLData/Tools")
