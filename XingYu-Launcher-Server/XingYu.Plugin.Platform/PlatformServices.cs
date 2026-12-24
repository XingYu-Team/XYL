// PlatformServices.cs —— 平台服务适配层：把内部内核（AccountsCore/AdminAuthCore/SkinStoreCore）包成 SDK 服务接口
// 供其它插件 Resolve<T>()：IAccountStore / IAdminAuth / ISkinStore；同时暴露内部核心给本插件路由使用。
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using XingYu.Sdk;

namespace XingYu.Plugins.Platform;

/// <summary>同步等待异步 IStore 调用的小工具（自定义 TCP 宿主无 SynchronizationContext，不产生死锁）。</summary>
internal static class StoreSync
{
    public static T Wait<T>(Task<T> task) => task.GetAwaiter().GetResult();
    public static void Wait(Task task) => task.GetAwaiter().GetResult();
}

internal static class PluginLogExtensions
{
    public static void Write(this ILog log, string level, string message)
    {
        if (log is null) return;
        switch (level)
        {
            case "warn": log.Warn(message); break;
            case "error": log.Error(message); break;
            case "debug": log.Debug(message); break;
            default: log.Info(message); break;
        }
    }
}

/// <summary>账号库服务：IStore("users.json") + AccountsCore。</summary>
internal sealed class AccountsService : IAccountStore
{
    private readonly AccountsCore _core;
    private readonly IStore _store;

    public AccountsService(IStore store, ILog log)
    {
        _store = store;
        _core = new AccountsCore(new AccountsPersistence
        {
            Path = "users.json",
            Load = () => StoreSync.Wait(store.ReadTextAsync("users.json")),
            Save = text =>
            {
                StoreSync.Wait(store.WriteTextAsync("users.json", text));
                return true;
            },
            Log = (level, msg) => log.Write(level, msg),
        });
    }

    /// <summary>本插件路由/账号内核直接使用（登录、令牌查删等 SDK 服务面之外的旧能力）。</summary>
    public AccountsCore Core => _core;

    // ---- IAccountStore ----

    public int UserCount => _core.UserCount;
    public int ActiveTokenCount => _core.ActiveTokenCount;

    public IReadOnlyList<UserSummary> ListUsers()
        => _core.ListUsers().Select(ToSdk).ToList();

    public bool UserExists(string username) => _core.UserExists(username ?? "");

    public bool TryGetUser(string username, out UserSummary user)
    {
        user = null;
        if (!_core.TryGetUser(username ?? "", out var d)) return false;
        user = new UserSummary
        {
            Username = d.Username,
            Uuid = d.Uuid,
            CreatedAt = DateTimeOffset.FromUnixTimeSeconds(d.CreatedAt),
            Online = d.TokenCount > 0,
        };
        return true;
    }

    public bool ValidatePassword(string username, string password)
        => _core.VerifyCredentials(username ?? "", password ?? "");

    public string CreateUser(string username, string password)
    {
        if (!_core.CreateUser(username ?? "", password ?? "", out var error)) return MapCreateError(error);
        return null;
    }

    private static string MapCreateError(string error)
    {
        if (error.StartsWith("用户名需为", StringComparison.Ordinal)) return "INVALID_USERNAME";
        if (error.StartsWith("密码长度需为", StringComparison.Ordinal)) return "INVALID_PASSWORD";
        if (error.StartsWith("用户已存在", StringComparison.Ordinal)) return "USER_EXISTS";
        return "INTERNAL";
    }

    public bool DeleteUser(string username) => _core.DeleteUser(username ?? "");

    public bool SetPassword(string username, string newPassword)
        => _core.ResetPassword(username ?? "", newPassword ?? "");

    public void RevokeUserTokens(string username) => _core.RevokeAllForUser(username ?? "");

    public void KickUser(string username) => _core.RevokeAllForUser(username ?? "");

