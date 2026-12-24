// UserSkinFeature.cs —— 皮肤自助上传（userskin，持 A 级路径）：/user/skin、/admin/skinupload
// + /api/v1/user/skin{,/delete} + /api/v1/admin/skinupload。默认关闭=403 FEATURE_DISABLED；删除不受开关限制；
// 每日限额默认 3、超限 429 TOO_MANY_UPLOADS；用户名只从 Bearer 令牌推导。
using System.Text;
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Admin;

internal sealed class UserSkinFeature
{
    private const string UserPagePath = "/user/skin";
    private const string AdminPagePath = "/admin/skinupload";
    private const int MaxBodyBytes = 1024 * 1024;
    private const int MaxSkinBytes = 256 * 1024;

    private readonly IPluginContext _ctx;
    private readonly SkinUploadStore _store;

    internal UserSkinFeature(IPluginContext ctx, SkinUploadStore store)
    {
        _ctx = ctx;
        _store = store;
    }

    internal void Register()
    {
        _ctx.Nav("账号与访问", UserPagePath, "我的皮肤");
        _ctx.Nav("账号与访问", AdminPagePath, "皮肤自助上传");
        _ctx.Page(UserPagePath, "skin-user");
        _ctx.Page(AdminPagePath, "skin-admin");
        _ctx.Route("GET", "/api/v1/user/skin", UserStatus);
        _ctx.Route("POST", "/api/v1/user/skin", UserUpload);
        _ctx.Route("POST", "/api/v1/user/skin/delete", UserDelete);
        _ctx.Route("GET", "/api/v1/admin/skinupload", AdminGet);
        _ctx.Route("POST", "/api/v1/admin/skinupload", AdminSet);
    }

    private async Task UserStatus(ReqCtx req)
    {
        var me = AdminCommon.ResolveUser(req, _ctx);
        if (me == null)
        {
            await req.WriteErrorAsync("UNAUTHORIZED", "用户令牌缺失、格式错或已失效，请重新登录", 401);
            return;
        }
        var snap = _store.Snapshot(me.Username);
        var url = "";
        string model = null;
        long? updatedAt = null;
        var skins = AdminCommon.Skins(_ctx);
        if (skins != null)
        {
            try
            {
                if (skins.TryGetByUsername(me.Username, out var skin) && skin != null)
                {
                    url = "/skins/" + AdminCommon.StripDashes(me.Uuid) + ".png";
                    model = skin.Model;
                    updatedAt = skin.UpdatedAt.ToUnixTimeSeconds();
                }
            }
            catch (Exception ex)
            {
                _ctx.Log?.Warn("读取皮肤状态失败: " + ex.Message);
            }
        }
        await req.WriteOkAsync(new
        {
            enabled = snap.Enabled,
            username = me.Username,
            model,
            updatedAt,
            url,
            uploadedToday = snap.UploadedToday,
            maxPerDay = snap.MaxPerDay,
        });
    }

