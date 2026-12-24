// SkinsFeature.cs —— 皮肤管理（skins）：管理员上传/查看/删除玩家皮肤。
//
// 页面：GET  /admin/skins              管理台（模板 skins.html，JS 取数）
// 接口：GET  /api/v1/admin/skins       皮肤清单 + 占用统计
//       POST /api/v1/admin/skins/upload 上传/覆盖玩家皮肤（JSON 里的 base64 PNG，体上限 1MB）
//       POST /api/v1/admin/skins/delete 删除玩家皮肤（需 confirm 与用户名一致）
//
// 皮肤文件与元数据全部经 platform 的 ISkinStore 读写（skins/<uuid>.png + skins.json），
// 本功能不直接碰文件；PNG magic/尺寸/256KB 校验由 ISkinStore.Set 负责，错误原文透传。
using System.Text;
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Content;

internal sealed class SkinsFeature
{
    private const string PagePath = "/admin/skins";
    private const string ApiPath = "/api/v1/admin/skins";
    private const string UploadPath = "/api/v1/admin/skins/upload";
    private const string DeletePath = "/api/v1/admin/skins/delete";

    /// <summary>上传请求体上限：256KB PNG 的 base64 约 341KB，留出 JSON 外壳余量取 1MB。</summary>
    private const int MaxUploadBody = 1024 * 1024;

    /// <summary>与 ISkinStore 的上限保持一致：前端据此提前拦截。</summary>
    private const int MaxSkinBytes = 256 * 1024;

    private readonly IPluginContext _ctx;
    private readonly ISkinStore _skins;

    internal SkinsFeature(IPluginContext ctx)
    {
        _ctx = ctx;
        _skins = ctx.Resolve<ISkinStore>();
        if (_skins is null) throw new InvalidOperationException("ISkinStore 服务不可用（platform 未提供）");
    }

    internal void Register()
    {
        _ctx.Nav("内容与皮肤", PagePath, "皮肤管理");
        _ctx.Feature("skins", "皮肤管理", PagePath);

        _ctx.Page(PagePath, "skins");
        _ctx.Route("GET", ApiPath, ApiList);
        _ctx.Route("POST", UploadPath, ApiUpload);
        _ctx.Route("POST", DeletePath, ApiDelete);
    }

    // ------------------------------ 接口 ------------------------------

    /// <summary>GET /api/v1/admin/skins —— 皮肤清单快照（按用户名升序）。</summary>
    private async Task ApiList(ReqCtx req)
    {
        if (!await ContentCommon.RequireAdminAsync(req, _ctx)) return;

        var entries = (_skins?.List() ?? Array.Empty<SkinInfo>())
            .OrderBy(e => e.Username ?? "", StringComparer.Ordinal)
            .ToList();
        long totalBytes = 0;
        var items = new List<object>(entries.Count);
        foreach (var e in entries)
        {
            var bytes = e.Bytes > 0 ? e.Bytes : (_skins.ReadBytes(e.Uuid)?.Length ?? 0);
            totalBytes += bytes;
            items.Add(new
            {
                username = e.Username ?? "",
                uuid = e.Uuid ?? "",
                model = e.Model == "slim" ? "slim" : "classic",
                updatedAt = e.UpdatedAt > DateTimeOffset.UnixEpoch ? e.UpdatedAt.ToUnixTimeSeconds() : 0L,
                bytes,
                url = "/skins/" + StripDashes(e.Uuid) + ".png",
            });
        }

        await req.WriteOkAsync(new
        {
            count = entries.Count,
            totalBytes,
            items,
        });
    }

