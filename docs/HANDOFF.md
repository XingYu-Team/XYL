# 交接说明（XYL Server 面板功能）

> 最后更新：2026-12-14 · 状态：**12 个功能全部交付并通过集成测试（183 项断言全绿）**

## 1. 当前状态（已实测，不是推测）

| 功能 | 页面 | 接口 | 验证 |
|---|---|---|---|
| 仪表盘 `dashboard` | `/admin/dashboard` | `GET /api/v1/admin/metrics` | 200，指标/系统信息/60 秒序列齐全 |
| 实时日志 `logs` | `/admin/logs` | `GET /api/v1/admin/logs`、`/download` | 200，增量游标/级别过滤/下载头正确 |
| 审计留痕 `audit` | `/admin/audit` | `GET /api/v1/admin/audit`、`/export.csv` | 200，能记录 admin 登录与变更操作 |
| 用户管理 `users` | `/admin/users` | `/list`、`/create`、`/delete`、`/batch`、`/export.csv` | 200，建号/删号/CSV/确认机制全过 |
| 会话令牌 `sessions` | `/admin/sessions` | `GET .../sessions`、`/revoke`、`/revoke-all` | 200，只出令牌前缀，前缀吊销生效 |
| 版本缓存 `cache` | `/admin/cache` | `GET .../cache`、`/warm`、`/delete` | 200，manifest 状态/占用/危险操作保护 |
| 公开状态页 `status` | `/status` | `GET /api/v1/status` | 200，免鉴权且不泄露 bind/密码 |
| 安全加固 `security` | `/admin/security` | `GET`、`/limit`、`/password` | 200，限流 429+Retry-After，自检 9 项全绿 |
| 皮肤管理 `skins` | `/admin/skins` | `GET .../skins`、`/upload`、`/delete` | 200，上传/删除/纹理 URL/profile textures 全通 |
| 备份恢复 `backup` | `/admin/backup` | `GET`、`/create`、`/download`、`/restore`、`/delete` | 200，路径穿越被拒，恢复走 confirm |
| API 调试台 `apiconsole` | `/admin/apiconsole` | `GET .../apiconsole/info` | 200，服务端零转发（无 SSRF 面） |
| 定时任务 `tasks` | `/admin/tasks` | `GET`、`/config`、`/run`、`/history` | 200，三任务可运行，自动备份用 `auto-users-` 前缀 |

基础设施同批完成并被验证：`Features.cs`（反射装配 + Pre/Observe/LogTee 三钩子）、`Metrics.cs`、
`Shell.cs`、`SkinStore.cs`（皮肤库 + Yggdrasil textures 接入）、`ServerSecurity.cs`（密码哈希/受信代理/自签证书）、
面板 UI kit、共享原语。原有三页 `/auth/login`、`/user`、`/admin` 无回归。

已装配清单可随时查：`GET /api/v1/admin/features` → `count: 12`。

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

183 项断言，覆盖：12 个功能页 200 + ALI 头 + 非 JSON 信封、功能清单、metrics 字段、logs 增量语义与下载头、
users 增删/CSV/重复建号/无 token 401、sessions 前缀吊销与吊销后令牌失效、audit 留痕 + CSV、
cache 危险操作保护、公开状态页不泄露敏感字段、限流 429 + Retry-After、管理员改密与恢复、
皮肤上传→profile textures→纹理 URL→删除、备份创建/下载/路径穿越/恢复/删除、
API 调试台 info、定时任务运行与 `auto-users-` 前缀。脚本会自己把管理员密码改回原值、删掉自己建的测试账号。

**写这类测试踩过的坑（都已修好，别再犯）**：

1. **不能用「随机用户名 + 错密码」测限流**：本项目 `/api/v1/auth/login` 对不存在的用户名会
   **自动注册并返回 200**，根本不产生"失败"。必须用**已存在账号 + 错密码**才能触发 401。
2. **不能用「`after=最大seq` 应返回空」测日志增量**：日志里含 ACCESS 记录，测试请求自身结束后也会追加一行，
   所以永远不空。正确断言是"返回行的 `seq` 全部 > `after`"（不重复旧行），而不是"零行"。
3. **改密会吊销全部管理员令牌**：`POST /api/v1/admin/password` 成功（含"改回原密码"）后，
   当前 token 立即失效，**必须重新登录并重新赋值 `admin`**，否则后面所有接口全 401。
