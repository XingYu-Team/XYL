# Troubleshooting

按症状查。带 ⚠️ 的是**本项目实际踩过**的坑，不是猜测。

---

## 服务端起不来 / 日志空白

⚠️ **`DOTNET_ROOT` 没设**。apphost 会打印 `You must install .NET to run this application` 然后退出，
日志一片空白——**不是代码问题**。

```bat
set DOTNET_ROOT=D:\Backup\dotnet
build-server-cs\out\xyl_server.exe
```

---

## 浏览器打不开 https 端口：`ERR_SSL_VERSION_OR_CIPHER_MISMATCH`

⚠️ 这是 Win7 上最容易踩的坑。

- **现象**：`https://127.0.0.1:7011` 显示"此网站无法提供安全连接 / 客户端和服务器不支持一般 SSL 协议版本或加密套件"
- **根因**：Kestrel 未指定协议时，Win7 SChannel **会挑 TLS 1.0** 协商；而现代浏览器已彻底移除 TLS 1.0/1.1
  （注意：客户端强制 TLS 1.2 也会失败，因为当时**服务端只肯给 1.0**，看起来像"SChannel 不支持 TLS 1.2"，其实不是）
- **现状**：本服务端已**默认把 HTTPS 限定为 TLS 1.2**。确认三件事：
  1. 启动日志有 `HTTPS 已启用 ... 协议 仅 TLS 1.2`
  2. 紧接着有 `HTTPS 自检通过：本机可用 Tls12`
  3. `/admin/security` 的 `tls` 与 `https-protocol` 均为 `ok`
- 修复后实测协商：`TLSv1.2 / ECDHE-RSA-AES256-SHA384`，Chromium 内核可正常访问

---

## 构建卡住不动（CPU 个位数、长时间无输出）

⚠️ 残留的 Roslyn 编译器服务（`VBCSCompiler`）卡死。杀掉它，或构建时加 `-p:UseSharedCompilation=false`：

```powershell
Get-Process VBCSCompiler | Stop-Process -Force
dotnet publish src\server-cs\XylServer.csproj -c Release -o build-server-cs\out -p:UseSharedCompilation=false
```

---

## 构建报"文件被锁定"

⚠️ `xyl_server.exe` 正在运行。先 `taskkill /F /IM xyl_server.exe /T` 再构建。

---

## 偶发 `Fatal error. Internal CLR error. (0x80131506)`

⚠️ 这台机器（Win7）的已知环境问题，与代码无关。`build-server-cs.cmd` 已内置重试 3 次。

---

## 控制台中文乱码 / `chcp 65001` 之后连 echo 都报错

⚠️ Win7 上 `chcp 65001` 有缺陷：切过去后连 `echo` 都报 "The system cannot write to the specified device"。

- 服务端**不要**设 `Console.OutputEncoding`：.NET 在真实控制台下本来就以 Unicode 写控制台，
  重定向到文件时也写 UTF-8 字节，都不需要代码页配合。
- 启动器的日志模块对真实控制台走 `WriteConsoleW`、对重定向走 UTF-8 字节，两条通道分开处理。

---

## 游戏启动后一闪而过，面板毫无反应

已修（第 4 轮）。现在 `xyl_launch.cpp` 把进程句柄交给独立的 `ProcessWatcher` 线程，
退出码带中文解释推给页面（`window.__xylGameExit`），例如：

```
游戏异常退出：0xC0000005（访问冲突），请查看上方日志
```

常见退出码：`0xC0000005` 访问冲突 / `0xC0000135` 缺少 DLL / `0xC00000FD` 栈溢出 / `1` 一般错误。

---

## 明确"正在准备版本"卡很久

分两种情况：

1. **正常**：首次安装 `client.jar`(23MB) + libraries + 3600 个 asset，确实要几分钟。
   日志会滚动出现下载条目；面板显示"正在准备/启动中"。
2. **异常**：半开 TCP / IE 代理失效导致下载不返回。第 5 轮已给 WinINet 加了三档超时 +
   总时限兜底，超时会写 `download timeout after N ms` 并删掉半截文件。

若再次出现"永远不动"，看日志有没有进度；没有就是网络层卡住。

---

## 点了"开始游戏"没反应，或者游戏起了两份

- **重复点击已被拦**：native 侧有 `g_launching` 原子闸门，第二次会返回
  `{"ok":false,"error":{"code":"BUSY",...}}`，日志里带"上一轮已进行 N 秒"。
- 若长时间 BUSY 不动：worker 可能真卡死了。**恢复手段是重启客户端**——刻意不做超时自动放闸，
  因为自动放闸会把"双 worker 并写 `assets/objects`"的原始缺陷重新引回来。

---

## 改了 `ui/` 却没生效

⚠️ `ui/` 是 POST_BUILD 的 `copy_directory` 复制到 `build\out\ui` 的。直接改 `ui/` 后
**必须重新构建**（或手动把文件复制过去）。

---

## 登录"随便填都能成功"

这是**设计行为**，不是漏洞：`/api/v1/auth/login` 对不存在的用户名会**自动注册**（离线服语义）。

若你不想这样，用面板的 `/admin/access` 切到 `closed`（只允许已存在账号）或 `whitelist`。

---

## 端口 7010 被占用

```powershell
Get-Process -Name xyl_server | Stop-Process -Force
```

或改 `server.json` 的 `port`（**改了要重启**），客户端设置页的服务端地址也要同步改。

---

## 客户端找不到 Java

面板的「版本设置」页有「自动探测」按钮，会列出候选（`JAVA_HOME` / `runtime/` / `ProgramFiles` / `PATH`）。
候选链按版本号从新到旧，`javaw.exe` 优先、`java.exe` 兜底。

⚠️ Win7 上**只有 Liberica JDK 17 实测可用**，标准 Temurin 17 不行。

另外启动前会按版本 JSON 的 `java_major` 做预检：低于要求的候选会跳过并记 INFO；
探测失败仍然放行（宁可让它试，也不要把游戏挡死）。

---

## 皮肤不显示

1. `/api/v1/admin/skins` 里有没有这个玩家？
2. `GET /skins/{uuid}.png` 能不能取到？（404 说明文件或 `skins.json` 不一致）
3. 玩家用的是**离线 UUID**（由用户名派生）；改名 = 换号，皮肤不会跟着走。
4. 玩家自助上传默认**关闭**，需在 `/admin/skinupload` 开启。

---

## 面板某项功能消失了

`Features.Load()` 对单个功能注册失败只打 `ERROR` 然后跳过。看启动日志里有没有
`功能 xxx 注册失败`，或用 `GET /api/v1/admin/features` 看当前实际装配数。

集成测试里有 `已装配功能数 ≥ 34` 的断言，就是为了让"功能静默消失"能被发现。
