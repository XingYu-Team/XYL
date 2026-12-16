// FeatureYgTest.cs —— 面板功能：Yggdrasil 契约自检
//
// 页面：GET  /admin/ygtest
// 接口：POST /api/v1/admin/ygtest/run   对"自己"顺序跑 13 条 Yggdrasil 协议断言
//
// 目的：ALI 头、204 语义、Yggdrasil 错误体这类"只有真的拿启动器进服才暴露"的问题，
//       可以靠服务端自连自身跑断言来定位 —— 断言全过而客户端仍连不上，问题就在客户端配置。
//
// 安全边界（本功能最容易踩的坑，改动时务必保持）：
//   1) SSRF 红线：目标地址**只由服务器配置拼出**（http://127.0.0.1:<Config.Port>）。
//      主机是写死的回环字面量、端口取自 server.json，路径一律是代码常量前缀 +
//      服务端自己生成的字符（临时用户名 / 离线 UUID / 随机 serverId）。
//      接口**不解析**请求体的任何字段，页面上也没有"自定义 URL"输入框 ——
//      不存在让用户指定主机或路径前缀的入口，请求只可能打到本机回环。
//   2) 断言会让服务端请求自己，所以每条都设 8 秒独立超时，失败不中断后续；
//      单条异常（超时 / 连接被拒 / JSON 解析失败）就地转成"该条失败"，
//      绝不让一条断言把整个接口打成 500。
//   3) 临时账号：名字为 ygt + 6 位随机小写字母数字（落在 3-16 位合法区间），密码随机 12 位；
//      建号成功后无论断言通过、失败还是中途抛异常，都在 finally 里 Accounts.DeleteUser 清理，
//      返回体的 cleanedUp 如实反映是否真的删掉了。
//   4) 所有动态文本都过 Shell.Esc；前端只用 createElement + textContent，不拼 innerHTML。
using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Xyl;

internal sealed class FeatureYgTest : IFeature
{
    /// <summary>自检页面路径。</summary>
    private const string PagePath = "/admin/ygtest";

    /// <summary>触发自检的接口路径（POST，管理员）。</summary>
    private const string RunPath = "/api/v1/admin/ygtest/run";

    /// <summary>authlib-injector 服务发现头（服务端由 Resp.Html 统一附加）。</summary>
    private const string AliHeader = "X-Authlib-Injector-API-Location";

    /// <summary>ALI 头期望值，与 Resp.YggdrasilApiLocation 一致。</summary>
    private const string AliExpected = "/api/yggdrasil/";

    /// <summary>Yggdrasil 端点前缀，与 Yggdrasil.RoutePrefix 一致。</summary>
    private const string YggPrefix = "/api/yggdrasil";

    /// <summary>单条断言的独立超时（毫秒）。</summary>
    private const int CheckTimeoutMs = 8000;

    /// <summary>detail 回放的响应片段上限（字符）。</summary>
    private const int MaxDetailChars = 300;

    /// <summary>断言总条数（与 Do(...) 的调用次数必须一致）。</summary>
    private const int TotalChecks = 13;

    /// <summary>临时账号名前缀与随机段长度：3 + 6 = 9 位，符合 3-16 位字母数字下划线。</summary>
    private const string TempUserPrefix = "ygt";
    private const int TempRandomLength = 6;

    /// <summary>临时账号密码长度（1-64 位合法）。</summary>
    private const int TempPasswordLength = 12;

    /// <summary>"角色不存在"用的全零 UUID：规范要求此时 204，不能是 404。</summary>
    private const string ZeroUuid = "00000000000000000000000000000000";

    /// <summary>轮次互斥：同一时刻只允许一轮自检（1 = 有轮次在跑）。</summary>
    private static int _running;

    public string Id => "ygtest";

    public string Title => "Yggdrasil 自检";

    public void Register(FeatureRouter r)
    {
        r.Nav(PagePath, Title);
        r.Page(PagePath, app => Shell.Admin("Yggdrasil 自检", PagePath, BuildBody(app), Head, Script));
        r.Post(RunPath, ApiRun);
    }

    // ------------------------------ 自检主体 ------------------------------

    /// <summary>
    /// POST /api/v1/admin/ygtest/run —— 跑完整一轮 13 条断言。
    /// 请求体被显式忽略：本接口不接受任何参数，因此不存在"用自检功能当 SSRF 跳板"的可能。
    /// </summary>
    private static async Task ApiRun(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        // 读掉请求体只为让连接可复用；内容一律不看、不解析。
        await Resp.ReadBody(ctx);

        // 一轮最多 13 次回环请求，并发点击没有意义，只会互相拖慢并把服务端连接占满。
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            await Resp.Json(ctx, 409, Json.Error("BUSY", "已有一轮自检在进行中，请等它跑完再试"));
            return;
        }