4. **测试必须可重复运行**：上次失败会留下测试账号，下一次 `create` 直接 `USER_EXISTS`。
   脚本开头应"预清理"（先删 TEST_USER / RATE_USER，不存在也无所谓）。
5. **文件名一致性是真实 bug 温床**：皮肤写入曾用带横线 UUID、读取用无横线 UUID → 纹理 404。
   凡是"写一个名字、再按另一个名字读"的地方，都要在测试里完整走一遍写→读链路。

## 4. 安全项：已真正补上（2026-12-14）

详见 [SECURITY.md](SECURITY.md)。以下三条原先的欠账**已实现并实测**：

1. **管理员密码不再明文**：新增 `--hash-password` 生成 PBKDF2-SHA256 哈希（120k 轮），也支持
   `adminPasswordFile` 指向独立密码文件；实测「哈希存储 + 明文登录」返回 200，错密码仍 401。
   启动日志会打印 `管理员凭据=hash`，明文配置会 WARN。
2. **TLS 真的能开**：新增 `--gen-cert` 用 .NET 自带 API 生成自签 PFX（不依赖 makecert/PowerShell PKI），
   `server.json` 的 `https:{enabled,port,certPath,certPassword,allowLegacyTls}` 打开后 Kestrel 双栈监听；
   实测 `https://127.0.0.1:7011/api/v1/health` 返回 200，Chromium 内核（Supermium）也可正常访问。
   ⚠️ **必须显式限定 TLS 1.2**：Win7 的 SChannel 支持 TLS 1.2，但不指定时会挑 **TLS 1.0** 协商，
   现代浏览器已移除 1.0/1.1 → 浏览器报 `ERR_SSL_VERSION_OR_CIPHER_MISMATCH`。已默认 fail-closed 限定 1.2，
   并在启动后做一次真实握手自检（日志 + `/admin/security` 的 `https-protocol` 项），不再静默降级。
3. **`X-Forwarded-For` 不再可伪造**：默认**完全忽略**该头，只有 `trustedProxies` 白名单里的对端发来的才采信；
   实测伪造 `X-Forwarded-For: 9.9.9.9` 后，审计里记录的仍是 `127.0.0.1`。
4. 顺带补上：**安全响应头**（CSP / X-Frame-Options / nosniff / Referrer-Policy / Permissions-Policy，
   HTTPS 下加 HSTS）、**管理员令牌 TTL 可配**（`adminTokenMinutes`，默认 120）。
5. `/admin/security` 自检扩到 **9 项**，当前配置下全绿。

**仍然存在的残余风险**（自检里标 warn，代码未消除，详见 SECURITY.md 第 4 节）：
管理员令牌存 `localStorage`、运行期改密不回写配置文件、限流状态只在内存、审计文件可被篡改、
面板无 CSRF token（管理接口走 Bearer 故不受影响）。

## 5. 其他需要留意的坑
1. **DSH 进程意外 quit 会把所有并行子智能体一起带走**（2026-12-11 发生过：有人用 DSH 访问 `chrome://quit`，
   这是 Chromium 的"退出浏览器"特权 URL，导航过去即退出浏览器进程，宿主随之被杀）：
   - **诊断顺序**：一批任务"同时失败、都停在同一步、又没有任何报错"时，先查宿主进程是否整体崩了，
     不要急着归因为"某个机制不可靠"——个体的失败不会这么整齐。
   - **写法**：子智能体应**写完一个文件立刻返回**，别攒到最后一起报；这样宿主崩溃时已完成的成果能保住。
     2026-12-14 这一轮 4 个全部一次到位（logs/users/cache/security），就是因为加了这条约束。
2. 8 个功能的 HTML/JS 都**没有在真浏览器里逐页点过**——验证靠的是集成测试（页面 200、带 ALI、结构正确、
   零 `innerHTML`、令牌只出前缀）与代码审查。样式细节（布局、暗色日志区观感）未经人眼确认。
3. `GET /` 是 200 + meta refresh 到面板（不是 302）；ALI 头只加在 HTML 页，JSON 响应不加。

## 6. 相关文件

- `src/server-cs/Features.cs` — 功能注册/分发/钩子骨架（新增功能不用改它）
- `src/server-cs/Metrics.cs` — 请求指标
- `src/server-cs/Shell.cs` — 页面外壳与格式化
- `src/server-cs/Feature*.cs` — 8 个功能模块，每个一个文件、互不依赖
- `docs/PANEL.md` — 面板模块机制 + 新增功能模板
- `src/server-cs/panel_selftest.mjs` — 集成测试（142 断言）
