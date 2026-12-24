// SkinPoolFeature.cs —— 皮肤批处理与默认皮肤池（skinpool）：批量导入/导出 zip + 默认皮肤池管理。
//
// 页面：GET  /admin/skinpool                    管理台（模板 skinpool.html，JS 取数）
// 接口：GET  /api/v1/admin/skinpool             统计 + 皮肤清单 + 默认池状态
//       GET  /api/v1/admin/skinpool/export.zip  打包全部皮肤为 zip（条目名 <用户名>.png）
//       POST /api/v1/admin/skinpool/import      请求体 = zip 原始字节，批量导入
//       POST /api/v1/admin/skinpool/default     {"model","pngBase64"} 上传默认皮肤 / {"model","delete":true} 删除
//       GET  /api/v1/admin/skinpool/default.png 预览某模型默认皮肤（需 Bearer）
//       POST /api/v1/admin/skinpool/apply-default {"model","confirm":"APPLY"} 给所有无皮肤账号应用默认皮肤
//
// 默认皮肤池文件在 skinpool/default-classic.png 与 skinpool/default-slim.png（经 IStore allow-list 读写，
// 原子写由 Store 保证）；玩家皮肤仍全部经 ISkinStore 读写。
// 安全边界：zip 条目名只用于匹配用户名，绝不参与拼接落盘路径（zip-slip 防御）；
//   导入体上限 4MB、条目数上限 200（超限整请求拒绝）；单条 PNG 仍过 ISkinStore.Set 校验。
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Content;

internal sealed class SkinPoolFeature
{
    private const string PagePath = "/admin/skinpool";
    private const string ApiPath = "/api/v1/admin/skinpool";
    private const string ExportPath = "/api/v1/admin/skinpool/export.zip";
    private const string ImportPath = "/api/v1/admin/skinpool/import";
    private const string DefaultPath = "/api/v1/admin/skinpool/default";
    private const string DefaultPngPath = "/api/v1/admin/skinpool/default.png";
    private const string ApplyPath = "/api/v1/admin/skinpool/apply-default";

    private const int MaxZipBytes = 4 * 1024 * 1024;
    private const int MaxEntries = 200;
    private const int MaxSkinBytes = 256 * 1024;
    private const int MaxDefaultBody = 1024 * 1024;

    private readonly IPluginContext _ctx;
    private readonly IStore _store;
    private readonly ISkinStore _skins;
    private readonly IAccountStore _accounts;

    internal SkinPoolFeature(IPluginContext ctx)
    {
        _ctx = ctx;
        _store = ctx.Store;
        _skins = ctx.Resolve<ISkinStore>();
        _accounts = ctx.Resolve<IAccountStore>();
        if (_skins is null) throw new InvalidOperationException("ISkinStore 服务不可用（platform 未提供）");
    }

    internal void Register()
    {
        _ctx.Nav("内容与皮肤", PagePath, "皮肤批处理");
        _ctx.Feature("skinpool", "皮肤批处理", PagePath);

        _ctx.Page(PagePath, "skinpool");
        _ctx.Route("GET", ApiPath, ApiStatus);
        _ctx.Route("GET", ExportPath, ApiExport);
        _ctx.Route("POST", ImportPath, ApiImport);
        _ctx.Route("POST", DefaultPath, ApiDefault);
        _ctx.Route("GET", DefaultPngPath, ApiDefaultPng);
        _ctx.Route("POST", ApplyPath, ApiApplyDefault);
    }

    // ------------------------------ 默认皮肤池（IStore 文件层） ------------------------------

    /// <summary>默认皮肤文件的相对路径：model 已按白名单归一，只可能是 classic / slim。</summary>
    private static string PoolPath(string model) =>
        "skinpool/default-" + (model == "slim" ? "slim" : "classic") + ".png";

    /// <summary>读默认皮肤字节；不存在或读失败返回 null（视为该模型无默认皮肤）。</summary>
    private async Task<byte[]> LoadDefaultAsync(string model)
    {
        try
        {
            var bytes = await _store.ReadBytesAsync(PoolPath(model));
            return bytes is { Length: > 0 } ? bytes : null;
        }
        catch (Exception ex)
        {
            _ctx.Log?.Warn($"读取默认皮肤失败（{model}）: {ex.Message}");
            return null;
        }
    }

