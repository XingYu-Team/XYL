# XYL 项目 · 踩坑记录

> 每条都来自本项目的真实复现，标明**现象 → 根因 → 修法 → 适用范围**。
> 新增条目优先合并进已有条目，避免碎片化。

---

## 1. CEF：窗口建好了但浏览器永远不创建（`OnAfterCreated` 不触发）

**现象**
`CefBrowserHost::CreateBrowser(...)` 返回 `true`，窗口正常显示，但
`CefClient::GetLifeSpanHandler()` 从未被调用、`OnAfterCreated` 从不触发；
若 URL 是自定义 scheme，CEF 还会向父窗口发 `WM_CLOSE` 把程序关掉，
进程退出码为 **0**（看起来像"正常退出"，极易误判）。

**根因**
`multi_threaded_message_loop = false` 时，主线程必须运行 **`CefRunMessageLoop()`**。
CEF 的 `CreateBrowser` 是异步的：它把创建任务 `CefPostTask` 到 UI 队列，而该队列
**只在 CEF 自己的消息泵里被执行**。用裸 `while (GetMessage(...))` 循环收到并派发
Win32 消息、但 CEF 的内部任务队列不会被驱动，于是创建任务永远躺在队列里。

**修法**
```cpp
CefInitialize(main_args, settings, app.get(), nullptr);
HostCreateMainWindow();        // 创建窗口 + CreateBrowser
CefRunMessageLoop();           // 取代裸 GetMessage 循环
```
退出时在 `CefLifeSpanHandler::OnBeforeClose` 里调用 `CefQuitMessageLoop()`。

**诊断技巧**
先用 `CefBrowserHost::CreateBrowserSync(...)` 做对照：
- 同步版能返回 browser、`OnAfterCreated` 正常 → 说明 CEF 环境没问题，问题在消息泵；
- 同步版也失败 → 才去查初始化、scheme 注册、子进程。

**适用范围**
所有 `multi_threaded_message_loop=false` 的 CEF 桌面应用（Windows/Linux 同理）。

---

## 2. CEF：自定义 scheme 页面全黑，且不请求 css/js

**现象**
`xyl-app://ui/index.html` 的 handler 返回 200、字节数正确，但页面全黑；
控制台看不到对 `style.css` / `app.js` 的后续请求。

**根因**
把 `"text/html; charset=utf-8"` 直接塞进了 `CefResponse::SetMimeType()`。
该接口只接受**纯 MIME 类型**，带 charset 会被判为非法类型，Chromium 因此
不按 HTML 解析，页面表现为空白、也不发起子资源请求。

**修法**
```cpp
response->SetMimeType("text/html");                                  // 纯类型
response->SetHeaderByName("Content-Type", "text/html; charset=utf-8", true); // charset 走头
```

**验证信号（很好用）**
修好后日志里应依次出现三条资源请求：`index.html` → `style.css` → `app.js`。
子资源是否被请求，是判断"HTML 有没有被真正解析"的可靠信号。

**适用范围**
所有用 `CefResourceHandler` 提供自定义 scheme / 本地资源的场景。

---

## 3. MSVC：中文注释导致 C4819，继而在 `/WX` 下"吞掉"后续声明

**现象**
CEF 官方 CMake 宏带 `/W4 /WX`，编译报 `C2220 以下警告被视为错误`，
来源是 `C4819: 该文件包含不能在当前代码页(936)中表示的字符`。
更隐蔽的是：`xyl_rpc.h` 里明明声明了函数，`xyl_client.cpp` 却报
`C3861: 找不到标识符`。

**根因**
源码是 UTF-8（无 BOM），MSVC 按系统代码页 936 解析。中文以双字节序列出现，
其中某些字节会被当成续行符或吃掉换行，导致**下一行代码被并入注释**，
于是声明"凭空消失"。

**修法**
在 target 上加 `/utf-8`：
```cmake
target_compile_options(xyl_client PRIVATE /utf-8)
```
另外把**控制台日志文本改用 ASCII**（注释可以保留中文），避免执行字符集为 GBK 时乱码。

**适用范围**
所有在中文 Windows 上用 MSVC 编译、且源码含中文注释或 `L"中文"` 字面量的工程。
CEF 二进制分发包本身没有中文，不受影响；受影响的是自己写的代码。

---