        // SSRF 红线：主机是写死的回环字面量，端口只来自 server.json 的 port。
        var baseUrl = "http://127.0.0.1:" + app.Config.Port;
        var state = new RunState();
        var results = new List<CheckResult>(TotalChecks);
        var watch = Stopwatch.StartNew();
        var check = new Stopwatch();
        var cleanedUp = true;
        var fatal = "";

        try
        {
            state.AccountReady = TryCreateTempAccount(app, state);
            Log.Info($"Yggdrasil 自检开始（{baseUrl}，" +
                     (state.AccountReady ? $"临时账号 {state.Username}" : $"临时账号创建失败: {state.AccountError}") + "）");

            using var http = NewClient();

            void Report(int no, string name, bool ok, int status, long ms, string detail) =>
                results.Add(new CheckResult(no, name, ok, status, ms, Clip(detail)));

            // 单条断言的统一壳：账号不可用时直接标失败并写明原因，其余断言继续跑。
            async Task Do(int no, string name, bool needsAccount,
                Func<Task<(bool Ok, int Status, string Detail)>> body)
            {
                if (needsAccount && !state.AccountReady)
                {
                    Report(no, name, false, 0, 0, "临时账号创建失败：" + state.AccountError
                                                  + "（该断言依赖账号，已跳过）");
                    return;
                }
                check.Restart();
                bool ok;
                int status;
                string detail;
                try
                {
                    var r = await body();
                    ok = r.Ok;
                    status = r.Status;
                    detail = r.Detail;
                }
                catch (Exception ex)
                {
                    // 超时 / 连接被拒 / 响应不是 JSON 等，都在这里就地落成"该条失败"
                    ok = false;
                    status = 0;
                    detail = "请求异常：" + Describe(ex);
                }
                Report(no, name, ok, status, check.ElapsedMilliseconds, detail);
            }

            await Do(1, "ALI 服务发现头", false, () => StepAli(http, baseUrl));
            await Do(2, "GET /api/yggdrasil/ 元数据", false, () => StepMeta(http, baseUrl, withSlash: true));
            await Do(3, "GET /api/yggdrasil 无尾斜杠", false, () => StepMeta(http, baseUrl, withSlash: false));
            await Do(4, "authenticate 正常登录", true, () => StepAuthenticate(http, baseUrl, state));
            await Do(5, "validate 有效令牌 204", true, () => StepValidateOk(http, baseUrl, state.AccessToken));
            await Do(6, "refresh 换发新令牌", true, () => StepRefresh(http, baseUrl, state));
            await Do(7, "validate 旧令牌 403", true, () => StepValidateForbidden(http, baseUrl, state.AccessToken));
            await Do(8, "profile 按 UUID 查询", true, () => StepProfile(http, baseUrl, state));
            await Do(9, "profile 不存在的 UUID 204", false, () => StepProfileMissing(http, baseUrl));
            await Do(10, "profiles/minecraft 批量查名", true, () => StepProfilesByName(http, baseUrl, state));
            await Do(11, "join / hasJoined 一次性消费", true, () => StepJoin(http, baseUrl, state));
            await Do(12, "authenticate 错误密码不套信封", true, () => StepWrongPassword(http, baseUrl, state));
            await Do(13, "invalidate 恒 204", true, () => StepInvalidate(http, baseUrl, state));
        }
        catch (Exception ex)
        {
            // 兜底：不让"自检自己"的意外异常变成一个没有明细的 500
            fatal = Describe(ex);
            Log.Error($"Yggdrasil 自检整体异常: {ex}");
        }
        finally
        {
            // 清理必须无条件执行：中途失败、抛异常、超时都要把临时账号删掉。
            if (state.AccountReady)
            {
                try
                {
                    cleanedUp = app.Accounts.DeleteUser(state.Username);
                }
                catch (Exception ex)
                {
                    cleanedUp = false;
                    Log.Error($"Yggdrasil 自检：删除临时账号 {state.Username} 失败: {ex.Message}");
                }
                if (cleanedUp) Log.Info($"Yggdrasil 自检：临时账号 {state.Username} 已删除");
                else Log.Warn($"Yggdrasil 自检：临时账号 {state.Username} 未能删除，请到用户管理手动清理");
            }
            else
            {
                cleanedUp = true;   // 没建号 = 没有残留
            }
            Volatile.Write(ref _running, 0);
        }

        var passed = results.Count(x => x.Ok);
        Log.Info($"Yggdrasil 自检完成：{passed}/{results.Count} 通过，耗时 {watch.ElapsedMilliseconds}ms");