    /// <summary>
    /// POST /api/v1/admin/skins/upload —— 体 {"username","model","pngBase64"}。
    /// 体上限 1MB（base64 正常在 340KB 量级），超限 413 PAYLOAD_TOO_LARGE。
    /// </summary>
    private async Task ApiUpload(ReqCtx req)
    {
        if (!await ContentCommon.RequireAdminAsync(req, _ctx)) return;

        var text = req.BodyText ?? "";
        if (Encoding.UTF8.GetByteCount(text) > MaxUploadBody)
        {
            await req.WriteErrorAsync(ErrorCodes.PayloadTooLarge,
                $"上传请求体超过 {MaxUploadBody} 字节上限（皮肤 PNG 上限 {MaxSkinBytes} 字节）", 413);
            return;
        }

        var parsed = ContentCommon.ParseObject(text);
        if (parsed is null)
        {
            await ContentCommon.BadRequestAsync(req, "请求体不是合法 JSON 对象");
            return;
        }
        var root = parsed.Value;

        if (!ContentCommon.TryString(root, "pngBase64", out var b64))
        {
            await ContentCommon.BadRequestAsync(req, "缺少字符串字段 pngBase64（应为 PNG 文件的 base64，不带 data: 前缀）");
            return;
        }
        // 容错：前端若误把 data URL 整串发来，这里顺手剥掉前缀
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
        if (png.Length == 0)
        {
            await ContentCommon.BadRequestAsync(req, "pngBase64 解码后为空，无法作为皮肤");
            return;
        }

        if (!ContentCommon.TryString(root, "username", out var rawName))
        {
            await ContentCommon.BadRequestAsync(req, "缺少字符串字段 username");
            return;
        }
        var username = rawName.Trim();
        if (!IsValidUsername(username))
        {
            await ContentCommon.BadRequestAsync(req, "用户名非法（长度或字符不符合账号规则）");
            return;
        }

        var accounts = _ctx.Resolve<IAccountStore>();
        if (accounts is null)
        {
            await req.WriteErrorAsync(ErrorCodes.Internal, "账号服务不可用", 500);
            return;
        }
        if (!accounts.UserExists(username))
        {
            await req.WriteErrorAsync("NOT_FOUND",
                $"账号不存在: {username}（请先让玩家登录一次，或由管理员在用户管理里建号）", 404);
            return;
        }

        var model = "classic";
        if (ContentCommon.TryString(root, "model", out var rawModel)) model = rawModel.Trim();
        var normModel = model == "slim" ? "slim" : "classic";

        var error = _skins.Set(username, png, normModel);
        if (error is not null)
        {
            await ContentCommon.BadRequestAsync(req, string.IsNullOrEmpty(error) ? "皮肤校验未通过" : error);
            return;
        }

        _ctx.Log?.Info($"管理台上传皮肤: {username}（{normModel}，{png.Length} 字节）");
        await req.WriteOkAsync(new
        {
            saved = true,
            username,
            model = normModel,
            bytes = png.Length,
        });
    }

    /// <summary>POST /api/v1/admin/skins/delete —— 体 {"username":"Steve","confirm":"Steve"}。</summary>
    private async Task ApiDelete(ReqCtx req)
    {
        if (!await ContentCommon.RequireAdminAsync(req, _ctx)) return;

        var parsed = ContentCommon.ParseObject(req.BodyText ?? "");
        if (parsed is null)
        {
            await ContentCommon.BadRequestAsync(req, "请求体不是合法 JSON 对象");
            return;
        }
        var root = parsed.Value;

        if (!ContentCommon.TryString(root, "username", out var rawName))
        {
            await ContentCommon.BadRequestAsync(req, "缺少字符串字段 username");
            return;
        }
        var username = rawName.Trim();
        if (!ContentCommon.TryString(root, "confirm", out var confirm) ||
            !string.Equals(confirm, username, StringComparison.Ordinal))
        {
            await req.WriteErrorAsync(ErrorCodes.ConfirmMismatch, "confirm 必须与 username 完全一致（用于二次确认）", 400);
            return;
        }

        if (!_skins.TryGetByUsername(username, out var skin) || skin is null)
        {
            await req.WriteErrorAsync("NOT_FOUND", $"该玩家没有已保存的皮肤: {username}", 404);
            return;
        }
        if (!_skins.Delete(skin.Uuid))
        {
            await req.WriteErrorAsync("NOT_FOUND", $"该玩家没有已保存的皮肤: {username}", 404);
            return;
        }

        _ctx.Log?.Info($"管理台删除皮肤: {username}");
        await req.WriteOkAsync(new { deleted = true, username });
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
}
