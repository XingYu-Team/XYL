// SkinStoreCore.cs —— 皮肤库内核：skins/{uuid 无横线}.png + skins.json + textures 属性生成
// 语义对齐旧 SkinStore.cs；文件名规则统一为“无横线小写 UUID”，读写两侧一致（04 §2）。
// 持久化经注入的委托完成（由 IStore allow-list 适配层提供），本类不直接碰文件系统。
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace XingYu.Plugins.Platform;

/// <summary>皮肤库持久化与对外基址（由 IStore 适配层注入）。</summary>
internal sealed class SkinPersistence
{
    /// <summary>读取 skins.json 文本；不存在返回 null。</summary>
    public Func<string> LoadMap { get; init; }
    /// <summary>原子写入 skins.json 文本；失败返回 false。</summary>
    public Func<string, bool> SaveMap { get; init; }
    /// <summary>按相对路径读 PNG 字节（如 skins/{uuid}.png）；不存在返回 null。</summary>
    public Func<string, byte[]> ReadPng { get; init; }
    /// <summary>原子写 PNG 字节；失败返回 false。</summary>
    public Func<string, byte[], bool> WritePng { get; init; }
    /// <summary>删除 PNG；不存在也返回 true。</summary>
    public Func<string, bool> DeletePng { get; init; }
    /// <summary>Yggdrasil 里给纹理 URL 用的公网基址。</summary>
    public string PublicOrigin { get; set; } = "http://127.0.0.1:7010";
    public Action<string, string> Log { get; init; }
}

internal sealed class SkinStoreCore
{
    private const int MaxBytes = 256 * 1024;
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private readonly object _gate = new();
    private readonly SkinPersistence _p;
    private readonly Dictionary<string, SkinEntry> _map = new(StringComparer.Ordinal);

    public SkinStoreCore(SkinPersistence persistence)
    {
        _p = persistence ?? throw new ArgumentNullException(nameof(persistence));
        LoadMap();
        Log("info", $"皮肤库就绪: {_map.Count} 个皮肤");
    }

    public string PublicOrigin
    {
        get => _p.PublicOrigin;
        set => _p.PublicOrigin = value ?? "";
    }

    private static string PngPath(string uuidNoDash) => "skins/" + uuidNoDash + ".png";

