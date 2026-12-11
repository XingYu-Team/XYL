# 交接说明（XYL Server 面板功能）

> 最后更新：2026-12-11 · 状态：**中途暂停，等下周星期一继续**
> 目标原话：「面板加点实用功能，有多少加多少」——已交付 4 个，还剩 4 个待做。

## 1. 当前状态（已实测，不是推测）

| 项 | 状态 |
|---|---|
| 面板功能模块机制（`Features.cs` 反射装配 + 三钩子） | ✅ 完成，编译通过，`已装配 N 个面板功能` 日志正常 |
| 指标层 `Metrics.cs` / 外壳 `Shell.cs` / 共享原语 | ✅ 完成 |
| 面板 UI kit（`Panel.Css` 扩展）+ 动态导航 | ✅ 完成 |
| 原有三页 `/auth/login`、`/user`、`/admin` | ✅ 无回归（`web_panel_selftest.ps1` 全绿） |
| 仪表盘 `dashboard` | ✅ 已交付，`/admin/dashboard` 200、`/api/v1/admin/metrics` 返回真实数据 |
| 审计留痕 `audit` | ✅ 已交付，`/admin/audit` 200、能记录到 `POST /api/v1/admin/login` |
| 会话令牌 `sessions` | ✅ 已交付，`/admin/sessions` 200、`/api/v1/admin/sessions` 字段齐全 |
| 公开状态页 `status` | ✅ 已交付，`/status` 200、`/api/v1/status` 无需鉴权 |
| 实时日志 `logs` | ❌ **未做** |
| 用户管理 `users`（建号/删号/批量/CSV） | ❌ **未做** |
| 版本缓存 `cache` | ❌ **未做** |
| 安全加固 `security`（登录限流/自检/管理员改密） | ❌ **未做** |

已装配清单可用 `GET /api/v1/admin/features` 随时查；当前返回 `count: 4`。

## 2. 怎么跑起来（这一步最容易忘）

```bat
rem 构建（会 retry 3 次，规避本机偶发的 0x80131506）
build-server-cs.cmd

rem 启动：DOTNET_ROOT 必须设，否则 apphost 报 "You must install .NET to run this application"
set DOTNET_ROOT=D:\Backup\dotnet
build-server-cs\out\xyl_server.exe
```

> 2026-12-11 就踩过这个坑：漏了 `DOTNET_ROOT`，exe 直接退出、日志一片空白，**不是代码问题**。

## 3. 剩余 4 个功能的准确契约

原始任务描述在团队任务板（`task-8` logs、`task-10` users、`task-12` cache、`task-14` security，均已是 pending/未认领状态）。
完整字段级契约见上一轮派单记录，要点复述：

- **logs**：`r.LogTee` 订阅环形缓冲（2000 行）；`GET /api/v1/admin/logs?after=&level=&q=&limit=` 返回 `{seq,total,dropped,lines:[{seq,ts,level,text}]}`；`/admin/logs` 自动跟随即 1 秒轮询；下载走 `Resp.Text` + `Content-Disposition`。
- **users**：`/admin/users` 页 + `/api/v1/admin/users/list|create|delete|batch|export.csv`；删除必须要求 `confirm == 用户名`，批量删除要求 `confirm == "DELETE"`（服务端校验，不能只靠前端）。
- **cache**：`/admin/cache` 页 + `GET /api/v1/admin/cache`、`POST .../warm`（≤10 个 id）、`POST .../delete`（单条或 `{all:true,confirm:"DELETE"}`）；**绝不删 `version_manifest.json`**。
- **security**：`r.Pre` 钩子对 `/api/v1/auth/login`、`/api/v1/admin/login`、`/api/v1/yggdrasil/authserver/authenticate`、`/api/v1/user/password` 做失败限流（429 + `Retry-After`），失败计数用 `ctx.Response.OnCompleted` 在请求结束后更新；`/admin/security` 页含自检清单 + 管理员改密（用已就绪的 `AdminAuth.ChangePassword`）。

## 4. 集成测试（已写好，还没跑全）

```bat
node .scratch\panel-selftest.mjs http://127.0.0.1:7010 adminpw-test
```

覆盖 12 组断言：8 个功能页 200+ALI、功能清单、metrics 字段、logs 增量/过滤/下载、users 增删/CSV、sessions 前缀吊销、audit 留痕+CSV、cache 危险操作保护、公开状态页不泄露敏感字段、限流 429、管理员改密与恢复、清理测试用户。
**当前会因为 4 个功能缺失而红**——等它们补齐后再跑；脚本自己会把管理员密码改回原值、清理测试用户。

## 5. 需要留意的坑

1. **`server.json` 里管理员密码仍是测试值 `adminpw-test`**（在 `build-server-cs\out\server.json`），上线前必须改。
2. 面板安全欠账未动：管理员密码明文存 `server.json`、无 TLS、管理员令牌存 `localStorage`。这就是 `security` 那项要解决的（至少把限流和自检补上）。
3. **DSH 进程意外 quit，把 8 个并行子智能体一起带走了**（根因已查明：有人用 DSH 访问了 `chrome://quit`——
   这是 Chromium 的"退出浏览器"特权 URL，导航过去即退出浏览器进程，宿主进程随之被杀。
   与项目代码无关，也不是并行机制不可靠）：
   崩溃时只有 4 个已经写完落盘（dashboard / audit / sessions / status 共 4 个 `.cs`，共 ~90KB），
   另外 4 个（logs / users / cache / security）在"准备写入"阶段进程就没了，所以没留下任何错误信息。
   两条可复用经验：
   - **诊断顺序**：一批任务"同时失败且都停在同一步、又没有任何报错"时，先查**宿主进程是否整体崩了**，
     不要急着归因为"某个工具/机制不可靠"——个体的失败不会这么整齐。
   - **写法**：子智能体应当**尽早落盘、分批提交**（写完一个文件先存，再写下一个），
     这样即使宿主中途崩溃，已完成的成果也能保住；这次 4/8 能活下来正是因为在崩溃前已经写出去了。
4. 已交付的 4 个功能**只做了冒烟验证**（页面 200 + 接口字段对），HTML/JS 没有逐行审查，也没在真浏览器里点过。
5. `GET /` 是 200 + meta refresh 到面板（不是 302），ALI 头只加在 HTML 页，JSON 响应不加。

## 6. 相关文件

- `src/server-cs/Features.cs` — 功能注册/分发/钩子骨架
- `src/server-cs/Metrics.cs` — 请求指标
- `src/server-cs/Shell.cs` — 页面外壳与格式化
- `src/server-cs/FeatureDashboard.cs` / `FeatureAudit.cs` / `FeatureSessions.cs` / `FeatureStatus.cs` — 已交付功能
- `docs/PANEL.md` — 面板模块机制 + 新增功能模板
- `.scratch/panel-selftest.mjs` — 集成测试