    public bool TryValidateUserToken(string token, out UserIdentity identity)
    {
        identity = null;
        if (string.IsNullOrEmpty(token) || !_core.Lookup(token, out var info)) return false;
        identity = new UserIdentity { Username = info.Username, Uuid = info.Uuid };
        return true;
    }

    public string GetUuid(string username)
        => _core.UserExists(username ?? "") ? AccountsCore.OfflineUuid(username!) : null;

    public IReadOnlyList<TokenView> ListTokens()
        => _core.ListTokens()
            .Select(t => new TokenView
            {
                Token = t.Token,
                Username = t.Username,
                Uuid = t.Uuid,
                IssuedAt = DateTimeOffset.FromUnixTimeSeconds(t.IssuedAt),
            })
            .ToList();

    public bool RevokeToken(string token) => _core.RevokeToken(token ?? "");

    public int RevokeAllUserTokens()
    {
        var tokens = _core.ListTokens();
        var n = 0;
        foreach (var t in tokens)
        {
            if (_core.RevokeToken(t.Token)) n++;
        }
        return n;
    }

    public IReadOnlyList<UserSummary> SearchUsers(string query = null)
        => _core.SearchUsers(query).Select(ToSdk).ToList();

    public bool ReloadFromDisk()
    {
        _core.ReloadFromDisk();
        return true;
    }

    /// <summary>整表替换 users.json：校验「根对象 + users 对象 + 每条记录含 salt/hash」→ 原子写 → 重载。</summary>
    public bool ReplaceUsersJson(string json, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "账号库内容为空";
            return false;
        }
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "账号库根必须是 JSON 对象";
                return false;
            }
            if (!doc.RootElement.TryGetProperty("users", out var users) || users.ValueKind != JsonValueKind.Object)
            {
                error = "账号库缺少 users 对象";
                return false;
            }
            foreach (var u in users.EnumerateObject())
            {
                if (u.Value.ValueKind != JsonValueKind.Object)
                {
                    error = $"账号记录格式非法: {u.Name}";
                    return false;
                }
                var saltOk = u.Value.TryGetProperty("salt", out var s) && s.ValueKind == JsonValueKind.String &&
                             !string.IsNullOrEmpty(s.GetString());
                var hashOk = u.Value.TryGetProperty("hash", out var h) && h.ValueKind == JsonValueKind.String &&
                             !string.IsNullOrEmpty(h.GetString());
                if (!saltOk || !hashOk)
                {
                    error = $"账号记录不完整（缺少 salt/hash）: {u.Name}";
                    return false;
                }
            }
        }
        catch (JsonException ex)
        {
            error = "账号库不是合法 JSON: " + ex.Message;
            return false;
        }
        try
        {
            StoreSync.Wait(_store.WriteTextAsync("users.json", json));
        }
        catch (Exception ex)
        {
            error = "写入账号库失败: " + ex.Message;
            return false;
        }
        _core.ReloadFromDisk();
        return true;
    }

    public bool TryMergeUserJson(string username, string salt, string hash, long createdAt, out string error)
        => _core.TryMergeUser(username ?? "", salt ?? "", hash ?? "", createdAt, out error);

    private static UserSummary ToSdk(AccountUserSummary u) => new()
    {
        Username = u.Username,
        Uuid = u.Uuid,
        CreatedAt = DateTimeOffset.FromUnixTimeSeconds(u.CreatedAt),
        Online = u.Online,
    };
}

/// <summary>管理员鉴权服务：IAdminAuth + AdminAuthCore。</summary>
internal sealed class AdminAuthService : IAdminAuth
{
    private readonly AdminAuthCore _core;

    public AdminAuthService(IAppConfig config, ILog log)
    {
        _core = new AdminAuthCore(config?.AdminPassword ?? "", config?.AdminTokenMinutes ?? 120,
            (level, msg) => log.Write(level, msg));
    }

    public AdminAuthCore Core => _core;

