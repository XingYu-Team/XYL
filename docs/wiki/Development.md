# Development

## 加一个面板功能的完整流程

面板的架构就是为这件事设计的：**一个功能 = 一个文件**，不碰任何既有文件。

### 1. 新建 `src/server-cs/FeatureXxx.cs`

```csharp
namespace Xyl;

internal sealed class FeatureHello : IFeature
{
    public string Id => "hello";        // 全小写 ASCII，唯一
    public string Title => "示例";       // 中文短名（导航显示这个）

    public void Register(FeatureRouter r)
    {
        r.Nav("/admin/hello", "示例");
        r.Page("/admin/hello", _ => Shell.Admin("示例", "/admin/hello", Body, script: Script));
        r.Get("/api/v1/admin/hello", async (ctx, app) =>
        {
            if (!await Program.RequireAdmin(ctx, app)) return;   // 鉴权必须第一行
            await Resp.Json(ctx, 200, Json.Ok(new { greeting = "hello" }));
        });
    }

    private const string Body = """
<div class="card"><h1>示例</h1><div id="out" class="muted">加载中…</div></div>
""";

    private const string Script = """
(function(){
  fetch('/api/v1/admin/hello',{headers:{'Authorization':'Bearer '+localStorage.getItem('xyl_admin')}})
    .then(function(r){return r.json();})
    .then(function(j){document.getElementById('out').textContent = j.ok ? j.data.greeting : '失败';});
})();
""";
}
```

重启服务即生效——`Features.Load()` 会反射扫描本程序集，按 `Id` 排序逐个 `Register`。

### 2. 加测试

在 `src/server-cs/panel_selftest.mjs` 里加一节（见下方"测试约定"），跑一遍。

### 3. 验证

```bat
build-server-cs.cmd
build-server-cs\out\xyl_server.exe
node src\server-cs\panel_selftest.mjs http://127.0.0.1:7010 adminpw-test
```

---

## 三类钩子

| 钩子 | 注册方法 | 时机 | 能力 | 典型用途 |
|---|---|---|---|---|
| 前置 | `r.Pre(fn)` | CORS 之后、路由之前 | 返回 `true` = 已写响应，框架短路 | 登录限流、维护模式、访问控制 |
| 后置 | `r.OnRequest(fn)` | 每请求结束后（含 404/5xx） | 只观察，**不能再写响应** | 审计、请求画像、最近进服 |
| 日志 | `r.LogTee(fn)` | 每次 `Log.*` 输出一行 | 收到已格式化整行 | 实时日志、错误聚合 |

**钩子绝不能抛异常**：框架会 catch 后继续（fail-open），所以抛错等于放行。
自己包 try/catch，并在异常时选择明确的安全行为 + 记 `ERROR`。

`LogTee` 用 `[ThreadStatic]` 防递归：tee 里再调 `Log.*` 不会套娃。

---

## 可直接用的共享原语

| 位置 | 提供 |
|---|---|
| `Accounts` | `ListUsers/SearchUsers/TryGetUser/CreateUser/DeleteUser/ResetPassword/ChangePassword/RevokeAllForUser(s)/ListTokens/RevokeToken/FilePath/ReloadFromDisk` |
| `Meta` | `Stats/CacheUsage/ManifestInfo/ListCachedVersions/DeleteCachedVersion/WarmVersionAsync/VersionsAsync` |
| `AdminAuth` | `Enabled/TtlMinutes/VerifyPassword/Issue/Validate/ActiveCount/ChangePassword` |
| `SkinStore` | `List/TryGet/FindByUuid/Set/Delete/ReadBytesByUuid/TexturesProperty/Count` |
| `ServerSecurity` | `PasswordVault`（哈希/校验）、`TrustedProxies`（受信代理）、`CertTool`（自签证书）、`HttpsProbe`（握手自检） |
| `Metrics` | `Snapshot()`（总量/分状态码/耗时/60 秒序列/最近样本/TOP 路径）、`Count` |
| `Shell` | `Admin/User/Custom` 页面外壳、`Esc`、`Ms/Duration/Bytes/Time` |
| `Program` | `RequireAdmin`、`TryParseObject/TryString`、`Resp.*`、`Json.Ok/Error/Serialize` |

**约定**：功能模块不要直接改这些文件。真需要一个新原语，先加到能力层，再让功能调用——
这样才能保持并行开发不冲突。

---

## 硬性约定

