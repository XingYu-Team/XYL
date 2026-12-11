// Admin.cs —— 管理员令牌
// 职责：校验 server.json 里的 adminPassword、签发/校验管理员令牌（与用户令牌分开存）。
// 未配置 adminPassword 时整体禁用：/api/v1/admin/* 返回 401，/admin 页面 404。
// 令牌有效期 2 小时（内存表，进程重启即失效）。
using System.Security.Cryptography;
using System.Text;

namespace Xyl;

internal sealed class AdminAuth
{
    private const int TtlSeconds = 2 * 60 * 60;

    private string _password;
    private readonly object _lock = new();
    private readonly Dictionary<string, long> _tokens = new(StringComparer.Ordinal);

    internal AdminAuth(string? password) => _password = password ?? "";

    /// <summary>是否配置了管理员密码。未配置 = 管理台整体关闭。</summary>
    internal bool Enabled => _password.Length > 0;

    internal bool VerifyPassword(string password)
    {
        if (!Enabled || password.Length == 0) return false;
        return FixedTimeEquals(password, _password);
    }

    /// <summary>签发管理员令牌；未启用返回 null。</summary>
    internal string? Issue()
    {
        if (!Enabled) return null;
        var token = Accounts.NewTokenHex();
        var now = Now();
        lock (_lock)
        {
            PurgeLocked(now);
            _tokens[token] = now + TtlSeconds;
        }
        return token;
    }

    internal bool Validate(string token)
    {
        if (token.Length == 0) return false;
        var now = Now();
        lock (_lock)
        {
            PurgeLocked(now);
            return _tokens.ContainsKey(token);
        }
    }

    internal int ActiveCount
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
    /// 运行期修改管理员密码：校验旧密码，成功后吊销**全部**既有管理员令牌（强制重新登录）。
    /// 注意：只改内存，不回写 server.json —— 进程重启后仍以配置文件里的密码为准。
    /// </summary>
    internal bool ChangePassword(string oldPassword, string newPassword, out string error)
    {
        error = "";
        if (!Enabled)
        {
            error = "管理台未启用（server.json 未配置 adminPassword）";
            return false;
        }
        if (newPassword.Length is < 1 or > 64)
        {
            error = "新密码长度需为 1-64 位";
            return false;
        }
        if (!VerifyPassword(oldPassword))
        {
            error = "原密码错误";
            return false;
        }
        lock (_lock)
        {
            _password = newPassword;
            _tokens.Clear();
        }
        Log.Info("管理员密码已在运行期修改，全部管理员令牌已吊销");
        return true;
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private void PurgeLocked(long now)
    {
        foreach (var key in _tokens.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList())
        {
            _tokens.Remove(key);
        }
    }

    private static bool FixedTimeEquals(string a, string b) =>
        a.Length == b.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(a), Encoding.ASCII.GetBytes(b));
}