## 4. Windows 7 + WinHTTP 无法访问 HTTPS（TLS 1.2）

**现象**
WinHTTP 请求 `https://piston-meta.mojang.com/...` 失败，错误
`12175 SECURE_FAILURE`（中文"安全频道支持出错"）；同一台机器上
PowerShell 7(.NET) 的 `Invoke-WebRequest` 访问同一 URL 却成功。

**根因**
Win7 SP1 自带 `winhttp.dll` 为 6.1.7600，**不支持 TLS 1.2**；而 .NET 走 SChannel
且系统已具备 TLS 1.2 能力（装了相应补丁），所以 .NET 能通、WinHTTP 不能通。
两者不是同一条协议栈，**不能互相类推**。

**修法（按优先级）**
1. 由服务端代理下载/元数据，客户端只与本机服务端明文通信（本项目采用）；
2. 服务端在 TLS 失败时回退 `http://`（同一主机，实测可返回同样内容），并打 WARN；
3. 长期方案：给目标机安装 WinHTTP 的 TLS 1.2 补丁（KB3140245）+ 注册表开关。

**注意**
`GetDouble("size")` 这类问题同源——见第 5 条；但本条强调：**在 Win7 上判断"能不能走 HTTPS"，
必须用 WinHTTP 自己实测，不能拿 .NET/PowerShell 的结果当依据。**

---

## 5. CEF JSON：`GetDouble` 读整数得 0

**现象**
解析 version json，`downloads.client.size` 读出 `0`，而原文是 `23028853`。

**根因**
`CefDictionaryValue::GetDouble(key)` 在值为 `VTYPE_INT` 时返回 0，不做隐式转换。

**修法**
```cpp
const int64_t size = static_cast<int64_t>(artifact->GetInt("size"));
```
需要更稳妥时先 `HasKey` + 判 `GetType()`，再分别取 `GetInt` / `GetDouble`。

**适用范围**
一切用 `CefParseJSON` / `CefDictionaryValue` 读取第三方 JSON（尤其 Mojang 元数据）的场景。

---

## 6. 构建/运行循环：`LNK1104 无法打开文件 out\xyl_client.exe`

**现象**
只剩链接这一步失败，报 `LNK1104`。

**根因**
上一次运行的 `xyl_client.exe`（或其 CEF 子进程）仍存活，Windows 锁住了可执行文件。
`Stop-Process` 有时不足以释放（子进程晚于主进程退出）。

**修法**
```bat
taskkill /F /IM xyl_client.exe /T
```
杀完等 3–6 秒再链接；可用"能否以写方式打开该 exe"来判断是否已释放。

**适用范围**
任何"改完→编译→运行→再编译"的快速迭代循环，尤其是会派生子进程的程序（CEF、Electron 等）。

---

## 7. CEF 窗口无法用 PrintWindow 截图（全黑）

**现象**
`PrintWindow(hwnd, hdc, PW_RENDERFULLCONTENT)` 返回 `False`，得到纯黑图；
即使加了 `--disable-gpu` 仍然全黑。全屏截屏又受"窗口抢不到前台"限制。

**结论与替代方案**
CEF 自绘窗口不走 GDI 绘制路径，`PrintWindow` 不可靠。可靠做法：
1. **让页面自报**：页面内 `console.log(...)`，native 侧在
   `CefDisplayHandler::OnConsoleMessage` 里转进 stdout。既能证明脚本执行，
   又能取到 `window.innerWidth`、`document.body.clientWidth` 等真实布局值；
2. 需要像素级验证时，改用 CEF 离屏渲染（`windowless_rendering_enabled`）自行取帧。

**适用范围**
所有需要自动化验证 CEF 界面渲染结果的场景。

---

## 8. 编译突然报找不到 `windows.h` / `crtdbg.h`：Windows SDK 被清空（离线恢复）

**现象**
项目之前编译得好好的，某次开始所有目标都失败：
```
fatal error C1083: 无法打开包括文件: "windows.h": No such file or directory
fatal error C1083: 无法打开包括文件: "crtdbg.h": No such file or directory
```
同时 `cl.exe` 本身还在（VS 完好），但：
- `C:\Program Files (x86)\Windows Kits` 整个目录不存在
- `VC\Tools\MSVC\<ver>\include` 文件数从正常约 1300 降到 243（`stdio.h`/`stdlib.h`/`stddef.h` 都没了）

