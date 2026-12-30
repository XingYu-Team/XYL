// XingYu.Main.dll —— 程序编排与主窗口宿主实现
#define XY_MODULE_MAIN
#define XYL_SHARED_BUILD

#include <windows.h>
#include <tlhelp32.h>
#include <winver.h>

#include <cstdarg>
#include <cstdio>
#include <string>
#include <vector>

#include "../logger/xy_logger.h"
#include "../cef/xy_cef.h"
#include "../shared/xyl_export.h"
#include "xyl_command.h"
#include "xyl_common.h"
#include "xyl_host.h"
#include "xyl_launch.h"
#include "xyl_mc.h"
#include "xyl_net.h"
#include "xyl_plugin_host.h"

namespace xyl {

namespace {

const wchar_t kWindowClass[] = L"XylMainWindow";
const wchar_t kWindowTitle[] = L"XYL 启动器";
const char kStartUrl[] = "xyl-app://ui/index.html";

// 无边框窗口：去掉标题栏与系统边框，边框由页面自绘。
//   WS_POPUP        —— 无标题栏
//   WS_THICKFRAME   —— 保留系统可缩放边框（也保证最大化时正确避让任务栏）
//   WS_MIN/MAXBOX   —— 让系统菜单与任务栏能正确识别最小化/最大化
const DWORD kWindowStyle = WS_POPUP | WS_THICKFRAME | WS_MINIMIZEBOX |
                           WS_MAXIMIZEBOX | WS_CLIPCHILDREN;
const DWORD kWindowExStyle = WS_EX_APPWINDOW;  // WS_POPUP 窗口默认不进任务栏

// 默认窗口尺寸：贴近 PCL 的紧凑比例（900x550 左右），避免小屏幕上占满
const int kDefaultWidth = 900;
const int kDefaultHeight = 560;

HINSTANCE g_instance = nullptr;
HWND g_main_hwnd = nullptr;
// CEF 的 App/Client 现在由 XingYu.CEF.API 内部持有，这里不再直接访问。

void Log(const char* text) {
  XY::Log::Writef("%s\n", text);
}

// 解析器自测：设置环境变量 XYL_PARSE_TEST 后，解析 testdata/1.20.1.json
// 并打印摘要，用于在无网络、无服务端的条件下验证 version json 解析正确性。
// 网络自测：设置 XYL_NET_TEST 后，用 WinINet 访问一个 https 地址。
// 关键验证点是本机 Win7 的 WinINet 能否完成 TLS 1.2 握手
// （WinHTTP 在此机器上必然失败，二者是不同协议栈）。
void RunNetSelfTest() {
  wchar_t buf[64] = {};
  if (GetEnvironmentVariableW(L"XYL_NET_TEST", buf,
                              static_cast<DWORD>(_countof(buf))) == 0) {
    return;
  }
  const char kUrl[] =
      "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";
  std::string body;
  std::string err;
  const bool ok = FetchToString(kUrl, 30000, body, err);
  XY::Log::Writef("[test-net] FetchToString ok=%d bytes=%zu err=%s\n", ok ? 1 : 0,
              body.size(), err.c_str());

  const std::string out = JoinPath(JoinPath(ExeDir(), "data"), "net_test.json");
  const DownloadResult r = DownloadToFile(kUrl, out, 30000, nullptr);
  XY::Log::Writef("[test-net] DownloadToFile ok=%d bytes=%lld err=%s\n",
              r.ok ? 1 : 0, static_cast<long long>(r.bytes), r.error.c_str());
  if (r.ok) {
    std::vector<char> disk;
    if (ReadFileBytes(out, disk)) {
      XY::Log::Writef("[test-net] file on disk = %zu bytes\n", disk.size());
    }
  }
}

// 启动链路自测：
//   XYL_LAUNCH_TEST=prepare -> 只准备依赖 + 打印命令行
//   XYL_LAUNCH_TEST=run     -> 准备后真正拉起 java
void RunLaunchSelfTest() {
  wchar_t mode[64] = {};
  if (GetEnvironmentVariableW(L"XYL_LAUNCH_TEST", mode,
                              static_cast<DWORD>(_countof(mode))) == 0) {
    return;
  }
  const std::string mode_str = WideToUtf8(mode);

  const std::string json_path =
      JoinPath(JoinPath(ExeDir(), "testdata"), "1.20.1.json");
  std::vector<char> raw;
  if (!ReadFileBytes(json_path, raw)) {
    XY::Log::Writef("[test-launch] read version json failed\n");
    return;
  }
  McVersion ver;
  std::string err;
  if (!ParseVersionJson(std::string(raw.begin(), raw.end()), ver, err)) {
    XY::Log::Writef("[test-launch] parse failed: %s\n", err.c_str());
    return;
  }

  LaunchOptions opt;
  opt.version_id = ver.id;
  opt.username = "Steve";
  opt.uuid = "5627dd98-e6be-3c21-b8a8-e92344183641";
  opt.access_token = "0";
  opt.java_exe = JoinPath(JoinPath(JoinPath(JoinPath(ExeDir(), "testdata"),
                                          "jdk17"),
                                  "jdk-17.0.21.1-full"),
                          "bin/java.exe");
  opt.game_dir = JoinPath(JoinPath(GameRoot(), "instances"), ver.id);

  // 可选：验证 authlib-injector 注入（XYL_AUTH_URL=http://127.0.0.1:7010/）
  wchar_t auth_url[512] = {};
  if (GetEnvironmentVariableW(L"XYL_AUTH_URL", auth_url,
                              static_cast<DWORD>(_countof(auth_url))) > 0) {
    opt.auth_server_url = WideToUtf8(auth_url);
    XY::Log::Writef("[test-launch] authServer=%s\n", opt.auth_server_url.c_str());
  }

  LogSink sink = [](const std::string& line) {
    XY::Log::Writef("[mc] %s\n", line.c_str());
  };

  XY::Log::Writef("[test-launch] java=%s\n", opt.java_exe.c_str());
  XY::Log::Writef("[test-launch] gameDir=%s\n", opt.game_dir.c_str());
  if (!EnsureGameFiles(opt, ver, sink, err)) {
    XY::Log::Writef("[test-launch] EnsureGameFiles failed: %s\n", err.c_str());
    return;
  }

  const std::string args = BuildArguments(opt, ver);
  XY::Log::Writef("[test-launch] === command line (%zu bytes) ===\n", args.size());
  XY::Log::Writef("[test-launch] %s\n", args.c_str());

  if (mode_str != "run") {
    XY::Log::Writef("[test-launch] prepare mode done (not launched)\n");
    return;
  }

  if (!LaunchGame(opt, ver, sink, err)) {
    XY::Log::Writef("[test-launch] LaunchGame failed: %s\n", err.c_str());
    return;
  }
  XY::Log::Writef("[test-launch] process created\n");
}

void RunParseSelfTest() {
  wchar_t buf[64] = {};
  if (GetEnvironmentVariableW(L"XYL_PARSE_TEST", buf,
                              static_cast<DWORD>(_countof(buf))) == 0) {
    return;
  }
  const std::string path =
      JoinPath(JoinPath(ExeDir(), "testdata"), "1.20.1.json");
  std::vector<char> raw;
  if (!ReadFileBytes(path, raw)) {
    XY::Log::Writef("[test] read failed: %s\n", path.c_str());
    return;
  }
  McVersion ver;
  std::string err;
  if (!ParseVersionJson(std::string(raw.begin(), raw.end()), ver, err)) {
    XY::Log::Writef("[test] parse failed: %s\n", err.c_str());
    return;
  }
  XY::Log::Writef("[test] id=%s mainClass=%s assets=%s java=%d\n", ver.id.c_str(),
              ver.main_class.c_str(), ver.assets_id.c_str(), ver.java_major);
  XY::Log::Writef("[test] client size=%lld sha1=%s\n",
              static_cast<long long>(ver.client_size), ver.client_sha1.c_str());
  XY::Log::Writef("[test] libraries=%zu jvmArgs=%zu gameArgs=%zu\n",
              ver.libraries.size(), ver.jvm_template.size(),
              ver.game_template.size());
  if (!ver.libraries.empty()) {
    XY::Log::Writef("[test] lib[0]=%s path=%s\n", ver.libraries.front().name.c_str(),
                ver.libraries.front().path.c_str());
    XY::Log::Writef("[test] lib[last]=%s\n", ver.libraries.back().name.c_str());
  }
  for (size_t i = 0; i < ver.game_template.size() && i < 10; ++i) {
    XY::Log::Writef("[test] game[%zu]=%s\n", i, ver.game_template[i].c_str());
  }
  // A3 回归断言：1.20.1 的 has_custom_resolution 规则应放行，命令行必须含
  // --width / --height（此前 rules.features 被整体拒绝导致两者被丢）。
  bool has_width = false;
  bool has_height = false;
  for (size_t i = 0; i < ver.game_template.size(); ++i) {
    if (ver.game_template[i] == "--width") has_width = true;
    if (ver.game_template[i] == "--height") has_height = true;
  }
  XY::Log::Writef("[test] resolution args: --width=%d --height=%d\n",
              has_width ? 1 : 0, has_height ? 1 : 0);
  for (size_t i = 0; i < ver.jvm_template.size(); ++i) {
    XY::Log::Writef("[test] jvm[%zu]=%s\n", i, ver.jvm_template[i].c_str());
  }
}

// 让 CEF 子窗口铺满父窗口客户区。
void ResizeChild() {
  HWND child = static_cast<HWND>(xycef_child_window());
  if (child == nullptr) {
    return;
  }
  RECT rc = {};
  GetClientRect(g_main_hwnd, &rc);
  const int w = rc.right - rc.left;
  const int h = rc.bottom - rc.top;
  if (w <= 0 || h <= 0) {
    return;
  }
  MoveWindow(child, 0, 0, w, h, TRUE);
  // 必须通知 CEF，否则画面不跟随窗口尺寸
  xycef_notify_resize();
}

LRESULT CALLBACK WndProc(HWND hwnd, UINT msg, WPARAM wparam, LPARAM lparam) {
  switch (msg) {
    case WM_SIZE:
      ResizeChild();
      return 0;
    case WM_ERASEBKGND:
      return 1;
    case WM_CLOSE:
      Log("[msg] WM_CLOSE");
      HostRequestClose();
      return 0;
    case WM_DESTROY:
      Log("[msg] WM_DESTROY");
      PostQuitMessage(0);
      return 0;
    case WM_NCDESTROY:
      Log("[msg] WM_NCDESTROY");
      break;
    default:
      break;
  }
  return DefWindowProcW(hwnd, msg, wparam, lparam);
}

}  // namespace

bool HostCreateMainWindow() {
  WNDCLASSEXW wc = {};
  wc.cbSize = sizeof(wc);
  wc.style = CS_HREDRAW | CS_VREDRAW;
  wc.lpfnWndProc = WndProc;
  wc.hInstance = g_instance;
  wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
  wc.hbrBackground = reinterpret_cast<HBRUSH>(GetStockObject(BLACK_BRUSH));
  wc.lpszClassName = kWindowClass;
  if (RegisterClassExW(&wc) == 0 &&
      GetLastError() != ERROR_CLASS_ALREADY_EXISTS) {
    Log("[x] RegisterClassEx failed");
    return false;
  }

  g_main_hwnd = CreateWindowExW(kWindowExStyle, kWindowClass, kWindowTitle,
                                kWindowStyle, CW_USEDEFAULT, CW_USEDEFAULT,
                                kDefaultWidth, kDefaultHeight, nullptr, nullptr,
                                g_instance, nullptr);
  if (g_main_hwnd == nullptr) {
    Log("[x] CreateWindowEx failed");
    return false;
  }

  // WS_POPUP 窗口会忽略 CW_USEDEFAULT，必须手动居中到工作区，
  // 否则新窗口总是出现在屏幕左上角。
  {
    RECT work = {};
    if (SystemParametersInfoW(SPI_GETWORKAREA, 0, &work, 0)) {
      RECT wr = {};
      GetWindowRect(g_main_hwnd, &wr);
      const int win_w = wr.right - wr.left;
      const int win_h = wr.bottom - wr.top;
      const int pos_x = work.left + ((work.right - work.left) - win_w) / 2;
      const int pos_y = work.top + ((work.bottom - work.top) - win_h) / 2;
      SetWindowPos(g_main_hwnd, nullptr, pos_x, pos_y, 0, 0,
                   SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }
  }
  RECT wr = {};
  GetWindowRect(g_main_hwnd, &wr);
  {
    char buf[256];
    std::snprintf(buf, sizeof(buf), "[dbg] main window rect=%ldx%ld", (long)(wr.right-wr.left), (long)(wr.bottom-wr.top));
    Log(buf);
  }
  ShowWindow(g_main_hwnd, SW_SHOW);
  UpdateWindow(g_main_hwnd);

  // CEF 的浏览器创建与生命周期都在 XingYu.CEF.API 内完成
  const bool created = xycef_create_main_browser(g_main_hwnd, kStartUrl);
  if (!created) {
    Log("[x] xycef_create_main_browser failed");
    return false;
  }
  Log("[ui] CreateBrowser returned TRUE");
  return true;
}

void HostDestroyMainWindow() {
  if (g_main_hwnd == nullptr) {
    return;
  }
  DestroyWindow(g_main_hwnd);
  g_main_hwnd = nullptr;
}

// 判断 pid 是否与当前进程使用同一 exe 映像（CEF 子进程会沿用宿主 exe）。
// 先按完整映像路径比较；查询失败（权限等）时退化为文件名比较。
static bool SameImageAsSelf(DWORD pid, const wchar_t* exe_name,
                            const std::wstring& self_image,
                            const std::wstring& self_file) {
  HANDLE h = ::OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
  if (h != nullptr) {
    wchar_t path[1024] = {};
    DWORD len = static_cast<DWORD>(_countof(path));
    const BOOL ok = ::QueryFullProcessImageNameW(h, 0, path, &len);
    ::CloseHandle(h);
    if (ok != 0 && self_image.size() > 0 &&
        lstrcmpiW(path, self_image.c_str()) == 0) {
      return true;
    }
  }
  return !self_file.empty() && exe_name != nullptr &&
         lstrcmpiW(exe_name, self_file.c_str()) == 0;
}

// 结束本进程创建的 CEF 子进程（GPU / renderer / utility 都是本 exe 的子进程）。
// 实测：主进程被 TerminateProcess 后，CEF 子进程不会立刻自行退出（5 秒后仍在）。
// 旧实现按映像名枚举并杀掉所有 XYL.exe；单实例互斥按目录隔离，多个目录副本可并存，
// 那会把别的副本一起杀掉（B1 多副本误杀）。现在只清「本进程子树 + 同一映像」：
//   · 先按 ParentProcessId 从自身 PID 扩展出后代集合（CEF 子进程都是后代）；
//   · 只收与当前 exe 同映像的进程：java.exe（游戏进程）虽是子进程但不同映像，不会被误杀；
//   · 其它目录的 XYL 副本不是本进程的后代，不受影响。
void HostTerminateSiblings() {
  const DWORD self = ::GetCurrentProcessId();
  wchar_t self_path[MAX_PATH] = {};
  const DWORD self_len = ::GetModuleFileNameW(nullptr, self_path, MAX_PATH);
  const std::wstring self_image = self_len > 0 ? self_path : L"";
  std::wstring self_file;
  if (!self_image.empty()) {
    const size_t slash = self_image.find_last_of(L"\\/");
    self_file = slash == std::wstring::npos ? self_image : self_image.substr(slash + 1);
  }

  HANDLE snap = ::CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
  if (snap == INVALID_HANDLE_VALUE) {
    return;
  }
  std::vector<PROCESSENTRY32W> procs;
  PROCESSENTRY32W e{};
  e.dwSize = sizeof(e);
  if (::Process32FirstW(snap, &e)) {
    do {
      procs.push_back(e);
    } while (::Process32NextW(snap, &e));
  }
  ::CloseHandle(snap);

  // 从自身 PID 出发反复扩展后代集合（只纳入与当前 exe 同映像的进程）。
  std::vector<DWORD> tree;
  tree.push_back(self);
  for (bool changed = true; changed;) {
    changed = false;
    for (const auto& p : procs) {
      if (p.th32ProcessID == self) {
        continue;
      }
      bool known = false;
      for (DWORD id : tree) {
        if (id == p.th32ProcessID) {
          known = true;
          break;
        }
      }
      if (known) {
        continue;
      }
      bool parent_known = false;
      for (DWORD id : tree) {
        if (id == p.th32ParentProcessID) {
          parent_known = true;
          break;
        }
      }
      if (!parent_known) {
        continue;
      }
      if (!SameImageAsSelf(p.th32ProcessID, p.szExeFile, self_image, self_file)) {
        continue;
      }
      tree.push_back(p.th32ProcessID);
      changed = true;
    }
  }

  for (size_t i = 1; i < tree.size(); ++i) {
    HANDLE h = ::OpenProcess(PROCESS_TERMINATE, FALSE, tree[i]);
    if (h != nullptr) {
      ::TerminateProcess(h, 0);
      ::CloseHandle(h);
    }
  }
}

void HostRequestClose() {
  static bool requested = false;
  if (requested) {
    return;
  }
  requested = true;
  XY::Log::Writef("[close] close requested\n");

  // 1) 尽力让 CEF 关掉浏览器（渲染进程有机会收尾）。不依赖它完成：
  //    CEF 109 下 CloseBrowser 是异步的，OnBeforeClose 触发时机不可靠。
  xycef_close_browser();

  // 2) 立即销毁宿主窗口：用户点关闭就该马上看到窗口消失。
  //    （曾经的实现等 CEF 回调回来才销毁，回调不到就成了"关闭按钮是废的"。）
  HostDestroyMainWindow();

  // 3) 显式停掉 CEF 消息循环：CefRunMessageLoop 只响应 CefQuitMessageLoop，
  //    不响应 WM_DESTROY 里 PostQuitMessage 发出的 WM_QUIT。
  xycef_quit_message_loop();
}

void HostBeginDrag() {
  if (g_main_hwnd == nullptr) {
    return;
  }
  // 借用系统拖动循环：释放鼠标捕获后以 HTCAPTION 触发非客户区拖拽。
  // 该调用会阻塞到用户松开鼠标，期间系统消息循环仍正常工作。
  ReleaseCapture();
  (void)SendMessageW(g_main_hwnd, WM_NCLBUTTONDOWN, HTCAPTION, 0);
}

void HostMinimize() {
  if (g_main_hwnd != nullptr) {
    ShowWindow(g_main_hwnd, SW_MINIMIZE);
  }
}

void HostToggleMaximize() {
  if (g_main_hwnd == nullptr) {
    return;
  }
  if (IsZoomed(g_main_hwnd) != 0) {
    ShowWindow(g_main_hwnd, SW_RESTORE);
  } else {
    ShowWindow(g_main_hwnd, SW_MAXIMIZE);
  }
}

bool HostIsMaximized() {
  return g_main_hwnd != nullptr && IsZoomed(g_main_hwnd) != 0;
}

// ---------------------- 只读 CLI（R5：--version / --help / --diagnose） ----------------------
// 铁律：
//   · 在日志初始化、CEF 子进程分流、单实例互斥、窗口创建之前解析并退出；
//   · 不加载/不初始化 CEF、不建窗口、不联网、不写运行数据（只读 exe 路径与 XYLData\bin\libcef.dll 文件版本）；
//   · 无参数或非选项参数（如被拖入的文件路径）保持原 GUI 启动；
//   · CEF 子进程（命令行含 --type=...）直接放行到原流程，不能当未知参数拒绝。
namespace cli {

const char kClientVersion[] = "0.1.0";

// 取 exe 所在目录（不含末尾路径分隔符）；失败返回空串。
std::wstring ExeDirPath() {
  wchar_t buf[4096] = {};
  const DWORD n = ::GetModuleFileNameW(nullptr, buf, 4096);
  if (n == 0 || n >= 4096) {
    return std::wstring();
  }
  std::wstring full(buf, n);
  const size_t pos = full.find_last_of(L"\\/");
  return pos == std::wstring::npos ? std::wstring() : full.substr(0, pos);
}

std::string Utf8FromWide(const std::wstring& w) {
  if (w.empty()) {
    return std::string();
  }
  const int n = ::WideCharToMultiByte(CP_UTF8, 0, w.c_str(),
                                      static_cast<int>(w.size()), nullptr, 0,
                                      nullptr, nullptr);
  if (n <= 0) {
    return std::string();
  }
  std::string out(static_cast<size_t>(n), '\0');
  ::WideCharToMultiByte(CP_UTF8, 0, w.c_str(), static_cast<int>(w.size()),
                        &out[0], n, nullptr, nullptr);
  return out;
}

std::wstring WideFromUtf8(const std::string& s) {
  if (s.empty()) {
    return std::wstring();
  }
  const int n = ::MultiByteToWideChar(CP_UTF8, 0, s.c_str(),
                                      static_cast<int>(s.size()), nullptr, 0);
  if (n <= 0) {
    return std::wstring();
  }
  std::wstring out(static_cast<size_t>(n), L'\0');
  ::MultiByteToWideChar(CP_UTF8, 0, s.c_str(), static_cast<int>(s.size()),
                        &out[0], n);
  return out;
}

// 极简参数拆分：空格/Tab 分隔，双引号包裹；支持 \" 转义。只用于本 CLI 的少量开关。
std::vector<std::wstring> SplitArgs(const wchar_t* cmdline) {
  std::vector<std::wstring> out;
  if (cmdline == nullptr) {
    return out;
  }
  const wchar_t* p = cmdline;
  while (*p != L'\0') {
    while (*p == L' ' || *p == L'\t') {
      ++p;
    }
    if (*p == L'\0') {
      break;
    }
    std::wstring token;
    bool in_quote = false;
    while (*p != L'\0' && (in_quote || (*p != L' ' && *p != L'\t'))) {
      if (*p == L'"') {
        in_quote = !in_quote;
        ++p;
        continue;
      }
      if (*p == L'\\' && p[1] == L'"') {
        token.push_back(L'"');
        p += 2;
        continue;
      }
      token.push_back(*p++);
    }
    out.push_back(token);
  }
  return out;
}

std::string JsonEscapeText(const std::string& in) {
  std::string out;
  out.reserve(in.size() + 8);
  for (size_t i = 0; i < in.size(); ++i) {
    const unsigned char c = static_cast<unsigned char>(in[i]);
    switch (c) {
      case '\\': out += "\\\\"; break;
      case '"': out += "\\\""; break;
      case '\b': out += "\\b"; break;
      case '\f': out += "\\f"; break;
      case '\n': out += "\\n"; break;
      case '\r': out += "\\r"; break;
      case '\t': out += "\\t"; break;
      default:
        if (c < 0x20) {
          char buf[8] = {};
          std::snprintf(buf, sizeof(buf), "\\u%04x", static_cast<unsigned>(c));
          out += buf;
        } else {
          out.push_back(static_cast<char>(c));
        }
    }
  }
  return out;
}

// 只读 <exe>\XYLData\bin\libcef.dll 的文件版本（四段数字）；缺库/缺文件返回空串（调用方写 "unknown"）。
// 动态取 version.dll 的导出，避免为 CLI 给 XingYu.Main 增加 version.lib 链接依赖。
std::string ReadLibCefVersion(const std::wstring& exe_dir) {
  if (exe_dir.empty()) {
    return std::string();
  }
  // 新布局：CEF 运行时在 XYLData\bin（根目录不再放 libcef.dll）。
  const std::wstring path = exe_dir + L"\\XYLData\\bin\\libcef.dll";
  HMODULE ver = ::LoadLibraryW(L"version.dll");
  if (ver == nullptr) {
    return std::string();
  }
  using SizeFn = DWORD(WINAPI*)(LPCWSTR, LPDWORD);
  using InfoFn = BOOL(WINAPI*)(LPCWSTR, DWORD, DWORD, LPVOID);
  using QueryFn = BOOL(WINAPI*)(LPCVOID, LPCWSTR, LPVOID*, PUINT);
  const SizeFn p_size = reinterpret_cast<SizeFn>(
      reinterpret_cast<void*>(::GetProcAddress(ver, "GetFileVersionInfoSizeW")));
  const InfoFn p_info = reinterpret_cast<InfoFn>(
      reinterpret_cast<void*>(::GetProcAddress(ver, "GetFileVersionInfoW")));
  const QueryFn p_query = reinterpret_cast<QueryFn>(
      reinterpret_cast<void*>(::GetProcAddress(ver, "VerQueryValueW")));
  std::string result;
  if (p_size != nullptr && p_info != nullptr && p_query != nullptr) {
    DWORD dummy = 0;
    const DWORD size = p_size(path.c_str(), &dummy);
    if (size > 0) {
      std::vector<unsigned char> buf(size, 0);
      if (p_info(path.c_str(), 0, size, buf.data()) != FALSE) {
        VS_FIXEDFILEINFO* info = nullptr;
        UINT len = 0;
        if (p_query(buf.data(), L"\\", reinterpret_cast<LPVOID*>(&info), &len) != FALSE &&
            info != nullptr) {
          result = std::to_string(static_cast<unsigned>(HIWORD(info->dwFileVersionMS))) +
                   "." + std::to_string(static_cast<unsigned>(LOWORD(info->dwFileVersionMS))) +
                   "." + std::to_string(static_cast<unsigned>(HIWORD(info->dwFileVersionLS))) +
                   "." + std::to_string(static_cast<unsigned>(LOWORD(info->dwFileVersionLS)));
        }
      }
    }
  }
  ::FreeLibrary(ver);
  return result;
}

// 从 cmd/终端启动 GUI 子系统 exe 时没有控制台：仅在 stdout 无效时附加到父进程控制台
// （不 AllocConsole、不新开窗口）；重定向到文件/管道时 stdout 有效，直接写。
void EnsureParentConsole() {
  HANDLE h = ::GetStdHandle(STD_OUTPUT_HANDLE);
  if (h == nullptr || h == INVALID_HANDLE_VALUE) {
    ::AttachConsole(ATTACH_PARENT_PROCESS);
  }
}

void WriteHandle(HANDLE h, const std::string& text) {
  if (h == nullptr || h == INVALID_HANDLE_VALUE || text.empty()) {
    return;
  }
  const DWORD type = ::GetFileType(h);
  if (type == FILE_TYPE_CHAR) {
    const std::wstring w = WideFromUtf8(text);
    DWORD written = 0;
    if (!w.empty()) {
      ::WriteConsoleW(h, w.c_str(), static_cast<DWORD>(w.size()), &written, nullptr);
    }
    return;
  }
  DWORD written = 0;
  ::WriteFile(h, text.data(), static_cast<DWORD>(text.size()), &written, nullptr);
}

void WriteOut(const std::string& text) {
  WriteHandle(::GetStdHandle(STD_OUTPUT_HANDLE), text);
}

void WriteErr(const std::string& text) {
  HANDLE h = ::GetStdHandle(STD_ERROR_HANDLE);
  if (h == nullptr || h == INVALID_HANDLE_VALUE) {
    h = ::GetStdHandle(STD_OUTPUT_HANDLE);  // 只有 stdout 被重定向时兜底
  }
  WriteHandle(h, text);
}

std::string BuildDiagnoseJson() {
  const std::wstring exe_dir = ExeDirPath();
  const std::wstring data_dir = exe_dir.empty() ? std::wstring() : (exe_dir + L"\\XYLData");
  const std::wstring config_dir = data_dir.empty() ? std::wstring() : (data_dir + L"\\Config");
  const std::wstring logs_dir = config_dir.empty() ? std::wstring() : (config_dir + L"\\logs");
  const std::wstring log_path = logs_dir.empty() ? std::wstring() : (logs_dir + L"\\xyl.log");
  const std::wstring cef_log_path = config_dir.empty() ? std::wstring() : (config_dir + L"\\cef.log");
  std::string cef_version = ReadLibCefVersion(exe_dir);
  if (cef_version.empty()) {
    cef_version = "unknown";
  }
  std::string json = "{";
  json += "\"clientVersion\":\"" + JsonEscapeText(kClientVersion) + "\"";
  json += ",\"cefVersion\":\"" + JsonEscapeText(cef_version) + "\"";
  json += ",\"logPath\":\"" + JsonEscapeText(Utf8FromWide(log_path)) + "\"";
  json += ",\"cefLogPath\":\"" + JsonEscapeText(Utf8FromWide(cef_log_path)) + "\"";
  json += ",\"dataDir\":\"" + JsonEscapeText(Utf8FromWide(data_dir)) + "\"";
  json += ",\"exeDir\":\"" + JsonEscapeText(Utf8FromWide(exe_dir)) + "\"";
  json += "}";
  return json;
}

const char kUsageShort[] =
    "用法: XYL.exe [--version | --help | --diagnose]\n"
    "      无参数启动图形界面（GUI）。\n";

std::string HelpText() {
  std::string text = "XYL ";
  text += kClientVersion;
  text += " —— XYL 启动器\n\n";
  text += "用法:\n";
  text += "  XYL.exe                    启动图形界面（默认）\n";
  text += "  XYL.exe --version          打印版本（格式: XYL <version>）\n";
  text += "  XYL.exe --help             显示本帮助\n";
  text += "  XYL.exe --diagnose         输出诊断 JSON（单行，stdout）\n\n";
  text += "只读命令不启动 CEF / 不创建窗口 / 不联网 / 不写运行数据（仅读取 XYLData\\bin\\libcef.dll 文件版本）。\n";
  text += "诊断字段: clientVersion, cefVersion, logPath, cefLogPath, dataDir, exeDir\n";
  text += "（clientVersion/cefVersion/logPath/cefLogPath 与运行期 /xyl/diag/info 对齐）。\n\n";
  text += "退出码: 0=成功；2=未知参数或用法错误。\n";
  return text;
}

// 返回 true 表示已作为 CLI 处理（调用方应直接以 exit_code 退出）；false 表示继续原 GUI 流程。
bool TryRun(int& exit_code) {
  exit_code = 0;
  const std::vector<std::wstring> argv = SplitArgs(::GetCommandLineW());
  if (argv.size() <= 1) {
    return false;  // 无参数：原 GUI
  }
  const std::vector<std::wstring> args(argv.begin() + 1, argv.end());

  // CEF 子进程（--type=gpu-process 等）直接放行；它们由 libcef 带参数拉起。
  for (size_t i = 0; i < args.size(); ++i) {
    if (args[i].size() >= 7 &&
        lstrcmpiW(args[i].substr(0, 7).c_str(), L"--type=") == 0) {
      return false;
    }
  }

  EnsureParentConsole();
  if (args.size() == 1) {
    const std::wstring& a = args[0];
    if (lstrcmpiW(a.c_str(), L"--version") == 0) {
      WriteOut(std::string("XYL ") + kClientVersion + "\n");
      return true;
    }
    if (lstrcmpiW(a.c_str(), L"--help") == 0) {
      WriteOut(HelpText());
      return true;
    }
    if (lstrcmpiW(a.c_str(), L"--diagnose") == 0) {
      WriteOut(BuildDiagnoseJson() + "\n");
      return true;
    }
  }

  // 未知选项：简短用法到 stderr，退出码 2。非选项参数（例如拖入的文件路径）按原行为忽略 → GUI。
  for (size_t i = 0; i < args.size(); ++i) {
    const std::wstring& a = args[i];
    if (!a.empty() && (a[0] == L'-' || a[0] == L'/')) {
      WriteErr("XYL: 未知参数: " + Utf8FromWide(a) + "\n");
      WriteErr(kUsageShort);
      exit_code = 2;
      return true;
    }
  }
  return false;
}

}  // namespace cli

}  // namespace xyl

// XingYu.Main.dll 的入口点：由 XYL.exe 的 wWinMain 调用。
// 参数用 void* 传 HINSTANCE，避免跨 DLL 暴露 Windows 头。
extern "C" XYMAIN_API int xylmain_run(void* hinstance_raw) {
  HINSTANCE hInstance = static_cast<HINSTANCE>(hinstance_raw);

  // R5：只读 CLI 必须在日志初始化 / CEF / 单实例互斥 / 窗口之前；无参数时原样走 GUI。
  {
    int cli_exit = 0;
    if (xyl::cli::TryRun(cli_exit)) {
      return cli_exit;
    }
  }

  xyl::g_instance = hInstance;

  // 日志：写入 XYLData/Config/logs/xyl.log，同时镜像到 stdout。
  XY::Log::Init();

  // 子进程（GPU / renderer / utility）在此分流。CEF 调用全部封装在 XingYu.CEF.API 内，
  // 因此 exe 自身不引用任何 CEF 类型、也不必链接 libcef_dll_wrapper。
  const int child_exit_code = xycef_execute_process(hInstance);
  if (child_exit_code >= 0) {
    return child_exit_code;
  }

  // ---------------- 单实例互斥 ----------------
  // 必须放在 xycef_execute_process 之后：CEF 的 GPU / renderer / utility 子进程
  // 也会进入本函数，靠 execute_process 内部分流后立即 return 才会走到这里。
  // 若把互斥体建在分流之前，第二个及后续子进程都会拿到 ERROR_ALREADY_EXISTS，
  // 被下面的"已有实例"逻辑当作重复启动而静默退出，结果就是渲染进程/GPU 进程
  // 缺失、主窗口白屏。这是本段位置的全部理由，不要上移。
  //
  // 名字要同时隔离「用户」与「目录副本」：同一个 exe 被同一用户再点一次必须
  // 命中同一个互斥体；而不同 Windows 用户、或 src - 副本/ 这类另拷贝一份的目录
  // （各有自己的 XYLData，互不影响）不应互相顶掉。因此把 exe 目录与用户名拼成
  // 种子做 sha1，取前 16 位十六进制做后缀。Local\ 前缀把可见性限制在当前登录
  // 会话，避免 RDP 多会话之间串味。
  HANDLE single_mutex = nullptr;
  {
    wchar_t user_name[256] = {};
    DWORD user_name_len = static_cast<DWORD>(_countof(user_name));
    if (GetUserNameW(user_name, &user_name_len) == 0) {
      user_name[0] = L'\0';  // 取不到用户名时退化为"仅按目录区分"
    }
    std::string seed = xyl::ExeDir();
    seed += "|";
    seed += xyl::WideToUtf8(std::wstring(user_name));
    std::string digest = XY::OS::Sha1Hex(seed.data(), seed.size());
    if (digest.empty()) {
      digest.assign("noseed");  // 摘要失败也不阻断启动
    }
    std::wstring mutex_name = L"Local\\XYL-SingleInstance-";
    mutex_name += xyl::Utf8ToWide(digest.substr(0, 16));

    // CreateMutexW 成功时不会把 LastError 清干净，先显式归零再判定。
    SetLastError(0);
    single_mutex = CreateMutexW(nullptr, FALSE, mutex_name.c_str());
    if (single_mutex == nullptr) {
      // 极少见（句柄耗尽等）：只记一行 WARN 后照常启动。
      // 绝不能因为拿不到互斥体就让启动器打不开。
      XY::Log::Writef("[warn] CreateMutex failed: %lu, continue without single-instance guard\n",
                     static_cast<unsigned long>(GetLastError()));
    } else if (GetLastError() == ERROR_ALREADY_EXISTS) {
      // 已有一个实例。静默激活它的主窗口，然后退出，不弹任何框。
      HWND existing = FindWindowW(xyl::kWindowClass, nullptr);
      if (existing != nullptr) {
        if (IsIconic(existing) != 0) {
          ShowWindow(existing, SW_RESTORE);
        }
        SetForegroundWindow(existing);
      } else {
        // 首实例可能还没建好窗口（启动早期）。按要求不等待、不重试：
        // 找不到窗口同样静默退出，用户再点一次图标会重新命中。
        xyl::Log("[boot] another instance is running, main window not found yet");
      }
      CloseHandle(single_mutex);
      return 0;
    }
    // 正常路径：互斥体句柄**故意不关闭**，进程退出时由系统回收。
    // 提前 CloseHandle 会让本次会话期间的后来者再建一个同名互斥体，
    // 单实例保护就形同失效。
  }

  // Chromium 数据目录：XYLData/Chromium（由 API.OS 自动创建；旧 ChromiumData 会 best-effort 改名迁移）
  const std::string chromium_dir = XY::OS::ChromiumDataDir();

  if (!xycef_initialize(hInstance, chromium_dir.c_str(), "zh-CN")) {
    MessageBoxW(nullptr, L"CEF 初始化失败", L"XYL", MB_ICONERROR | MB_OK);
    return 1;
  }

  xyl::Log("[boot] CefInitialize returned, entering message loop");

  // 注册启动器业务命令（/xyl/launch）。窗口控制命令由 XingYu.CEF.API 内部处理。
  xycef_set_local_command_handler(&xyl_launch_command, nullptr);

  xyl::RunParseSelfTest();
  xyl::RunNetSelfTest();
  xyl::RunLaunchSelfTest();

  // 插件运行时（PluginKit 嵌入）：在日志、CEF 子进程分流、单实例检查、CEF 初始化成功与
  // 本地命令处理器注册之后，主窗口/消息循环之前启动。启动失败只记 WARN、不阻断。
  // 插件目录缺失时 plugin_host_start 返回 false（error 内带目录路径），同样只 WARN。
  {
    std::string plugin_error;
    if (!xyl::plugin_host_start(&plugin_error)) {
      XY::Log::Warn("plugin", plugin_error.empty() ? "插件运行时未启动" : plugin_error.c_str());
    }
  }

  // 必须在 CefInitialize 返回后、消息循环启动前创建窗口与浏览器，
  // 否则异步 CreateBrowser 任务不会被 CEF 的 UI 消息泵执行。
  if (!xyl::HostCreateMainWindow()) {
    xyl::Log("[x] main window / browser creation failed");
  }

  // CEF 契约：multi_threaded_message_loop=false 时，主线程必须运行
  // CefRunMessageLoop()，它同时驱动 Win32 消息与 CEF 内部 UI 任务队列。
  // 用裸 GetMessage 循环会导致 CefPostTask 排队的任务永不执行，
  // 表现为 CreateBrowser 返回 true 但浏览器永远不创建（OnAfterCreated 不触发）。
  xycef_run_message_loop();
  XY::Log::Writef("[boot] CefRunMessageLoop returned\n");

  // 插件运行时收尾：必须在 HostDestroyMainWindow（兜底）与 HostTerminateSiblings 之前显式
  // PkEmbedStop(5000)+PkEmbedDestroy。正常退出随后会 TerminateProcess，不能依赖静态析构。
  // plugin_host_stop 幂等；未启动/已停止时直接返回。
  // 注：正常关闭路径里窗口已在 HostRequestClose 中销毁（随后 quit message loop）；
  // 本轮插件运行时不含 CEF，停在这里与窗口销毁无依赖冲突。若后续引入依赖 CEF 的插件，
  // 应把停止点提前到 HostRequestClose 销毁窗口之前。
  xyl::plugin_host_stop();

  // 收尾：正常关闭路径里窗口已在 HostRequestClose 中销毁；
  // 若从别的路径退出了循环而窗口还在，这里补销毁。
  xyl::HostDestroyMainWindow();

  // 用 TerminateProcess 直接结束进程，跳过 CRT 退出序列与所有静态析构。
  // 为什么不走正常 return：
  // 1) 不调 CefShutdown —— 它实测会无限阻塞，且唯一价值只是 Chromium
  //    的干净 flush（等价于用户长期手敲 taskkill /F 的后果，下次启动走崩溃恢复）；
  // 2) 连 `return 0` 都不安全：wWinMain 返回后 CRT 退出还要跑所有 DLL 的
  //    静态析构 / DllMain detach，未经 CefShutdown 的 libcef 静态对象会卡死退出
  //    （实测日志已打印 "exiting"，进程仍存活 30 秒+ 直至被强杀）。
  // CEF 子进程（GPU/渲染，同样叫 XYL.exe）在主进程死后并不会立刻自退
  // （实测 5 秒后仍残留），所以先只清理本进程创建的 CEF 子进程
  // （HostTerminateSiblings：进程树 + 同一映像，不碰其它目录的副本与 java 游戏进程）。
  xyl::HostTerminateSiblings();
  XY::Log::Writef("[boot] terminating process (TerminateProcess)\n");
  ::TerminateProcess(::GetCurrentProcess(), 0);
  return 0;  // 不可达
}
