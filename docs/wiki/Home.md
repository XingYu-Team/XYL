# XYL · Minecraft 启动器与自研 Yggdrasil 服务端

XYL 是一个**自包含的 Minecraft 外置登录方案**：一个 C++/CEF 启动器，加一个自己实现的
Yggdrasil / authlib-injector 服务端，附带一个 37 个功能的内置 Web 管理面板。

不需要 Mojang 账号，不需要第三方登录服务——账号体系、皮肤、元数据代理、管理面板全部在你自己的机器上。

---

## 它长什么样

| 部分 | 技术栈 | 产物 |
|---|---|---|
| 启动器 | C++17 + CEF 109，UI 用 HTML/CSS/JS 承载在自定义协议 `xyl-app://` 下 | `XYL.exe` + 5 个 DLL |
| 服务端 | C# / ASP.NET Core net10.0，Kestrel | `xyl_server.exe` |
| 管理面板 | 内嵌在服务端里，零外部依赖、离线可用 | `/admin` 等 40+ 页面 |

两端的连接方式：启动器把 `authlib-injector.jar` 以 `-javaagent` 形式注入 Minecraft，
指向你的服务端；服务端对外提供 `/api/yggdrasil/*` 的 Yggdrasil 协议端点。

---

## 五分钟上手

```bat
rem 服务端（先建，客户端要连它）
build-server-cs.cmd
set DOTNET_ROOT=D:\Backup\dotnet
build-server-cs\out\xyl_server.exe

rem 客户端
build.cmd
build\out\XYL.exe
```

细节见 [Getting Started](Getting-Started)，包括 Win7 上的工具链要求。

---

## 文档导航

- **[Getting Started](Getting-Started)** —— 构建、运行、目录布局、Win7 注意事项
- **[Client](Client)** —— 启动器架构、模块拆分、`/xyl/*` 命令、UI 五区
- **[Server](Server)** —— 服务端结构、`server.json` 全部配置项
- **[Panel Features](Panel-Features)** —— 37 个面板功能索引（按用途分组）
- **[API](API)** —— 对外协议：`/api/v1/*` 与 Yggdrasil `/api/yggdrasil/*`
- **[Security & Deployment](Security-and-Deployment)** —— 密码哈希、TLS、反向代理、自检清单
- **[Troubleshooting](Troubleshooting)** —— 常见故障与坑（含 Win7 特有）
- **[Development](Development)** —— 如何新增一个面板功能、测试怎么写

---

## 当前状态

| 项 | 值 |
|---|---|
| 面板功能 | 37 个（反射装配，一个功能一个文件） |
| 集成测试 | 468 项断言全绿 |
| 服务端编译 | 零错误零警告 |
| 客户端编译 | `cmake --build` 零错误 |
| 目标系统 | Windows 7 SP1 x64 起（开发与验证环境就是 Win7） |

未实现/已知边界见 [Troubleshooting](Troubleshooting) 与各页末尾。

---

## 设计取舍（先说清楚，避免误会）

1. **面板不联网**：所有页面零外部资源、零 CDN、不做"检查更新"。所以离线部署不会白屏，也不会暴露部署方 IP。
2. **玩家密码沿用 `sha256(salt_hex + password)`**：为了与早期 C++ 版 `users.json` 逐位兼容。**管理员密码**则用 PBKDF2-SHA256/120k。两者强度不同，见 [Security](Security-and-Deployment)。
3. **配置改动需重启**：`server.json` 在启动时一次性加载（`private init`），没有热更新。面板里的生效配置页会明确标注哪些项改了要重启。
4. **面板只监听回环**：默认 `bind=127.0.0.1`。要对外必须先加 HTTPS 反向代理，见 [Security](Security-and-Deployment)。

---

## 开发里程碑

这套东西不是一次写成的，而是「调研 → 并行实现 → 编译 → 扩测试 → 推送」的闭环反复迭代出来的。
每一轮都先派**只读调研员**盘点"还能加什么"，有货就按每波 ≤4 个并行子智能体实现，直到调研员判定饱和。

| 指标 | 起点 | 现在 |
|---|---|---|
| 面板功能 | 12 | **37** |
| 集成测试断言 | 183 | **468**（全绿） |
| 客户端改进 | 0 | **21 项** |
| 修掉的真 bug | — | **16 个** |

本次开发会话累计调度了 **64 个子智能体**（调研 + 实现），并行开发靠的是"一个功能一个文件"的
架构——这也是 [Development](Development) 里被反复强调的那条约定。

闭环在第 5 轮由调研员判定**饱和**，理由不是"想不出来"，而是：管理员日常动作已全覆盖；
多个角度已被 2–5 个功能重复覆盖；真正卡住过的点都已修完并留了代码痕迹；
唯一还需手改 `server.json` 是明确的边界决策（配置热更新已被权衡排除）。