    public bool IsEnabled => _core.Enabled;
    public bool IsAdminToken(string token) => _core.Validate(token);
    public int TtlMinutes => _core.TtlMinutes;
    public int ActiveTokenCount => _core.ActiveCount;

    public string IssueToken(string password)
        => _core.VerifyAdminPassword(password ?? "") ? _core.Issue() : null;

    public Task<bool> ChangePasswordAsync(string currentPassword, string newPassword)
        => Task.FromResult(_core.ChangePassword(currentPassword ?? "", newPassword ?? "", out _));

    public void RevokeAll() => _core.RevokeAll();
}

/// <summary>皮肤存储服务：IStore("skins.json" + "skins/*.png") + SkinStoreCore。</summary>
internal sealed class SkinStoreService : ISkinStore
{
    private readonly SkinStoreCore _core;
    private readonly ILog _log;

    public SkinStoreService(IStore store, ILog log, string publicOrigin)
    {
        _log = log;
        _core = new SkinStoreCore(new SkinPersistence
        {
            LoadMap = () => StoreSync.Wait(store.ReadTextAsync("skins.json")),
            SaveMap = text =>
            {
                StoreSync.Wait(store.WriteTextAsync("skins.json", text));
                return true;
            },
            ReadPng = path => StoreSync.Wait(store.ReadBytesAsync(path)),
            WritePng = (path, bytes) =>
            {
                StoreSync.Wait(store.WriteBytesAsync(path, bytes));
                return true;
            },
            DeletePng = path => StoreSync.Wait(store.DeleteAsync(path)),
            PublicOrigin = publicOrigin ?? "",
            Log = (level, msg) => log.Write(level, msg),
        });
    }

    public SkinStoreCore Core => _core;

    // ---- ISkinStore ----

    public IReadOnlyList<SkinInfo> List()
        => _core.List().Select(ToSdk).ToList();

    public bool TryGetByUuid(string uuid, out SkinInfo skin)
    {
        skin = null;
        if (!_core.FindByUuid(uuid ?? "", out var e)) return false;
        skin = ToSdk(e);
        return true;
    }

    public bool TryGetByUsername(string username, out SkinInfo skin)
    {
        skin = null;
        if (!_core.TryGet(username ?? "", out var e)) return false;
        skin = ToSdk(e);
        return true;
    }

    public byte[] ReadBytes(string uuid)
    {
        // 兼容旧调用：参数既可能是 uuid（带/不带横线），也可能是用户名
        if (_core.FindByUuid(uuid ?? "", out _)) return _core.ReadBytesByUuid(uuid);
        if (_core.TryGet(uuid ?? "", out var e)) return _core.ReadBytesByUuid(e.Uuid);
        return null;
    }

    public string Set(string username, byte[] png, string model)
    {
        var (ok, err) = _core.Set(username ?? "", png, model ?? "classic");
        return ok ? null : err;
    }

    public bool Delete(string uuid)
    {
        // SDK 语义为 uuid；旧实现/部分调用方传用户名 —— 两种都接受
        if (_core.FindByUuid(uuid ?? "", out var byUuid)) return _core.Delete(byUuid.Username);
        if (_core.TryGet(uuid ?? "", out var byName)) return _core.Delete(byName.Username);
        return false;
    }

    public string GetTexturesProperty(string username) => _core.TexturesProperty(username ?? "");

    public bool ValidatePng(byte[] bytes, out string error)
    {
        var (ok, err) = SkinStoreCore.ValidatePng(bytes);
        error = ok ? null : err;
        return ok;
    }

    private static SkinInfo ToSdk(SkinEntry e) => new()
    {
        Uuid = e.Uuid,
        Username = e.Username,
        Model = e.Model,
        UpdatedAt = DateTimeOffset.FromUnixTimeSeconds(e.UpdatedAt),
        Bytes = e.Bytes,
    };
}