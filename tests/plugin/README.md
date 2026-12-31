# tests/plugin — 插件运行时嵌入验收（无 CEF）

本目录是 XYL 客户端插件运行时"嵌入路径"的独立验收宿主。源码 `embed_smoke.c` 已由**根 CMake** 的 `plugin_embed_smoke` 目标构建（`build.cmd` 会一并构建，也可单目标构建）；测试产物只进 `build/plugin-tests`，不进 `build/out`、不进 `rc.zip`。`pkmgr` 不移植、不参与本验收。`enable_ctl=0` 只关闭 ctl 控制管道；Manager 与每个 `pkhost.exe` 之间仍通过 `\\.\pipe\pluginkit.<session>.<pluginId>` 数据管道通信（日志可见"管道已连接"，`ready` 状态也来自该数据管道），该数据管道由运行时内部使用，本宿主不直接创建或连接它。另覆盖直接 C ABI：`hello.capi.info` 的 os_abi/json_abi/json_ok/json_key 字段，以及给出可选 `xyl_root`（设置 `XYL_ROOT_DIR`）时的 `exe_dir`/`config_dir` 断言。

| 文件 | 作用 |
|---|---|
| `embed_smoke.c` | 纯 C 验收宿主（基于 PluginKit `tests/embed_smoke.c` 改写：每进程唯一 session、`add`、`kv.roundtrip`、字段级断言、显式 W 版 Toolhelp 统计） |
| `README.md` | 本文件：构建/运行方式、覆盖范围、未覆盖项、验证记录 |

## 验收目标

只链 `XingYu.Plugin.System`（**不链 CEF**）、`enable_ctl = 0`、`log_dir = NULL`，证明插件运行时作为一个库被嵌入宿主后：

1. `PkEmbedApiVersion()` 与头文件 `PK_EMBED_API_VERSION` 一致；
2. `PkEmbedCreate` + `PkEmbedStart` 成功（`auto_start=1`，创建阶段即拉起插件）；
3. 不依赖/不创建 ctl 控制管道（每插件数据管道仍由运行时内部使用），`PkEmbedList` 能看到 `hello` 进入 `ready`，且存在 `pkhost.exe` 子进程；
4. `PkEmbedCall("hello","echo","text=embed-hi")` 回传该文本；
5. `PkEmbedCall("hello","add","a=3;b=4")` 回传 `sum=7`；
6. `PkEmbedCall("hello","kv.roundtrip",...)` 写入后回读一致（`roundtrip=true`）；
7. 小缓冲触发 `PK_EMBED_NEED_BUFFER` 且 `out_need` 被填充；
8. `PkEmbedStatus("hello")` 为 `ready`，未知 id 返回 `PK_E_NOT_FOUND`；
9. `PkEmbedStop` 后 `PkEmbedIsStarted()==0`，`PkEmbedDestroy` 置空句柄；
10. 退出前 5 秒内，本进程直属的 `pkhost.exe` 子进程数为 0（无残留）；
11. `PkEmbedCall("hello","capi.info","")` 返回扁平字段并断言 `os_abi=1`、`json_abi=1`、`json_ok=1`、`json_key=xyl`（hello 的固定 JSON 取 hello 字段，值为 `xyl`）；
12. 若给出 `xyl_root`（必须在 `PkEmbedCreate` 之前用 `SetEnvironmentVariableW(L"XYL_ROOT_DIR", ...)` 设置，由 pkhost/hello 继承），`exe_dir` 等于该 root、`config_dir` 以该 root 开头。

**不启动 CEF、不启动 XYL.exe / 服务端 / GUI；不创建 ctl 控制管道（每插件数据管道仍由运行时内部使用，pkmgr 不参与）。** 本宿主只做进程内嵌插件调用。

## 构建（根 CMake 目标）

XYL 当前集成事实（`CMakeLists.txt`）：

