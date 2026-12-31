# XYL 插件运行时（PluginKit v1 内核移植，x64，不含 CEF）
#
# 目标（契约，勿改目标名/输出位置）：
#   xyl_pkcommon            静态库：PluginKit common（wire/frame/log/ini/platform/value）
#   pkhost                  EXE     -> ${XYL_BIN_DIR}/pkhost.exe（无 CEF 依赖）
#   XingYu.Plugin.System    SHARED  -> ${XYL_BIN_DIR}/XingYu.Plugin.System.dll
#                          （PK_EMBED_BUILD=1，实现 sdk/plugin/include/pk_embed.h 的 PkEmbed* C ABI；
#                            import lib 输出到 ${CMAKE_BINARY_DIR}/plugin/lib，不进 XYLData/bin）
#   plugin_hello            SHARED  -> ${CMAKE_BINARY_DIR}/plugin-samples/plugins/hello/hello.dll
#                          （hello 样例 + 同目录 plugin.ini）
#
# 公共头在 sdk/plugin/include；源码在 src/plugin/{common,host,manager,pkembed}。
# 仅 C++11 / x64 / /MT；不引用 CEF 头或库；不包含 pkcef / cef_subprocess / cef_browser / pkmgr。

if(NOT CMAKE_SIZEOF_VOID_P EQUAL 8)
  message(FATAL_ERROR "XYL Plugin System 仅支持 x64（当前指针宽度 ${CMAKE_SIZEOF_VOID_P} 字节）")
endif()

if(NOT XYL_BIN_DIR)
  message(FATAL_ERROR "XYL_BIN_DIR 未定义：应由根 CMakeLists 传入 build/out/XYLData/bin")
endif()

