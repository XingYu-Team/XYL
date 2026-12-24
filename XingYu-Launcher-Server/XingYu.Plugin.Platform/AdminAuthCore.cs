// AdminAuthCore.cs —— 管理员口令校验与管理员令牌表（平台 accounts 内核）
// 语义对齐旧 Admin.cs / ServerSecurity.cs：PBKDF2-SHA256(120k) 与历史明文双兼容；令牌内存表、TTL 5–1440 分钟（默认 120）。
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace XingYu.Plugins.Platform;

internal sealed class AdminAuthCore
{
    private const int DefaultTtlMinutes = 120;
    private const string Prefix = "pbkdf2-sha256$";
    private const int Iterations = 120_000;
    private const int SaltBytes = 16;
    private const int KeyBytes = 32;

    private readonly int _ttlSeconds;
    private readonly object _lock = new();
    private readonly Dictionary<string, long> _tokens = new(StringComparer.Ordinal);
    private string _password;
    private readonly Action<string, string> _log;

    public AdminAuthCore(string password, int ttlMinutes = DefaultTtlMinutes, Action<string, string> log = null)
    {
        _password = password ?? "";
        _ttlSeconds = Math.Clamp(ttlMinutes, 5, 1440) * 60;
        _log = log;
    }

    // ------------------------------ 口令存储（与旧 PasswordVault 一致） ------------------------------

    public static bool LooksHashed(string stored) =>
        stored is not null && stored.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>把明文密码转成可写进配置文件的 PBKDF2-SHA256 哈希串（--hash-password 用）。</summary>
    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, KeyBytes);
        return Prefix + Iterations + "$" +
               Convert.ToBase64String(salt) + "$" + Convert.ToBase64String(key);
    }

    /// <summary>校验密码：stored 可为 PBKDF2 哈希串或历史明文；两者都做定时安全比较。</summary>
    public static bool VerifyPassword(string password, string stored)
    {
        if (string.IsNullOrEmpty(stored)) return false;
        if (!LooksHashed(stored))
            return password is not null && FixedTimeEquals(password, stored);

        var parts = stored.Split('$');
        if (parts.Length != 4) return false;
        if (!int.TryParse(parts[1], out var iter) || iter is < 1000 or > 5_000_000) return false;
        byte[] salt, want;
        try
        {
            salt = Convert.FromBase64String(parts[2]);
            want = Convert.FromBase64String(parts[3]);
        }
        catch (FormatException)
        {
            return false;
        }
        if (salt.Length < 8 || want.Length < 16) return false;
        var got = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password ?? ""), salt, iter, HashAlgorithmName.SHA256, want.Length);
        return CryptographicOperations.FixedTimeEquals(got, want);
    }

    private static bool FixedTimeEquals(string a, string b) =>
        a.Length == b.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    // ------------------------------ 令牌 ------------------------------

    /// <summary>当前令牌有效期（分钟），供自检页展示。</summary>
    public int TtlMinutes => _ttlSeconds / 60;

    /// <summary>是否配置了管理员密码。未配置 = 管理台整体关闭。</summary>
    public bool Enabled => _password.Length > 0;

    public bool VerifyAdminPassword(string password)
    {
        if (!Enabled || string.IsNullOrEmpty(password)) return false;
        return VerifyPassword(password, _password);
    }

    /// <summary>签发管理员令牌；未启用返回 null。</summary>
    public string Issue()
    {
        if (!Enabled) return null;
        var token = AccountsCore.NewTokenHex();
        var now = Now();
        lock (_lock)
        {
            PurgeLocked(now);
            _tokens[token] = now + _ttlSeconds;
        }
        return token;
    }

    public bool Validate(string token)
    {
        if (string.IsNullOrEmpty(token)) return false;
        var now = Now();
        lock (_lock)
        {
            PurgeLocked(now);
            return _tokens.ContainsKey(token);
        }
    }

    /// <summary>吊销全部管理员令牌（不动口令）。</summary>
    public void RevokeAll()
    {
        lock (_lock) _tokens.Clear();
    }

    public int ActiveCount
    {
        get
        {
            var now = Now();
            lock (_lock)
            {
                PurgeLocked(now);
                return _tokens.Count;
            }
        }
    }

    /// <summary>
    /// 运行期修改管理员密码：校验旧密码，成功后吊销全部既有管理员令牌（强制重新登录）。
    /// 只改内存，不回写 server.json —— 进程重启后仍以配置文件里的密码为准。
    /// </summary>
    public bool ChangePassword(string oldPassword, string newPassword, out string error)
    {
        error = "";
        if (!Enabled)
        {
            error = "管理台未启用（server.json 未配置 adminPassword）";
            return false;
        }
        if (newPassword is null || newPassword.Length is < 1 or > 64)
        {
            error = "新密码长度需为 1-64 位";
            return false;
        }
        if (!VerifyAdminPassword(oldPassword))
        {
            error = "原密码错误";
            return false;
        }
        lock (_lock)
        {
            _password = newPassword;
            _tokens.Clear();
        }
        _log?.Invoke("info", "管理员密码已在运行期修改，全部管理员令牌已吊销");
        return true;
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private void PurgeLocked(long now)
    {
        foreach (var key in _tokens.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList())
            _tokens.Remove(key);
    }
}