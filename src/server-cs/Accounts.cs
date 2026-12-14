// Accounts.cs —— 账号库、令牌表、离线 UUID、密码摘要
// 职责：
//   1) 读写与 C++ 版逐位兼容的 users.json：
//      {"version":1,"users":{"Steve":{"salt":"32位小写hex","hash":"64位小写hex","createdAt":123}}}
//      hash = sha256_hex( salt的hex字符串 + password )，绝不存明文；
//   2) 离线 UUID = MD5(UTF8("OfflinePlayer:"+name)) 后按 Java 规则置位；
//   3) 内存令牌表（进程重启即失效），/api/v1/auth/* 与 Yggdrasil 共用。
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Xyl;

/// <summary>登录结果：区分参数非法(400)/凭据错误(401)/内部错误(500)。</summary>
internal sealed record LoginResult(
    bool Ok, bool BadRequest, bool BadCredentials,
    string Message, string Username, string Uuid, string Token);

internal sealed class Accounts
{
    internal sealed record TokenInfo(string Username, string Uuid, long IssuedAt);

    /// <summary>管理台用户列表用：Online = 当前是否有活跃令牌。</summary>
    internal sealed record UserSummary(string Username, string Uuid, long CreatedAt, bool Online);

    private sealed record Account(string SaltHex, string HashHex, long CreatedAt);

    private readonly object _lock = new();
    private readonly string _path;
    private readonly Dictionary<string, Account> _users = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TokenInfo> _tokens = new(StringComparer.Ordinal);

    internal Accounts(string path)
    {
        _path = path;
        Load();
    }

    // ------------------------------ 静态工具 ------------------------------