    private Dictionary<string, SkinEntry> LoadMap()
    {
        var map = new Dictionary<string, SkinEntry>(StringComparer.Ordinal);
        string text;
        try { text = _p.LoadMap?.Invoke(); }
        catch (Exception ex) { Log("warn", $"skins.json 读取失败（{ex.Message}），按空库处理"); return map; }
        if (string.IsNullOrEmpty(text)) return map;
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return map;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.Object) continue;
                var model = p.Value.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString() ?? "classic" : "classic";
                var updated = p.Value.TryGetProperty("updatedAt", out var u) && u.ValueKind == JsonValueKind.Number
                    ? u.GetInt64() : 0;
                var bytes = p.Value.TryGetProperty("bytes", out var b) && b.ValueKind == JsonValueKind.Number
                    ? b.GetInt64() : 0;
                map[p.Name] = new SkinEntry(p.Name, AccountsCore.OfflineUuid(p.Name),
                    model == "slim" ? "slim" : "classic", updated, bytes);
            }
        }
        catch (Exception ex)
        {
            Log("warn", $"skins.json 读取失败（{ex.Message}），按空库处理");
            return new Dictionary<string, SkinEntry>(StringComparer.Ordinal);
        }
        foreach (var kv in map) _map[kv.Key] = kv.Value;
        return map;
    }

    private bool SaveLocked()
    {
        try
        {
            var sb = new StringBuilder("{");
            var first = true;
            foreach (var (name, e) in _map.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append(JsonSerializer.Serialize(name))
                  .Append(":{\"model\":").Append(JsonSerializer.Serialize(e.Model))
                  .Append(",\"updatedAt\":").Append(e.UpdatedAt)
                  .Append(",\"bytes\":").Append(e.Bytes).Append('}');
            }
            sb.Append('}');
            var ok = _p.SaveMap?.Invoke(sb.ToString()) ?? false;
            if (!ok) Log("error", "写入 skins.json 失败");
            return ok;
        }
        catch (Exception ex)
        {
            Log("error", $"写入 skins.json 失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>全部皮肤（按用户名排序）。</summary>
    public List<SkinEntry> List()
    {
        lock (_gate) return _map.Values.OrderBy(e => e.Username, StringComparer.Ordinal).ToList();
    }

    public bool TryGet(string username, out SkinEntry entry)
    {
        lock (_gate)
        {
            if (username is not null && _map.TryGetValue(username, out var e))
            {
                entry = e;
                return true;
            }
            entry = null;
            return false;
        }
    }

    public bool FindByUuid(string uuid, out SkinEntry entry)
    {
        var want = AccountsCore.StripDashes(uuid ?? "");
        lock (_gate)
        {
            foreach (var e in _map.Values)
            {
                if (AccountsCore.StripDashes(e.Uuid) == want)
                {
                    entry = e;
                    return true;
                }
            }
        }
        entry = null;
        return false;
    }

    public int Count
    {
        get { lock (_gate) return _map.Count; }
    }

    /// <summary>校验并保存皮肤。返回 (成功, 错误说明)。</summary>
    public (bool Ok, string Error) Set(string username, byte[] png, string model)
    {
        if (!AccountsCore.IsValidUsername(username)) return (false, "用户名非法");
        var (ok, err) = ValidatePng(png);
        if (!ok) return (false, err);

        var normModel = model == "slim" ? "slim" : "classic";
        var uuid = AccountsCore.OfflineUuid(username);
        // 文件名一律用**无横线** UUID：必须与 ReadBytesByUuid / Delete / textures URL 完全一致
        var path = PngPath(AccountsCore.StripDashes(uuid));
        lock (_gate)
        {
            try
            {
                if (!(_p.WritePng?.Invoke(path, png) ?? false))
                    return (false, "写入皮肤文件失败");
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
        Log("info", $"已更新皮肤: {username}（{normModel}，{png.Length} 字节）");
        return (true, "");
    }

    public bool Delete(string username)
    {
        lock (_gate)
        {
            if (username is null || !_map.TryGetValue(username, out var e)) return false;
            _map.Remove(username);
            SaveLocked();
            try
            {
                _p.DeletePng?.Invoke(PngPath(AccountsCore.StripDashes(e.Uuid)));
            }
            catch (Exception ex)
            {
                Log("warn", $"删除皮肤文件失败: {ex.Message}");
            }
            Log("info", $"已删除皮肤: {username}");
            return true;
        }
    }

    /// <summary>按 UUID 读纹理字节（供 /skins/{uuid}.png 路由使用）。</summary>
    public byte[] ReadBytesByUuid(string uuid)
    {
        if (!FindByUuid(uuid, out var e)) return null;
        try
        {
            return _p.ReadPng?.Invoke(PngPath(AccountsCore.StripDashes(e.Uuid)));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>生成 Yggdrasil profile 的 textures 属性（base64 后的 JSON）。没有皮肤时返回 null。</summary>
    public string TexturesProperty(string username)
    {
        if (!TryGet(username, out var e)) return null;
        var dashless = AccountsCore.StripDashes(e.Uuid);
        var textureUrl = $"{PublicOrigin.TrimEnd('/')}/skins/{dashless}.png";
        var json =
            "{\"timestamp\":" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() +
            ",\"profileId\":\"" + dashless + "\"" +
            ",\"profileName\":\"" + EscapeJson(username) + "\"" +
            ",\"textures\":{\"SKIN\":{\"url\":\"" + EscapeJson(textureUrl) + "\"" +
            (e.Model == "slim" ? ",\"metadata\":{\"model\":\"slim\"}" : "") + "}}}";
        return Convert.ToBase64String(Utf8NoBom.GetBytes(json));
    }

    private static string EscapeJson(string s) =>
        s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    /// <summary>校验 PNG：magic + IHDR 尺寸必须 64x64 或 64x32 + 体积上限 256KB。</summary>
    public static (bool Ok, string Error) ValidatePng(byte[] data)
    {
        if (data is null || data.Length == 0) return (false, "皮肤数据为空");
        if (data.Length > MaxBytes) return (false, $"皮肤文件过大（{data.Length} 字节，上限 {MaxBytes}）");
        if (data.Length < 24) return (false, "不是有效的 PNG（文件过短）");
        ReadOnlySpan<byte> magic = stackalloc byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        for (var i = 0; i < magic.Length; i++)
            if (data[i] != magic[i]) return (false, "不是有效的 PNG（magic 不匹配）");
        if (data[12] != (byte)'I' || data[13] != (byte)'H' || data[14] != (byte)'D' || data[15] != (byte)'R')
            return (false, "PNG 缺少 IHDR 块");
        var width = (data[16] << 24) | (data[17] << 16) | (data[18] << 8) | data[19];
        var height = (data[20] << 24) | (data[21] << 16) | (data[22] << 8) | data[23];
        if (!(width == 64 && (height == 64 || height == 32)))
            return (false, $"皮肤尺寸必须是 64x64 或 64x32，当前 {width}x{height}");
        return (true, "");
    }

    private void Log(string level, string message) => _p.Log?.Invoke(level, message);
}