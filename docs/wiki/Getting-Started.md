# Getting Started

## 环境要求

| 项 | 要求 | 说明 |
|---|---|---|
| 操作系统 | Windows 7 SP1 x64 起 | 开发与验证环境就是 Win7 SP1，更老的系统未测 |
| .NET SDK | 10.0.x | 本机在 `D:\Backup\dotnet`，**不在 PATH** |
| MSVC | Visual Studio 2019 BuildTools（14.29.x） | 提供 `cl.exe` / `cmake.exe` / `ninja.exe`，都不在 PATH |
| CEF | 109.1.18 x64（Release-only） | 需自行放置到 `CEF-109-Windows64/`，不入库（太大） |
| JDK | 17（Liberica 可用） | Win7 上只有 **Liberica JDK 17** 实测可用；标准 Temurin 17 不行 |

> CEF SDK 与 `testdata/`（含 JDK）都在 `.gitignore` 里，克隆后需要自己放。

## 构建服务端

```bat
build-server-cs.cmd
```

脚本做三件事：设 `DOTNET_ROOT` → `dotnet publish -c Release -o build-server-cs\out` → 失败自动重试 3 次。

重试不是偷懒：这台机器偶发 `Fatal error. Internal CLR error. (0x80131506)`，重试即可。

## 运行服务端

```bat
set DOTNET_ROOT=D:\Backup\dotnet
build-server-cs\out\xyl_server.exe
```

**`DOTNET_ROOT` 必须设**，否则 apphost 直接退出并打印 `You must install .NET to run this application`，
日志一片空白——这不是代码问题，别去查代码。

启动日志里应该能看到：

```
已加载 server.json: bind=127.0.0.1 port=7010 管理员凭据=hash
已装配 37 个面板功能: about, apiconsole, audit, ...
HTTPS 自检通过：本机可用 Tls12（Aes256/256 位）
xyl_server 就绪，监听 127.0.0.1:7010 与 https:7011
```

## 构建客户端

```bat
build.cmd
```

产物在 `build\out\`：

| 产物 | 作用 |
|---|---|
| `XYL.exe` | 入口壳，不含 CEF（只有 88KB） |
| `XY.Main.dll` | 窗口、`/xyl/*` 命令、启动流程、版本解析 |
| `XY.CEF.API.dll` | 唯一链接 `libcef_dll_wrapper` 的模块 |
| `XY.Core.dll` | JSON、`XY::String` |
| `XY.Logger.dll` | 分级日志 + 轮转 |
| `API.OS.dll` | 路径/配置/网络/哈希等系统能力 |
| `ui\` | 面板 UI（POST_BUILD 从 `ui/` 复制过来） |

> **改了 `ui/` 记得重新构建**：那一步是 POST_BUILD 的 `copy_directory`，直接改 `ui/` 不会反映到
> `build\out\ui`。这条坑很容易误判成"改了没生效"。

## 目录布局

```
XYL/                       源码
├─ ui/                    面板 UI（index.html / app.js / style.css）
├─ src/
│  ├─ client/             入口壳、公共头
│  ├─ main/               窗口 / 命令 / 启动 / 版本
│  ├─ cef/                CEF 装配、协议、RPC、页面自测脚本
│  ├─ core/               XY::String、JSON
│  ├─ api/                系统能力（路径/配置/HTTP/哈希）
│  ├─ logger/             日志
│  ├─ server/             早期 C++ 服务端（保留作对照）
│  └─ server-cs/          **当前服务端**（C# / ASP.NET Core）
├─ docs/                  契约与踩坑（本 Wiki 的源）
├─ third_party/           authlib-injector.jar
└─ build/、build-server-cs/   构建产物（不入库）

<exe 目录>/
├─ XYLData/Config/        client.json / server.txt / logs/
├─ XYLData/ChromiumData/  CEF profile
└─ .minecraft/            游戏根（versions / assets / libraries / instances）
```

## 首次跑通的最短路径

1. 起服务端（默认 7010）
2. 起客户端 → 登录（服务端"用户名不存在即自动注册"）
3. 选版本 → 开始游戏 → 日志里应出现 `Setting user` / `Sound engine` / `atlas/blocks.png-atlas`
4. MC 的 `authHost` 应指向 `http://127.0.0.1:7010/api/yggdrasil/authserver`

登录页的地址栏只需要填**服务端根地址**，authlib-injector 会通过 ALI 响应头自动发现 `/api/yggdrasil/` 前缀。

## 下一步

- 装好了想配置：见 [Server](Server)（`server.json` 全部字段）
- 要给别人用：**先读** [Security & Deployment](Security-and-Deployment)
- 起不来：见 [Troubleshooting](Troubleshooting)