    /// <summary>Java UUID.nameUUIDFromBytes("OfflinePlayer:"+name)，返回带横线小写形式。</summary>
    internal static string OfflineUuid(string name)
    {
        var b = MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + name));
        b[6] = (byte)((b[6] & 0x0f) | 0x30);   // version 3
        b[8] = (byte)((b[8] & 0x3f) | 0x80);   // IETF variant
        // bigEndian=true 才能与 Java 的字节序一致（默认构造按小端解释前三段）
        return new Guid(b, bigEndian: true).ToString("D");
    }

    /// <summary>去掉横线并转小写（Yggdrasil 的 id 用无横线形式）。</summary>
    internal static string StripDashes(string uuid) => uuid.Replace("-", "").ToLowerInvariant();

    internal static bool IsValidUsername(string name) =>
        name.Length is >= 3 and <= 16 && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    internal static bool IsValidPassword(string pw) => pw.Length is >= 1 and <= 64;

    internal static string NewTokenHex() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    private static string HashPassword(string saltHex, string password) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(saltHex + password)));

    // ------------------------------ 账号 ------------------------------

    /// <summary>用户名不存在则自动注册；存在则校验密码。</summary>
    internal LoginResult Login(string username, string password)
    {
        if (!IsValidUsername(username))
            return new LoginResult(false, true, false, "用户名需为 3-16 位，仅允许字母、数字和下划线", "", "", "");
        if (!IsValidPassword(password))
            return new LoginResult(false, true, false, "密码长度需为 1-64 位", "", "", "");

        lock (_lock)
        {
            var uuid = OfflineUuid(username);
            if (!_users.TryGetValue(username, out var acc))
            {
                var salt = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
                acc = new Account(salt, HashPassword(salt, password), DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                _users[username] = acc;
                if (!Save())
                {
                    _users.Remove(username);
                    return new LoginResult(false, false, false, "账号入库失败", "", "", "");
                }
                Log.Info($"自动注册新用户: {username}");
            }
            else if (!ConstantTimeEquals(HashPassword(acc.SaltHex, password), acc.HashHex))
            {
                return new LoginResult(false, false, true, "用户名或密码错误", "", "", "");
            }

            var token = NewTokenHex();
            _tokens[token] = new TokenInfo(username, uuid, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            return new LoginResult(true, false, false, "", username, uuid, token);
        }
    }

    /// <summary>校验密码，但不自动注册（signout 用）。</summary>
    internal bool VerifyCredentials(string username, string password)
    {
        lock (_lock)
        {
            return _users.TryGetValue(username, out var acc)
                   && ConstantTimeEquals(HashPassword(acc.SaltHex, password), acc.HashHex);
        }
    }

    internal bool UserExists(string username)
    {
        lock (_lock) return _users.ContainsKey(username);
    }

    /// <summary>由带横线/无横线 UUID 反查角色名，大小写与横线均不敏感。</summary>
    internal bool FindUsernameByUuid(string uuid, out string username)
    {
        var want = StripDashes(uuid);
        lock (_lock)
        {
            foreach (var name in _users.Keys)
            {
                if (StripDashes(OfflineUuid(name)) == want)
                {
                    username = name;
                    return true;
                }
            }
        }
        username = "";
        return false;
    }

    // ------------------------------ 令牌 ------------------------------

    internal bool Lookup(string token, out TokenInfo info)
    {
        lock (_lock)
        {
            if (_tokens.TryGetValue(token, out var t))
            {
                info = t;
                return true;
            }
            info = null!;
            return false;
        }
    }

    internal bool Logout(string token)
    {
        lock (_lock) return _tokens.Remove(token);
    }

    /// <summary>为已存在用户签发新 token（不校验密码，调用方自行完成认证语义）。</summary>
    internal bool IssueTokenFor(string username, out string token, out TokenInfo info)
    {
        lock (_lock)
        {
            token = "";
            info = null!;
            if (!_users.ContainsKey(username)) return false;
            token = NewTokenHex();
            info = new TokenInfo(username, OfflineUuid(username), DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            _tokens[token] = info;
            return true;
        }
    }

    /// <summary>吊销该用户全部 token，返回吊销数量。</summary>
    internal int RevokeAllForUser(string username)
    {
        lock (_lock) return RevokeAllLocked(username);
    }

    private int RevokeAllLocked(string username)
    {
        var keys = _tokens.Where(kv => kv.Value.Username == username).Select(kv => kv.Key).ToList();
        foreach (var k in keys) _tokens.Remove(k);
        return keys.Count;
    }

    // ------------------------------ 管理台 / 自助改密 ------------------------------

    internal int UserCount
    {
        get { lock (_lock) return _users.Count; }
    }

    internal int ActiveTokenCount
    {
        get { lock (_lock) return _tokens.Count; }
    }

    /// <summary>管理台用户列表（按用户名排序，带在线标记）。</summary>
    internal List<UserSummary> ListUsers()
    {
        lock (_lock)
        {
            var online = new HashSet<string>(_tokens.Values.Select(t => t.Username), StringComparer.Ordinal);
            return _users
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => new UserSummary(kv.Key, OfflineUuid(kv.Key), kv.Value.CreatedAt,
                    online.Contains(kv.Key)))
                .ToList();
        }
    }

    /// <summary>管理员重置密码（不校验旧密码）；成功后吊销该用户全部令牌。</summary>
    internal bool ResetPassword(string username, string newPassword)
    {
        if (!IsValidPassword(newPassword)) return false;
        lock (_lock)
        {
            if (!_users.TryGetValue(username, out var acc)) return false;
            var salt = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            _users[username] = acc with { SaltHex = salt, HashHex = HashPassword(salt, newPassword) };
            if (!Save())
            {
                _users[username] = acc;   // 落盘失败则回滚，避免内存与磁盘不一致
                return false;
            }
            RevokeAllLocked(username);
            Log.Info($"管理台重置了 {username} 的密码");
            return true;
        }
    }

    /// <summary>
    /// 用户自助改密（需校验旧密码）。成功后吊销该用户全部令牌（等价于强制重新登录）。
    /// badOldPassword = true 表示用户不存在或旧密码错误。
    /// </summary>
    internal bool ChangePassword(string username, string oldPassword, string newPassword,
        out bool badOldPassword)
    {
        badOldPassword = false;
        if (!IsValidPassword(newPassword)) return false;
        lock (_lock)
        {
            if (!_users.TryGetValue(username, out var acc))
            {
                badOldPassword = true;
                return false;
            }
            if (!ConstantTimeEquals(HashPassword(acc.SaltHex, oldPassword), acc.HashHex))
            {
                badOldPassword = true;
                return false;
            }
            var salt = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            _users[username] = acc with { SaltHex = salt, HashHex = HashPassword(salt, newPassword) };
            if (!Save())
            {
                _users[username] = acc;
                return false;
            }
            RevokeAllLocked(username);
            Log.Info($"{username} 修改了自己的密码");
            return true;
        }
    }

    // ------------------------------ 面板功能用的扩展原语 ------------------------------
    // 说明：以下方法供各面板功能模块（用户管理/会话管理等）使用，集中在此以免多个功能
    //       各自改 Accounts.cs；语义与既有方法保持一致（同一把 _lock、同样的落盘与回滚）。

    /// <summary>令牌视图：含完整令牌串，仅管理台可见（用于"单令牌吊销"）。</summary>
    internal sealed record TokenView(string Token, string Username, string Uuid, long IssuedAt);

    /// <summary>用户详情（管理台用户页/会话页用）。</summary>
    internal sealed record UserDetail(string Username, string Uuid, long CreatedAt, int TokenCount);

    /// <summary>管理员直接建号（不自动注册、不改已存在的账号）。</summary>
    internal bool CreateUser(string username, string password, out string error)
    {
        error = "";
        if (!IsValidUsername(username))
        {
            error = "用户名需为 3-16 位，仅允许字母、数字和下划线";
            return false;
        }
        if (!IsValidPassword(password))
        {
            error = "密码长度需为 1-64 位";
            return false;
        }
        lock (_lock)
        {
            if (_users.ContainsKey(username))
            {
                error = $"用户已存在: {username}";
                return false;
            }
            var salt = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            _users[username] = new Account(salt, HashPassword(salt, password),
                DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            if (!Save())
            {
                _users.Remove(username);
                error = "账号入库失败";
                return false;
            }
            Log.Info($"管理台创建了用户: {username}");
            return true;
        }
    }

    /// <summary>删除用户（连带吊销其全部令牌）。users.json 里是唯一一处会丢数据的地方，
    /// 调用方必须自己二次确认。</summary>
    internal bool DeleteUser(string username)
    {
        lock (_lock)
        {
            if (!_users.TryGetValue(username, out var acc)) return false;
            _users.Remove(username);
            if (!Save())
            {
                _users[username] = acc;   // 落盘失败回滚
                return false;
            }
            RevokeAllLocked(username);
            Log.Info($"管理台删除了用户: {username}");
            return true;
        }
    }

    /// <summary>当前全部活跃令牌（按签发时间新 → 旧）。</summary>
    internal List<TokenView> ListTokens()
    {
        lock (_lock)
        {
            return _tokens
                .Select(kv => new TokenView(kv.Key, kv.Value.Username, kv.Value.Uuid, kv.Value.IssuedAt))
                .OrderByDescending(t => t.IssuedAt)
                .ThenBy(t => t.Username, StringComparer.Ordinal)
                .ToList();
        }
    }

    /// <summary>吊销单个令牌（管理台"下线某个会话"）。</summary>
    internal bool RevokeToken(string token)
    {
        lock (_lock)
        {
            if (!_tokens.Remove(token)) return false;
            Log.Info("管理台吊销了一个令牌");
            return true;
        }
    }

    /// <summary>用户详情；不存在返回 false。</summary>
    internal bool TryGetUser(string username, out UserDetail detail)
    {
        lock (_lock)
        {
            if (!_users.TryGetValue(username, out var acc))
            {
                detail = null!;
                return false;
            }
            var n = _tokens.Values.Count(t => t.Username == username);
            detail = new UserDetail(username, OfflineUuid(username), acc.CreatedAt, n);
            return true;
        }
    }

    /// <summary>按名字前缀/子串搜索（管理台用户页的过滤框）。</summary>
    internal List<UserSummary> SearchUsers(string? keyword)
    {
        var all = ListUsers();
        if (string.IsNullOrWhiteSpace(keyword)) return all;
        var k = keyword.Trim();
        return all.Where(u => u.Username.Contains(k, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>批量吊销（返回实际吊销数）。</summary>
    internal int RevokeAllForUsers(IEnumerable<string> usernames)
    {
        lock (_lock)
        {
            var n = 0;
            foreach (var u in usernames.ToArray()) n += RevokeAllLocked(u);
            return n;
        }
    }

    /// <summary>账号库文件路径（备份/恢复功能用；不要在外部直接写它）。</summary>
    internal string FilePath => _path;

    /// <summary>
    /// 从磁盘重新加载账号库（恢复备份后调用）。会清空内存改动与全部用户令牌。
    /// 注意：调用方必须自己保证磁盘上的文件是合法且已校验过的。
    /// </summary>
    internal void ReloadFromDisk()
    {
        lock (_lock)
        {
            _users.Clear();
            Load();
            _tokens.Clear();
            Log.Warn("账号库已从磁盘重新加载，全部用户令牌已失效");
        }
    }

    // ------------------------------ 落盘 ------------------------------

    private void Load()
    {
        if (!File.Exists(_path))
        {
            Log.Info($"账号库不存在，将从空库开始: {_path}");
            return;
        }
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(_path));
            if (!doc.RootElement.TryGetProperty("users", out var users) ||
                users.ValueKind != JsonValueKind.Object)
            {
                Log.Warn("账号库缺少 users 对象，按空库处理");
                return;
            }
            foreach (var u in users.EnumerateObject())
            {
                if (u.Value.ValueKind != JsonValueKind.Object) continue;
                var salt = u.Value.TryGetProperty("salt", out var s) ? s.GetString() : null;
                var hash = u.Value.TryGetProperty("hash", out var h) ? h.GetString() : null;
                long createdAt = u.Value.TryGetProperty("createdAt", out var c) &&
                                 c.ValueKind == JsonValueKind.Number
                    ? c.GetInt64() : 0;
                if (string.IsNullOrEmpty(salt) || string.IsNullOrEmpty(hash))
                {
                    Log.Warn($"跳过格式不完整的账号记录: {u.Name}");
                    continue;
                }
                _users[u.Name] = new Account(salt!, hash!, createdAt);
            }
            Log.Info($"已加载账号 {_users.Count} 个");
        }
        catch (Exception ex)
        {
            Log.Error($"账号库读取失败（{ex.Message}），按空库处理");
            _users.Clear();
        }
    }

    /// <summary>原子替换写入；键按序号排序，输出顺序稳定可比对。</summary>
    private bool Save()
    {
        var sb = new StringBuilder("{\"version\":1,\"users\":{");
        var first = true;
        foreach (var (name, acc) in _users.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append(Json.Serialize(name))
              .Append(":{\"salt\":").Append(Json.Serialize(acc.SaltHex))
              .Append(",\"hash\":").Append(Json.Serialize(acc.HashHex))
              .Append(",\"createdAt\":").Append(acc.CreatedAt)
              .Append('}');
        }
        sb.Append("}}");
        try
        {
            var tmp = _path + ".tmp";
            EnsureDirectory(Path.GetDirectoryName(_path));
            File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
            File.Move(tmp, _path, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"写入账号库失败: {ex.Message}");
            return false;
        }
    }

    private static void EnsureDirectory(string? dir)
    {
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    }

    private static bool ConstantTimeEquals(string a, string b) =>
        a.Length == b.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(a), Encoding.ASCII.GetBytes(b));
}
