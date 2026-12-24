// OpsCommon.cs —— Feat.Ops 七个功能共用的请求/JSON/Store/鉴权小工具。
// 全部按盘上 XingYu.SDK 契约实现（IStore 异步；IAdminAuth 鉴权；ScheduleSpec(name, interval)）。
using System.Text;
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Ops;

internal static class OpsCommon
{
    /// <summary>不转义中文的 JSON 序列化选项（与旧版 Json.Serialize 输出风格一致）。</summary>
    internal static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    internal static string ToJson(object value) => JsonSerializer.Serialize(value, JsonOpts);

    /// <summary>解析 JSON 对象请求体；不是对象 / 非法 JSON 返回 null。</summary>
    internal static JsonElement? ParseObject(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            return doc.RootElement.Clone();
        }
        catch
        {
            return null;
        }
    }

    internal static string GetString(JsonElement obj, string key)
    {
        if (obj.ValueKind != JsonValueKind.Object) return "";
        return obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : "";
    }

    internal static bool TryString(JsonElement obj, string key, out string value)
    {
        value = "";
        if (obj.ValueKind != JsonValueKind.Object) return false;
        if (!obj.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.String) return false;
        value = v.GetString() ?? "";
        return true;
    }

    internal static bool TryBool(JsonElement obj, string key, out bool value)
    {
        value = false;
        if (obj.ValueKind != JsonValueKind.Object) return false;
        if (!obj.TryGetProperty(key, out var v)) return false;
        if (v.ValueKind == JsonValueKind.True) { value = true; return true; }
        if (v.ValueKind == JsonValueKind.False) { value = false; return true; }
        return false;
    }

    internal static bool TryInt(JsonElement obj, string key, out int value)
    {
        value = 0;
        if (obj.ValueKind != JsonValueKind.Object) return false;
        if (!obj.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.Number) return false;
        return v.TryGetInt32(out value);
    }

    internal static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    internal static string Clip(string s, int max)
    {
        s ??= "";
        s = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length <= max ? s : s[..max] + "…";
    }

    /// <summary>N1：管理员 401 文案本地化（宿主 ILocalizer；缺失时回退原中文，默认 zh-CN 逐字不变）。</summary>
    internal static string AdminErrorText(IPluginContext ctx, ReqCtx req, string key, string fallbackZh)
    {
        try
        {
            var loc = ctx.Resolve<ILocalizer>();
            if (loc != null) return loc.T(req.Language, key);
        }
        catch { }
        return fallbackZh;
    }

    /// <summary>是否管理员：只认 Bearer 管理员令牌（经 platform 的 IAdminAuth 校验）。</summary>
    internal static async Task<bool> RequireAdminAsync(ReqCtx req, IPluginContext ctx)
    {
        var ok = false;
        try
        {
            var auth = ctx.Resolve<IAdminAuth>();
            ok = auth != null && auth.IsAdminToken(req.BearerToken);
        }
        catch
        {
            ok = false;
        }
        if (!ok)
        {
            await req.WriteErrorAsync("UNAUTHORIZED",
                AdminErrorText(ctx, req, LocKeys.AdminTokenRequired, "需要管理员令牌"), 401);
            return false;
        }
        return true;
    }

    internal static int AdminTokenCount(IPluginContext ctx)
    {
        try
        {
            var auth = ctx.Resolve<IAdminAuth>();
            return auth?.ActiveTokenCount ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    internal static string Query(ReqCtx req, string key)
    {
        try
        {
            if (req.Query != null && req.Query.TryGetValue(key, out var v) && v != null) return v;
        }
        catch
        {
            // 查询参数缺失/异常一律按空串
        }
        return "";
    }

    internal static string Header(ReqCtx req, string key)
    {
        try
        {
            if (req.Headers != null && req.Headers.TryGetValue(key, out var v) && v != null) return v;
        }
        catch
        {
            // 头缺失/异常一律按空串
        }
        return "";
    }

    internal static void SetHeader(ReqCtx req, string name, string value)
    {
        try { req.SetHeader(name, value); } catch { }
    }

    // ------------------------------ 配置扩展字段（反射桥接） ------------------------------
    // CertPath/CertPassword/AllowLegacyTls/AdminEnabled/AdminPasswordSource/HttpsProbeOk
    // 由 T02 追加到 IAppConfig；为不阻塞本插件编译，这里用反射读取，字段落定后可直接换成强类型属性。
    internal static string ConfigString(IPluginContext ctx, string name, string fallback = "")
    {
        try
        {
            var pi = ctx.Config?.GetType().GetProperty(name);
            var v = pi?.GetValue(ctx.Config);
            return v as string ?? fallback;
        }
        catch { return fallback; }
    }

    internal static bool ConfigBool(IPluginContext ctx, string name, bool fallback = false)
    {
        try
        {
            var pi = ctx.Config?.GetType().GetProperty(name);
            var v = pi?.GetValue(ctx.Config);
            return v is bool b ? b : fallback;
        }
        catch { return fallback; }
    }

    internal static bool? ConfigNullableBool(IPluginContext ctx, string name)
    {
        try
        {
            var pi = ctx.Config?.GetType().GetProperty(name);
            var v = pi?.GetValue(ctx.Config);
            return v is bool b ? b : (bool?)null;
        }
        catch { return null; }
    }

    // ------------------------------ Store 桥接 ------------------------------
    // IStore 是异步接口；业务里大量同步读状态（Pre 钩子/页面配置）用阻塞桥接。
    // 自研 Web 层无 SynchronizationContext，不会死锁；数据文件均为 KB 级本地文件。
    internal static T Await<T>(Task<T> task) => task.GetAwaiter().GetResult();

    internal static void AwaitVoid(Task task) => task.GetAwaiter().GetResult();

    internal static bool StoreExists(IPluginContext ctx, string name)
    {
        try { return Await(ctx.Store.ExistsAsync(name)); } catch { return false; }
    }

    internal static string StoreReadText(IPluginContext ctx, string name)
    {
        try { return Await(ctx.Store.ReadTextAsync(name)) ?? ""; } catch { return ""; }
    }

    /// <summary>原子写；失败抛异常 → 返回 false（调用方据此保留旧内存态）。</summary>
    internal static bool StoreWriteText(IPluginContext ctx, string name, string text)
    {
        try { AwaitVoid(ctx.Store.WriteTextAsync(name, text)); return true; } catch { return false; }
    }

    internal static byte[] StoreReadBytes(IPluginContext ctx, string name)
    {
        try { return Await(ctx.Store.ReadBytesAsync(name)); } catch { return null; }
    }

    internal static bool StoreWriteBytes(IPluginContext ctx, string name, byte[] bytes)
    {
        try { AwaitVoid(ctx.Store.WriteBytesAsync(name, bytes)); return true; } catch { return false; }
    }

    internal static bool StoreDelete(IPluginContext ctx, string name)
    {
        try { return Await(ctx.Store.DeleteAsync(name)); } catch { return false; }
    }

    /// <summary>列表返回数据根相对路径（正斜杠），调用方用 Path.GetFileName 取文件名即可。</summary>
    internal static IReadOnlyList<string> StoreList(IPluginContext ctx, string directory, string pattern)
    {
        try { return Await(ctx.Store.ListAsync(directory, pattern)) ?? Array.Empty<string>(); } catch { return Array.Empty<string>(); }
    }

    /// <summary>运行目录下的绝对路径（仅用于取文件时间等只读元数据；读写仍走 Store）。</summary>
    internal static string DataPath(string relative) => Path.Combine(AppContext.BaseDirectory, relative.Replace('/', Path.DirectorySeparatorChar));

    internal static DateTime LastWriteUtc(string relative)
    {
        try
        {
            var fi = new FileInfo(DataPath(relative));
            return fi.Exists ? fi.LastWriteTimeUtc : DateTime.MinValue;
        }
        catch
        {
            return DateTime.MinValue;
        }
    }

    internal static long FileLength(string relative)
    {
        try
        {
            var fi = new FileInfo(DataPath(relative));
            return fi.Exists ? fi.Length : 0;
        }
        catch
        {
            return 0;
        }
    }

    // ------------------------------ 定时任务登记 ------------------------------
    /// <summary>经 Task.System 登记一个周期作业（注销插件时由宿主统一停掉）。</summary>
    internal static void ScheduleEvery(IPluginContext ctx, string name, int seconds, Action job)
    {
        ctx.Schedule(name, new ScheduleSpec(name, TimeSpan.FromSeconds(seconds)), _ => job());
    }
}
