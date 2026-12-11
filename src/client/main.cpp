// XYL · XYL.exe —— 薄入口壳
//
// 这里刻意只做三件事：取 HINSTANCE、调用 XY.Main、返回退出码。
// 任何业务逻辑、窗口创建、CEF 调用都不应出现在 exe 中。
#include <windows.h>

#include "xy_main.h"

int APIENTRY wWinMain(HINSTANCE hInstance,
                      HINSTANCE hPrevInstance,
                      LPWSTR lpCmdLine,
                      int nCmdShow) {
  (void)hPrevInstance;
  (void)lpCmdLine;
  (void)nCmdShow;
  return xylmain_run(hInstance);
}