**根因**
Windows SDK 头文件被整体移除（疑似清理/误删），并非代码或 CMake 配置问题。
**不要**去改 include 路径、不要删 `#include`、不要以为是自己改坏了——先按下面核实事实。

**核实命令（30 秒定位）**
```powershell
foreach($p in 'C:\Program Files (x86)\Windows Kits',
              'C:\Program Files (x86)\Windows Kits\10\Include',
              'C:\Program Files (x86)\Windows Kits\10\Include\10.0.19041.0\ucrt\crtdbg.h'){
  "{0,-6} {1}" -f (Test-Path $p), $p
}
# 交叉验证：cmd dir 与 Get-ChildItem 都数一遍，排除"只是权限看不见"
cmd /c "dir /b `"...VC\Tools\MSVC\<ver>\include`" | find /c /v `"`""
```

**修复：从 VS 安装缓存离线重装 SDK（无需联网）**
SDK 的 msi + cab 通常完整保留在 `C:\ProgramData\Package Cache` 下，
按版本目录（如 `{GUID}v10.1.19041.5609`）分组，msi 会自动在同目录找 cab：
```powershell
$pc='C:\ProgramData\Package Cache'
$msis = Get-ChildItem $pc -Filter '*.msi' -Recurse -Depth 3 |
        Where-Object { $_.DirectoryName -match 'v10\.1\.19041\.5609' }
