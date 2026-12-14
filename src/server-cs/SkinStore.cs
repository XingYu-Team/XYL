// SkinStore.cs —— 皮肤库：文件存储 + 元数据 + 生成 Yggdrasil textures 属性
//
// 职责：
//   1) 把玩家皮肤 PNG 存到 <baseDir>/skins/<uuid>.png，元数据写 skins.json（原子替换）；
//   2) 对 Yggdrasil profile 输出 textures 属性（base64 的 JSON），让 authlib-injector 与
//      Minecraft 能拿到皮肤 —— 这就是"XungYuSkins"服务端侧的最小实现；
//   3) 严格的输入校验：PNG magic、尺寸必须 64x64 或 64x32、单文件 256KB 上限。
//
// 约束：这是共享内核文件，功能模块只通过下面这些方法使用它，不要在其内部加页面逻辑。
using System.Text;
using System.Text.Json;

namespace Xyl;

/// <summary>一条皮肤记录。</summary>
internal sealed record SkinEntry(string Username, string Uuid, string Model, long UpdatedAt, long Bytes);

internal static class SkinStore
{
    private const int MaxBytes = 256 * 1024;
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly object Gate = new();

    private static string _dir = "";
    private static string _mapPath = "";
    private static Dictionary<string, SkinEntry> _map = new(StringComparer.Ordinal);

    /// <summary>Yggdrasil 里给纹理 URL 用的公网基址（由 Program 在启动时注入）。</summary>
    internal static string PublicOrigin { get; set; } = "http://127.0.0.1:7010";

    internal static void Configure(string baseDir)
    {
        _dir = Path.Combine(baseDir, "skins");
        _mapPath = Path.Combine(baseDir, "skins.json");
        try
        {
            Directory.CreateDirectory(_dir);
        }
        catch (Exception ex)
        {
            Log.Warn($"创建皮肤目录失败: {ex.Message}");
        }
        _map = LoadMap();
        Log.Info($"皮肤库就绪: {_map.Count} 个皮肤，目录 {_dir}");
    }

