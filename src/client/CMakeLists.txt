# XYL.exe —— 极薄入口壳（运行时加载 XingYu.Main.dll + 内嵌 XYLData/bin 运行时包）
#
# 新布局：XYL.exe 在 out 根；业务/CEF 运行库在 out\XYLData\bin。
# XYL.exe 不静态链接任何 XingYu/XY DLL 或 libcef.dll：wWinMain 里
# SetDllDirectoryW(<exe>\XYLData\bin) → LoadLibraryExW(XingYu.Main.dll) → xylmain_run。
# 唯一静态库是 zlib（/MT，用于解包内嵌 rc.zip；不产生运行时 DLL）。
# XYLData/bin 的全部文件（客户端 DLL + PluginKit 运行时 + CEF 运行时 + locales 等）以 deflate ZIP
# 形式作为 RCDATA 101 内嵌（UpdateResourceW 注入，见下）；
# bin_extractor.cpp 在 bin 缺失时解包它。

add_executable(xyl_client WIN32 main.cpp bin_extractor.cpp)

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
  ${CMAKE_CURRENT_SOURCE_DIR}/../../third_party/zlib
)

# 只链接 zlib 静态库；仍不静态依赖任何 XingYu/XY DLL 或 libcef.dll
# （运行时由 wWinMain 动态加载 XYLData\bin\XingYu.Main.dll）。
target_link_libraries(xyl_client PRIVATE xyl_zlib)

# ---- CEF 运行时与资源复制到 XYLData/bin（stamp 步骤，先于 rc.zip 打包）----
# 原先挂在 xyl_client POST_BUILD 上；现在必须在打包 rc.zip 之前完成，故独立成
# 带戳记的 custom command，只在 CEF 源文件/脚本变化时重新复制。
set(CEF_TARGET_OUT_DIR "${XYL_BIN_DIR}")
set(XYL_CEF_COPY_SRC "")
set(XYL_CEF_COPY_REL "")
foreach(f ${CEF_BINARY_FILES})
  list(APPEND XYL_CEF_COPY_SRC "${CEF_BINARY_DIR_RELEASE}/${f}")
  list(APPEND XYL_CEF_COPY_REL "${f}")
endforeach()
foreach(f ${CEF_RESOURCE_FILES})
  if(IS_DIRECTORY "${CEF_RESOURCE_DIR}/${f}")
    file(GLOB_RECURSE _xyl_cef_sub RELATIVE "${CEF_RESOURCE_DIR}" "${CEF_RESOURCE_DIR}/${f}/*")
    foreach(sf ${_xyl_cef_sub})
      list(APPEND XYL_CEF_COPY_SRC "${CEF_RESOURCE_DIR}/${sf}")
      list(APPEND XYL_CEF_COPY_REL "${sf}")
    endforeach()
  else()
    list(APPEND XYL_CEF_COPY_SRC "${CEF_RESOURCE_DIR}/${f}")
    list(APPEND XYL_CEF_COPY_REL "${f}")
  endif()
endforeach()
set(XYL_STAGE_DIR "${CMAKE_BINARY_DIR}/xyl_stage")
set(XYL_RC_DIR "${CMAKE_BINARY_DIR}/xyl_rc")
file(MAKE_DIRECTORY "${XYL_STAGE_DIR}" "${XYL_RC_DIR}")
set(XYL_CEF_STAMP "${XYL_STAGE_DIR}/cef.stamp")
add_custom_command(
  OUTPUT "${XYL_CEF_STAMP}"
  COMMAND ${CMAKE_COMMAND}
          "-DXYL_BIN_DIR=${XYL_BIN_DIR}"
          "-DXYL_CEF_SRC_FILES=${XYL_CEF_COPY_SRC}"
          "-DXYL_CEF_REL_FILES=${XYL_CEF_COPY_REL}"
          -P "${CMAKE_CURRENT_SOURCE_DIR}/../../cmake/xyl_copy_cef.cmake"
  COMMAND ${CMAKE_COMMAND} -E touch "${XYL_CEF_STAMP}"
  DEPENDS ${XYL_CEF_COPY_SRC} "${CMAKE_CURRENT_SOURCE_DIR}/../../cmake/xyl_copy_cef.cmake"
  COMMENT "复制 CEF 运行时/资源到 XYLData/bin"
  VERBATIM)
add_custom_target(xyl_bin_cef DEPENDS "${XYL_CEF_STAMP}")
add_dependencies(xyl_bin_cef xyl_layout_dirs)

# add_dependencies 只表达构建顺序（不产生链接依赖）：5 个 DLL、布局/清理目标、
# CEF 运行时复制先完成，之后才链接 XYL.exe / 打包 rc.zip。
add_dependencies(xyl_client
  xyl_layout_dirs xyl_old_layout_cleanup xyl_bin_cef
  API.OS XingYu.Logger XingYu.Core XingYu.CEF.API XingYu.Main)

# ---- rc.zip + RCDATA 101 注入（XYL.exe 每次构建的收尾步骤）----
# 1) bin 指纹变化时才重打 rc.zip（全部文件、相对 bin 根、deflate method 8）；
# 2) 用 build/xyl_tools/xyl_resource_inject.exe（UpdateResourceW）把 rc.zip 注入
#    XYL.exe 为 RCDATA 101（type 10），避免 105MB 资源走 rc.exe + link.exe；
# 3) 注入后 --check 验证。
add_custom_target(xyl_rc_embed ALL
  COMMAND ${CMAKE_COMMAND}
          "-DXYL_BIN_DIR=${XYL_BIN_DIR}"
          "-DXYL_RC_DIR=${XYL_RC_DIR}"
          "-DXYL_EXE=${XYL_OUT_DIR}/XYL.exe"
          "-DXYL_INJECTOR=${CMAKE_BINARY_DIR}/xyl_tools/xyl_resource_inject.exe"
          "-DXYL_PACK_SCRIPT=${CMAKE_CURRENT_SOURCE_DIR}/../../cmake/xyl_pack_bin.cmake"
          -P "${CMAKE_CURRENT_SOURCE_DIR}/../../cmake/xyl_pack_inject.cmake"
  COMMENT "同步内嵌运行时 rc.zip 到 XYL.exe（RCDATA 101）"
  VERBATIM)
add_dependencies(xyl_rc_embed
  xyl_client xyl_bin_cef xyl_resource_inject
  # PluginKit 运行时（pkhost.exe / XingYu.Plugin.System.dll）先产出到 XYLData/bin，再打 rc.zip。
  pkhost XingYu.Plugin.System)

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