foreach($m in $msis){
  Start-Process msiexec.exe -ArgumentList @('/i',"`"$($m.FullName)`"",'/qn','/norestart') -Wait
}
```
- 实测 71 个组件装成 68 个；失败的 3 个都是 **ARM 平台**组件，返回 `1633`（不支持该 arch），
  对 x64 构建毫无影响，**可以忽略**。
- 只装一个核心包（`Universal CRT Headers Libraries and Sources`）就能让 `crtdbg.h` 回来，
  但建议全量装，避免后续缺 `um\windows.h` 之类。
- 验证：`Test-Path '...\Windows Kits\10\Include\10.0.19041.0\ucrt\crtdbg.h'` 为 True。

**重要结论：VC 自己的 include 缺文件不一定是死路**
即使 `VC\Tools\MSVC\<ver>\include` 只剩 243 个文件（缺 `stdio.h`、`stdlib.h`、`stddef.h`），
只要 UCRT 目录有同名头文件，MSVC 的默认搜索顺序会回退到 UCRT，**编译仍可通过**
（本项目实测链接成功）。所以恢复顺序是：**先修 Windows SDK，再试编译**，
不要一看到 VC include 不全就判定必须重装 VS。

**适用范围**
任何 MSVC 工程；尤其是"昨天还能编译、今天全线 C1083"的场景。

### 8.1 二次复发：这次连安装缓存都没了（2026-12-10）

**现象**
隔天再次出现同样的 C1083 / LNK1181，但这次：
- `C:\Program Files (x86)\Windows Kits` 整个目录消失（与上次相同）
- **`C:\ProgramData\Package Cache` 里的 71 个 SDK msi 也全没了**（上次还在，这是新情况）
- 全盘搜 `crtdbg.h` 无结果
- `VC\Tools\MSVC\...\include` 仍是 243 个文件（老症状）

**结论：本地已无可用的离线恢复材料**，PITFALLS 第 8 条的 msi 批量重装方案失效。

**恢复途径（按可靠性排序）**
1. **VS Installer 的 setup.exe 修复**（本次采用，机主操作）：
   `C:\Program Files (x86)\Microsoft Visual Studio\Installer\setup.exe`
   选"修复"→ 勾上 Windows 10 SDK 组件。**耗时较长（约 10–30 分钟）**，
   期间不要反复重试编译，也不要动代码/CMake。
2. 在线安装 SDK：`winsdksetup.exe`（约 1.3 MB 引导器，会联网拉 ~1 GB）。
3. 从其他同版本机器直接拷贝 `Windows Kits` 与 `VC\Tools\MSVC\...\include`。

**诊断口诀（30 秒判断是否又复发）**
```powershell
foreach($p in 'C:\Program Files (x86)\Windows Kits',
              'C:\Program Files (x86)\Windows Kits\10\Include\10.0.19041.0\ucrt\crtdbg.h',
              'C:\Program Files (x86)\Windows Kits\10\Lib\10.0.19041.0\um\x64\kernel32.lib'){
  "{0,-6} {1}" -f (Test-Path $p), $p
}
(Get-ChildItem 'C:\ProgramData\Package Cache' -Filter '*.msi' -Recurse -Depth 4).Count
```
**三个都 False + msi 计数 0 = 彻底没了，等机主修，别自己折腾。**

**教训**
这类"整目录消失"不是构建配置问题，是**环境级的反复损坏**。
每次出现先跑上面的口诀（30 秒），而不是先去读编译错误怀疑代码。
另外：**Package Cache 不该被当作可靠备份**——它会被清理。

---

## 9. 控制台中文输出：`chcp 65001` 有害、`std::wcout` 会丢字

**现象**
- 本机 `chcp 65001` 切到 UTF-8 代码页后，`echo !` 直接报
  `The system cannot write to the specified device.`（连 ASCII 感叹号都写不出去）
- 退回 `chcp 936` 后 `echo "你好!"` 正常
- 那么程序若在 936 下直接输出 UTF-8 字节，中文必然乱码
- 改用 `std::wcout` 也不行：实测 `std::wcout << L"wide-cjk-中文"` 写进重定向文件后
  只剩 `wide-cjk-`，**中文被静默丢弃**（默认 "C" locale 无法把宽字符转到窄流，失败不报错）

**根因**
1. Win7 的 conhost 在 UTF-8 代码页（65001）下有写入缺陷，不只是中文，某些 ASCII 也会失败。
2. `std::wcout` 依赖 locale 的 codecvt 做宽→窄转换，未设置 locale 时非 ASCII 字符转换失败后
   被丢弃，且不抛异常。

**修法：按输出目标分两条路，不用 chcp、不用 wcout**
```cpp
HANDLE h = GetStdHandle(STD_OUTPUT_HANDLE);
DWORD mode = 0;
if (GetConsoleMode(h, &mode)) {
  // 真实控制台：UTF-8 -> UTF-16，用 WriteConsoleW 直接写 Unicode，绕过代码页
  // 注意必须自己补 "\r\n"（LF 不足以换行）
  WriteConsoleW(h, wide.c_str(), (DWORD)wide.size(), &written, nullptr);
} else {
  // 被重定向（管道/文件）：写 UTF-8 字节，保证日志采集与 grep/工具链正常
  std::cout << utf8 << '\n';
}
```
- 控制台得到正确的 Unicode 显示（受字体影响，但不受代码页影响）
- 重定向仍是 UTF-8，日志文件和管道解析都不受影响
- **日志文件本身始终 UTF-8**（用 `std::ofstream` + `std::filesystem::u8path` 打开，兼容中文路径）

**附带结论**
- 判断"是否真控制台"用 `GetConsoleMode(h, &mode)`，比 `_isatty` 在 Windows 上更准确
- 本项目内部字符串统一 UTF-8，因此**坚持窄字节流**（`std::cout`），宽字符只在写控制台那一刻临时转换

**适用范围**
所有 Windows 控制台程序，尤其需要同时支持"控制台直看"和"重定向采集"的工具。

---

## 10. 执行通道失效：pwsh 全线 exit 1、Node `spawn` 管道 EPERM

**现象**
- DSH 的 pwsh 工具**连 `echo ok` 都返回 `exit code 1` 且无任何输出**。
  前台、后台、`Start-Process`、最简单的内置命令都一样；重试多次不复原。
  期间此前同一会话的大量 pwsh 命令都正常，属于**中途劣化**。
- 同一环境下，Node 脚本 `spawn(child, [], { stdio: 'pipe' })` 会失败（EPERM），
  因为受限模式下**程序不能打开命名管道**。

**根因**
1. pwsh 通道在跑了大量复杂脚本后进入不可用状态（具体触发点未定位，
   怀疑与并发句柄、`Start-Process` + 重定向句柄累积有关）。这是**环境级故障**，
   不是脚本语法问题——同一个 `echo` 都会失败。
2. Node 的 `child_process` 默认 `stdio: 'pipe'` / `'inherit'` 依赖管道，
   在受限模式下被拒绝。缓存的既有结论是 `stdio:'ignore'` 可用、`'pipe'` 不可用。

**修法 / 规避**
1. **文件工具（read/write/edit/glob/grep）不受影响**，pwsh 挂掉时仍可继续做代码工作
   ——不要因为 shell 不可用就停下所有进展。
2. Node 里让子进程**直接写文件描述符**，绕开管道：
```js
const fd = fs.openSync(logPath, 'w');
spawn(exe, args, { stdio: ['ignore', fd, fd] });   // 不要用 'pipe'
```
   脚本自己的结论也 `fs.writeFileSync` 到文件，由调用方读取，
   这样**整条链路不经过任何管道**，在受限环境下稳定。
3. 判断 pwsh 是"偶发失败"还是"整体失效"：用最简命令（`echo ok`）探测，
   若最简命令也连续失败 3 次以上，判定为整体失效，**不要再堆复杂命令试探**。
4. 恢复：重启 DSH 会话。

**教训**
"命令失败"要先区分**是命令错还是通道坏**。判据很便宜：跑一个 `echo`。
本次我先怀疑脚本语法/引号嵌套，浪费了多轮；正确顺序是先探通道。

**适用范围**
所有依赖 shell 执行通道的自动化流程；尤其是长时间、高频调用 shell 的会话。

---

## 11. 客户端拆 DLL 实战：三个必踩的坑（v1 历史；文件名/布局为旧态）

> 本节是 v1 拆分时期（旧布局：`XY.*.dll` 与 exe 同级）的记录，`XY.Main.dll` 等旧名与路径**不是 v2 现行布局**。v2（S7）已改名为 `XingYu.*.dll` 并移入 `XYLData/bin/`，`XYL.exe` 改为动态加载；现行布局/加载链见 `docs/CLIENT-LAYOUT.md` v2。以下现象与根因（导出宏/import lib/CRT/CEF 边界等）仍具参考价值。

### 11.1 DLL 没生成 `.lib` → `LNK1181`

**现象**
`XY.Main.dll` 编译成功（240 KB），但链接 exe 时报
`LNK1181: 无法打开输入文件 "src\main\XY.Main.lib"`。
对比发现其它四个模块都有 `.lib`，唯独它没有。

**根因**
DLL 里的入口函数没加导出宏：
```cpp
extern "C" int xylmain_run(void*) { ... }          // 没有 __declspec(dllexport)
```
MSVC 因此不生成 import library。仅"编译成功"完全不能说明导出生效。

**修法**
```cpp
#define XY_MODULE_MAIN
#define XYL_SHARED_BUILD
#include "../shared/xyl_export.h"
...
extern "C" XYMAIN_API int xylmain_run(void*) { ... }
```

**判据（比看代码快）**
构建后 `Get-ChildItem build -Filter "<模块>.lib"`，**没有 .lib 就是没导出**，
不要先去怀疑 CMake 的输出目录配置。

### 11.2 `xyjson_size` 只处理数组 → assets 被判定为空

**现象**
端到端全部 10 项 PASS、MC 也进了主菜单，但日志里是：
```
assets 就绪：复用 0，新下载 0，失败 0      ← 之前一直是「复用 3600」
```
**功能"看起来正常"**（因为资源文件本来就躺在磁盘上），只有全新机器才会暴露：
一个资源都不会下载。

**根因**
自实现 JSON 的 `xyjson_size()` 我写成了"只对 Array 返回元素数"，
而 Mojang asset index 的 `objects` 是 **Object**（键是资源名）→ 静默返回 0。

**修法**
```cpp
if (v->type == Array)  return items.size();
if (v->type == Object) return members.size();   // 对象也要能取"大小"
```

**教训**
"零错误 + 功能可用"不等于正确。**要盯日志里的数量指标**（复用数、下载数、总条数），
它们比 PASS/FAIL 更能发现静默降级。这类 bug 只在空环境下爆，本地复现不了。

### 11.3 `Start-Process` 起的子进程会随 pwsh 退出被杀

**现象**
用 `Start-Process node script` + `Start-Sleep 125` 跑端到端，结果文件只写到
"等待 105s" 就停住；检查发现 node / 被测进程全部消失。

**根因**
DSH 的 pwsh 工具把子进程放在 job 里，pwsh 退出（或异常）时连带清理，
所以"后台启动 + 稍后读文件"的模式不可靠。

**修法**
让 pwsh **前台阻塞**到子进程结束：
```powershell
& $node 'script.mjs'      # 不要 Start-Process
```
配合脚本自身"把结论写文件"，即使 stdout 捕获受限也能拿到结果。

**适用范围**
所有用 DSH pwsh 工具启动长任务（>30s）的场景。

---

## 12. 内嵌运行时包（RCDATA 101 / rc.zip）：构建与首次解包

> 2026-12-30 内嵌 bin 增量的经验/约束。**构建与静态核对**已做；**真实缺 bin 首次解包尚未执行**（留给用户/独立验证），下列不称运行期已验证。

### 12.1 大 RCDATA 不走 rc.exe + link.exe，改用链接后 UpdateResource 注入

**设计取舍（源码注释口径）**
运行库包（约 111MB 的 deflate ZIP）作为资源直接走 rc.exe + link.exe 体积/耗时都不合适。现行实现：`cmake/xyl_pack_bin.cmake` 把 `XYLData/bin` 打成 `build/xyl_rc/rc.zip`（deflate ZIP32；当前 30 条目 = bin 根 28 文件 + `locales` 2 个 pak，含插件运行时 `pkhost.exe`/`XingYu.Plugin.System.dll`），再由 `tools/xyl_resource_inject.cpp` 用 `UpdateResourceW` 写入 `XYL.exe` 的 RCDATA 101（type 10）；构建收尾的 `xyl_rc_embed`（自定义目标，不是 `POST_BUILD` 命令）调用 `cmake/xyl_pack_inject.cmake` 完成打包+注入，并用 `xyl_resource_inject.exe --check` 校验资源存在且以 `PK` 开头。

**未确认**：本机是否曾因大资源走 rc+link 失败/超时没有留存记录；这里记录的是现有实现与注释依据，不把“必然失败”写成事实。

**注意**
- `rc.zip` 只含 `XYLData/bin` 的文件（相对 bin 根、无 `bin/` 前缀）；`WebUI`/`Tools`/`Config`/`.minecraft` 不在包内，所以当前**不是完整单文件分发**。
- 产物同时保留 `XYLData/bin`（当前 bin 根 28 文件 + `locales` 2 个 pak）；`XYL.exe` 只在 `bin` 目录不存在时解包，已存在则**不校验/不覆盖/不删除**；若 bin 已损坏或不完整，自动解包不会修复，需要重新安装/解压或先移除该目录再启动（运行期路径未实测）。
- 解包发生在 `wWinMain` 的 `SetDllDirectoryW`/`LoadLibraryExW` 之前，因此 `XYLData/bin` 缺失时连只读 CLI（`--version` 等）也会先写 `XYLData/bin`；只有 bin 已存在时“CLI 不写运行数据”才成立。

### 12.2 指纹只含“名字 + 大小 + mtime”，可能漏重打/漏注入（未确认）

`cmake/xyl_pack_inject.cmake` 用 `bin` 内文件的名字、大小、mtime（UTC）生成指纹：指纹变化才重打 `rc.zip`。注入判定还看 `build/xyl_rc/injected.stamp`、`XYL.exe` 是否小于 10MB、`rc.zip` 是否比 stamp 新。

因此以下场景**可能**漏重打/漏注入（未复现，标注未确认）：文件被替换为同大小同 mtime、极端时间戳；或 `XYL.exe` 被替换成 >10MB 的未注入版本而 stamp 又比 `rc.zip` 新。遇到“改了 bin 但内嵌资源没变/内嵌资源不见了”，先排除指纹误判；文档层建议用 `build.cmd clean` 重建或检查/删除 `build/xyl_rc` 后重构建（不要在不确认的情况下删除用户 `XYLData`/`.minecraft`）。

### 12.3 zlib 目录不要裁剪：保留 LICENSE 与完整头文件

`third_party/zlib` 是 zlib 1.3.1 的**完整分发**，`XYL.exe` 以 `/MT` 静态链接（`xyl_zlib` 只编清单中的 .c，不产生运行时 DLL）。不要为了“只编 10 个 .c”而删掉 `LICENSE`、`ChangeLog`、`README`、`gzguts.h`、`zconf.h` 等未被直接编译的文件——许可证与来源记录必须保留，后续维护/重新生成也依赖完整目录。许可证文本见 `third_party/zlib/LICENSE`。