1. 动态文本进 HTML 必须 `Shell.Esc()`；前端一律 `createElement` + `textContent`，**禁止 `innerHTML` 拼数据**。
2. 管理接口第一行 `Program.RequireAdmin`；未配置 `adminPassword` 时它会自动 401。
3. 页面私有样式写在**本页**（`head` 参数里），不要改 `Panel.Css`（共享文件）。
4. 读请求体用 `Resp.ReadBody`（64KB 上限）；**上传类**（>64KB）自己流式读并设上限（如 1MB/4MB），超限回 413。
5. 令牌类敏感信息**只出前缀**；密码/证书口令永不进响应、日志、页面。
6. 危险操作（删号/删备份/清缓存/全部下线）必须有 `confirm` 字面量校验，**服务端自己判**，不只靠前端弹窗。
7. 页面路径与功能 id 不一定一致（如 `skinupload`），新增页面时按实际路径登记。

---

## 测试约定（写错过很多次，都是坑）

`panel_selftest.mjs` 是 HTTP 客户端，会自己改配置与账号，所以必须**可重复运行**。

```bat
node src\server-cs\panel_selftest.mjs http://127.0.0.1:7010 adminpw-test
```

### 必须遵守

1. **开头预清理**：脚本以创建 `PanelTest1` 等账号开始前，先尝试删除同名账号。
   否则上次失败留下的账号会让本次 `USER_EXISTS`。
2. **唯一用户名**：需要临时账号时用 `'Diffu' + (Date.now() % 100000)` 这类一次性名字，
   避免与其它分节的账号抢名。
3. **破坏性操作必须恢复**：改过 `maxPerDay`、`registration` 模式、`maintenance` 开关，
   都要在分节末尾恢复，否则后续分节失败。
4. **别用会真删线上数据的任务**：`schedule/run` 里跑 `sweep-tmp`（只清 24 小时前的 `*.tmp`），
   不要跑 `prune-skins`（会真删孤儿皮肤）。

### 已知会踩的断言陷阱

| 陷阱 | 正确做法 |
|---|---|
| 用"随机用户名 + 错密码"测限流 | 本项目未知用户名会**自动注册并返回 200**，根本不算失败。必须用**已存在账号 + 错密码** |
| 断言 `logs?after=最大seq` 返回空 | 日志含 ACCESS 记录，请求自身也会追加一行，永远不空。正确断言是"返回行的 `seq` 全部 > `after`" |
| 改密后继续用旧 token | `/api/v1/admin/password` 成功（含改回）会**吊销全部管理员令牌**，必须重新登录并重新赋值 |
| 写一个名字、按另一个名字读 | 皮肤曾出现"写入用带横线 UUID、读取用无横线"→ 纹理 404。写读链路一定要端到端测 |
| 审计窗口太小 | 历史记录会把本次挤出 `limit=30`，用 `limit=200` |
| 只测拒绝路径 | 每个破坏性接口都要测**成功路径**（此前的 `users/batch` 与删号快照恢复就是这样漏掉的） |

---

## 并行开发（多 agent）

这个项目大量用并行子智能体推进，几条经验：

1. **一个 agent 一个文件**。写清楚"只准动 `src\server-cs\FeatureXxx.cs`"，
   并提醒工作目录里有 `src - 副本/` 这类副本目录（已 gitignore，别改错）。
2. **每波 ≤4 个**，且同波内文件不重叠。UI 三件套（`index.html`+`app.js`+`style.css`）
   是共享单文件 → **一波最多一个 UI 项**。
3. **要求"写完一个文件立刻返回"**：别攒到最后一起报。宿主进程崩溃时，已落盘的成果能保住。
4. **统一编译与测试由 lead 做**。agent 不跑构建（并行构建会抢 obj 目录锁），
   它只负责按契约写对代码，编译错误由 lead 反馈回去修。
5. 需要新增共享原语时，**lead 先加好再派单**，否则多个 agent 会同时想改 `Accounts.cs`。

---

## 客户端开发

- **不要跨 DLL 传 `std::string`/STL 容器**（`/MT` 静态 CRT）。跨模块用 `XY::String` 或调用方缓冲区。
- 只有 `XY.CEF.API` 链接 `libcef_dll_wrapper`；exe 是 CEF-free 的。
- **所有 CEF 的 browser/frame 调用必须在 UI 线程**。从 raw 线程调用请走 `CefPostTask(TID_UI)`
  （参考 `xycef_execute_in_page` 的实现）。
- 改 `ui/` 后必须重新构建才会复制到 `build\out\ui`。
- 改 DOM 的 id/class 时，**同步更新** `src/cef/xyl_client.cpp` 里的 `kAutoTestJs`
  （页面自测脚本按 `.version-item`、`data-id`、`btnStart` 等定位）。
