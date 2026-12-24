# XYL.exe —— 极薄入口壳（只调用 XY.Main::xylmain_run）
#
# 业务逻辑、窗口、CEF 调用都在 XY.Main / XY.CEF.API 里，这里只有 wWinMain。

add_executable(xyl_client WIN32 main.cpp)

# 产物名按目标布局命名为 XYL.exe
set_target_properties(xyl_client PROPERTIES OUTPUT_NAME "XYL")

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

target_link_libraries(xyl_client PRIVATE XY.Main)

# ---- 把 CEF 运行时与 ui 资源复制到产物目录 ----
# XY.CEF.API.dll 依赖 libcef.dll / locale paks 等，必须与 exe 同级。
set(CEF_TARGET_OUT_DIR "${CMAKE_RUNTIME_OUTPUT_DIRECTORY}")

COPY_FILES(xyl_client "${CEF_BINARY_FILES}" "${CEF_BINARY_DIR_RELEASE}" "${CEF_TARGET_OUT_DIR}")
COPY_FILES(xyl_client "${CEF_RESOURCE_FILES}" "${CEF_RESOURCE_DIR}" "${CEF_TARGET_OUT_DIR}")

# ui 前端资源：独立 ALL 目标，每次构建都同步；不能用 POST_BUILD —— 那只在 XYL.exe
# 重新链接后才执行，只改 ui 时不会触发（R2-A3）。只改 ui 后 `cmake --build build` 即可生效。
add_custom_target(xyl_ui_sync ALL
  COMMAND ${CMAKE_COMMAND} -E copy_directory
          "${CMAKE_CURRENT_SOURCE_DIR}/../../ui"
          "${CEF_TARGET_OUT_DIR}/ui"
  COMMENT "同步 ui 前端资源到产物目录"
  VERBATIM)

# authlib-injector：运行时通过 -javaagent 改写 authlib，指向自有 Yggdrasil 服务端。
add_custom_command(TARGET xyl_client POST_BUILD
  COMMAND ${CMAKE_COMMAND} -E copy_if_different
          "${CMAKE_CURRENT_SOURCE_DIR}/../../third_party/authlib-injector.jar"
          "${CEF_TARGET_OUT_DIR}/authlib-injector.jar"
  COMMENT "复制 authlib-injector.jar 到产物目录")
