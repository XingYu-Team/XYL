// ExportFeature.cs —— 功能 export：整站可迁移数据打 zip（迁移自旧 FeatureExportAll.cs）。
// 固定白名单逐项判断存在才写：绝不按目录遍历/通配；server.json、admin.password、*.pfx、backups/、trash/、
// cache/、audit.jsonl 等从结构上不可能进 zip；条目名由常量拼接，无目录穿越。
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Data;

internal sealed class ExportFeature
{
    private const string PagePath = "/admin/export";
    private const string ApiPath = "/api/v1/admin/export";
    private const string ZipPath = "/api/v1/admin/export/zip";
    private const long MaxTotalBytes = 50L * 1024 * 1024;
    private const string SkinPreviewPath = "skins/<用户名>.png";
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>会被打包的小型站点状态文件（只读文件字节，不解析内容）。</summary>
    private static readonly (string Name, string Note)[] StateFiles =
    {
        ("access.json", "注册准入规则"),
        ("bans.json", "封禁规则"),
        ("notices.json", "站点公告"),
        ("messages.json", "玩家私信"),
        ("maintenance.json", "维护模式设置"),
    };

    /// <summary>被刻意排除的文件/目录及原因：页面"被排除"栏由这张表驱动。</summary>
    private static readonly Exclusion[] Excluded =
    {
        new("server.json", "含管理员凭据（adminPassword 哈希或明文）与证书口令"),
        new("admin.password", "管理员密码文件"),
        new("cert.pfx / *.pfx", "TLS 证书（含私钥与口令）"),
        new("*.pem / *.key", "私钥与密钥材料"),
        new("cache/", "版本元数据缓存，体积大且能自动重建"),
        new("backups/", "账号库历史备份，含旧密码哈希且体积大"),
        new("trash/", "回收站数据"),
        new("logs / *.log", "运行期日志"),
        new("audit.jsonl", "运行期审计日志，体积大且与迁机无关"),
        new("report.json", "运行期统计报表缓存，可重建"),
        new("*.dll / *.exe / *.pdb / web.config", "程序本体与宿主配置（迁机直接拷贝程序目录）"),
    };

    private const string WarnText =
        "此导出包含 users.json（内有玩家密码哈希，可离线爆破），请妥善保管：不要上传公共网盘/代码仓库/聊天群，传完即删。";

    private readonly DataServices _s;

    public ExportFeature(DataServices s) => _s = s;

    public void Register(IPluginContext ctx)
    {
        ctx.Feature("export", "数据导出", PagePath);
        ctx.Nav("数据与备份", PagePath, "数据导出");
        var page = new PageData();
        page.Vars["version"] = _s.Config?.Version ?? "-";
        ctx.Page(PagePath, "export", page);
        ctx.Route("GET", ApiPath, ApiPreview);
        ctx.Route("GET", ZipPath, ApiZip);
    }

    private sealed record SourceFile(string Entry, byte[] Bytes, string Note, bool IsSkin);
    private sealed record Exclusion(string Name, string Reason);
    private sealed record LoadedFile(string Entry, byte[] Bytes, string Note);