    private async Task UserUpload(ReqCtx req)
    {
        var me = AdminCommon.ResolveUser(req, _ctx);
        if (me == null)
        {
            await req.WriteErrorAsync("UNAUTHORIZED", "用户令牌缺失、格式错或已失效，请重新登录", 401);
            return;
        }
        var snap = _store.Snapshot(me.Username);
        if (!snap.Enabled)
        {
            await req.WriteErrorAsync("FEATURE_DISABLED", "自助上传已关闭，请联系服主", 403);
            return;
        }
        if (snap.UploadedToday >= snap.MaxPerDay)
        {
            await req.WriteErrorAsync("TOO_MANY_UPLOADS", "今天已上传 " + snap.UploadedToday + " 次，上限 " + snap.MaxPerDay + " 次，请明天再试", 429);
            return;
        }
        var byteLen = Encoding.UTF8.GetByteCount(req.BodyText ?? "");
        if (byteLen > MaxBodyBytes)
        {
            await req.WriteErrorAsync("PAYLOAD_TOO_LARGE", "请求体超过 " + MaxBodyBytes + " 字节上限（1MB）；皮肤 PNG 本身上限 " + MaxSkinBytes + " 字节（256KB）", 413);
            return;
        }
        var root = AdminCommon.ParseObject(req.BodyText);
        if (root == null)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "请求体不是合法 JSON 对象", 400);
            return;
        }
        var obj = root.Value;
        if (!AdminCommon.TryString(obj, "model", out var rawModel) || (rawModel.Trim() != "classic" && rawModel.Trim() != "slim"))
        {
            await req.WriteErrorAsync("BAD_REQUEST", "缺少或非法的 model 字段（只能是 classic 或 slim）", 400);
            return;
        }
        var model = rawModel.Trim();
        if (!AdminCommon.TryString(obj, "pngBase64", out var b64))
        {
            await req.WriteErrorAsync("BAD_REQUEST", "缺少字符串字段 pngBase64（PNG 的 base64；带 data: 前缀也行，服务端会剥掉）", 400);
            return;
        }
        var comma = b64.IndexOf("base64,", StringComparison.OrdinalIgnoreCase);
        if (b64.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma >= 0)
            b64 = b64.Substring(comma + "base64,".Length);
        if (b64.Length == 0)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "pngBase64 不能为空", 400);
            return;
        }
        byte[] png;
        try { png = Convert.FromBase64String(b64); }
        catch (FormatException)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "pngBase64 不是合法的 base64 字符串", 400);
            return;
        }
        var skins = AdminCommon.Skins(_ctx);
        if (skins == null)
        {
            await req.WriteErrorAsync("INTERNAL", "皮肤服务不可用", 500);
            return;
        }
        var err = skins.Set(me.Username, png, model);
        if (err != null)
        {
            await req.WriteErrorAsync("BAD_REQUEST", string.IsNullOrEmpty(err) ? "皮肤校验未通过" : err, 400);
            return;
        }
        _store.Increment(me.Username);
        _ctx.Log?.Info("玩家自助上传皮肤: " + me.Username + "（" + model + "，" + png.Length + " 字节）");
        await req.WriteOkAsync(new { uploaded = true, model, bytes = png.Length });
    }

    private async Task UserDelete(ReqCtx req)
    {
        var me = AdminCommon.ResolveUser(req, _ctx);
        if (me == null)
        {
            await req.WriteErrorAsync("UNAUTHORIZED", "用户令牌缺失、格式错或已失效，请重新登录", 401);
            return;
        }
        var deleted = false;
        var skins = AdminCommon.Skins(_ctx);
        if (skins != null)
        {
            try { deleted = skins.Delete(me.Username); }
            catch (Exception ex) { _ctx.Log?.Warn("删除皮肤失败: " + ex.Message); }
        }
        if (deleted) _ctx.Log?.Info("玩家删除了自己的皮肤: " + me.Username);
        await req.WriteOkAsync(new { deleted });
    }

    private async Task AdminGet(ReqCtx req)
    {
        if (!await AdminCommon.RequireAdminAsync(req, _ctx)) return;
        await req.WriteOkAsync(_store.AdminData());
    }

    private async Task AdminSet(ReqCtx req)
    {
        if (!await AdminCommon.RequireAdminAsync(req, _ctx)) return;
        var root = AdminCommon.ParseObject(req.BodyText);
        if (root == null)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "请求体不是合法 JSON 对象", 400);
            return;
        }
        var obj = root.Value;
        bool? enabled = null;
        int? maxPerDay = null;
        if (obj.TryGetProperty("enabled", out var enabledEl))
        {
            if (enabledEl.ValueKind == JsonValueKind.True) enabled = true;
            else if (enabledEl.ValueKind == JsonValueKind.False) enabled = false;
            else
            {
                await req.WriteErrorAsync("BAD_REQUEST", "enabled 必须是布尔值", 400);
                return;
            }
        }
        if (obj.TryGetProperty("maxPerDay", out var maxEl))
        {
            if (maxEl.ValueKind != JsonValueKind.Number || !maxEl.TryGetInt32(out var parsed))
            {
                await req.WriteErrorAsync("BAD_REQUEST", "maxPerDay 必须是整数", 400);
                return;
            }
            if (parsed < SkinUploadStore.MinMaxPerDay || parsed > SkinUploadStore.MaxMaxPerDay)
            {
                await req.WriteErrorAsync("BAD_REQUEST", "maxPerDay 必须在 " + SkinUploadStore.MinMaxPerDay + "-" + SkinUploadStore.MaxMaxPerDay + " 之间（当前 " + parsed + "）", 400);
                return;
            }
            maxPerDay = parsed;
        }
        if (enabled == null && maxPerDay == null)
        {
            await req.WriteErrorAsync("BAD_REQUEST", "至少要提供 enabled 或 maxPerDay 之一", 400);
            return;
        }
        if (!_store.TryConfigure(enabled, maxPerDay, out var error))
        {
            await req.WriteErrorAsync("STORE_FAILED", error, 500);
            return;
        }
        await req.WriteOkAsync(_store.AdminData());
    }
}
