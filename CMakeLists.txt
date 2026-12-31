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

# ---- 目标产物布局（整备-A） ----
#   build/out/XYL.exe                 薄壳（根目录唯一构建产物；.minecraft 仍在 exe 同级）
#   build/out/XYLData/bin/            5 个客户端 DLL + XingYu.Plugin.System.dll + pkhost.exe
#                                     + *.manifest + CEF 运行时 + locales/
#   build/out/XYLData/WebUI/          ui/ 同步
#   build/out/XYLData/Tools/          authlib-injector.jar
#   build/out/XYLData/Plugins/        预留空目录（PluginKit 运行时在 bin；样例插件在 build/plugin-samples）
set(XYL_OUT_DIR "${CMAKE_BINARY_DIR}/out")
set(XYL_DATA_DIR "${XYL_OUT_DIR}/XYLData")
set(XYL_BIN_DIR "${XYL_DATA_DIR}/bin")
set(XYL_WEBUI_DIR "${XYL_DATA_DIR}/WebUI")
set(XYL_TOOLS_DIR "${XYL_DATA_DIR}/Tools")
set(XYL_PLUGINS_DIR "${XYL_DATA_DIR}/Plugins")

# 可执行文件（XYL.exe）留在 out 根；各 DLL 在自己的 CMakeLists 里把
# RUNTIME_OUTPUT_DIRECTORY 覆写为 XYL_BIN_DIR。
set(CMAKE_RUNTIME_OUTPUT_DIRECTORY "${XYL_OUT_DIR}")
file(MAKE_DIRECTORY "${XYL_BIN_DIR}" "${XYL_WEBUI_DIR}" "${XYL_TOOLS_DIR}" "${XYL_PLUGINS_DIR}")

# CEF 的 wrapper 与 libcef 全量使用静态 CRT（/MT），本项目必须保持一致，
# 否则跨静态库边界传递 STL 对象会出现运行期崩溃。
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded" CACHE STRING "MSVC runtime" FORCE)

# 允许单独构建某一端，便于并行开发时互不阻塞。
# 旧 C++ 服务端（src/server，0.1.0）已 deprecated：v2 服务端在 XingYu-Launcher-Server/
# （.NET 10，产物 XingYu-Launcher-Server/build/out/xyl_server.exe 0.2.0）。
# 默认不再构建旧服务端；仅在显式 -DXYL_BUILD_SERVER=ON 时才构建（会打印 deprecation 警告）。
option(XYL_BUILD_SERVER "Build the deprecated legacy C++ server (0.1.0); the v2 server is XingYu-Launcher-Server" OFF)
option(XYL_BUILD_CLIENT "Build the XYL client (requires CEF)" ON)
# 插件运行时嵌入冒烟测试（tests/plugin/embed_smoke.c；产物只进 build/plugin-tests，
# 不进 out / rc.zip）。默认开启，可按需 -DXYL_BUILD_PLUGIN_TESTS=OFF 关闭。
option(XYL_BUILD_PLUGIN_TESTS "Build the plugin runtime embed smoke test" ON)

if(XYL_BUILD_SERVER)
  message(WARNING "XYL_BUILD_SERVER=ON: building the deprecated legacy C++ server (0.1.0). The supported server is XingYu-Launcher-Server/build/out/xyl_server.exe (v0.2.0).")
  add_subdirectory(src/server)