set(PK_INCLUDE_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../../sdk/plugin/include")
set(PK_SAMPLE_HELLO_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../../sdk/plugin/samples/hello")
set(PK_SRC_DIR "${CMAKE_CURRENT_SOURCE_DIR}")

# PluginKit v1 的公共编译约定（沿用原工程；/GS- 去掉，/MT 与 /std 由 target 属性统一）。
set(PK_COMMON_DEFS
  UNICODE _UNICODE
  WIN32_LEAN_AND_MEAN
  NOMINMAX
  _CRT_SECURE_NO_WARNINGS
  WINVER=0x0601
  _WIN32_WINNT=0x0601
  NTDDI_VERSION=0x06010000
  PK_SESSION_DEFAULT=\"xyl\"
  PK_BUILD=1
)
set(PK_COMMON_OPTS /W3 /EHsc /MP /utf-8 /Zc:inline /bigobj /wd4100 /wd4244 /wd4267)

function(pk_apply_common tgt)
  set_target_properties(${tgt} PROPERTIES
    CXX_STANDARD 11
    CXX_STANDARD_REQUIRED ON
    CXX_EXTENSIONS OFF
    MSVC_RUNTIME_LIBRARY "MultiThreaded"
  )
  target_compile_definitions(${tgt} PRIVATE ${PK_COMMON_DEFS})
  target_compile_options(${tgt} PRIVATE ${PK_COMMON_OPTS})
endfunction()

# ---- common（冻结的 8 个 TU，与原工程一致） ----
set(PK_COMMON_SOURCES
  ${PK_SRC_DIR}/common/pk_platform.cpp
  ${PK_SRC_DIR}/common/pk_value.cpp
  ${PK_SRC_DIR}/common/pk_wire.cpp
  ${PK_SRC_DIR}/common/pk_log.cpp
  ${PK_SRC_DIR}/common/pk_ini.cpp
  ${PK_SRC_DIR}/common/pk_frame_pipe.cpp
  ${PK_SRC_DIR}/common/pk_frame_stream.cpp
  ${PK_SRC_DIR}/common/pk_frame_trace.cpp
)
add_library(xyl_pkcommon STATIC ${PK_COMMON_SOURCES})
pk_apply_common(xyl_pkcommon)
target_include_directories(xyl_pkcommon PUBLIC "${PK_INCLUDE_DIR}" PRIVATE "${PK_SRC_DIR}/common")
target_link_libraries(xyl_pkcommon PUBLIC ws2_32 shell32 advapi32)

# ---- pkhost.exe（无 CEF；与原 src/host 源清单一致） ----
add_executable(pkhost
  ${PK_SRC_DIR}/host/main.cpp
  ${PK_SRC_DIR}/host/host_cmdline.cpp
  ${PK_SRC_DIR}/host/host_lifecycle.cpp
  ${PK_SRC_DIR}/host/host_service.cpp
  ${PK_SRC_DIR}/host/host_config.cpp
  ${PK_SRC_DIR}/host/host_rpc.cpp
  ${PK_SRC_DIR}/host/plugin_loader.cpp
  ${PK_SRC_DIR}/host/task_queue.cpp
  ${PK_SRC_DIR}/host/sandbox/pk_hook.cpp
  ${PK_SRC_DIR}/host/sandbox/pk_policy.cpp
  ${PK_SRC_DIR}/host/sandbox/pk_sandbox.cpp
  ${PK_SRC_DIR}/host/sandbox/pk_sandbox_config.cpp
)
pk_apply_common(pkhost)
target_compile_definitions(pkhost PRIVATE PK_HOST=1)
target_include_directories(pkhost PRIVATE "${PK_SRC_DIR}/host" "${PK_INCLUDE_DIR}")
target_link_libraries(pkhost PRIVATE xyl_pkcommon psapi)
set_target_properties(pkhost PROPERTIES
  OUTPUT_NAME "pkhost"
  RUNTIME_OUTPUT_DIRECTORY "${XYL_BIN_DIR}"
)

# ---- XingYu.Plugin.System.dll（pkembed + manager，PK_EMBED_BUILD=1） ----
# Manager 的源码与 pkembed 同编（不复用 pkmgr；pkmgr 不移植）。与原 pkembed 的源清单一致。
file(MAKE_DIRECTORY "${CMAKE_BINARY_DIR}/plugin/lib")
add_library(XingYu.Plugin.System SHARED
  ${PK_SRC_DIR}/pkembed/pkembed.cpp
  ${PK_SRC_DIR}/pkembed/pkembed_text.cpp
  ${PK_SRC_DIR}/manager/manager.cpp
  ${PK_SRC_DIR}/manager/manager_route.cpp
  ${PK_SRC_DIR}/manager/manager_spawn.cpp
  ${PK_SRC_DIR}/manager/plugin_instance.cpp
  ${PK_SRC_DIR}/manager/plugin_instance_io.cpp
  ${PK_SRC_DIR}/manager/plugin_manifest.cpp
  ${PK_SRC_DIR}/manager/sandbox_proc.cpp
  ${PK_SRC_DIR}/manager/control_server.cpp
)
pk_apply_common(XingYu.Plugin.System)
target_compile_definitions(XingYu.Plugin.System PRIVATE PK_EMBED_BUILD=1)
target_include_directories(XingYu.Plugin.System PRIVATE
  "${PK_SRC_DIR}/manager"
  "${PK_SRC_DIR}/pkembed"
  "${PK_INCLUDE_DIR}"
)
target_link_libraries(XingYu.Plugin.System PRIVATE xyl_pkcommon ws2_32 shell32 advapi32 psapi)
set_target_properties(XingYu.Plugin.System PROPERTIES
  OUTPUT_NAME "XingYu.Plugin.System"
  PREFIX ""
  RUNTIME_OUTPUT_DIRECTORY "${XYL_BIN_DIR}"
  LIBRARY_OUTPUT_DIRECTORY "${XYL_BIN_DIR}"
  ARCHIVE_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/plugin/lib"
)

# ---- plugin_hello（样例插件；输出 build/plugin-samples/plugins/hello/hello.dll + plugin.ini） ----
add_library(plugin_hello SHARED "${PK_SAMPLE_HELLO_DIR}/hello.cpp")
pk_apply_common(plugin_hello)
target_compile_definitions(plugin_hello PRIVATE PK_PLUGIN_BUILD=1)
target_include_directories(plugin_hello PRIVATE "${PK_INCLUDE_DIR}")
target_link_libraries(plugin_hello PRIVATE xyl_pkcommon API.OS XingYu.Core)
set_target_properties(plugin_hello PROPERTIES
  PREFIX ""
  OUTPUT_NAME "hello"
  RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/plugin-samples/plugins/hello"
  LIBRARY_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/plugin-samples/plugins/hello"
  ARCHIVE_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/plugin-samples/plugins/hello"
)
if(EXISTS "${PK_SAMPLE_HELLO_DIR}/plugin.ini")
  add_custom_command(TARGET plugin_hello POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E copy_if_different
      "${PK_SAMPLE_HELLO_DIR}/plugin.ini"
      "${CMAKE_BINARY_DIR}/plugin-samples/plugins/hello/plugin.ini"
    COMMENT "部署 hello 的 plugin.ini")
endif()