    private static Dictionary<string, SkinEntry> LoadMap()
    {
        var map = new Dictionary<string, SkinEntry>(StringComparer.Ordinal);
        if (!File.Exists(_mapPath)) return map;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(_mapPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return map;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.Object) continue;
                var model = p.Value.TryGetProperty("model", out var m) ? m.GetString() ?? "classic" : "classic";
                var updated = p.Value.TryGetProperty("updatedAt", out var u) && u.ValueKind == JsonValueKind.Number
                    ? u.GetInt64() : 0;
                var bytes = p.Value.TryGetProperty("bytes", out var b) && b.ValueKind == JsonValueKind.Number
                    ? b.GetInt64() : 0;
                map[p.Name] = new SkinEntry(p.Name, Accounts.OfflineUuid(p.Name),
                    model == "slim" ? "slim" : "classic", updated, bytes);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"skins.json 读取失败（{ex.Message}），按空库处理");
        }
        return map;
    }

    private static bool SaveLocked()
    {
        try
        {
            var sb = new StringBuilder("{");
            var first = true;
            foreach (var (name, e) in _map.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append(Json.Serialize(name)).Append(":{\"model\":").Append(Json.Serialize(e.Model))
                  .Append(",\"updatedAt\":").Append(e.UpdatedAt)
                  .Append(",\"bytes\":").Append(e.Bytes).Append('}');
            }
            sb.Append('}');
            var tmp = _mapPath + ".tmp";
            File.WriteAllText(tmp, sb.ToString(), Utf8NoBom);
            File.Move(tmp, _mapPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"写入 skins.json 失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>全部皮肤（按用户名排序）。</summary>
    internal static List<SkinEntry> List()
    {
        lock (Gate) return _map.Values.OrderBy(e => e.Username, StringComparer.Ordinal).ToList();
    }

    internal static bool TryGet(string username, out SkinEntry entry)
    {
        lock (Gate)
        {
            if (_map.TryGetValue(username, out var e))
            {
                entry = e;
                return true;
            }
            entry = null!;
            return false;
        }
    }

    internal static bool FindByUuid(string uuid, out SkinEntry entry)
    {
        var want = Accounts.StripDashes(uuid);
        lock (Gate)
        {
            foreach (var e in _map.Values)
            {
                if (Accounts.StripDashes(e.Uuid) == want)
                {
                    entry = e;
                    return true;
                }
            }
        }
        entry = null!;
        return false;
    }

    internal static int Count
    {
        get { lock (Gate) return _map.Count; }
    }

    /// <summary>校验并保存皮肤。返回 (成功, 错误说明)。</summary>
    internal static (bool Ok, string Error) Set(string username, byte[] png, string model)
    {
        if (!Accounts.IsValidUsername(username)) return (false, "用户名非法");
        var (ok, err) = ValidatePng(png);
        if (!ok) return (false, err);

        var normModel = model == "slim" ? "slim" : "classic";
        var uuid = Accounts.OfflineUuid(username);
        // 文件名一律用**无横线** UUID：必须与 ReadBytesByUuid / Delete / textures URL 完全一致，
        // 否则会出现"写进去读不出来"（曾经踩过：写带横线、读不带横线 → 纹理 404）。
        var path = Path.Combine(_dir, Accounts.StripDashes(uuid) + ".png");
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(_dir);
                var tmp = path + ".tmp";
                File.WriteAllBytes(tmp, png);
                File.Move(tmp, path, overwrite: true);
            }
            catch (Exception ex)
            {
                return (false, $"写入皮肤文件失败: {ex.Message}");
            }
            var prev = _map.TryGetValue(username, out var old) ? old : null;
            _map[username] = new SkinEntry(username, uuid, normModel,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(), png.Length);
            if (!SaveLocked())
            {
                if (prev is null) _map.Remove(username); else _map[username] = prev;
                return (false, "皮肤元数据入库失败");
            }
        }
        Log.Info($"已更新皮肤: {username}（{normModel}，{png.Length} 字节）");
        return (true, "");
    }

    internal static bool Delete(string username)
    {
        lock (Gate)
        {
            if (!_map.TryGetValue(username, out var e)) return false;
            _map.Remove(username);
            SaveLocked();
            try
            {
                var path = Path.Combine(_dir, Accounts.StripDashes(e.Uuid) + ".png");
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception ex)
            {
                Log.Warn($"删除皮肤文件失败: {ex.Message}");
            }
            Log.Info($"已删除皮肤: {username}");
            return true;
        }
    }

    /// <summary>按 UUID 读纹理字节（供 /skins/{uuid}.png 路由使用）。</summary>
    internal static byte[]? ReadBytesByUuid(string uuid)
    {
        if (!FindByUuid(uuid, out var e)) return null;
        try
        {
            var path = Path.Combine(_dir, Accounts.StripDashes(e.Uuid) + ".png");
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 生成 Yggdrasil profile 的 textures 属性（base64 后的 JSON）。
    /// 没有皮肤时返回 null —— 调用方据此保持 properties 为空数组（不改变原有行为）。
    /// </summary>
    internal static string? TexturesProperty(string username)
    {
        if (!TryGet(username, out var e)) return null;
        var textureUrl = $"{PublicOrigin.TrimEnd('/')}/skins/{Accounts.StripDashes(e.Uuid)}.png";
        var json =
            "{\"timestamp\":" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() +
            ",\"profileId\":\"" + Accounts.StripDashes(e.Uuid) + "\"" +
            ",\"profileName\":\"" + EscapeJson(username) + "\"" +
            ",\"textures\":{\"SKIN\":{\"url\":\"" + EscapeJson(textureUrl) + "\"" +
            (e.Model == "slim" ? ",\"metadata\":{\"model\":\"slim\"}" : "") + "}}}";
        return Convert.ToBase64String(Utf8NoBom.GetBytes(json));
    }

    private static string EscapeJson(string s) =>
        s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    /// <summary>校验 PNG：magic + IHDR 尺寸必须 64x64 或 64x32 + 体积上限。</summary>
    private static (bool Ok, string Error) ValidatePng(byte[] data)
    {
        if (data.Length == 0) return (false, "皮肤数据为空");
        if (data.Length > MaxBytes) return (false, $"皮肤文件过大（{data.Length} 字节，上限 {MaxBytes}）");
        if (data.Length < 24) return (false, "不是有效的 PNG（文件过短）");
        ReadOnlySpan<byte> magic = stackalloc byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        for (var i = 0; i < magic.Length; i++)
        {
            if (data[i] != magic[i]) return (false, "不是有效的 PNG（magic 不匹配）");
        }
        // IHDR: 8 字节 magic + 4 字节长度 + 4 字节 "IHDR" + 4 宽 + 4 高
        if (data[12] != (byte)'I' || data[13] != (byte)'H' || data[14] != (byte)'D' || data[15] != (byte)'R')
            return (false, "PNG 缺少 IHDR 块");
        var width = (data[16] << 24) | (data[17] << 16) | (data[18] << 8) | data[19];
        var height = (data[20] << 24) | (data[21] << 16) | (data[22] << 8) | data[23];
        var sizeOk = width == 64 && (height == 64 || height == 32);
        if (!sizeOk) return (false, $"皮肤尺寸必须是 64x64 或 64x32，当前 {width}x{height}");
        return (true, "");
    }
}