endif()
if(XYL_BUILD_CLIENT)
  # 每次构建都确保布局目录存在（out 被清理后也能自动重建）。
  add_custom_target(xyl_layout_dirs ALL
    COMMAND ${CMAKE_COMMAND} -E make_directory
            "${XYL_BIN_DIR}" "${XYL_WEBUI_DIR}" "${XYL_TOOLS_DIR}" "${XYL_PLUGINS_DIR}"
    COMMENT "创建 XYLData 布局目录（bin/WebUI/Tools/Plugins）"
    VERBATIM)

  # 构建期清理 out 根目录的旧布局产物（白名单；每次构建执行）。
  # 目的：防止旧的根目录 libcef.dll / XY.*.dll 抢先被 LoadLibrary 加载。
  # 只删这里列出的精确路径；绝不碰 .minecraft、XYLData/（含 Config、ChromiumData）、
  # cache、server.log、users.json 等运行态数据。
  add_custom_target(xyl_old_layout_cleanup ALL
    COMMAND ${CMAKE_COMMAND} -E rm -f
            "${XYL_OUT_DIR}/XY.Main.dll" "${XYL_OUT_DIR}/XY.Main.dll.manifest"
            "${XYL_OUT_DIR}/XY.CEF.API.dll" "${XYL_OUT_DIR}/XY.CEF.API.dll.manifest"
            "${XYL_OUT_DIR}/XY.Logger.dll" "${XYL_OUT_DIR}/XY.Logger.dll.manifest"
            "${XYL_OUT_DIR}/XY.Core.dll" "${XYL_OUT_DIR}/XY.Core.dll.manifest"
            "${XYL_OUT_DIR}/API.OS.dll" "${XYL_OUT_DIR}/API.OS.dll.manifest"
            "${XYL_OUT_DIR}/libcef.dll" "${XYL_OUT_DIR}/chrome_elf.dll"
            "${XYL_OUT_DIR}/chrome_100_percent.pak" "${XYL_OUT_DIR}/chrome_200_percent.pak"
            "${XYL_OUT_DIR}/resources.pak" "${XYL_OUT_DIR}/icudtl.dat"
            "${XYL_OUT_DIR}/d3dcompiler_47.dll" "${XYL_OUT_DIR}/libEGL.dll"
            "${XYL_OUT_DIR}/libGLESv2.dll" "${XYL_OUT_DIR}/snapshot_blob.bin"
            "${XYL_OUT_DIR}/v8_context_snapshot.bin" "${XYL_OUT_DIR}/vk_swiftshader.dll"
            "${XYL_OUT_DIR}/vk_swiftshader_icd.json" "${XYL_OUT_DIR}/vulkan-1.dll"
            "${XYL_OUT_DIR}/authlib-injector.jar"
    COMMAND ${CMAKE_COMMAND} -E rm -rf
            "${XYL_OUT_DIR}/locales" "${XYL_OUT_DIR}/ui"
    COMMENT "清理 out 根目录旧布局产物（白名单）"
    VERBATIM)

  # ---- zlib 1.3.1（静态库 /MT）：内嵌 bin 解包（inflate + CRC）与构建辅助 ----
  set(XYL_ZLIB_DIR "${CMAKE_CURRENT_SOURCE_DIR}/third_party/zlib")
  add_library(xyl_zlib STATIC
    "${XYL_ZLIB_DIR}/adler32.c"
    "${XYL_ZLIB_DIR}/compress.c"
    "${XYL_ZLIB_DIR}/crc32.c"
    "${XYL_ZLIB_DIR}/deflate.c"
    "${XYL_ZLIB_DIR}/infback.c"
    "${XYL_ZLIB_DIR}/inffast.c"
    "${XYL_ZLIB_DIR}/inflate.c"
    "${XYL_ZLIB_DIR}/inftrees.c"
    "${XYL_ZLIB_DIR}/trees.c"
    "${XYL_ZLIB_DIR}/zutil.c"
  )
  target_include_directories(xyl_zlib PUBLIC "${XYL_ZLIB_DIR}")
  target_compile_definitions(xyl_zlib PRIVATE _CRT_SECURE_NO_WARNINGS)
  set_target_properties(xyl_zlib PROPERTIES C_STANDARD 99)
  # 纯静态库（不新增运行时 DLL）；/MT 由全局 CMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded 统一。

  # ---- 构建辅助：把 rc.zip 作为 RCDATA 101 注入 XYL.exe（UpdateResourceW，避开 link 大资源）----
  # 输出到 build/xyl_tools，不进 out 根（out 根只允许 XYL.exe）。
  add_executable(xyl_resource_inject "${CMAKE_CURRENT_SOURCE_DIR}/tools/xyl_resource_inject.cpp")
  target_compile_features(xyl_resource_inject PRIVATE cxx_std_17)
  target_compile_definitions(xyl_resource_inject PRIVATE UNICODE _UNICODE NOMINMAX WIN32_LEAN_AND_MEAN)
  target_compile_options(xyl_resource_inject PRIVATE /utf-8 /W3)
  set_target_properties(xyl_resource_inject PROPERTIES
    MSVC_RUNTIME_LIBRARY "MultiThreaded"
    RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/xyl_tools")

  # 拆分后的模块：按依赖顺序
  add_subdirectory(src/api)
  add_subdirectory(src/logger)
  add_subdirectory(src/core)
  add_subdirectory(src/cef)
  # PluginKit 运行时（x64 /MT，不含 CEF）：pkhost.exe -> XYLData/bin，XingYu.Plugin.System.dll
  # -> XYLData/bin，样例插件 plugin_hello -> build/plugin-samples/plugins/hello/。
  # 必须在 src/main 之前：XingYu.Main 链接 XingYu.Plugin.System。
  add_subdirectory(src/plugin)
  add_subdirectory(src/main)
  add_subdirectory(src/client)

  # ---- 公开插件 SDK staging（build/plugin-sdk）：头文件 + LICENSE/README + 导入库 ----
  # 供外部插件作者编译/链接 hello 样例：include/（含 xyl_*_c_api.h）、LICENSE、README.md、
  # lib/API.OS.lib、lib/XingYu.Core.lib。仅构建产物（build/plugin-sdk），不进 out / rc.zip。
  set(XYL_PLUGIN_SDK_DIR "${CMAKE_BINARY_DIR}/plugin-sdk")
  set(_xyl_sdk_doc_cmds "")
  foreach(_doc LICENSE README.md)
    if(EXISTS "${CMAKE_CURRENT_SOURCE_DIR}/sdk/plugin/${_doc}")
      list(APPEND _xyl_sdk_doc_cmds
        COMMAND ${CMAKE_COMMAND} -E copy_if_different
                "${CMAKE_CURRENT_SOURCE_DIR}/sdk/plugin/${_doc}"
                "${XYL_PLUGIN_SDK_DIR}/${_doc}")
    endif()
  endforeach()
  add_custom_target(xyl_plugin_sdk_stage ALL
    COMMAND ${CMAKE_COMMAND} -E make_directory
            "${XYL_PLUGIN_SDK_DIR}/include" "${XYL_PLUGIN_SDK_DIR}/lib"
    COMMAND ${CMAKE_COMMAND} -E copy_directory
            "${CMAKE_CURRENT_SOURCE_DIR}/sdk/plugin/include"
            "${XYL_PLUGIN_SDK_DIR}/include"
    ${_xyl_sdk_doc_cmds}
    COMMAND ${CMAKE_COMMAND} -E copy_if_different
            "$<TARGET_LINKER_FILE:API.OS>"
            "${XYL_PLUGIN_SDK_DIR}/lib/API.OS.lib"
    COMMAND ${CMAKE_COMMAND} -E copy_if_different
            "$<TARGET_LINKER_FILE:XingYu.Core>"
            "${XYL_PLUGIN_SDK_DIR}/lib/XingYu.Core.lib"
    COMMENT "公开插件 SDK staging：build/plugin-sdk（include + LICENSE/README + import libs）"
    VERBATIM)
  add_dependencies(xyl_plugin_sdk_stage API.OS XingYu.Core)

  # 插件运行时嵌入冒烟测试：只链 XingYu.Plugin.System（PkEmbed* C ABI）+ 系统库，
  # 不链 CEF/pkmgr、不启动 XYL.exe；测试产物只在 build/plugin-tests，不进 out / rc.zip。
  if(XYL_BUILD_PLUGIN_TESTS)
    add_executable(plugin_embed_smoke "${CMAKE_CURRENT_SOURCE_DIR}/tests/plugin/embed_smoke.c")
    set_target_properties(plugin_embed_smoke PROPERTIES
      C_STANDARD 99
      C_STANDARD_REQUIRED ON
      MSVC_RUNTIME_LIBRARY "MultiThreaded"
      RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/plugin-tests")
    target_compile_definitions(plugin_embed_smoke PRIVATE
      _CRT_SECURE_NO_WARNINGS UNICODE _UNICODE NOMINMAX WIN32_LEAN_AND_MEAN)
    target_compile_options(plugin_embed_smoke PRIVATE /W3 /utf-8)
    target_include_directories(plugin_embed_smoke PRIVATE
      "${CMAKE_CURRENT_SOURCE_DIR}/sdk/plugin/include")
    target_link_libraries(plugin_embed_smoke PRIVATE
      XingYu.Plugin.System advapi32 psapi user32 shell32)
    add_dependencies(plugin_embed_smoke plugin_hello pkhost XingYu.Plugin.System)
    # staging 必须每次构建刷新：不能挂 POST_BUILD —— 只重建 pkhost/hello 而 smoke 未重链时
    # POST_BUILD 不执行，plugin-tests 会跑旧副本。ALL custom target 每次构建都执行
    # copy_if_different / copy_directory，并依赖所有产物目标，保证 build/plugin-tests 下的
    # XingYu.Plugin.System.dll、pkhost.exe、plugins/ 始终反映当次构建的产物。
    # 只写 build/plugin-tests；不触碰 out / rc.zip，不把测试产物带进发布包。
    add_custom_target(xyl_plugin_test_stage ALL
      COMMAND ${CMAKE_COMMAND} -E make_directory "${CMAKE_BINARY_DIR}/plugin-tests"
      COMMAND ${CMAKE_COMMAND} -E copy_if_different
              "${XYL_BIN_DIR}/XingYu.Plugin.System.dll"
              "${CMAKE_BINARY_DIR}/plugin-tests/XingYu.Plugin.System.dll"
      COMMAND ${CMAKE_COMMAND} -E copy_if_different
              "${XYL_BIN_DIR}/pkhost.exe"
              "${CMAKE_BINARY_DIR}/plugin-tests/pkhost.exe"
      # hello 样例现在直接链接 API.OS / XingYu.Core，测试目录需同时带上这两个 DLL。
      COMMAND ${CMAKE_COMMAND} -E copy_if_different
              "${XYL_BIN_DIR}/API.OS.dll"
              "${CMAKE_BINARY_DIR}/plugin-tests/API.OS.dll"
      COMMAND ${CMAKE_COMMAND} -E copy_if_different
              "${XYL_BIN_DIR}/XingYu.Core.dll"
              "${CMAKE_BINARY_DIR}/plugin-tests/XingYu.Core.dll"
      COMMAND ${CMAKE_COMMAND} -E copy_directory
              "${CMAKE_BINARY_DIR}/plugin-samples/plugins"
              "${CMAKE_BINARY_DIR}/plugin-tests/plugins"
      COMMENT "刷新插件验收 staging：build/plugin-tests（DLL/pkhost/样例插件，每次构建）"
      VERBATIM)
    add_dependencies(xyl_plugin_test_stage plugin_embed_smoke pkhost plugin_hello XingYu.Plugin.System API.OS XingYu.Core)
  endif()
endif()

PRINT_CEF_CONFIG()
