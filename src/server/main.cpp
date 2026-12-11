// main.cpp —— xyl_server 进程入口
// 职责：设置控制台编码，把控制权交给 app.RunServer()；这里不含任何业务逻辑。
#include <windows.h>

#include <cstdio>
#include <exception>

#include "app.h"

int main() {
  // 让中文日志在 Windows 控制台正常显示
  ::SetConsoleOutputCP(CP_UTF8);
  ::SetConsoleCP(CP_UTF8);
  // 注意：不要调用 setvbuf(stdout, nullptr, _IOLBF, 0)，MSVC 下会让进程立即退出。
  try {
    return xyl::RunServer();
  } catch (const std::exception& ex) {
    std::fprintf(stderr, "[fatal] %s\n", ex.what());
    return 1;
  } catch (...) {
    std::fprintf(stderr, "[fatal] 未知异常\n");
    return 1;
  }
}