- 选项 `XYL_BUILD_PLUGIN_TESTS`，**默认 ON**；设为 OFF 可关闭测试目标。
- 目标 `plugin_embed_smoke`：源 `tests/plugin/embed_smoke.c`；C99；`/MT`；`/W3 /utf-8`；宏 `_CRT_SECURE_NO_WARNINGS UNICODE _UNICODE NOMINMAX WIN32_LEAN_AND_MEAN`；include 目录 `sdk/plugin/include`；链接 `XingYu.Plugin.System` + 系统库 `advapi32 psapi user32 shell32`；依赖 `plugin_hello`、`pkhost`、`XingYu.Plugin.System`。
- 输出目录 `build/plugin-tests/`：`plugin_embed_smoke.exe`。运行时与样例插件由根 CMake 的 `xyl_plugin_test_stage`（ALL 目标，**每次构建都执行**，依赖 `plugin_embed_smoke`/`pkhost`/`plugin_hello`/`XingYu.Plugin.System`）复制到同目录；不用 POST_BUILD，避免只重建 pkhost/hello 而 smoke 未重链时 staging 不刷新、测试跑旧副本。复制内容：
  - `build/plugin-tests/XingYu.Plugin.System.dll`（实现 PkEmbed* C ABI 的运行时 DLL；导入库为 `build/plugin/lib/XingYu.Plugin.System.lib`）
  - `build/plugin-tests/pkhost.exe`（每插件一个的宿主进程，来自 `build/out/XYLData/bin/`）
  - `build/plugin-tests/plugins/`（由 `build/plugin-samples/plugins/` 复制而来，含样例 `hello/plugin.ini` + `hello/hello.dll`）
- 样例插件 `hello` 由 `plugin_hello` 目标构建到 `build/plugin-samples/plugins/hello/`；生产布局中运行时位于 `build/out/XYLData/bin/`（`pkhost.exe`、`XingYu.Plugin.System.dll`），`build/out/XYLData/Plugins/` 为空预留目录，不在本测试中使用。

构建方式（在已配置好的 XYL 构建目录；需要 vcvars64/Ninja 环境，`build.cmd` 会自动准备）：

```cmd
cmake --build build --target plugin_embed_smoke
```

或直接 `build.cmd`（会构建全部客户端目标，包括本测试目标）。构建以根 `CMakeLists.txt` 的 `plugin_embed_smoke` 定义为唯一口径（include `sdk/plugin/include`，链接 `XingYu.Plugin.System`）。

## 运行

```cmd
cd build\plugin-tests
rem 不设 xyl_root：20 项 check（原有 15 项 + capi.info 5 项）
.\plugin_embed_smoke.exe plugins
rem 设 xyl_root（第三参数/第二位置参数见下）：22 项 check
.\plugin_embed_smoke.exe plugins ..\out
rem 显式 host_path + xyl_root（host_path 可为 "" 以跳过）
.\plugin_embed_smoke.exe plugins .\pkhost.exe ..\out
```

- 参数：`plugin_embed_smoke.exe <plugin_dir> [host_path] [xyl_root]`；`plugins` 即 `build/plugin-tests/plugins`（含 `hello/`）。
  - 兼容只给两个参数：第二个位置参数若为 `*.exe` 或已存在的文件，按旧用法当 `host_path`；否则（如 `..\out`，且非文件）当 `xyl_root`。因此 `plugin_embed_smoke.exe plugins ..\out` 会设置 `XYL_ROOT_DIR=..\out`；要同时传 host_path 与 xyl_root 用三个参数（`plugins "" ..\out` 可跳过 host_path）。
  - `host_path` 可省略（默认使用 exe 同目录的 `pkhost.exe`）；若把 exe 移到别处，需把 `XingYu.Plugin.System.dll`、`pkhost.exe` 放在其旁，或显式传入 `pkhost.exe` 绝对路径。
  - `xyl_root` 仅在 `PkEmbedCreate` 之前以宽字符写入 `XYL_ROOT_DIR`，由 `pkhost.exe`/hello 继承；相对路径按原样传入，运行时只去掉尾部斜杠（本宿主断言时同样忽略大小写与尾斜杠）；`config_dir` 形如 `<root>\XYLData\Config`，断言以其开头。不传时恢复原行为（不设置该环境变量）。
