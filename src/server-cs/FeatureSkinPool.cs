// FeatureSkinPool.cs —— 面板功能：皮肤批处理（导入/导出 zip）与默认皮肤池
//
// 页面：GET  /admin/skinpool
// 接口：GET  /api/v1/admin/skinpool                  统计 + 皮肤清单 + 默认池状态
//       GET  /api/v1/admin/skinpool/export.zip      打包全部皮肤为 zip（条目名 <用户名>.png）
//       POST /api/v1/admin/skinpool/import          请求体 = zip 原始字节，批量导入
//       POST /api/v1/admin/skinpool/default         {"model","pngBase64"} 上传默认皮肤 / {"model","delete":true} 删除
//       GET  /api/v1/admin/skinpool/default.png     预览某模型默认皮肤（需 Bearer，前端取 blob 后转 objectURL）
//       POST /api/v1/admin/skinpool/apply-default   {"model","confirm":"APPLY"} 给所有无皮肤账号应用默认皮肤
//
// 存在理由：换机器迁移或批量上皮肤时，只能一张张在 /admin/skins 上传；没皮肤的玩家外观也不统一。
// 本模块只调用 SkinStore / Accounts 的既有公开方法，不改动它们，也不碰 backups/ 的保留策略
// （默认皮肤池自己用 <AppContext.BaseDirectory>/skinpool/ 目录）。
//
// 安全边界（重要）：
//   1) 所有接口一律 RequireAdmin：皮肤是玩家可见资产，批量读写更必须有管理员令牌；
//   2) **zip-slip 防御**：压缩包里的条目名**只用于匹配用户名**，绝不参与拼接任何输出/落盘路径。
//      取名字只用 Path.GetFileNameWithoutExtension(entry.Name)（纯文件名，目录部分直接丢弃），
//      全程不碰 entry.FullName；真正的落盘路径一律由 SkinStore.Set 内部按 UUID 生成；
//   3) 上传体积：导入体上限 4MB，自己流式读（先看 ContentLength 再累计计数），
//      超限一律 413 PAYLOAD_TOO_LARGE —— **不能**用 Resp.ReadBody（64KB 上限）；
//   4) 条目数上限 200：超出整请求 400（不部分导入），避免一次打包把服务端拖死；
//   5) 每个 PNG 仍要过 SkinStore.Set 的既有校验（magic / 64x64或64x32 / 256KB），
//      失败逐条记录、不中断整体导入；
//   6) 进 HTML 的动态文本全部过 Shell.Esc；前端只用 createElement + textContent。
using System.IO.Compression;
using System.Text.Json;

namespace Xyl;

internal sealed class FeatureSkinPool : IFeature
{
    private const string PagePath = "/admin/skinpool";
    private const string ApiPath = "/api/v1/admin/skinpool";
    private const string ExportPath = "/api/v1/admin/skinpool/export.zip";
    private const string ImportPath = "/api/v1/admin/skinpool/import";
    private const string DefaultPath = "/api/v1/admin/skinpool/default";
    private const string DefaultPngPath = "/api/v1/admin/skinpool/default.png";
    private const string ApplyPath = "/api/v1/admin/skinpool/apply-default";

    /// <summary>导入 zip 的请求体上限：4MB。200 张 256KB 的皮肤压缩后通常远小于此。</summary>
    private const int MaxZipBytes = 4 * 1024 * 1024;

    /// <summary>单次导入的条目数上限（含目录条目）。超出整请求拒绝，不做部分导入。</summary>
    private const int MaxEntries = 200;

    /// <summary>与 SkinStore.ValidatePng 的上限保持一致：前端据此提前拦截，省一次往返。</summary>
    private const int MaxSkinBytes = 256 * 1024;

    /// <summary>默认皮肤上传体上限：256KB 的 PNG 用 base64 表达约 350KB，取 1MB 留足 JSON 外壳余量。</summary>
    private const int MaxDefaultBody = 1024 * 1024;

    /// <summary>本页专用微调样式（共享的 panel.css 不能改，功能页样式只放自己这里）。</summary>
    private const string Head =
        "<style>" +
        "img.pool-preview{width:96px;height:96px;image-rendering:pixelated;border:1px solid #d0d7de;" +
        "border-radius:4px;background:#f6f8fa;display:none;margin-top:6px}" +
        "input.pool-confirm{min-width:140px}" +
        "</style>";

    public string Id => "skinpool";

    public string Title => "皮肤批处理";

    public void Register(FeatureRouter r)
    {
        r.Nav(PagePath, Title);
        r.Page(PagePath, _ => Shell.Admin("皮肤批处理", PagePath, BodyTemplate, Head, Script));
        r.Get(ApiPath, ApiStatus);
        r.Get(ExportPath, ApiExport);
        r.Post(ImportPath, ApiImport);
        r.Post(DefaultPath, ApiDefault);
        r.Get(DefaultPngPath, ApiDefaultPng);
        r.Post(ApplyPath, ApiApplyDefault);
    }

    // ------------------------------ 默认皮肤池（文件层） ------------------------------

    /// <summary>默认皮肤池目录：程序基目录下的 skinpool/，与 backups/ 完全分开，不受其保留策略影响。</summary>
    private static string PoolDir => Path.Combine(AppContext.BaseDirectory, "skinpool");

    /// <summary>
    /// 默认皮肤文件路径。文件名固定为 default-classic.png / default-slim.png，
    /// model 在这里已经过白名单归一（只可能是 classic 或 slim），所以不存在路径注入面。
    /// </summary>
    private static string PoolFile(string model) =>
        Path.Combine(PoolDir, "default-" + (model == "slim" ? "slim" : "classic") + ".png");

