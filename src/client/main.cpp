// XYL · XYL.exe —— 薄入口壳（运行时加载 XingYu.Main.dll）
//
// 新布局：XYL.exe 在根目录，业务/CEF 运行库在 <exe>\XYLData\bin\。
// XYL.exe 不静态链接任何 XY DLL：计算 exe 目录 → SetDllDirectoryW(<exe>\XYLData\bin)
// → LoadLibraryExW(<exe>\XYLData\bin\XingYu.Main.dll, LOAD_WITH_ALTERED_SEARCH_PATH)
// → GetProcAddress("xylmain_run") → 调用并返回退出码。
// 任何业务逻辑、窗口创建、CEF 调用都不应出现在 exe 中；CEF 子进程以 --type= 重新执行
// XYL.exe 时走同一条加载链。成功调用后不 FreeLibrary（进程退出/CEF 线程仍可能在使用）。
#include <windows.h>

#include <string>

#include "bin_extractor.h"

namespace {

using XylMainRunFn = int (*)(void*);  // int xylmain_run(void* hinstance)

// 取 exe 所在目录（不含末尾路径分隔符）；失败返回空串。
std::wstring GetExeDir() {
  wchar_t buf[4096] = {};
  const DWORD n = ::GetModuleFileNameW(nullptr, buf, 4096);
  if (n == 0 || n >= 4096) {
    return std::wstring();
  }
  std::wstring full(buf, n);
  const size_t pos = full.find_last_of(L"\\/");
  return pos == std::wstring::npos ? std::wstring() : full.substr(0, pos);
}

}  // namespace

int APIENTRY wWinMain(HINSTANCE hInstance,
                      HINSTANCE hPrevInstance,
                      LPWSTR lpCmdLine,
                      int nCmdShow) {
  (void)hPrevInstance;
  (void)lpCmdLine;
  (void)nCmdShow;

  const std::wstring exe_dir = GetExeDir();
  if (exe_dir.empty()) {
    ::MessageBoxW(nullptr, L"无法确定 XYL.exe 所在目录。", L"XYL",
                  MB_ICONERROR | MB_OK);
    return 1;
  }

  // 首次运行（XYLData\bin 不存在）时，把 XYL.exe 内嵌的 RCDATA 101（rc.zip）解包到
  // XYLData\bin；必须在 SetDllDirectoryW / LoadLibraryExW 之前完成。已存在 bin 目录时直接继续。
  {
    std::wstring extract_error;
    if (!EnsureEmbeddedBin(exe_dir, extract_error)) {
      const std::wstring msg =
          L"无法准备运行时目录 XYLData\\bin：\n" + extract_error;
      ::MessageBoxW(nullptr, msg.c_str(), L"XYL", MB_ICONERROR | MB_OK);
      return 1;
    }
  }

  const std::wstring bin_dir = exe_dir + L"\\XYLData\\bin";
  const std::wstring main_dll = bin_dir + L"\\XingYu.Main.dll";

  // 把运行库目录加入 DLL 搜索路径：XingYu.Main 的依赖（XingYu.CEF.API / API.OS /
  // XingYu.Logger / XingYu.Core / CEF 运行时等）都在 XYLData\bin 下。
  ::SetDllDirectoryW(bin_dir.c_str());

  // LOAD_WITH_ALTERED_SEARCH_PATH：用 DLL 自身的目录作为依赖搜索起点（不依赖当前目录）。
  HMODULE main_mod = ::LoadLibraryExW(main_dll.c_str(), nullptr,
                                      LOAD_WITH_ALTERED_SEARCH_PATH);
  if (main_mod == nullptr) {
    const DWORD err = ::GetLastError();
    std::wstring msg = L"无法加载运行库：\n" + main_dll +
                       L"\n\nGetLastError=" + std::to_wstring(err) +
                       L"\n请确认 XYLData\\bin 目录完整（重新解压/安装可修复）。";
    ::MessageBoxW(nullptr, msg.c_str(), L"XYL", MB_ICONERROR | MB_OK);
    return 1;
  }

  const auto run = reinterpret_cast<XylMainRunFn>(
      reinterpret_cast<void*>(::GetProcAddress(main_mod, "xylmain_run")));
  if (run == nullptr) {
    const DWORD err = ::GetLastError();
    std::wstring msg = L"运行库缺少入口 xylmain_run：\n" + main_dll +
                       L"\n\nGetLastError=" + std::to_wstring(err);
    ::MessageBoxW(nullptr, msg.c_str(), L"XYL", MB_ICONERROR | MB_OK);
    return 1;
  }

  const int exit_code = run(hInstance);
  // 不调用 FreeLibrary：CEF 子进程/后台线程与消息循环仍可能引用该模块，释放会崩溃；
  // 进程退出时由系统回收。
  return exit_code;
}