- 退出码：`0` 全部通过；`1` 至少一项断言失败；`2` 用法错误 / API 版本不匹配 / `PkEmbedCreate` 失败。
- 运行前可用 `tasklist /FI "IMAGENAME eq pkhost.exe"` 确认无上一轮残留；本宿主 session 为 `xyl-embedsmoke-<pid>`，避免与其它实例的管道/会话冲突，但残留子进程可能干扰"无残留"断言。输出中的 `(no ctl pipe)` 仅表示不创建 ctl 控制管道，不代表不使用每插件数据管道。
- 若运行时的子进程镜像不叫 `pkhost.exe`，需以 `/DPKHOST_EXE_NAME=\"实际名字.exe\"` 重新编译本测试目标（默认 `"pkhost.exe"`，宏值始终为窄串）；否则"子进程存在/无残留"断言会失准。当前 XYL 运行时使用 `pkhost.exe`，目标按默认构建。
- 预期输出骨架（每项一行 `PASS/FAIL`）：
  ```
  [1] API version handshake
    PASS  api=1
  [2] create + start (enable_ctl=0, log_dir=NULL, session=xyl-embedsmoke-<pid>)
    PASS  config: enable_ctl=0 and log_dir=NULL
    PASS  PkEmbedCreate
    PASS  PkEmbedStart
  [3] wait for hello to reach ready (no ctl pipe)
    PASS  hello reached ready
    PASS  pkhost.exe child process exists
  [4] PkEmbedCall hello.echo
    ... PASS  echo returned the text
  [5] PkEmbedCall hello.add
    ... PASS  add returned sum=7
  [6] PkEmbedCall hello.kv.roundtrip
    ... PASS  kv.roundtrip read back the written value
  [7] PK_EMBED_NEED_BUFFER path (4-byte buffer)
    PASS  NEED_BUFFER + out_need filled
  [8] PkEmbedStatus hello / unknown id
    ... PASS  status shows ready
    PASS  unknown id returns PK_E_NOT_FOUND
  [9] PkEmbedCall hello.capi.info (direct C ABI)
    ... PASS  capi.info call succeeded
    ... PASS  capi.info os_abi=1
    ... PASS  capi.info json_abi=1
    ... PASS  capi.info json_ok=1
    ... PASS  capi.info json_key=xyl
    （给出 xyl_root 时另有两行：
      PASS  capi.info exe_dir equals xyl_root
      PASS  capi.info config_dir starts with xyl_root）
  [10] stop + destroy
    PASS  PkEmbedStop
    PASS  IsStarted()==0 after stop
    PASS  PkEmbedDestroy nulled the handle
  [11] no pkhost.exe left behind
    PASS  no orphan pkhost.exe after destroy

  RESULT: ALL PASSED (20 checks, 0 failed)        # 不传 xyl_root
  RESULT: ALL PASSED (22 checks, 0 failed)        # 传了 xyl_root
  ```
  （API 握手单独打印 `PASS api=...`，不计入 check 数；`pid`/`uptimeMs`/`exe_dir` 等运行时值每次不同。）

## 覆盖与缺口

**已覆盖**：API 版本；(enable_ctl=0, log_dir=NULL) 配置断言；Create/Start；hello ready 轮询（15s）；直属 pkhost 子进程存在；echo 字段级匹配；add 字段级匹配（避免 `sum=7` 误匹配 `sum=70`）；kv.roundtrip 回读（每进程唯一 key/value）；4 字节缓冲的 NEED_BUFFER + out_need；Status ready；未知 id 的 `PK_E_NOT_FOUND`；Stop/IsStarted/Destroy；退出后 5s 内无直属残留 pkhost；`capi.info` 的 os_abi/json_abi/json_ok/json_key；给出 `xyl_root` 时 `exe_dir` 全等与 `config_dir` 前缀。