        if (fatal.Length > 0)
        {
            await Resp.Json(ctx, 500, Json.Error("INTERNAL", "自检执行失败：" + fatal));
            return;
        }

        // 用字典而不是匿名对象：字段名 base 是 C# 保留字，匿名类型里写 @base 虽合法但太脆。
        var data = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["base"] = baseUrl,
            ["total"] = results.Count,
            ["passed"] = passed,
            ["failed"] = results.Count - passed,
            ["elapsedMs"] = watch.ElapsedMilliseconds,
            ["results"] = results.Select(x => new
            {
                no = x.No,
                name = x.Name,
                ok = x.Ok,
                status = x.Status,
                ms = x.Ms,
                detail = x.Detail,
            }).ToList(),
            ["account"] = state.Username,
            ["cleanedUp"] = cleanedUp,
        };
        await Resp.Json(ctx, 200, Json.Ok(data));
    }

    // ------------------------------ 13 条断言 ------------------------------

    /// <summary>1) GET / 必须带 ALI 头，且值等于 /api/yggdrasil/（启动器服务发现的前提）。</summary>
    private static async Task<(bool, int, string)> StepAli(HttpClient http, string baseUrl)
    {
        var r = await Send(http, baseUrl + "/", "GET", null);
        if (string.Equals(r.Ali, AliExpected, StringComparison.Ordinal))
            return (true, r.Status, "ALI=" + r.Ali);
        return (false, r.Status, "期望 ALI=" + AliExpected + "，实际 "
            + (r.Ali.Length == 0 ? "缺少该响应头" : r.Ali));
    }

    /// <summary>2/3) 元数据：/api/yggdrasil/ 与 /api/yggdrasil 都要 200 且含 meta；前者还要含 skinDomains。</summary>
    private static async Task<(bool, int, string)> StepMeta(HttpClient http, string baseUrl, bool withSlash)
    {
        var path = YggPrefix + (withSlash ? "/" : "");
        var r = await Send(http, baseUrl + path, "GET", null);
        if (r.Status != 200)
            return (false, r.Status, "期望 200，实际 " + r.Status + "：" + BodySnippet(r.Body));

        using var doc = TryParseJson(r.Body);
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object)
            return (false, r.Status, "响应不是合法 JSON 对象：" + BodySnippet(r.Body));

        var root = doc.RootElement;
        if (!root.TryGetProperty("meta", out var meta) || meta.ValueKind != JsonValueKind.Object)
            return (false, r.Status, "缺少 meta 对象：" + BodySnippet(r.Body));

        if (!withSlash) return (true, r.Status, "meta 存在（无尾斜杠同样可用）");

        if (!root.TryGetProperty("skinDomains", out var domains) || domains.ValueKind != JsonValueKind.Array)
            return (false, r.Status, "缺少 skinDomains 数组：" + BodySnippet(r.Body));
        return (true, r.Status, "meta 与 skinDomains 均存在（skinDomains " + domains.GetArrayLength() + " 项）");
    }

    /// <summary>4) authenticate：正确密码必须 200，且含 accessToken / clientToken / selectedProfile。</summary>
    private static async Task<(bool, int, string)> StepAuthenticate(HttpClient http, string baseUrl, RunState st)
    {
        var payload = Json.Serialize(new
        {
            username = st.Username,
            password = st.Password,
            agent = new { name = "Minecraft", version = 1 },
        });
        var r = await Send(http, baseUrl + YggPrefix + "/authserver/authenticate", "POST", payload);
        if (r.Status != 200)
            return (false, r.Status, "期望 200，实际 " + r.Status + "：" + BodySnippet(r.Body));

        using var doc = TryParseJson(r.Body);
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object)
            return (false, r.Status, "响应不是合法 JSON 对象：" + BodySnippet(r.Body));

        var root = doc.RootElement;
        if (!ReadString(root, "accessToken", out var accessToken) || accessToken.Length == 0)
            return (false, r.Status, "缺少 accessToken：" + BodySnippet(r.Body));
        if (!ReadString(root, "clientToken", out var clientToken) || clientToken.Length == 0)
            return (false, r.Status, "缺少 clientToken：" + BodySnippet(r.Body));
        if (!root.TryGetProperty("selectedProfile", out var profile) || profile.ValueKind != JsonValueKind.Object)
            return (false, r.Status, "缺少 selectedProfile：" + BodySnippet(r.Body));
        if (!ReadString(profile, "id", out var id) || !ReadString(profile, "name", out var name))
            return (false, r.Status, "selectedProfile 缺少 id 或 name：" + BodySnippet(r.Body));

        st.AccessToken = accessToken;
        st.ClientToken = clientToken;
        st.ProfileId = Accounts.StripDashes(id);
        return (true, r.Status,
            "accessToken/clientToken/selectedProfile 均存在（selectedProfile=" + name + "）");
    }

    /// <summary>5) validate：有效令牌必须 204（无正文）。</summary>
    private static async Task<(bool, int, string)> StepValidateOk(HttpClient http, string baseUrl, string token)
    {
        var payload = Json.Serialize(new { accessToken = token });
        var r = await Send(http, baseUrl + YggPrefix + "/authserver/validate", "POST", payload);
        return r.Status == 204
            ? (true, r.Status, "204 无正文（令牌有效）")
            : (false, r.Status, "期望 204，实际 " + r.Status + "：" + BodySnippet(r.Body));
    }

    /// <summary>6) refresh：200 且换发的新 accessToken 必须与旧的不同。</summary>
    private static async Task<(bool, int, string)> StepRefresh(HttpClient http, string baseUrl, RunState st)
    {
        var payload = Json.Serialize(new { accessToken = st.AccessToken, clientToken = st.ClientToken });
        var r = await Send(http, baseUrl + YggPrefix + "/authserver/refresh", "POST", payload);
        if (r.Status != 200)
            return (false, r.Status, "期望 200，实际 " + r.Status + "：" + BodySnippet(r.Body));

        using var doc = TryParseJson(r.Body);
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object)
            return (false, r.Status, "响应不是合法 JSON 对象：" + BodySnippet(r.Body));
        if (!ReadString(doc.RootElement, "accessToken", out var fresh) || fresh.Length == 0)
            return (false, r.Status, "缺少 accessToken：" + BodySnippet(r.Body));
        if (string.Equals(fresh, st.AccessToken, StringComparison.Ordinal))
            return (false, r.Status, "新 accessToken 与旧令牌相同（未真正换发）");

        st.RefreshToken = fresh;
        return (true, r.Status, "已换发新 accessToken（与旧令牌不同）");
    }

    /// <summary>7) validate 旧令牌：必须 403 且错误体含 ForbiddenOperationException。</summary>
    private static async Task<(bool, int, string)> StepValidateForbidden(HttpClient http, string baseUrl, string token)
    {
        var payload = Json.Serialize(new { accessToken = token });
        var r = await Send(http, baseUrl + YggPrefix + "/authserver/validate", "POST", payload);
        if (r.Status != 403)
            return (false, r.Status, "期望 403，实际 " + r.Status + "：" + BodySnippet(r.Body));
        if (r.Body.IndexOf("ForbiddenOperationException", StringComparison.Ordinal) < 0)
            return (false, r.Status, "403 但错误体不含 ForbiddenOperationException：" + BodySnippet(r.Body));
        return (true, r.Status, "403 且错误体含 ForbiddenOperationException：" + BodySnippet(r.Body));
    }

    /// <summary>8) profile 按无横线 UUID 查询：200 且含 id/name，properties 必须是数组。</summary>
    private static async Task<(bool, int, string)> StepProfile(HttpClient http, string baseUrl, RunState st)
    {
        var uuid = Accounts.StripDashes(Accounts.OfflineUuid(st.Username));
        var r = await Send(http, baseUrl + YggPrefix + "/sessionserver/session/minecraft/profile/" + uuid,
            "GET", null);
        if (r.Status != 200)
            return (false, r.Status, "期望 200，实际 " + r.Status + "：" + BodySnippet(r.Body));

        using var doc = TryParseJson(r.Body);
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object)
            return (false, r.Status, "响应不是合法 JSON 对象：" + BodySnippet(r.Body));

        var root = doc.RootElement;
        if (!ReadString(root, "id", out var id) || id.Length == 0)
            return (false, r.Status, "缺少 id：" + BodySnippet(r.Body));
        if (!ReadString(root, "name", out var name) || name.Length == 0)
            return (false, r.Status, "缺少 name：" + BodySnippet(r.Body));
        if (!root.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Array)
            return (false, r.Status, "properties 不是数组：" + BodySnippet(r.Body));
        return (true, r.Status, "id=" + id + "，name=" + name + "，properties " + props.GetArrayLength() + " 项");
    }

    /// <summary>9) 不存在的角色：必须 204（规范语义），写成 404 就是客户端会踩的坑。</summary>
    private static async Task<(bool, int, string)> StepProfileMissing(HttpClient http, string baseUrl)
    {
        var r = await Send(http, baseUrl + YggPrefix + "/sessionserver/session/minecraft/profile/" + ZeroUuid,
            "GET", null);
        if (r.Status == 204) return (true, r.Status, "204 无正文（未把「角色不存在」写成 404）");
        if (r.Status == 404)
            return (false, r.Status, "返回 404：Yggdrasil 规范要求「角色不存在」用 204 表示：" + BodySnippet(r.Body));
        return (false, r.Status, "期望 204，实际 " + r.Status + "：" + BodySnippet(r.Body));
    }

    /// <summary>10) profiles/minecraft：POST ["name"] 必须 200，且返回数组里含该名字。</summary>
    private static async Task<(bool, int, string)> StepProfilesByName(HttpClient http, string baseUrl, RunState st)
    {
        var payload = Json.Serialize(new[] { st.Username });
        var r = await Send(http, baseUrl + YggPrefix + "/api/profiles/minecraft", "POST", payload);
        if (r.Status != 200)
            return (false, r.Status, "期望 200，实际 " + r.Status + "：" + BodySnippet(r.Body));

        using var doc = TryParseJson(r.Body);
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Array)
            return (false, r.Status, "响应不是 JSON 数组：" + BodySnippet(r.Body));

        var found = false;
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            if (el.ValueKind == JsonValueKind.Object && ReadString(el, "name", out var n)
                && string.Equals(n, st.Username, StringComparison.Ordinal))
            {
                found = true;
                break;
            }
        }
        return found
            ? (true, r.Status, "返回数组含 " + st.Username + "（共 " + doc.RootElement.GetArrayLength() + " 项）")
            : (false, r.Status, "返回数组里没有 " + st.Username + "：" + BodySnippet(r.Body));
    }

    /// <summary>11) join → hasJoined 200 → 再查一次 204（会话一次性消费）。</summary>
    private static async Task<(bool, int, string)> StepJoin(HttpClient http, string baseUrl, RunState st)
    {
        var serverId = RandomAlnum(16);
        var joinBody = Json.Serialize(new
        {
            accessToken = st.RefreshToken,
            selectedProfile = st.ProfileId,
            serverId,
        });
        var join = await Send(http, baseUrl + YggPrefix + "/sessionserver/session/minecraft/join", "POST", joinBody);
        if (join.Status != 204)
            return (false, join.Status, "join 期望 204，实际 " + join.Status + "：" + BodySnippet(join.Body));

        var query = "/sessionserver/session/minecraft/hasJoined?username="
                    + Uri.EscapeDataString(st.Username) + "&serverId=" + Uri.EscapeDataString(serverId);
        var first = await Send(http, baseUrl + YggPrefix + query, "GET", null);
        if (first.Status != 200)
            return (false, first.Status, "join=204，但 hasJoined 期望 200，实际 " + first.Status
                                        + "：" + BodySnippet(first.Body));

        var second = await Send(http, baseUrl + YggPrefix + query, "GET", null);
        if (second.Status != 204)
            return (false, second.Status, "join=204、hasJoined=200，但二次查询期望 204（一次性消费），实际 "
                                          + second.Status + "：" + BodySnippet(second.Body));

        return (true, join.Status, "join=204，hasJoined=200，二次查询=204（会话已被消费）");
    }

    /// <summary>12) 错误密码：403，错误体是 {error,errorMessage}，且绝不能出现 ok 字段（不套信封）。</summary>
    private static async Task<(bool, int, string)> StepWrongPassword(HttpClient http, string baseUrl, RunState st)
    {
        // 前缀里的 '-' 是随机密码生成器不会产出的字符，保证与真实密码必然不同
        var wrong = "wrong-" + RandomAlnum(6);
        var payload = Json.Serialize(new { username = st.Username, password = wrong });
        var r = await Send(http, baseUrl + YggPrefix + "/authserver/authenticate", "POST", payload);
        if (r.Status != 403)
            return (false, r.Status, "期望 403，实际 " + r.Status + "（若启用了登录失败限流，此处可能被 429）"
                                    + "：" + BodySnippet(r.Body));

        using var doc = TryParseJson(r.Body);
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object)
            return (false, r.Status, "403 但响应不是合法 JSON 对象：" + BodySnippet(r.Body));

        var root = doc.RootElement;
        if (!ReadString(root, "error", out var err) || err.Length == 0)
            return (false, r.Status, "缺少 error 字段（不是 Yggdrasil 原生错误体）：" + BodySnippet(r.Body));
        if (!root.TryGetProperty("errorMessage", out var em) || em.ValueKind != JsonValueKind.String)
            return (false, r.Status, "缺少 errorMessage 字段：" + BodySnippet(r.Body));
        if (root.TryGetProperty("ok", out _))
            return (false, r.Status, "错误体里出现了 ok 字段（Yggdrasil 响应不应套 {ok,data} 信封）："
                                     + BodySnippet(r.Body));
        return (true, r.Status, "403 且为 {error,errorMessage}（error=" + err + "），无 ok 字段");
    }

    /// <summary>13) invalidate：恒 204，无论令牌是否存在。</summary>
    private static async Task<(bool, int, string)> StepInvalidate(HttpClient http, string baseUrl, RunState st)
    {
        var token = st.RefreshToken.Length > 0 ? st.RefreshToken : st.AccessToken;
        var payload = Json.Serialize(new { accessToken = token });
        var r = await Send(http, baseUrl + YggPrefix + "/authserver/invalidate", "POST", payload);
        return r.Status == 204
            ? (true, r.Status, "204 无正文")
            : (false, r.Status, "期望 204，实际 " + r.Status + "：" + BodySnippet(r.Body));
    }

    // ------------------------------ 临时账号 ------------------------------

    /// <summary>
    /// 建一个一次性账号。名字撞名时重试（最多 5 次），其它失败（用户名非法 / 落盘失败）
    /// 直接把原因写进 AccountError，调用方据此把依赖账号的断言标失败。
    /// </summary>
    private static bool TryCreateTempAccount(AppCtx app, RunState st)
    {
        var password = RandomPassword(TempPasswordLength);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var name = TempUserPrefix + RandomAlnum(TempRandomLength);
            st.Username = name;
            st.Password = password;
            if (app.Accounts.UserExists(name)) continue;   // 撞名，换一个再来
            if (app.Accounts.CreateUser(name, password, out var error))
            {
                st.AccountReady = true;
                return true;
            }
            st.AccountError = error.Length == 0 ? "未知原因" : error;
            return false;
        }
        st.AccountError = "连续 5 次生成的临时用户名都已存在";
        return false;
    }

    private static string RandomAlnum(int length)
    {
        const string chars = "abcdefghijklmnopqrstuvwxyz0123456789";
        var sb = new StringBuilder(length);
        for (var i = 0; i < length; i++) sb.Append(chars[RandomNumberGenerator.GetInt32(chars.Length)]);
        return sb.ToString();
    }

    /// <summary>随机密码：去掉容易看错的字符（0/O、1/l/I）。</summary>
    private static string RandomPassword(int length)
    {
        const string chars = "abcdefghijkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        var sb = new StringBuilder(length);
        for (var i = 0; i < length; i++) sb.Append(chars[RandomNumberGenerator.GetInt32(chars.Length)]);
        return sb.ToString();
    }

    // ------------------------------ HTTP 工具 ------------------------------

    /// <summary>
    /// 回环专用客户端：不走任何代理（防止 HTTP_PROXY 把本机请求带偏），
    /// 不跟随重定向（断言要看原始状态码，不能被跳转改写）。
    /// 超时不设在 HttpClient 上，而是每条请求各自挂 8 秒的 CancellationToken。
    /// </summary>
    private static HttpClient NewClient()
    {
        var handler = new HttpClientHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
        };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>发一次请求并读回状态码、正文、ALI 头。url 必须由调用方用 baseUrl + 常量拼出。</summary>
    private static async Task<HttpReply> Send(HttpClient http, string url, string method, string? jsonBody)
    {
        using var cts = new CancellationTokenSource(CheckTimeoutMs);
        using var req = new HttpRequestMessage(new HttpMethod(method), url);
        if (jsonBody is not null) req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        using var resp = await http.SendAsync(req, cts.Token);
        var body = resp.Content is null ? "" : await resp.Content.ReadAsStringAsync(cts.Token);
        var ali = resp.Headers.TryGetValues(AliHeader, out var values) ? string.Join(",", values) : "";
        return new HttpReply((int)resp.StatusCode, body, ali);
    }

    /// <summary>把响应正文压成一行并截断，用于 detail 里回放"实际拿到了什么"。</summary>
    private static string BodySnippet(string body)
    {
        var s = body.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ").Trim();
        if (s.Length == 0) return "（无正文）";
        return Clip(s);
    }

    private static string Clip(string s) =>
        s.Length <= MaxDetailChars ? s : s[..MaxDetailChars] + "…(已截断)";

    private static string Describe(Exception ex)
    {
        if (ex is OperationCanceledException) return "超时（单条上限 " + CheckTimeoutMs + "ms）";
        var inner = ex.GetBaseException();
        var msg = inner.Message.Replace("\r", " ").Replace("\n", " ");
        return msg.Length == 0 ? inner.GetType().Name : inner.GetType().Name + ": " + msg;
    }

    private static JsonDocument? TryParseJson(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool ReadString(JsonElement obj, string name, out string value)
    {
        value = "";
        if (obj.ValueKind != JsonValueKind.Object) return false;
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String) return false;
        value = el.GetString() ?? "";
        return true;
    }

    // ------------------------------ 数据结构 ------------------------------

    /// <summary>单条断言结果（序列化时由匿名对象转成小写键）。</summary>
    private sealed record CheckResult(int No, string Name, bool Ok, int Status, long Ms, string Detail);

    /// <summary>一次性 HTTP 结果。</summary>
    private sealed record HttpReply(int Status, string Body, string Ali);

    /// <summary>一轮自检的账号与令牌状态（断言之间靠它传递）。</summary>
    private sealed class RunState
    {
        internal string Username = "";
        internal string Password = "";
        internal bool AccountReady;
        internal string AccountError = "";
        internal string AccessToken = "";
        internal string ClientToken = "";
        internal string RefreshToken = "";
        internal string ProfileId = "";
    }

    // ------------------------------ 页面 ------------------------------

    /// <summary>
    /// 自连基址直接写在页面里（端口来自 server.json），省得用户猜。
    /// 这只是"我们自己配置里的值"的展示，不能反过来说明页面接受用户输入。
    /// </summary>
    private static string BuildBody(AppCtx app) =>
        Body.Replace("{{base}}", Shell.Esc("http://127.0.0.1:" + app.Config.Port), StringComparison.Ordinal);

    /// <summary>本页专用微调样式（共享的 panel.css 不能改，功能页样式只放自己这里）。</summary>
    private const string Head =
        "<style>" +
        "#rows td{vertical-align:top}" +
        "#rows .code{max-width:620px;white-space:pre-wrap;word-break:break-word;" +
        "font-size:12px;line-height:1.45;margin:0}" +
        "#rows .badge{padding:1px 6px}" +
        "</style>";

    // 初始状态一律"未运行"：数字与表格只由脚本经鉴权接口取回后写入。
    private const string Body = """
<div class="card">
  <h1>Yggdrasil 自检</h1>
  <p class="muted small">本页让服务端<b>对自己</b>跑一遍 Yggdrasil 协议断言，用于区分"服务端问题"与"客户端配置问题"。只在服务器本机回环上发起请求。</p>
  <div class="toolbar">
    <button id="btnRun" type="button" class="primary">开始自检</button>
    <span class="grow"></span>
    <span class="muted small">自连基址 <span class="mono" id="kv-base">{{base}}</span></span>
  </div>
  <div id="msg" class="msg">尚未运行。点击"开始自检"。</div>
</div>

<div class="card">
  <h2>汇总</h2>
  <div class="grid">
    <div class="stat">
      <div class="k">通过 / 总数</div>
      <div class="v" id="s-passed">-</div>
      <div class="sub" id="s-total">未运行</div>
    </div>
    <div class="stat">
      <div class="k">失败</div>
      <div class="v" id="s-failed">-</div>
      <div class="sub">失败不中断后续断言</div>
    </div>
    <div class="stat">
      <div class="k">总耗时</div>
      <div class="v" id="s-elapsed">-</div>
      <div class="sub">13 条顺序执行，单条上限 8 秒</div>
    </div>
    <div class="stat">
      <div class="k">临时账号</div>
      <div class="v mono" id="s-account">-</div>
      <div class="sub" id="s-clean">未运行</div>
    </div>
  </div>
  <p class="muted small mt">断言覆盖：ALI 服务发现头、元数据（含无尾斜杠路径）、authenticate / validate / refresh / invalidate、profile、profiles/minecraft、join 与 hasJoined，以及"角色不存在要 204 不是 404""错误体不套 {ok,data} 信封"这类客户端最容易踩的语义。</p>
</div>

<div class="card">
  <h2>逐条结果</h2>
  <div id="state" class="empty">尚未运行。点击上方"开始自检"。</div>
  <div class="table-wrap hidden" id="wrap">
    <table class="zebra">
      <thead><tr><th>#</th><th>断言</th><th>结果</th><th class="right">状态码</th><th class="right">耗时</th><th>详情</th></tr></thead>
      <tbody id="rows"></tbody>
    </table>
  </div>
  <div class="small mt muted">整轮自检会临时创建一个 ygt 前缀账号，结束后立即删除（cleanedUp 如实反映是否删成功）。若整轮全是"连接被拒"，检查 server.json 的 bind 是否既不是 127.0.0.1 也不是 0.0.0.0（那样本机回环连不上自己）；若出现大量 403 / 429，先排查访问控制（注册开关）与登录失败限流是否把 127.0.0.1 一起挡了。</div>
</div>
""";

    // ------------------------------ 前端脚本（ES5，全部 textContent）------------------------------
    // 不拼 innerHTML：断言名与响应片段都是服务端/远端文本，一律 createElement + textContent。

    private const string Script = """
(function(){
  var TKEY = 'xyl_admin';
  var atoken = localStorage.getItem(TKEY);

  var btn = document.getElementById('btnRun');
  var msg = document.getElementById('msg');
  var rows = document.getElementById('rows');
  var wrap = document.getElementById('wrap');
  var stateEl = document.getElementById('state');
  var running = false;

  function setMsg(text, cls){
    msg.className = 'msg' + (cls ? ' ' + cls : '');
    msg.textContent = text || '';
  }

  function setText(id, text){
    var el = document.getElementById(id);
    if (el) el.textContent = (text === null || text === undefined) ? '-' : String(text);
  }

  function errText(j){
    if (!j || !j.error) return '未知错误';
    return (j.error.code ? '[' + j.error.code + '] ' : '') + (j.error.message || '未知错误');
  }

  function fmtMs(v){
    var n = Number(v);
    if (!isFinite(n) || n < 0) n = 0;
    return n < 1000 ? n + 'ms' : (Math.round(n / 100) / 10) + 's';
  }

  function cell(tr, text, cls){
    var td = document.createElement('td');
    if (cls) td.className = cls;
    td.textContent = (text === null || text === undefined) ? '' : String(text);
    tr.appendChild(td);
    return td;
  }

  /* 一行断言结果：编号 / 断言名 / 通过失败徽章 / 状态码 / 耗时 / 详情片段 */
  function rowOf(r){
    var tr = document.createElement('tr');
    cell(tr, (r.no === undefined || r.no === null) ? '-' : r.no, 'mono nowrap');

    cell(tr, r.name || '', '');

    var tdOk = cell(tr, '', 'nowrap');
    var badge = document.createElement('span');
    badge.className = 'badge ' + (r.ok ? 'ok' : 'err');
    badge.textContent = r.ok ? '通过' : '失败';
    tdOk.appendChild(badge);

    cell(tr, r.status ? String(r.status) : '-', 'mono nowrap right');
    cell(tr, fmtMs(r.ms), 'mono nowrap right');

    var tdDetail = cell(tr, '', '');
    var code = document.createElement('div');
    code.className = 'code';
    code.textContent = r.detail || '';
    tdDetail.appendChild(code);
    return tr;
  }

  function render(d){
    rows.textContent = '';
    var list = d.results || [];
    for (var i = 0; i < list.length; i++) rows.appendChild(rowOf(list[i]));

    if (list.length) {
      wrap.classList.remove('hidden');
      stateEl.classList.add('hidden');
    } else {
      wrap.classList.add('hidden');
      stateEl.classList.remove('hidden');
    }

    var passed = Number(d.passed) || 0;
    var total = Number(d.total) || 0;
    var failed = Number(d.failed) || 0;

    setText('s-passed', passed + ' / ' + total);
    setText('s-total', total ? '共 ' + total + ' 条断言' : '未运行');
    setText('s-failed', failed);
    setText('s-elapsed', fmtMs(d.elapsedMs));
    setText('s-account', d.account || '-');
    setText('s-clean', d.cleanedUp === true ? '已删除临时账号' : '未能删除，请到用户管理手动清理');
    if (d.base) setText('kv-base', d.base);
  }

  function run(){
    if (running) return;
    running = true;
    btn.disabled = true;
    setMsg('自检进行中：逐条断言顺序执行，单条上限 8 秒…');

    fetch('/api/v1/admin/ygtest/run', {
      method: 'POST',
      headers: {'Authorization': 'Bearer ' + atoken, 'Content-Type': 'application/json'},
      body: '{}',
      cache: 'no-store'
    }).then(function(res){
      if (res.status === 401) {
        atoken = null;
        try { localStorage.removeItem(TKEY); } catch (e) { }
        setMsg('管理员令牌无效或已过期，请先到 /admin 用管理员密码重新登录。', 'err');
        return null;
      }
      return res.json().then(function(j){ return j; }, function(){ return null; });
    }, function(){
      setMsg('网络错误：无法连接服务端', 'err');
      return null;
    }).then(function(j){
      running = false;
      btn.disabled = false;
      if (!j) return;
      if (!j.ok) { setMsg('自检失败：' + errText(j), 'err'); return; }

      var d = j.data || {};
      render(d);
      var failed = Number(d.failed) || 0;
      var total = Number(d.total) || 0;
      if (failed === 0) setMsg('全部 ' + total + ' 条断言通过（' + fmtMs(d.elapsedMs) + '）。');
      else setMsg(failed + ' 条断言失败，明细见下表。', 'err');
    });
  }

  btn.addEventListener('click', run);
})();
""";
}