    /// <summary>逐项装配白名单：只加入确实存在的文件；缺文件不是错误。</summary>
    private async Task<List<SourceFile>> BuildSourcesAsync()
    {
        var list = new List<SourceFile>(16);

        // 1) 账号库
        byte[] users = null;
        try { users = await _s.Store.ReadBytesAsync("users.json"); }
        catch (Exception ex) { _s.Log.Warn($"导出读取 users.json 失败: {ex.Message}"); }
        if (users != null)
            list.Add(new SourceFile("users.json", users, "账号库（含密码哈希）", false));

        // 2) 皮肤元数据
        byte[] skinsMap = null;
        try { skinsMap = await _s.Store.ReadBytesAsync("skins.json"); }
        catch (Exception ex) { _s.Log.Warn($"导出读取 skins.json 失败: {ex.Message}"); }
        if (skinsMap != null)
            list.Add(new SourceFile("skins.json", skinsMap, "皮肤元数据（用户名 → 模型/时间）", false));

        // 3) 皮肤 PNG：zip 条目用可读的 <用户名>.png（用户名只允许字母数字下划线）
        List<SkinInfo> skins = new();
        try { if (_s.Skins != null) skins = _s.Skins.List().ToList(); }
        catch (Exception ex) { _s.Log.Warn($"导出枚举皮肤失败: {ex.Message}"); }
        foreach (var skin in skins)
        {
            byte[] png = null;
            try { png = _s.Skins.ReadBytes(skin.Uuid); }
            catch (Exception ex) { _s.Log.Warn($"导出读取皮肤 {skin.Username} 失败: {ex.Message}"); }
            if (png == null || png.Length == 0)
            {
                _s.Log.Warn($"导出跳过皮肤 {skin.Username}：磁盘文件缺失");
                continue;
            }
            var entry = "skins/" + (DataCommon.IsValidUsername(skin.Username)
                ? skin.Username
                : DataCommon.StripDashes(skin.Uuid)) + ".png";
            list.Add(new SourceFile(entry, png, $"玩家 {skin.Username} 的皮肤（{skin.Model}）", true));
        }

        // 4) 小型站点状态文件
        foreach (var (name, note) in StateFiles)
        {
            byte[] data = null;
            try { data = await _s.Store.ReadBytesAsync(name); }
            catch { /* 缺文件/不可读 → 跳过 */ }
            if (data != null) list.Add(new SourceFile(name, data, note, false));
        }

        return list;
    }


    private int SkinCountSafe()
    {
        try { return _s.Skins?.List().Count ?? 0; }
        catch { return 0; }
    }

    // ------------------------------ 接口：清单预览 ------------------------------

    private async Task ApiPreview(ReqCtx req)
    {
        if (!await DataCommon.RequireAdminAsync(_s, req)) return;

        var srcs = await BuildSourcesAsync();
        var skinCount = srcs.Count(s => s.IsSkin);
        var skinBytes = srcs.Where(s => s.IsSkin).Sum(s => (long)s.Bytes.Length);
        var totalBytes = srcs.Sum(s => (long)s.Bytes.Length);
        var missingSkins = Math.Max(0, SkinCountSafe() - skinCount);

        var included = new List<object>(srcs.Count + 1);
        var skinsAdded = false;
        foreach (var s in srcs)
        {
            if (s.IsSkin)
            {
                if (skinsAdded) continue;
                skinsAdded = true;
                var note = $"皮肤 {skinCount} 张";
                if (missingSkins > 0) note += $"（另有 {missingSkins} 张磁盘文件缺失，导出时跳过）";
                included.Add(new { path = SkinPreviewPath, bytes = skinBytes, note });
                continue;
            }
            included.Add(new { path = s.Entry, bytes = (long)s.Bytes.Length, note = s.Note });
        }

        var (cacheFiles, cacheBytes) = await CacheUsageAsync();

        await req.WriteOkAsync(new
        {
            included,
            excluded = Excluded.Select(e => new { name = e.Name, reason = e.Reason }),
            counts = new
            {
                users = _s.Accounts?.UserCount ?? 0,
                skins = SkinCountSafe(),
                files = srcs.Count,
            },
            totalBytes,
            cache = new { files = cacheFiles, bytes = cacheBytes },
            limitBytes = MaxTotalBytes,
            warning = WarnText,
        });
    }

    private async Task<(int Files, long Bytes)> CacheUsageAsync()
    {
        var files = 0;
        long bytes = 0;
        try
        {
            var rels = await DataCommon.ListRelAsync(_s.Store, "cache", "*");
            foreach (var rel in rels)
            {
                try
                {
                    var data = await _s.Store.ReadBytesAsync(rel);
                    if (data == null) continue;
                    files++;
                    bytes += data.LongLength;
                }
                catch { /* 跳过不可读项 */ }
            }
        }
        catch { /* 缓存目录不可读按 0 */ }
        return (files, bytes);
    }