**未覆盖 / 边界**：
- 本宿主只验证嵌入式 C ABI 的最小路径，不覆盖 CEF/UI/游戏启动/服务端联调。
- 未覆盖：CEF 插件、ctl 控制管道（`enable_ctl=0` 已关闭；每插件数据管道仍由运行时内部使用，不在本宿主断言范围）、日志落盘（`log_dir` 非空）、崩溃/自动重启、task/event、多实例并发、`PkEmbedList`/`PkEmbedStatus` 的 NEED_BUFFER 路径、重启后的 kv 持久性。
- `capi.info` 断言依赖 hello 样例提供该方法；`XYL_ROOT_DIR` 路径比较只做大小写不敏感与尾斜杠忽略（相对 root 仍按相对字符串比较，不做 `..` 规范化）；未验证 JSON 内容本身，只验证 hello 返回的 `json_ok`/`json_key` 字段。
- "无残留"只统计**本进程直属**且进程名等于 `PKHOST_EXE_NAME` 的子进程（沿用基线口径）；若运行时改为经中间进程派生、或子进程改名，需要同步调整宏/统计口径（已留宏，不改逻辑）。
- kv.roundtrip 会在 hello 的 KV 存储中留下唯一 key `xyl-embedsmoke-kv-<pid>`（无删除 RPC）；如需彻底清理，手工删除该插件的 KV 数据。
- 固定超时：ready 15s、无残留等待 5s、RPC 默认 8s（`cfg.rpc_timeout_ms`）；慢机器上可改源码常量。

## 验证记录（2026-12-30 / 2026-12-31）

- 源文件仅包含 `windows.h`/`tlhelp32.h`/标准 C 头（含 `wchar.h`）/`pk_embed.h`；无 CEF 头、无 `XYL.exe` 启动代码。
- 语法自检（不生成 obj/exe）：VS2019 BuildTools x64 `cl /nologo /TC /Zs /W4 /utf-8` + XYL `sdk/plugin/include` + Windows SDK 10.0.19041，**不加** `UNICODE` 与**加** `/DUNICODE /D_UNICODE` 两种模式均 **exit 0、无 warning**。
- **UNICODE 修复（进程名比较）**：原实现用未加后缀的 `PROCESSENTRY32`/`Process32First`（在目标定义 `UNICODE/_UNICODE` 时展开为 W 版），却用窄串 `_stricmp(pe.szExeFile, PKHOST_EXE_NAME)`，只比较首字节导致 `[3] pkhost.exe child process exists` 假失败。现固定使用 `PROCESSENTRY32W`/`Process32FirstW`/`Process32NextW` + `_wcsicmp`，并用 `MultiByteToWideChar(CP_UTF8)` 把始终为窄串的 `PKHOST_EXE_NAME` 转宽；行为不再依赖 `UNICODE` 宏开/关。其余断言未改。
- 构建与运行（真实 XYL 插件运行时，`build` 目录，2026-12-30）：`cmake --build build --target plugin_embed_smoke` **exit 0**；`cd build\plugin-tests && .\plugin_embed_smoke.exe plugins` → 原有 15 个 check 全部 PASS（第 [3] 项 `pkhost.exe child process exists` PASS，后续 echo/add/kv/NEED_BUFFER/Status/Stop/Destroy/无残留均 PASS），`RESULT: ALL PASSED (15 checks, 0 failed)`，退出码 0，结束后无 `pkhost.exe` 残留。
- **直接 C ABI / `XYL_ROOT_DIR` 扩展与实测（2026-12-31 12:58 构建后）**：新增 `capi.info` 5 项断言与可选 `xyl_root` 的 2 项断言；本文件已通过 UNICODE 开/关两种 `cl /TC /Zs /W4` 语法自检（exit 0、无 warning）。该次构建产出 `plugin_embed_smoke.exe` 后实际运行：`build\plugin-tests\plugin_embed_smoke.exe plugins ..\out` → `RESULT: ALL PASSED (22 checks, 0 failed)`，exit 0（不传 root 时按断言为 20 checks；`..\out` 作为 `xyl_root` 时为 22 checks）。
