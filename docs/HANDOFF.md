# 交接说明（XYL Server 面板功能）

> 最后更新：2026-12-14 · 状态：**8 个功能全部交付并通过集成测试（142 项断言全绿）**
> 目标原话：「面板加点实用功能，有多少加多少」——已交付 8 个。

## 1. 当前状态（已实测，不是推测）

| 功能 | 页面 | 接口 | 验证 |
|---|---|---|---|
| 仪表盘 `dashboard` | `/admin/dashboard` | `GET /api/v1/admin/metrics` | 200，指标/系统信息/60 秒序列齐全 |
| 实时日志 `logs` | `/admin/logs` | `GET /api/v1/admin/logs`、`/download` | 200，增量游标/级别过滤/下载头正确 |
| 审计留痕 `audit` | `/admin/audit` | `GET /api/v1/admin/audit`、`/export.csv` | 200，能记录 admin 登录与变更操作 |
| 用户管理 `users` | `/admin/users` | `/list`、`/create`、`/delete`、`/batch`、`/export.csv` | 200，建号/删号/CSV/确认机制全过 |
| 会话令牌 `sessions` | `/admin/sessions` | `GET /api/v1/admin/sessions`、`/revoke`、`/revoke-all` | 200，只出令牌前缀，前缀吊销生效 |
| 版本缓存 `cache` | `/admin/cache` | `GET /api/v1/admin/cache`、`/warm`、`/delete` | 200，manifest 状态/占用/危险操作保护 |
| 公开状态页 `status` | `/status` | `GET /api/v1/status` | 200，免鉴权且不泄露 bind/密码 |
| 安全加固 `security` | `/admin/security` | `GET`、`/limit`、`/password` | 200，限流 429+Retry-After 实测生效，自检 7 项，改密与恢复通过 |

基础设施同批完成并被验证：`Features.cs`（反射装配 + Pre/Observe/LogTee 三钩子）、`Metrics.cs`、`Shell.cs`、
面板 UI kit、共享原语（`Accounts` 建号删号令牌、`Meta` 缓存管理、`AdminAuth.ChangePassword`）。
原有三页 `/auth/login`、`/user`、`/admin` 无回归。

已装配清单可随时查：`GET /api/v1/admin/features` → `count: 8`。

## 2. 怎么跑起来（这一步最容易忘）

```bat
rem 构建（内部 retry 3 次，规避本机偶发的 0x80131506）
build-server-cs.cmd

rem 启动：DOTNET_ROOT 必须设，否则 apphost 报 "You must install .NET to run this application"
set DOTNET_ROOT=D:\Backup\dotnet
build-server-cs\out\xyl_server.exe
```

> 2026-12-11 踩过一次：漏了 `DOTNET_ROOT`，exe 直接退出、日志一片空白，**不是代码问题**。

## 3. 集成测试

```bat
node src\server-cs\panel_selftest.mjs http://127.0.0.1:7010 adminpw-test
```

142 项断言，覆盖：8 个功能页 200 + ALI 头 + 非 JSON 信封、功能清单、metrics 字段、logs 增量语义与下载头、
users 增删/CSV/重复建号/无 token 401、sessions 前缀吊销与吊销后令牌失效、audit 留痕 + CSV、
cache 危险操作保护、公开状态页不泄露敏感字段、限流 429 + Retry-After、管理员改密与恢复、清理测试账号。
脚本会自己把管理员密码改回原值、删掉自己建的测试账号。

**写这类测试踩过的两个坑（都已修好，别再犯）**：

1. **不能用「随机用户名 + 错密码」测限流**：本项目 `/api/v1/auth/login` 对不存在的用户名会
   **自动注册并返回 200**，根本不产生"失败"。必须用**已存在账号 + 错密码**才能触发 401。
2. **不能用「`after=最大seq` 应返回空」测日志增量**：日志里含 ACCESS 记录，测试请求自身结束后也会追加一行，
   所以永远不空。正确断言是"返回行的 `seq` 全部 > `after`"（不重复旧行），而不是"零行"。

## 4. 需要留意的坑

1. **`server.json` 里管理员密码仍是测试值 `adminpw-test`**（`build-server-cs\out\server.json`），上线前必须改。
   `security` 页的自检第 ① 项已经会把它标红。
2. 面板安全欠账仍有：管理员密码明文存 `server.json`、无 TLS、管理员令牌存 `localStorage`、
   限流用的 `X-Forwarded-For` 可伪造（直接暴露公网时换头可绕过）。这些在 `/admin/security` 的自检里都标了
   `warn` / `err`，但**没有真正解决**——真要上公网必须先加 HTTPS 反向代理。
3. **DSH 进程意外 quit 会把所有并行子智能体一起带走**（2026-12-11 发生过：有人用 DSH 访问 `chrome://quit`，
   这是 Chromium 的"退出浏览器"特权 URL，导航过去即退出浏览器进程，宿主随之被杀）：
   - **诊断顺序**：一批任务"同时失败、都停在同一步、又没有任何报错"时，先查宿主进程是否整体崩了，
     不要急着归因为"某个机制不可靠"——个体的失败不会这么整齐。
   - **写法**：子智能体应**写完一个文件立刻返回**，别攒到最后一起报；这样宿主崩溃时已完成的成果能保住。
     2026-12-14 这一轮 4 个全部一次到位（logs/users/cache/security），就是因为加了这条约束。
4. 8 个功能的 HTML/JS 都**没有在真浏览器里逐页点过**——验证靠的是集成测试（页面 200、带 ALI、结构正确、
   零 `innerHTML`、令牌只出前缀）与代码审查。样式细节（布局、暗色日志区观感）未经人眼确认。
5. `GET /` 是 200 + meta refresh 到面板（不是 302）；ALI 头只加在 HTML 页，JSON 响应不加。

## 5. 相关文件

- `src/server-cs/Features.cs` — 功能注册/分发/钩子骨架（新增功能不用改它）
- `src/server-cs/Metrics.cs` — 请求指标
- `src/server-cs/Shell.cs` — 页面外壳与格式化
- `src/server-cs/Feature*.cs` — 8 个功能模块，每个一个文件、互不依赖
- `docs/PANEL.md` — 面板模块机制 + 新增功能模板
- `src/server-cs/panel_selftest.mjs` — 集成测试（142 断言）