    /// <summary>读默认皮肤字节；不存在或读失败返回 null（视为该模型无默认皮肤）。</summary>
    private static byte[]? LoadDefault(string model)
    {
        try
        {
            var path = PoolFile(model);
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch (Exception ex)
        {
            Log.Warn($"读取默认皮肤失败（{model}）: {ex.Message}");
            return null;
        }
    }

    /// <summary>原子写默认皮肤（先写 .tmp 再 Move(overwrite)），避免半截文件被当成可用默认皮肤。</summary>
    private static bool SaveDefault(string model, byte[] png, out string error)
    {
        error = "";
        try
        {
            Directory.CreateDirectory(PoolDir);
            var path = PoolFile(model);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, png);
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            error = $"写入默认皮肤失败: {ex.Message}";
            return false;
        }
    }

    private static bool DeleteDefault(string model, out string error)
    {
        error = "";
        var path = PoolFile(model);
        try
        {
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
        catch (Exception ex)
        {
            error = $"删除默认皮肤失败: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 默认皮肤的 PNG 体检：magic + IHDR 尺寸 + 体积上限。
    /// 说明：默认皮肤不属于任何玩家，走不了 SkinStore.Set 的校验，所以这里本地做一遍同样的三项检查；
    /// 真正应用到玩家时还会再过一次 SkinStore.Set（那边有完整校验），属于双保险。
    /// </summary>
    private static (bool Ok, string Error) ValidatePoolPng(byte[] data)
    {
        if (data.Length == 0) return (false, "皮肤数据为空");
        if (data.Length > MaxSkinBytes) return (false, $"皮肤文件过大（{data.Length} 字节，上限 {MaxSkinBytes}）");
        if (data.Length < 24) return (false, "不是有效的 PNG（文件过短）");
        ReadOnlySpan<byte> magic = stackalloc byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        for (var i = 0; i < magic.Length; i++)
        {
            if (data[i] != magic[i]) return (false, "不是有效的 PNG（magic 不匹配）");
        }
        if (data[12] != (byte)'I' || data[13] != (byte)'H' || data[14] != (byte)'D' || data[15] != (byte)'R')
            return (false, "PNG 缺少 IHDR 块");
        var width = (data[16] << 24) | (data[17] << 16) | (data[18] << 8) | data[19];
        var height = (data[20] << 24) | (data[21] << 16) | (data[22] << 8) | data[23];
        if (!(width == 64 && (height == 64 || height == 32)))
            return (false, $"皮肤尺寸必须是 64x64 或 64x32，当前 {width}x{height}");
        return (true, "");
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>
    /// GET /api/v1/admin/skinpool —— 统计快照。
    /// skins = 皮肤库记录数（可能含已删号残留）；withSkin/withoutSkin 以账号为准，
    /// 因此三者之间不一定满足 skins == withSkin（残留记录会体现在差值里）。
    /// </summary>
    private static async Task ApiStatus(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var entries = SkinStore.List();
        var users = app.Accounts.ListUsers();
        var withSkin = 0;
        foreach (var u in users)
        {
            if (SkinStore.TryGet(u.Username, out _)) withSkin++;
        }

        var classicBytes = LoadDefault("classic")?.Length ?? 0;
        var slimBytes = LoadDefault("slim")?.Length ?? 0;

        var body = Json.Ok(new
        {
            skins = entries.Count,
            withSkin,
            withoutSkin = users.Count - withSkin,
            defaults = new
            {
                classic = new { exists = classicBytes > 0, bytes = classicBytes },
                slim = new { exists = slimBytes > 0, bytes = slimBytes },
            },
            items = entries.Select(e => new
            {
                username = e.Username,
                uuid = e.Uuid,
                model = e.Model,
                bytes = e.Bytes,
                updatedAt = e.UpdatedAt,
            }),
        });
        await Resp.Json(ctx, 200, body);
    }

    /// <summary>
    /// GET /api/v1/admin/skinpool/export.zip —— 全部皮肤打成一个 zip 下载。
    /// 条目名用用户名（已通过 IsValidUsername 的只有字母/数字/下划线，天然无路径分隔符），
    /// 但仍然做两道兜底：非法用户名退化用 UUID、重名追加序号 —— 保证压缩包内条目名唯一且干净。
    /// 下载文件名用服务器本地时间：skins-&lt;yyyyMMdd-HHmmss&gt;.zip。
    /// </summary>
    private static async Task ApiExport(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var entries = SkinStore.List();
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
                    var png = SkinStore.ReadBytesByUuid(e.Uuid);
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
        ctx.Response.Headers["Content-Disposition"] = "attachment; filename=\"" + name + "\"";
        Log.Info($"皮肤导出：打包 {packed} 份，跳过 {skipped} 份，{zipBytes.Length} 字节");
        await Resp.Bytes(ctx, 200, "application/zip", zipBytes);
    }

    /// <summary>
    /// 生成压缩包内的条目名：只保留纯文件名部分，任何路径成分都进不来。
    /// 重名时追加 -2/-3 序号（同名但大小写不同的用户名也视为重名，避免解压工具互相覆盖）。
    /// </summary>
    private static string EntryName(SkinEntry e, HashSet<string> used)
    {
        var baseName = Accounts.IsValidUsername(e.Username) ? e.Username : Accounts.StripDashes(e.Uuid);
        // 兜底：即便前两条都不成立，也只留安全字符，绝不出现 / \ : .. 之类
        var safe = new string(baseName.Where(c => char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-').ToArray());
        if (safe.Length == 0) safe = "skin";

        var name = safe;
        var n = 2;
        while (!used.Add(name + ".png")) name = safe + "-" + n++;
        return name + ".png";
    }

    /// <summary>
    /// POST /api/v1/admin/skinpool/import —— 请求体就是 zip 原始字节（Content-Type: application/zip）。
    /// 流程：限长读入 → 开 ZipArchive → 条目数 >200 整请求 400 → 逐条目（跳过目录、只处理 .png）
    ///       → 用纯文件名匹配用户名（zip-slip 防御）→ 账号必须已存在 → 单条大小闸门 → SkinStore.Set。
    /// 单条失败只记录不中断；返回逐条 details，前端据此显示成功/失败清单。
    /// 模型选择：query 里的 model=classic|slim 可强制覆盖；否则沿用该玩家已有皮肤的模型，没有则 classic。
    /// </summary>
    private static async Task ApiImport(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var raw = await ReadBytesLimited(ctx, MaxZipBytes);
        if (raw is null)
        {
            await Resp.Json(ctx, 413,
                Json.Error("PAYLOAD_TOO_LARGE", $"导入请求体超过 {MaxZipBytes} 字节上限（4MB）"));
            return;
        }
        if (raw.Length == 0)
        {
            await BadRequest(ctx, "请求体为空，应为 zip 压缩包的原始字节");
            return;
        }

        var forced = (ctx.Request.Query["model"].ToString() ?? "").Trim();
        if (forced != "classic" && forced != "slim") forced = "";

        var imported = 0;
        var failed = 0;
        var skipped = 0;
        var details = new List<object>();

        try
        {
            using var ms = new MemoryStream(raw, writable: false);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read);

            // 条目数闸门放在最前面：超限就整请求拒绝，绝不做"悄悄只导入前 200 个"的半成品
            if (zip.Entries.Count > MaxEntries)
            {
                await Resp.Json(ctx, 400,
                    Json.Error("TOO_MANY_ENTRIES", $"压缩包内条目数 {zip.Entries.Count} 超过上限 {MaxEntries}"));
                return;
            }

            foreach (var entry in zip.Entries)
            {
                // 目录条目（Name 为空）：跳过。注意这里只用 entry.Name——
                // entry.FullName 里可能带 ../ 之类，本模块从头到尾不读它，也就无从拼路径。
                if (entry.Name.Length == 0)
                {
                    skipped++;
                    continue;
                }
                if (!Path.GetExtension(entry.Name).Equals(".png", StringComparison.OrdinalIgnoreCase))
                {
                    skipped++;   // 非 .png 静默跳过：一个 zip 里混进 README/缩略图不该算"失败"
                    continue;
                }

                // ★ zip-slip 核心：只取纯文件名（丢弃任何目录部分），它只用来匹配用户名
                var name = Path.GetFileNameWithoutExtension(entry.Name);

                if (!Accounts.IsValidUsername(name))
                {
                    failed++;
                    details.Add(new { name, ok = false, message = "用户名不合法（需 3-16 位字母/数字/下划线）" });
                    continue;
                }
                if (!app.Accounts.UserExists(name))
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

                byte[]? png;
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
                    model = SkinStore.TryGet(name, out var prev) ? prev.Model : "classic";

                // 保存前的所有校验（PNG magic / 尺寸 / 256KB）都在 SkinStore.Set 内部，错误原文透传
                var (ok, error) = SkinStore.Set(name, png, model);
                if (!ok)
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
            await BadRequest(ctx, "不是合法的 zip 压缩包（或使用了不支持的压缩算法）");
            return;
        }
        catch (Exception ex)
        {
            Log.Error($"皮肤导入失败: {ex.Message}");
            await Resp.Json(ctx, 500, Json.Error("INTERNAL", "解析压缩包时发生内部错误"));
            return;
        }

        Log.Info($"皮肤导入完成：成功 {imported}，失败 {failed}，跳过 {skipped}");
        await Resp.Json(ctx, 200, Json.Ok(new { imported, failed, details }));
    }

    /// <summary>
    /// POST /api/v1/admin/skinpool/default —— 两个动作合用一个端点：
    ///   上传：{"model":"classic","pngBase64":"..."}（≤256KB）
    ///   删除：{"model":"classic","delete":true}
    /// model 必须显式给出且只能是 classic/slim（不做"猜一个"的容错，避免误覆盖另一个模型）。
    /// </summary>
    private static async Task ApiDefault(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var text = await ReadTextLimited(ctx, MaxDefaultBody);
        if (text is null)
        {
            await Resp.Json(ctx, 413,
                Json.Error("PAYLOAD_TOO_LARGE", $"请求体超过 {MaxDefaultBody} 字节上限（默认皮肤 PNG 上限 {MaxSkinBytes} 字节）"));
            return;
        }
        if (!Program.TryParseObject(text, out var root))
        {
            await BadRequest(ctx, "请求体不是合法 JSON 对象");
            return;
        }
        if (!TryModel(root, out var model))
        {
            await BadRequest(ctx, "缺少或非法的 model 字段（只能是 classic 或 slim）");
            return;
        }

        if (root.TryGetProperty("delete", out var del) && del.ValueKind == JsonValueKind.True)
        {
            var deleted = DeleteDefault(model, out var delError);
            if (delError.Length > 0)
            {
                await Resp.Json(ctx, 500, Json.Error("INTERNAL", delError));
                return;
            }
            if (!deleted)
            {
                await Resp.Json(ctx, 404, Json.Error("NOT_FOUND", $"{model} 没有已保存的默认皮肤"));
                return;
            }
            Log.Info($"已删除默认皮肤（{model}）");
            await Resp.Json(ctx, 200, Json.Ok(new { model, deleted = true, exists = false }));
            return;
        }

        if (!Program.TryString(root, "pngBase64", out var b64))
        {
            await BadRequest(ctx, "缺少字符串字段 pngBase64（应为 PNG 文件的 base64，不带 data: 前缀）；删除请传 delete:true");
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
            await BadRequest(ctx, "pngBase64 不是合法的 base64 字符串");
            return;
        }

        var (ok, error) = ValidatePoolPng(png);
        if (!ok)
        {
            await BadRequest(ctx, error);
            return;
        }
        if (!SaveDefault(model, png, out var saveError))
        {
            await Resp.Json(ctx, 500, Json.Error("INTERNAL", saveError));
            return;
        }

        Log.Info($"已保存默认皮肤（{model}，{png.Length} 字节）");
        await Resp.Json(ctx, 200, Json.Ok(new { model, saved = true, exists = true, bytes = png.Length }));
    }

    /// <summary>
    /// GET /api/v1/admin/skinpool/default.png?model=classic —— 默认皮肤预览字节。
    /// 页面上的 &lt;img&gt; 无法带 Bearer 头，所以前端用 fetch 取 blob 再转 objectURL；
    /// 缓存时间给 0，上传新默认皮肤后刷新页面立刻能看到新图。
    /// </summary>
    private static async Task ApiDefaultPng(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var model = (ctx.Request.Query["model"].ToString() ?? "").Trim();
        if (model != "slim") model = "classic";
        var png = LoadDefault(model);
        if (png is null)
        {
            await Resp.Json(ctx, 404, Json.Error("NOT_FOUND", $"{model} 没有已保存的默认皮肤"));
            return;
        }
        await Resp.Bytes(ctx, 200, "image/png", png);
    }

    /// <summary>
    /// POST /api/v1/admin/skinpool/apply-default —— {"model":"classic","confirm":"APPLY"}。
    /// confirm 必须是字面量 APPLY（大小写敏感），防止误点；默认皮肤不存在返回 404。
    /// 遍历全部账号，只给 SkinStore 里**没有**皮肤的账号写；已有皮肤的一个都不动。
    /// </summary>
    private static async Task ApiApplyDefault(HttpContext ctx, AppCtx app)
    {
        if (!await Program.RequireAdmin(ctx, app)) return;

        var body = await Resp.ReadBody(ctx);
        if (body is null)
        {
            await BadRequest(ctx, "请求体超过 64KB 上限");
            return;
        }
        if (!Program.TryParseObject(body, out var root))
        {
            await BadRequest(ctx, "请求体不是合法 JSON 对象");
            return;
        }
        if (!TryModel(root, out var model))
        {
            await BadRequest(ctx, "缺少或非法的 model 字段（只能是 classic 或 slim）");
            return;
        }
        if (!Program.TryString(root, "confirm", out var confirm) ||
            !string.Equals(confirm, "APPLY", StringComparison.Ordinal))
        {
            await Resp.Json(ctx, 400,
                Json.Error("CONFIRM_MISMATCH", "confirm 必须是 APPLY（用于二次确认）"));
            return;
        }

        var png = LoadDefault(model);
        if (png is null)
        {
            await Resp.Json(ctx, 404, Json.Error("NOT_FOUND",
                $"{model} 没有已保存的默认皮肤，请先上传一张再一键应用"));
            return;
        }

        var applied = 0;
        var failed = 0;
        foreach (var u in app.Accounts.ListUsers())
        {
            if (SkinStore.TryGet(u.Username, out _)) continue;   // 已有皮肤的账号不覆盖
            var (ok, _) = SkinStore.Set(u.Username, png, model);
            if (ok) applied++;
            else failed++;
        }

        Log.Info($"一键应用默认皮肤（{model}）：成功 {applied}，失败 {failed}");
        await Resp.Json(ctx, 200, Json.Ok(new { applied, failed }));
    }

    // ------------------------------ 请求体工具 ------------------------------

    /// <summary>
    /// 读原始字节正文（指定上限）。返回 null 表示超限（调用方回 413）。
    /// 先看 ContentLength 快速拒绝，再流式累计计数 —— 声明长度作假也越不过上限。
    /// 导入 zip 必须走这里：Resp.ReadBody 的 64KB 上限装不下 4MB 的包。
    /// </summary>
    private static async Task<byte[]?> ReadBytesLimited(HttpContext ctx, int max)
    {
        if (ctx.Request.ContentLength is long len && len > max) return null;
        using var ms = new MemoryStream();
        var buf = new byte[16384];
        var total = 0;
        int n;
        while ((n = await ctx.Request.Body.ReadAsync(buf)) > 0)
        {
            total += n;
            if (total > max) return null;
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    /// <summary>读文本正文（指定上限）。返回 null 表示超限。</summary>
    private static async Task<string?> ReadTextLimited(HttpContext ctx, int max)
    {
        var bytes = await ReadBytesLimited(ctx, max);
        return bytes is null ? null : System.Text.Encoding.UTF8.GetString(bytes);
    }

    /// <summary>从流里读最多 max 字节；超出上限返回 null（不把可疑的大条目读进内存）。</summary>
    private static byte[]? ReadStreamLimited(Stream s, int max)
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
        if (!Program.TryString(root, "model", out var raw)) return false;
        raw = raw.Trim();
        if (raw == "classic" || raw == "slim")
        {
            model = raw;
            return true;
        }
        return false;
    }

    private static Task BadRequest(HttpContext ctx, string message) =>
        Resp.Json(ctx, 400, Json.Error("BAD_REQUEST", message));

    // ------------------------------ 页面骨架 ------------------------------
    // 页面源码里不含任何皮肤数据与用户名：数字与条目一律由脚本带管理员 Bearer 调接口后填入，
    // 这样未登录也能取到的 HTML 不会泄露玩家资产。

    private const string BodyTemplate = """
<div class="card">
  <h1>皮肤批处理与默认皮肤池</h1>
  <p class="muted small">用于换机器迁移或批量上皮肤：把 <span class="mono">skins/</span> 下的皮肤一次性导出成 zip，或把整理好的 zip 一次性导入。没有皮肤的玩家可以用「默认皮肤池」统一外观。默认皮肤存在服务端 <span class="mono">skinpool/default-classic.png</span> 与 <span class="mono">skinpool/default-slim.png</span>，与 <span class="mono">backups/</span> 互不影响。</p>
  <div class="grid">
    <div class="stat">
      <div class="k">皮肤总数</div>
      <div class="v" id="c-skins">-</div>
      <div class="sub">皮肤库记录数（可能含已删号残留）</div>
    </div>
    <div class="stat">
      <div class="k">有皮肤的账号</div>
      <div class="v" id="c-with">-</div>
      <div class="sub">账号存在且有皮肤</div>
    </div>
    <div class="stat">
      <div class="k">无皮肤账号</div>
      <div class="v" id="c-without">-</div>
      <div class="sub">可用默认皮肤池统一</div>
    </div>
    <div class="stat">
      <div class="k">默认皮肤池</div>
      <div class="v" id="c-defaults" style="font-size:18px">-</div>
      <div class="sub">classic / slim 各自是否有</div>
    </div>
  </div>
  <div id="msg" class="msg"></div>
</div>

<div class="card">
  <h2>导出</h2>
  <p class="muted small">把当前全部皮肤打包成 zip 下载，压缩包内条目名为 <span class="mono">&lt;用户名&gt;.png</span>，可直接改名/整理后再导入回来。</p>
  <div class="toolbar">
    <button id="btnExport" type="button" class="primary">导出全部皮肤（zip）</button>
    <span class="grow"></span>
    <span class="small muted" id="exportNote"></span>
  </div>
  <div id="exportMsg" class="msg"></div>
</div>

<div class="card">
  <h2>导入</h2>
  <p class="muted small">选择一个 zip（条目名即用户名，例如 <span class="mono">Steve.png</span>），上传后逐条处理：<b>账号必须已存在</b>（不会自动建号），每个 PNG 仍要满足 64x64 或 64x32、≤256KB。请求体上限 4MB，单次最多 200 个条目。</p>
  <div class="toolbar">
    <input id="impFile" type="file" accept=".zip">
    <input id="impConfirm" class="pool-confirm" type="text" placeholder="输入 IMPORT 确认" autocomplete="off" spellcheck="false">
    <button id="impBtn" type="button" class="primary">导入</button>
    <span class="grow"></span>
    <span class="small muted">需要手打 IMPORT（大写）才能提交</span>
  </div>
  <div id="impMsg" class="msg"></div>
  <div class="table-wrap hidden" id="impWrap">
    <table class="zebra">
      <thead><tr><th>条目名</th><th>结果</th><th>说明</th></tr></thead>
      <tbody id="impRows"></tbody>
    </table>
  </div>
  <div class="small mt muted">重名条目以压缩包内靠后的为准；非 .png 条目会被静默跳过。</div>
</div>

<div class="card">
  <h2>默认皮肤池</h2>
  <p class="muted small">为 classic / slim 各存一张默认皮肤（PNG，64x64 或 64x32，≤256KB）。这些文件只作为「一键应用」的来源，不会自动生效。</p>
  <div class="row">
    <div class="grow">
      <b>classic</b>
      <span class="small muted" id="d-classic-note">-</span>
    </div>
    <input id="d-classic-file" type="file" accept="image/png">
    <button id="d-classic-upload" type="button">上传默认皮肤</button>
    <button id="d-classic-del" type="button" class="danger">删除默认</button>
  </div>
  <img id="d-classic-img" class="pool-preview" alt="classic 默认皮肤预览">
  <div class="row mt">
    <div class="grow">
      <b>slim</b>
      <span class="small muted" id="d-slim-note">-</span>
    </div>
    <input id="d-slim-file" type="file" accept="image/png">
    <button id="d-slim-upload" type="button">上传默认皮肤</button>
    <button id="d-slim-del" type="button" class="danger">删除默认</button>
  </div>
  <img id="d-slim-img" class="pool-preview" alt="slim 默认皮肤预览">
  <div id="dMsg" class="msg"></div>
</div>

<div class="card">
  <h2>一键应用默认皮肤</h2>
  <p class="muted small">只给<b>当前没有皮肤</b>的账号写入默认皮肤，已有皮肤的一个都不动。当前无皮肤账号数：<b id="applyCount">-</b>。操作前会二次确认。</p>
  <div class="toolbar">
    <button id="btnApplyClassic" type="button">给所有无皮肤账号应用 classic 默认皮肤</button>
    <button id="btnApplySlim" type="button">给所有无皮肤账号应用 slim 默认皮肤</button>
  </div>
  <div id="applyMsg" class="msg"></div>
</div>
""";

    // ------------------------------ 前端脚本（ES5，全部 createElement + textContent）------------------------------
    // 不用 innerHTML 拼任何数据；用户名/条目名/错误消息一律 textContent 赋值，天然免疫注入。
    // 预览图走 fetch + blob + objectURL，既不用 <img src> 带不上 Bearer，也不接受任何外部路径。

    private const string Script = """
(function(){
  'use strict';

  var TKEY = 'xyl_admin';
  var atoken = localStorage.getItem(TKEY);

  var MAX_ZIP = 4194304;    // 4MB，与服务端一致
  var MAX_SKIN = 262144;    // 256KB，与服务端一致

  var msg = document.getElementById('msg');
  var exportMsg = document.getElementById('exportMsg');
  var impMsg = document.getElementById('impMsg');
  var dMsg = document.getElementById('dMsg');
  var applyMsg = document.getElementById('applyMsg');
  var impFile = document.getElementById('impFile');
  var impConfirm = document.getElementById('impConfirm');
  var impBtn = document.getElementById('impBtn');
  var impWrap = document.getElementById('impWrap');
  var impRows = document.getElementById('impRows');
  var exportNote = document.getElementById('exportNote');

  var state = {
    skins: 0, withSkin: 0, withoutSkin: 0,
    defaults: {classic: {exists: false, bytes: 0}, slim: {exists: false, bytes: 0}}
  };
  var previewUrls = {classic: '', slim: ''};
  var busy = false;

  function hdr(){ return {'Authorization': 'Bearer ' + atoken}; }

  function setMsg(el, text, cls){
    el.className = 'msg' + (cls ? ' ' + cls : '');
    el.textContent = text || '';
  }

  function setText(id, text){
    var el = document.getElementById(id);
    if (el) el.textContent = text;
  }

  function errText(j){
    if (!j || !j.error) return '未知错误';
    return (j.error.code ? '[' + j.error.code + '] ' : '') + (j.error.message || '未知错误');
  }

  function one(x){ return String(Math.round(x * 10) / 10); }
  function two(x){ return String(Math.round(x * 100) / 100); }

  function fmtBytes(b){
    var v = Number(b);
    if (!isFinite(v) || v < 0) v = 0;
    if (v < 1024) return v + ' B';
    if (v < 1048576) return one(v / 1024) + ' KB';
    if (v < 1073741824) return one(v / 1048576) + ' MB';
    return two(v / 1073741824) + ' GB';
  }

  function pad(n){ return n < 10 ? '0' + n : '' + n; }

  function clip(text, max){
    var s = String(text || '');
    return s.length > max ? s.slice(0, max) + '…' : s;
  }

  function stamp(){
    var d = new Date();
    return '' + d.getFullYear() + pad(d.getMonth() + 1) + pad(d.getDate()) + '-' +
      pad(d.getHours()) + pad(d.getMinutes()) + pad(d.getSeconds());
  }

  function fail401(){
    atoken = null;
    try { localStorage.removeItem(TKEY); } catch (e) { }
    setMsg(msg, '管理员令牌无效或已过期，请先到 /admin 用管理员密码重新登录。', 'err');
  }

  /* 统一 JSON 请求：401 就地提示并清掉本地令牌；解析失败返回 null */
  function api(url, payload){
    var opt = {headers: hdr(), cache: 'no-store'};
    if (payload) {
      opt.method = 'POST';
      opt.headers['Content-Type'] = 'application/json';
      opt.body = JSON.stringify(payload);
    }
    return fetch(url, opt).then(function(r){
      if (r.status === 401) { fail401(); return null; }
      return r.json().then(function(j){ return j; }, function(){ return null; });
    }, function(){
      setMsg(msg, '网络错误：无法连接服务端', 'err');
      return null;
    });
  }

  /* ---------------- 统计与预览 ---------------- */

  function loadDefaultsNote(){
    var c = state.defaults.classic, s = state.defaults.slim;
    setText('c-defaults', 'classic ' + (c.exists ? '有' : '无') + ' · slim ' + (s.exists ? '有' : '无'));
    setText('d-classic-note', c.exists ? ('已设置，' + fmtBytes(c.bytes)) : '尚未设置（该模型无默认皮肤）');
    setText('d-slim-note', s.exists ? ('已设置，' + fmtBytes(s.bytes)) : '尚未设置（该模型无默认皮肤）');
  }

  /* 预览图：fetch 带 Bearer 取 blob，再转 objectURL 给 img；旧 URL 必须 revoke 防止内存泄漏 */
  function loadPreview(model){
    var img = document.getElementById('d-' + model + '-img');
    var old = previewUrls[model];
    if (old) {
      try { URL.revokeObjectURL(old); } catch (e) { }
      previewUrls[model] = '';
    }
    img.style.display = 'none';
    img.removeAttribute('src');
    if (!state.defaults[model] || !state.defaults[model].exists) return;

    fetch('/api/v1/admin/skinpool/default.png?model=' + model, {headers: hdr(), cache: 'no-store'})
      .then(function(r){ return r.ok ? r.blob() : null; })
      .then(function(b){
        if (!b) return;
        var u = URL.createObjectURL(b);
        previewUrls[model] = u;
        img.src = u;
        img.style.display = 'block';
      }, function(){ /* 预览失败不影响主流程 */ });
  }

  function load(){
    return api('/api/v1/admin/skinpool').then(function(j){
      if (!j) return;
      if (!j.ok) { setMsg(msg, '加载失败：' + errText(j), 'err'); return; }

      var d = j.data || {};
      state.skins = Number(d.skins) || 0;
      state.withSkin = Number(d.withSkin) || 0;
      state.withoutSkin = Number(d.withoutSkin) || 0;

      var df = d.defaults || {};
      state.defaults.classic = {
        exists: !!(df.classic && df.classic.exists),
        bytes: Number(df.classic && df.classic.bytes) || 0
      };
      state.defaults.slim = {
        exists: !!(df.slim && df.slim.exists),
        bytes: Number(df.slim && df.slim.bytes) || 0
      };

      setText('c-skins', String(state.skins));
      setText('c-with', String(state.withSkin));
      setText('c-without', String(state.withoutSkin));
      setText('applyCount', String(state.withoutSkin));
      exportNote.textContent = state.skins ? ('共 ' + state.skins + ' 份皮肤可导出') : '当前没有皮肤可导出';

      loadDefaultsNote();
      loadPreview('classic');
      loadPreview('slim');

      setMsg(msg, '共 ' + state.skins + ' 份皮肤；有皮肤账号 ' + state.withSkin +
        ' 个，无皮肤账号 ' + state.withoutSkin + ' 个。');
    });
  }

  /* ---------------- 导出 ---------------- */

  function doExport(){
    if (busy) return;
    busy = true;
    setMsg(exportMsg, '正在打包…');
    fetch('/api/v1/admin/skinpool/export.zip', {headers: hdr(), cache: 'no-store'}).then(function(r){
      if (r.status === 401) { fail401(); return null; }
      if (!r.ok) {
        return r.json().then(function(j){
          setMsg(exportMsg, '导出失败：' + errText(j), 'err');
          return null;
        }, function(){
          setMsg(exportMsg, '导出失败（HTTP ' + r.status + '）', 'err');
          return null;
        });
      }
      var cd = r.headers.get('Content-Disposition') || '';
      var m = /filename="([^"]+)"/.exec(cd);
      var name = m ? m[1] : ('skins-' + stamp() + '.zip');
      return r.blob().then(function(b){ return {blob: b, name: name}; });
    }).then(function(x){
      busy = false;
      if (!x) return;
      var url = URL.createObjectURL(x.blob);
      var a = document.createElement('a');
      a.href = url;
      a.download = x.name;
      document.body.appendChild(a);
      a.click();
      document.body.removeChild(a);
      setTimeout(function(){ try { URL.revokeObjectURL(url); } catch (e) { } }, 4000);
      setMsg(exportMsg, '已生成 ' + x.name + '（' + fmtBytes(x.blob.size) + '）', 'ok');
    }, function(){
      busy = false;
      setMsg(exportMsg, '网络错误：无法连接服务端', 'err');
    });
  }

  /* ---------------- 导入 ---------------- */

  function clearImpRows(){
    impRows.textContent = '';
    impWrap.classList.add('hidden');
  }

  function addImpRow(name, ok, message){
    var tr = document.createElement('tr');
    var td1 = document.createElement('td');
    td1.className = 'mono';
    td1.textContent = clip(name, 80);
    var td2 = document.createElement('td');
    var badge = document.createElement('span');
    badge.className = 'badge ' + (ok ? 'ok' : 'err');
    badge.textContent = ok ? '成功' : '失败';
    td2.appendChild(badge);
    var td3 = document.createElement('td');
    td3.className = 'small';
    td3.textContent = ok ? '' : clip(message, 200);
    tr.appendChild(td1);
    tr.appendChild(td2);
    tr.appendChild(td3);
    impRows.appendChild(tr);
  }

  function doImport(){
    if (busy) return;

    var files = impFile.files;
    var f = (files && files.length) ? files[0] : null;
    if (!f) { setMsg(impMsg, '请先选择一个 zip 文件', 'err'); return; }
    if (!/\.zip$/i.test(String(f.name || ''))) {
      setMsg(impMsg, '只接受 .zip 文件（当前：' + clip(f.name, 60) + '）', 'err');
      return;
    }
    if (!f.size) { setMsg(impMsg, '文件为空，请重新选择', 'err'); return; }
    if (f.size > MAX_ZIP) {
      setMsg(impMsg, '文件过大：' + fmtBytes(f.size) + '，上限 ' + fmtBytes(MAX_ZIP), 'err');
      return;
    }
    var cf = (impConfirm.value || '').replace(/^\s+|\s+$/g, '');
    if (cf !== 'IMPORT') {
      setMsg(impMsg, '请在确认框里原样输入 IMPORT（大写）后再导入', 'err');
      return;
    }
    if (!atoken) { setMsg(impMsg, '尚未登录管理台，无法导入', 'err'); return; }

    busy = true;
    impBtn.disabled = true;
    clearImpRows();
    setMsg(impMsg, '正在上传并逐条处理…（' + fmtBytes(f.size) + '）');

    fetch('/api/v1/admin/skinpool/import', {
      method: 'POST',
      headers: {'Authorization': 'Bearer ' + atoken, 'Content-Type': 'application/zip'},
      body: f
    }).then(function(r){
      if (r.status === 401) { fail401(); return null; }
      return r.json().then(function(j){ return {status: r.status, body: j}; }, function(){ return null; });
    }).then(function(x){
      busy = false;
      impBtn.disabled = false;
      if (!x) { setMsg(impMsg, '导入失败：网络错误或响应不可解析', 'err'); return; }
      var j = x.body;
      if (!j) { setMsg(impMsg, '导入失败：响应不可解析（HTTP ' + x.status + '）', 'err'); return; }
      if (!j.ok) { setMsg(impMsg, '导入失败：' + errText(j), 'err'); return; }

      var d = j.data || {};
      var details = d.details || [];
      var okN = Number(d.imported) || 0;
      var badN = Number(d.failed) || 0;

      for (var i = 0; i < details.length; i++) {
        addImpRow(String(details[i].name || ''), !!details[i].ok, String(details[i].message || ''));
      }
      if (details.length) impWrap.classList.remove('hidden');

      setMsg(impMsg, '导入完成：成功 ' + okN + ' 条，失败 ' + badN + ' 条',
        badN ? 'warn' : 'ok');
      impFile.value = '';
      impConfirm.value = '';
      load();
    }, function(){
      busy = false;
      impBtn.disabled = false;
      setMsg(impMsg, '网络错误：无法连接服务端', 'err');
    });
  }

  /* ---------------- 默认皮肤池 ---------------- */

  function looksPng(file){
    return /\.png$/i.test(String(file.name || ''));
  }

  function uploadDefault(model){
    if (busy) return;
    var fi = document.getElementById('d-' + model + '-file');
    var files = fi.files;
    var f = (files && files.length) ? files[0] : null;
    if (!f) { setMsg(dMsg, '请先选择一张 PNG 作为 ' + model + ' 默认皮肤', 'err'); return; }
    if (!looksPng(f)) { setMsg(dMsg, '只接受 .png 文件（当前：' + clip(f.name, 60) + '）', 'err'); return; }
    if (!f.size) { setMsg(dMsg, '文件为空，请重新选择', 'err'); return; }
    if (f.size > MAX_SKIN) {
      setMsg(dMsg, '文件过大：' + fmtBytes(f.size) + '，上限 ' + fmtBytes(MAX_SKIN), 'err');
      return;
    }
    if (!atoken) { setMsg(dMsg, '尚未登录管理台，无法上传', 'err'); return; }

    busy = true;
    setMsg(dMsg, '正在上传 ' + model + ' 默认皮肤…');

    var reader = new FileReader();
    reader.onerror = function(){
      busy = false;
      setMsg(dMsg, '读取本地文件失败，请重新选择文件', 'err');
    };
    reader.onload = function(){
      var raw = String(reader.result || '');
      var comma = raw.indexOf('base64,');
      var b64 = comma >= 0 ? raw.slice(comma + 7) : '';
      if (!b64) {
        busy = false;
        setMsg(dMsg, '读取结果不是 data URL，无法提取 base64', 'err');
        return;
      }
      api('/api/v1/admin/skinpool/default', {model: model, pngBase64: b64}).then(function(j){
        busy = false;
        if (!j) { setMsg(dMsg, '上传失败：网络错误或响应不可解析', 'err'); return; }
        if (!j.ok) { setMsg(dMsg, '上传失败：' + errText(j), 'err'); return; }
        fi.value = '';
        setMsg(dMsg, '已保存 ' + model + ' 默认皮肤（' + fmtBytes((j.data && j.data.bytes) || f.size) + '）', 'ok');
        load();
      });
    };
    reader.readAsDataURL(f);
  }

  function deleteDefault(model){
    if (busy) return;
    if (!window.confirm('确认删除 ' + model + ' 的默认皮肤？\n删除后该模型就没有默认皮肤，一键应用也会失败。')) return;
    busy = true;
    setMsg(dMsg, '正在删除 ' + model + ' 默认皮肤…');
    api('/api/v1/admin/skinpool/default', {model: model, delete: true}).then(function(j){
      busy = false;
      if (!j) { setMsg(dMsg, '删除失败：网络错误或响应不可解析', 'err'); return; }
      if (!j.ok) { setMsg(dMsg, '删除失败：' + errText(j), 'err'); return; }
      setMsg(dMsg, '已删除 ' + model + ' 默认皮肤', 'ok');
      load();
    });
  }

  /* ---------------- 一键应用 ---------------- */

  function applyDefault(model){
    if (busy) return;
    if (!state.defaults[model] || !state.defaults[model].exists) {
      setMsg(applyMsg, model + ' 还没有默认皮肤，请先在上面的默认皮肤池里上传。', 'err');
      return;
    }
    if (!state.withoutSkin) {
      setMsg(applyMsg, '当前没有无皮肤账号，无需应用。', 'warn');
      return;
    }
    if (!window.confirm('将给 ' + state.withoutSkin + ' 个无皮肤账号应用 ' + model +
      ' 默认皮肤。\n已有皮肤的账号不会被改动。确认继续？')) return;

    busy = true;
    setMsg(applyMsg, '正在应用 ' + model + ' 默认皮肤…');
    api('/api/v1/admin/skinpool/apply-default', {model: model, confirm: 'APPLY'}).then(function(j){
      busy = false;
      if (!j) { setMsg(applyMsg, '应用失败：网络错误或响应不可解析', 'err'); return; }
      if (!j.ok) { setMsg(applyMsg, '应用失败：' + errText(j), 'err'); return; }
      var d = j.data || {};
      var applied = Number(d.applied) || 0;
      var failed = Number(d.failed) || 0;
      setMsg(applyMsg, '已应用 ' + applied + ' 个账号' + (failed ? '，失败 ' + failed + ' 个' : ''),
        failed ? 'warn' : 'ok');
      load();
    });
  }

  /* ---------------- 事件绑定（无定时器：只在用户动作后拉数据） ---------------- */

  document.getElementById('btnExport').onclick = doExport;
  impBtn.onclick = doImport;
  impConfirm.oninput = function(){
    if (impConfirm.value === 'IMPORT') setMsg(impMsg, '已确认，可以点「导入」。');
  };
  document.getElementById('d-classic-upload').onclick = function(){ uploadDefault('classic'); };
  document.getElementById('d-slim-upload').onclick = function(){ uploadDefault('slim'); };
  document.getElementById('d-classic-del').onclick = function(){ deleteDefault('classic'); };
  document.getElementById('d-slim-del').onclick = function(){ deleteDefault('slim'); };
  document.getElementById('btnApplyClassic').onclick = function(){ applyDefault('classic'); };
  document.getElementById('btnApplySlim').onclick = function(){ applyDefault('slim'); };

  if (atoken) {
    load();
  } else {
    setMsg(msg, '尚未登录管理台：请先打开 /admin 用管理员密码登录，再回到本页。', 'err');
    exportNote.textContent = '未登录';
    setMsg(applyMsg, '未登录管理台，无法应用默认皮肤。', 'err');
    setMsg(dMsg, '未登录管理台，无法修改默认皮肤池。', 'err');
    setMsg(impMsg, '未登录管理台，无法导入。', 'err');
  }
})();
""";
}