    /// <summary>原子写默认皮肤（交给 IStore 的 temp+rename）。</summary>
    private async Task<(bool Ok, string Error)> SaveDefaultAsync(string model, byte[] png)
    {
        try
        {
            await _store.WriteBytesAsync(PoolPath(model), png);
            return (true, "");
        }
        catch (Exception ex)
        {
            return (false, $"写入默认皮肤失败: {ex.Message}");
        }
    }

    /// <summary>删除默认皮肤；返回 (是否存在并删除, 错误)。</summary>
    private async Task<(bool Deleted, string Error)> DeleteDefaultAsync(string model)
    {
        try
        {
            var exists = await _store.ExistsAsync(PoolPath(model));
            if (!exists) return (false, "");
            var deleted = await _store.DeleteAsync(PoolPath(model));
            return (deleted, deleted ? "" : $"删除默认皮肤失败: {PoolPath(model)}");
        }
        catch (Exception ex)
        {
            return (false, $"删除默认皮肤失败: {ex.Message}");
        }
    }

    /// <summary>默认皮肤 PNG 体检：优先用 platform 的 ISkinStore.ValidatePng（同一套规则/文案），回退本地 PngCheck。</summary>
    private (bool Ok, string Error) ValidatePoolPng(byte[] data)
    {
        if (_skins is not null)
        {
            try
            {
                if (_skins.ValidatePng(data, out var err)) return (true, "");
                return (false, string.IsNullOrEmpty(err) ? "皮肤校验未通过" : err);
            }
            catch
            {
                // 服务实现异常时回退本地校验
            }
        }
        return PngCheck.Validate(data);
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>GET /api/v1/admin/skinpool —— 统计快照。</summary>
    private async Task ApiStatus(ReqCtx req)
    {
        if (!await ContentCommon.RequireAdminAsync(req, _ctx)) return;

        var entries = (_skins?.List() ?? Array.Empty<SkinInfo>())
            .OrderBy(e => e.Username ?? "", StringComparer.Ordinal)
            .ToList();
        var users = _accounts?.ListUsers() ?? Array.Empty<UserSummary>();
        var withSkin = 0;
        foreach (var u in users)
        {
            if (_skins is not null && _skins.TryGetByUsername(u.Username, out _)) withSkin++;
        }

        var classicBytes = (await LoadDefaultAsync("classic"))?.Length ?? 0;
        var slimBytes = (await LoadDefaultAsync("slim"))?.Length ?? 0;

        var items = new List<object>(entries.Count);
        foreach (var e in entries)
        {
            items.Add(new
            {
                username = e.Username ?? "",
                uuid = e.Uuid ?? "",
                model = e.Model == "slim" ? "slim" : "classic",
                bytes = e.Bytes > 0 ? e.Bytes : (_skins.ReadBytes(e.Uuid)?.Length ?? 0),
                updatedAt = ToUnixSeconds(e.UpdatedAt),
            });
        }

        await req.WriteOkAsync(new
        {
            skins = entries.Count,
            withSkin,
            withoutSkin = users.Count - withSkin,
            defaults = new
            {
                classic = new { exists = classicBytes > 0, bytes = classicBytes },
                slim = new { exists = slimBytes > 0, bytes = slimBytes },
            },
            items,
        });
    }

    /// <summary>GET /api/v1/admin/skinpool/export.zip —— 全部皮肤打成一个 zip 下载。</summary>
    private async Task ApiExport(ReqCtx req)
    {
        if (!await ContentCommon.RequireAdminAsync(req, _ctx)) return;

        var entries = (_skins?.List() ?? Array.Empty<SkinInfo>())
            .OrderBy(e => e.Username ?? "", StringComparer.Ordinal)
            .ToList();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var packed = 0;
        var skipped = 0;
        byte[] zipBytes;

        using (var ms = new MemoryStream())
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var e in entries)
                {
                    // 磁盘上有记录但文件丢了（手工删过 / 迁移不完整）：跳过，不让整次导出失败
                    var png = _skins.ReadBytes(e.Uuid);
                    if (png is null || png.Length == 0)
                    {
                        skipped++;
                        continue;
                    }
                    var entry = zip.CreateEntry(EntryName(e, used), CompressionLevel.Optimal);
                    using var s = entry.Open();
                    s.Write(png, 0, png.Length);
                    packed++;
                }
            }
            zipBytes = ms.ToArray();
        }

        var name = "skins-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".zip";
        // 响应头必须在开始写正文之前设置
        req.SetHeader("Content-Disposition", "attachment; filename=\"" + name + "\"");
        _ctx.Log?.Info($"皮肤导出：打包 {packed} 份，跳过 {skipped} 份，{zipBytes.Length} 字节");
        await req.WriteBytesAsync(zipBytes, "application/zip", 200);
    }

    /// <summary>生成压缩包内的条目名：只保留纯文件名部分；重名追加 -2/-3 序号。</summary>
    private static string EntryName(SkinInfo e, HashSet<string> used)
    {
        var username = e.Username ?? "";
        var baseName = IsValidUsername(username) ? username : StripDashes(e.Uuid);
        // 兜底：即便前两条都不成立，也只留安全字符，绝不出现 / \ : .. 之类
        var safe = new string(baseName.Where(c => char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-').ToArray());
        if (safe.Length == 0) safe = "skin";

        var name = safe;
        var n = 2;
        while (!used.Add(name + ".png")) name = safe + "-" + n++;
        return name + ".png";
    }

    /// <summary>POST /api/v1/admin/skinpool/import —— 请求体就是 zip 原始字节。</summary>
    private async Task ApiImport(ReqCtx req)
    {
        if (!await ContentCommon.RequireAdminAsync(req, _ctx)) return;

        var raw = req.BodyBytes ?? Array.Empty<byte>();
        if (raw.Length > MaxZipBytes)
        {
            await req.WriteErrorAsync(ErrorCodes.PayloadTooLarge, $"导入请求体超过 {MaxZipBytes} 字节上限（4MB）", 413);
            return;
        }
        if (raw.Length == 0)
        {
            await ContentCommon.BadRequestAsync(req, "请求体为空，应为 zip 压缩包的原始字节");
            return;
        }

        var forced = "";
        if (req.Query is not null && req.Query.TryGetValue("model", out var qModel))
            forced = (qModel ?? "").Trim();
        if (forced != "classic" && forced != "slim") forced = "";

        var imported = 0;
        var failed = 0;
        var skipped = 0;
        var details = new List<object>();

        try
        {
            using var ms = new MemoryStream(raw, writable: false);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read);

            // 条目数闸门放在最前面：超限整请求拒绝，绝不做"悄悄只导入前 200 个"的半成品
            if (zip.Entries.Count > MaxEntries)
            {
                await req.WriteErrorAsync(ErrorCodes.TooManyEntries,
                    $"压缩包内条目数 {zip.Entries.Count} 超过上限 {MaxEntries}", 400);
                return;
            }

            foreach (var entry in zip.Entries)
            {
                // 目录条目（Name 为空）：跳过。只读 entry.Name，绝不读 entry.FullName（zip-slip 防御）
                if (entry.Name.Length == 0)
                {
                    skipped++;
                    continue;
                }
                if (!Path.GetExtension(entry.Name).Equals(".png", StringComparison.OrdinalIgnoreCase))
                {
                    skipped++; // 非 .png 静默跳过
                    continue;
                }

                // zip-slip 核心：只取纯文件名（丢弃任何目录部分），它只用来匹配用户名
                var name = Path.GetFileNameWithoutExtension(entry.Name);

                if (!IsValidUsername(name))
                {
                    failed++;
                    details.Add(new { name, ok = false, message = "用户名不合法（需 3-16 位字母/数字/下划线）" });
                    continue;
                }
                if (_accounts is null || !_accounts.UserExists(name))
                {
                    failed++;
                    details.Add(new { name, ok = false, message = "账号不存在（导入不会自动建号）" });
                    continue;
                }
                if (entry.Length > MaxSkinBytes)
                {
                    failed++;
                    details.Add(new { name, ok = false, message = $"条目过大（{entry.Length} 字节，上限 {MaxSkinBytes}）" });
                    continue;
                }

                byte[] png;
                try
                {
                    using var es = entry.Open();
                    png = ReadStreamLimited(es, MaxSkinBytes);
                }
                catch (Exception ex)
                {
                    failed++;
                    details.Add(new { name, ok = false, message = "读取条目失败: " + ex.Message });
                    continue;
                }
                if (png is null)
                {
                    failed++;
                    details.Add(new { name, ok = false, message = "条目解压后超过 256KB 上限（疑似压缩炸弹）" });
                    continue;
                }

                var model = forced;
                if (model.Length == 0)
                    model = _skins.TryGetByUsername(name, out var prev) && prev is not null ? (prev.Model == "slim" ? "slim" : "classic") : "classic";

                var error = _skins.Set(name, png, model);
                if (error is not null)
                {
                    failed++;
                    details.Add(new { name, ok = false, message = string.IsNullOrEmpty(error) ? "皮肤校验未通过" : error });
                    continue;
                }
                imported++;
                details.Add(new { name, ok = true, message = "" });
            }
        }
        catch (InvalidDataException)
        {
            await ContentCommon.BadRequestAsync(req, "不是合法的 zip 压缩包（或使用了不支持的压缩算法）");
            return;
        }
        catch (Exception ex)
        {
            _ctx.Log?.Error($"皮肤导入失败: {ex.Message}");
            await req.WriteErrorAsync(ErrorCodes.Internal, "解析压缩包时发生内部错误", 500);
            return;
        }

        _ctx.Log?.Info($"皮肤导入完成：成功 {imported}，失败 {failed}，跳过 {skipped}");
        await req.WriteOkAsync(new { imported, failed, details });
    }

    /// <summary>POST /api/v1/admin/skinpool/default —— 上传 {"model","pngBase64"} / 删除 {"model","delete":true}。</summary>
    private async Task ApiDefault(ReqCtx req)
    {
        if (!await ContentCommon.RequireAdminAsync(req, _ctx)) return;

        var text = req.BodyText ?? "";
        if (Encoding.UTF8.GetByteCount(text) > MaxDefaultBody)
        {
            await req.WriteErrorAsync("PAYLOAD_TOO_LARGE",
                $"请求体超过 {MaxDefaultBody} 字节上限（默认皮肤 PNG 上限 {MaxSkinBytes} 字节）", 413);
            return;
        }
        var parsed = ContentCommon.ParseObject(text);
        if (parsed is null)
        {
            await ContentCommon.BadRequestAsync(req, "请求体不是合法 JSON 对象");
            return;
        }
        var root = parsed.Value;
        if (!TryModel(root, out var model))
        {
            await ContentCommon.BadRequestAsync(req, "缺少或非法的 model 字段（只能是 classic 或 slim）");
            return;
        }

        if (root.TryGetProperty("delete", out var del) && del.ValueKind == JsonValueKind.True)
        {
            var (deleted, delError) = await DeleteDefaultAsync(model);
            if (delError.Length > 0)
            {
                await req.WriteErrorAsync(ErrorCodes.Internal, delError, 500);
                return;
            }
            if (!deleted)
            {
                await req.WriteErrorAsync(ErrorCodes.NotFound, $"{model} 没有已保存的默认皮肤", 404);
                return;
            }
            _ctx.Log?.Info($"已删除默认皮肤（{model}）");
            await req.WriteOkAsync(new { model, deleted = true, exists = false });
            return;
        }

        if (!ContentCommon.TryString(root, "pngBase64", out var b64))
        {
            await ContentCommon.BadRequestAsync(req, "缺少字符串字段 pngBase64（应为 PNG 文件的 base64，不带 data: 前缀）；删除请传 delete:true");
            return;
        }
        // 容错：前端若误把 data URL 整串发来，顺手剥掉前缀
        var comma = b64.IndexOf("base64,", StringComparison.OrdinalIgnoreCase);
        if (b64.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma >= 0)
            b64 = b64[(comma + "base64,".Length)..];

        byte[] png;
        try
        {
            png = Convert.FromBase64String(b64);
        }
        catch (FormatException)
        {
            await ContentCommon.BadRequestAsync(req, "pngBase64 不是合法的 base64 字符串");
            return;
        }

        var (ok, error) = ValidatePoolPng(png);
        if (!ok)
        {
            await ContentCommon.BadRequestAsync(req, error);
            return;
        }
        var (savedOk, saveError) = await SaveDefaultAsync(model, png);
        if (!savedOk)
        {
            await req.WriteErrorAsync(ErrorCodes.Internal, saveError, 500);
            return;
        }

        _ctx.Log?.Info($"已保存默认皮肤（{model}，{png.Length} 字节）");
        await req.WriteOkAsync(new { model, saved = true, exists = true, bytes = png.Length });
    }

    /// <summary>GET /api/v1/admin/skinpool/default.png?model=classic —— 默认皮肤预览字节（需 Bearer）。</summary>
    private async Task ApiDefaultPng(ReqCtx req)
    {
        if (!await ContentCommon.RequireAdminAsync(req, _ctx)) return;

        var model = "classic";
        if (req.Query is not null && req.Query.TryGetValue("model", out var qModel) && (qModel ?? "").Trim() == "slim")
            model = "slim";
        var png = await LoadDefaultAsync(model);
        if (png is null)
        {
            await req.WriteErrorAsync(ErrorCodes.NotFound, $"{model} 没有已保存的默认皮肤", 404);
            return;
        }
        await req.WriteBytesAsync(png, "image/png", 200);
    }

    /// <summary>POST /api/v1/admin/skinpool/apply-default —— {"model":"classic","confirm":"APPLY"}。</summary>
    private async Task ApiApplyDefault(ReqCtx req)
    {
        if (!await ContentCommon.RequireAdminAsync(req, _ctx)) return;

        var parsed = ContentCommon.ParseObject(req.BodyText ?? "");
        if (parsed is null)
        {
            await ContentCommon.BadRequestAsync(req, "请求体不是合法 JSON 对象");
            return;
        }
        var root = parsed.Value;
        if (!TryModel(root, out var model))
        {
            await ContentCommon.BadRequestAsync(req, "缺少或非法的 model 字段（只能是 classic 或 slim）");
            return;
        }
        if (!ContentCommon.TryString(root, "confirm", out var confirm) ||
            !string.Equals(confirm, "APPLY", StringComparison.Ordinal))
        {
            await req.WriteErrorAsync(ErrorCodes.ConfirmMismatch, "confirm 必须是 APPLY（用于二次确认）", 400);
            return;
        }

        var png = await LoadDefaultAsync(model);
        if (png is null)
        {
            await req.WriteErrorAsync(ErrorCodes.NotFound,
                $"{model} 没有已保存的默认皮肤，请先上传一张再一键应用", 404);
            return;
        }

        var applied = 0;
        var failed = 0;
        var users = _accounts?.ListUsers() ?? Array.Empty<UserSummary>();
        foreach (var u in users)
        {
            // 已有皮肤的账号不覆盖
            if (_skins.TryGetByUsername(u.Username, out _)) continue;
            var error = _skins.Set(u.Username, png, model);
            if (error is null) applied++;
            else failed++;
        }

        _ctx.Log?.Info($"一键应用默认皮肤（{model}）：成功 {applied}，失败 {failed}");
        await req.WriteOkAsync(new { applied, failed });
    }

    // ------------------------------ 请求体工具 ------------------------------

    /// <summary>从流里读最多 max 字节；超出上限返回 null（不把可疑的大条目读进内存）。</summary>
    private static byte[] ReadStreamLimited(Stream s, int max)
    {
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        var total = 0;
        int n;
        while ((n = s.Read(buf, 0, buf.Length)) > 0)
        {
            total += n;
            if (total > max) return null;
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    /// <summary>严格取 model 字段：只接受 classic / slim 两个字面量。</summary>
    private static bool TryModel(JsonElement root, out string model)
    {
        model = "classic";
        if (!ContentCommon.TryString(root, "model", out var raw)) return false;
        raw = raw.Trim();
        if (raw == "classic" || raw == "slim")
        {
            model = raw;
            return true;
        }
        return false;
    }

    // ------------------------------ 小工具 ------------------------------

    /// <summary>账号规则：3–16 位字母/数字/下划线（与平台 IAccountStore 一致）。</summary>
    private static bool IsValidUsername(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length < 3 || name.Length > 16) return false;
        foreach (var c in name)
        {
            var ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_';
            if (!ok) return false;
        }
        return true;
    }

    private static string StripDashes(string uuid) => (uuid ?? "").Replace("-", "");

    /// <summary>DateTimeOffset → unix 秒（未设置/早于 1970 记 0，与旧 DTO 的 long 口径一致）。</summary>
    private static long ToUnixSeconds(DateTimeOffset t) =>
        t > DateTimeOffset.UnixEpoch ? t.ToUnixTimeSeconds() : 0;
}
