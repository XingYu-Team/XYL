# XingYu.Core.SDK

SDK 契约（`XingYu.Sdk`）的默认实现与封装；不引用 ASP.NET Core，只用 BCL + System.Text.Json。
所有类型命名空间 `XingYu.Core.Sdk`（`Routing.cs` 同时引用 `XingYu.Sdk` 的 ReqCtx/PageData）。

| 文件 | 公开类型 | 说明 |
|---|---|---|
| Json.cs | `Json` | camelCase 序列化、Ok/Error 信封、UTF-8 无 BOM 编解码 |
| AtomicFile.cs | `AtomicFile` | .tmp+刷盘+rename 原子写、`.corrupt-<ts>` 隔离 |
| StorePolicy.cs | `IStorePolicy` / `StorePolicy` / `StoreGrant` / `StorePath` | 按插件 id 的 allow-list（默认表按 04 §2 + 附录 C#4） |
| FileStore.cs | `FileStore`（: `IStore`） | 原子写、allow-list 强制、坏 JSON 隔离、ListAsync 相对路径 |
| Logging.cs | `LogBus` / `LogRing` / `LogLine` / `LogLevel` / `ScopedLog`（: `ILog`） | 分级、控制台+文件、插件前缀、环形缓冲、LogTee 订阅 |
| Config.cs | `AppConfig`（: `IAppConfig`） | server.json 解析 + plugins{} + 默认值 + 运行态注入 |
| Routing.cs | `RouteTable` / `RouteSnapshot` / `RouteTransaction` / 各类 Entry | COW 路由/页面/导航/Pre/Observe/LogTee 唯一真源，Owner 属主 |
| TemplateRenderer.cs | `TemplateRenderer` | `{{var}}` 转义、`{{raw:var}}` 原样、未知为空 |

## 典型接线

```csharp
var bus = new LogBus();                                  // logs/server-yyyyMMdd.log + 控制台 + 2000 行环
var table = new RouteTable(bus);                         // 自动桥接快照里的 LogTee
var cfg = AppConfig.Load(baseDir, bus);                  // 解析 server.json；App 再注入管理员口令/握手结果
var store = new FileStore(baseDir, "feat.admin", policy: null, bus); // 每插件一个 IStore

// 装载：RouteTable 的唯一原子切换点
var tx = table.BeginReplace(pluginId);
tx.Route("GET", "/admin/x", handler).Nav("运维", "/admin/x", "X");
tx.Page("/admin/x", "x", pageData, ctx => ctx.WriteHtmlAsync(TemplateRenderer.Render(html, pageData)));
tx.Commit();                                             // 失败路径 tx.Abort()，旧快照原样保留

// Web 层每请求：取一次快照并持有到响应结束（在途请求零干扰）
var snap = table.Current;
if (snap.TryGetRoute(req.Method, req.Path, out var route)) await route.Handler(req);
else if (req.Method == "GET" && snap.TryGetPage(req.Path, out var page)) await page.Handler(req);
```

## 约定

- 写失败抛异常；读失败返回 null/false；allow-list 拒绝的写抛 `UnauthorizedAccessException`。
- `FileStore` 对 `.json`：写入前校验合法性（非法抛 `ArgumentException`）；读取发现坏 JSON 时，本插件有写权限则隔离为 `<file>.corrupt-yyyyMMdd-HHmmss` 并返回 null，只读消费者只告警不隔离。
- `ListAsync` 非递归，返回数据根相对路径（`/` 分隔、Ordinal 排序、仅 allow-list 可读项）。
- `RouteTable` 中 `Route` 先于 `Page` 匹配；`Page` 是 GET 精确路径，Handler 由宿主用 `TemplateRenderer` 合成后传入。
- allow-list 是显式白名单；feat.data 的只读范围已收窄（不含 server.json/admin.password/cert.pfx 等），且 denial 优先于授权（`StorePolicy.WithDeny`，默认排除 `*.corrupt-*`）。
- 日志行：`[yyyy-MM-dd HH:mm:ss] LEVEL [pluginId] msg`（host 无前缀）。
