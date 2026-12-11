# XYL Server —— 纯 Win32，零第三方依赖。
# 源文件清单由 server 负责人在此处维护（新增/删除 .cpp 请同步本文件）。

set(XYL_SERVER_SOURCES
  main.cpp
  app.cpp
  auth.cpp
  common.cpp
  hash.cpp
  http.cpp
  json.cpp
  meta.cpp
  upstream.cpp
  yggdrasil.cpp
)

add_executable(xyl_server ${XYL_SERVER_SOURCES})

target_compile_features(xyl_server PRIVATE cxx_std_17)

# 必须与 CEF wrapper 保持一致的静态运行库，避免将来进程间混用 CRT。
set_target_properties(xyl_server PROPERTIES MSVC_RUNTIME_LIBRARY "MultiThreaded")

target_compile_definitions(xyl_server PRIVATE
  UNICODE _UNICODE
  NOMINMAX
  WIN32_LEAN_AND_MEAN
  _WIN32_WINNT=0x0601
  WINVER=0x0601
)

# /utf-8：源文件含中文注释，按 UTF-8 解析（MSVC 默认按本地代码页会错解）。
# /EHsc：需要标准 C++ 异常展开语义（try/catch 与 std::thread 组合），否则报 C4530。
if(MSVC)
  target_compile_options(xyl_server PRIVATE /utf-8 /EHsc /W3)
endif()

target_link_libraries(xyl_server PRIVATE ws2_32.lib winhttp.lib)
