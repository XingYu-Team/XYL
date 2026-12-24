// CacheFeature.cs —— 版本元数据缓存：查看 / 预热 / 删除（manifest 永不删除；清空全部需 confirm=DELETE）。
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Ops;

internal sealed class CacheFeature
{
    private const string PagePath = "/admin/cache";
    private const string ApiPath = "/api/v1/admin/cache";
    private const string WarmPath = "/api/v1/admin/cache/warm";
    private const string DeletePath = "/api/v1/admin/cache/delete";
    private const int MaxWarmIds = 10;
    private const string ConfirmWord = "DELETE";
    private const int MaxIdLength = 64;
    private const string ManifestName = "version_manifest.json";
    private static readonly Regex SafeId = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant);

    private readonly IPluginContext _ctx;

    internal CacheFeature(IPluginContext ctx) => _ctx = ctx;

    internal void Register()
    {
        _ctx.Nav("运维", PagePath, "版本缓存");
        _ctx.Page(PagePath, "cache.html");
        _ctx.Route("GET", ApiPath, ApiState);
        _ctx.Route("POST", WarmPath, ApiWarm);
        _ctx.Route("POST", DeletePath, ApiDelete);
    }

    // ------------------------------ 缓存视图 ------------------------------
    private (bool Cached, long AgeSec, long Bytes, int Versions) ManifestInfo()
    {
        if (!OpsCommon.StoreExists(_ctx, "cache/" + ManifestName)) return (false, -1, 0, 0);
        long bytes = 0;
        var mtime = OpsCommon.LastWriteUtc("cache/" + ManifestName);
        try
        {
            var fi = new FileInfo(OpsCommon.DataPath("cache/" + ManifestName));
            if (fi.Exists) bytes = fi.Length;
        }
        catch { }
        var age = mtime == DateTime.MinValue ? -1 : (long)Math.Max(0, (DateTime.UtcNow - mtime).TotalSeconds);
        var versions = 0;
        try
        {
            var root = OpsCommon.ParseObject(OpsCommon.StoreReadText(_ctx, "cache/" + ManifestName));
            if (root is not null && root.Value.TryGetProperty("versions", out var arr) && arr.ValueKind == JsonValueKind.Array)
                versions = arr.GetArrayLength();
        }
        catch { }
        return (true, age, bytes, versions);
    }

    private List<(string Id, long Bytes, long Mtime)> ListCached()
    {
        var list = new List<(string, long, long)>();
        foreach (var f in OpsCommon.StoreList(_ctx, "cache", "version_*.json"))
        {
            var name = Path.GetFileName(f) ?? f;
            if (!name.StartsWith("version_", StringComparison.OrdinalIgnoreCase) || !name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
            var id = name[8..^5];
            if (id.Length == 0) continue;
            long bytes = 0;
            try
            {
                var fi = new FileInfo(OpsCommon.DataPath("cache/" + name));
                if (fi.Exists) bytes = fi.Length;
            }
            catch { }
            var mtime = OpsCommon.LastWriteUtc("cache/" + name);
            var mtimeUnix = mtime == DateTime.MinValue ? 0 : new DateTimeOffset(mtime, TimeSpan.Zero).ToUnixTimeSeconds();
            list.Add((id, bytes, mtimeUnix));
        }
        return list.OrderByDescending(x => x.Item3).ToList();
    }

    // ------------------------------ 接口 ------------------------------
    private async Task ApiState(ReqCtx req)
    {
        if (!await OpsCommon.RequireAdminAsync(req, _ctx)) return;
        var mf = ManifestInfo();
        var items = ListCached();
        await req.WriteOkAsync(new
        {
            manifest = new { cached = mf.Cached, ageSec = mf.AgeSec, bytes = mf.Bytes, versions = mf.Versions },
            usage = new { count = items.Count, bytes = items.Sum(x => x.Bytes) },
            items = items.Select(x => new { id = x.Id, bytes = x.Bytes, mtime = x.Mtime }).ToArray(),
        });
    }

    private async Task ApiWarm(ReqCtx req)
    {
        if (!await OpsCommon.RequireAdminAsync(req, _ctx)) return;
        var root = OpsCommon.ParseObject(req.BodyText);
        if (root is null)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "请求体不是合法 JSON 对象", 400);
            return;
        }
        if (!root.Value.TryGetProperty("ids", out var idsEl) || idsEl.ValueKind != JsonValueKind.Array)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "缺少数组字段 ids（示例：{\"ids\":[\"1.20.1\"]}）", 400);
            return;
        }
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var el in idsEl.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.String) continue;
            var id = (el.GetString() ?? "").Trim();
            if (id.Length == 0 || id.Length > MaxIdLength) continue;
            if (!seen.Add(id)) continue;
            ids.Add(id);
        }
        if (ids.Count == 0)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "ids 不能为空（去掉重复项与空串后没有任何版本 id）", 400);
            return;
        }
        if (ids.Count > MaxWarmIds)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "一次最多预热 " + MaxWarmIds + " 个版本 id（去重后 " + ids.Count + " 个），请分批提交", 400);
            return;
        }

        var results = new List<object>(ids.Count);
        var success = 0;
        foreach (var id in ids)
        {
            var (status, message) = await WarmOneAsync(id);
            if (status >= 200 && status < 300) success++;
            results.Add(new { id, status, message });
        }
        await req.WriteOkAsync(new { results, success, failed = ids.Count - success });
    }

    /// <summary>单条预热：经宿主 IMetaDownloader 取版本 JSON，写入 cache/version_{id}.json。</summary>
    private async Task<(int Status, string Message)> WarmOneAsync(string id)
    {
        if (!SafeId.IsMatch(id)) return (400, "非法的版本 id");
        try
        {
            IMetaDownloader dl;
            try { dl = _ctx.Resolve<IMetaDownloader>(); }
            catch (Exception ex) { return (502, "无法取得元数据下载服务: " + ex.Message); }
            if (dl == null) return (502, "元数据下载服务不可用");

            var text = await dl.FetchVersionJsonAsync(id);
            if (string.IsNullOrEmpty(text))
            {
                // 区分"清单里没有该版本"与"上游失败"：再取一次清单做判断
                var manifest = await dl.FetchManifestAsync();
                if (!string.IsNullOrEmpty(manifest) && !ManifestHasVersion(manifest, id))
                    return (404, "上游清单中没有该版本: " + id);
                return (502, "上游获取版本 JSON 失败（或上游清单不可达）: " + id);
            }
            if (OpsCommon.ParseObject(text) is null) return (502, "上游版本 JSON 无法解析");
            if (!OpsCommon.StoreWriteText(_ctx, "cache/version_" + id + ".json", text))
                return (500, "写入缓存失败");
            return (200, "已缓存 " + text.Length + " 字节");
        }
        catch (Exception ex)
        {
            return (502, "预热失败: " + ex.Message);
        }
    }

    private static bool ManifestHasVersion(string manifestText, string id)
    {
        try
        {
            var mroot = OpsCommon.ParseObject(manifestText);
            if (mroot is null || !mroot.Value.TryGetProperty("versions", out var versions) || versions.ValueKind != JsonValueKind.Array) return false;
            foreach (var v in versions.EnumerateArray())
                if (string.Equals(OpsCommon.GetString(v, "id"), id, StringComparison.Ordinal)) return true;
            return false;
        }
        catch
        {
            return false;
        }
    }

    private async Task ApiDelete(ReqCtx req)
    {
        if (!await OpsCommon.RequireAdminAsync(req, _ctx)) return;
        var root = OpsCommon.ParseObject(req.BodyText);
        if (root is null)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "请求体不是合法 JSON 对象", 400);
            return;
        }
        var body = root.Value;
        var all = body.TryGetProperty("all", out var allEl) && allEl.ValueKind == JsonValueKind.True;
        if (all)
        {
            if (!OpsCommon.TryString(body, "confirm", out var confirm) || !string.Equals(confirm, ConfirmWord, StringComparison.Ordinal))
            {
                await req.WriteErrorAsync("CONFIRM_MISMATCH", "清空全部缓存必须传 {\"all\":true,\"confirm\":\"DELETE\"}", 400);
                return;
            }
            var deleted = 0;
            foreach (var entry in ListCached())
                if (OpsCommon.StoreDelete(_ctx, "cache/version_" + entry.Id + ".json")) deleted++;
            _ctx.Log?.Info("管理台清空版本缓存: 删除 " + deleted + " 个单版本文件（manifest 保留）");
            await req.WriteOkAsync(new { deleted });
            return;
        }

        if (!OpsCommon.TryString(body, "id", out var rawId))
        {
            await req.WriteErrorAsync("BAD_REQUEST", "缺少字符串字段 id（或使用 {\"all\":true,\"confirm\":\"DELETE\"} 清空全部）", 400);
            return;
        }
        var id = rawId.Trim();
        if (id.Length == 0 || id.Length > MaxIdLength || !SafeId.IsMatch(id))
        {
            await req.WriteErrorAsync("BAD_REQUEST", "非法的版本 id（只允许字母数字 . _ -，且不能含路径分隔符）", 400);
            return;
        }
        if (!OpsCommon.StoreExists(_ctx, "cache/version_" + id + ".json"))
        {
            await req.WriteErrorAsync("NOT_FOUND", "缓存中没有该版本: " + id, 404);
            return;
        }
        if (!OpsCommon.StoreDelete(_ctx, "cache/version_" + id + ".json"))
        {
            await req.WriteErrorAsync("INTERNAL", "删除缓存失败", 500);
            return;
        }
        _ctx.Log?.Info("管理台删除版本缓存: " + id);
        await req.WriteOkAsync(new { deleted = 1, id });
    }
}