    // ------------------------------ 接口：打包下载 ------------------------------

    private async Task ApiZip(ReqCtx req)
    {
        if (!await DataCommon.RequireAdminAsync(_s, req)) return;

        var srcs = await BuildSourcesAsync();

        var planned = srcs.Sum(s => (long)s.Bytes.Length);
        if (planned > MaxTotalBytes)
        {
            await TooLarge(req, planned);
            return;
        }

        var skipped = new List<(string Path, string Reason)>();
        var missingSkins = Math.Max(0, SkinCountSafe() - srcs.Count(s => s.IsSkin));
        if (missingSkins > 0)
            skipped.Add(("skins/*", $"{missingSkins} 张皮肤在磁盘上找不到对应文件，已跳过"));

        var loaded = new List<LoadedFile>(srcs.Count);
        long sum = 0;
        foreach (var s in srcs)
        {
            sum += s.Bytes.Length;
            if (sum > MaxTotalBytes)
            {
                await TooLarge(req, sum);
                return;
            }
            loaded.Add(new LoadedFile(s.Entry, s.Bytes, s.Note));
        }

        byte[] zip;
        try
        {
            zip = ComposeZip(loaded, skipped);
        }
        catch (Exception ex)
        {
            _s.Log.Error($"整站数据导出打包失败: {ex}");
            await req.WriteErrorAsync(ErrorCodes.Internal, "打包失败，请查看服务端日志", 500);
            return;
        }

        _s.Log.Info($"整站数据导出: {loaded.Count} 个文件，{DataCommon.Bytes(zip.Length)}，跳过 {skipped.Count} 项");

        var fileName = "xyl-export-" + DataCommon.Stamp(DateTime.Now) + ".zip";
        req.SetHeader("Content-Disposition", "attachment; filename=\"" + fileName + "\"");
        req.SetHeader("Cache-Control", "no-store");
        await req.WriteBytesAsync(zip, "application/zip");
    }

    private Task TooLarge(ReqCtx req, long bytes) =>
        req.WriteErrorAsync("TOO_LARGE",
            $"待打包数据约 {DataCommon.Bytes(bytes)}，超过 {DataCommon.Bytes(MaxTotalBytes)} 上限；请先清理皮肤或 cache 后再导出", 500);

    // ------------------------------ 打包核心 ------------------------------

    private byte[] ComposeZip(List<LoadedFile> loaded, List<(string Path, string Reason)> skipped)
    {
        var manifest = BuildManifest(loaded, skipped);

        using var buffer = new MemoryStream(1 << 20);
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var f in loaded)
            {
                // 条目名是白名单里的常量拼接，不带任何磁盘绝对路径，天然无目录穿越
                var entry = archive.CreateEntry(f.Entry, CompressionLevel.Optimal);
                using var es = entry.Open();
                es.Write(f.Bytes, 0, f.Bytes.Length);
            }

            // manifest 放最后：此时 skipped 已经收集完整
            var man = archive.CreateEntry("manifest.json", CompressionLevel.Optimal);
            using var ms = man.Open();
            ms.Write(manifest, 0, manifest.Length);
        }
        return buffer.ToArray();
    }

    private byte[] BuildManifest(List<LoadedFile> loaded, List<(string Path, string Reason)> skipped)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var manifest = new
        {
            format = "xyl-export/1",
            exportedAt = now,
            exportedAtText = DataCommon.Time(now),
            serverVersion = _s.Config?.Version ?? "-",
            counts = new
            {
                users = _s.Accounts?.UserCount ?? 0,
                skins = SkinCountSafe(),
                files = loaded.Count,
            },
            files = loaded.Select(f => new { path = f.Entry, bytes = f.Bytes.Length, note = f.Note }),
            skipped = skipped.Select(s => new { path = s.Path, reason = s.Reason }),
            excluded = Excluded.Select(e => new { name = e.Name, reason = e.Reason }),
            warning = WarnText,
        };
        var json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        return Utf8NoBom.GetBytes(json + "\n");
    }
}
