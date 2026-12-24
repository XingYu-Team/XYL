namespace XingYu.Sdk;

/// <summary>管理员鉴权（platform 提供）：登录签令牌、校验 Bearer、改密吊销全部。</summary>
public interface IAdminAuth
{
    bool IsEnabled { get; }
    bool IsAdminToken(string? token);
    int TtlMinutes { get; }
    int ActiveTokenCount { get; }
    string? IssueToken(string password);
    Task<bool> ChangePasswordAsync(string? currentPassword, string newPassword);
    void RevokeAll();
}

/// <summary>用户摘要（users.json 一行 + 运行态在线标记）。</summary>
public sealed class UserSummary
{
    public string Username { get; set; } = "";
    public string Uuid { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public bool Online { get; set; }
}

/// <summary>令牌主体。</summary>
public sealed class UserIdentity
{
    public string Username { get; set; } = "";
    public string Uuid { get; set; } = "";
}

/// <summary>账号库服务（platform 提供）。CreateUser/SetPassword 等失败返回错误码。</summary>
public interface IAccountStore
{
    int UserCount { get; }
    int ActiveTokenCount { get; }
    IReadOnlyList<UserSummary> ListUsers();
    bool UserExists(string username);
    bool TryGetUser(string username, out UserSummary? user);
    bool ValidatePassword(string username, string password);
    string? CreateUser(string username, string password);
    bool DeleteUser(string username);
    bool SetPassword(string username, string newPassword);
    void RevokeUserTokens(string username);
    void KickUser(string username);
    bool TryValidateUserToken(string token, out UserIdentity? identity);
    string? GetUuid(string username);
    IReadOnlyList<TokenView> ListTokens();
    bool RevokeToken(string token);
    int RevokeAllUserTokens();
    IReadOnlyList<UserSummary> SearchUsers(string? query = null);
    bool ReloadFromDisk();
    /// <summary>整表替换 users.json（校验 JSON 后原子写 + 重载）；失败返回 false 并给出 error。</summary>
    bool ReplaceUsersJson(string json, out string error);
    /// <summary>按用户名合并一条账号记录（trash 恢复用；已存在则不覆盖）；成功或已存在返回 true。</summary>
    bool TryMergeUserJson(string username, string salt, string hash, long createdAt, out string error);
}

/// <summary>皮肤元数据（skins.json 一行）。</summary>
public sealed class SkinInfo
{
    public string Uuid { get; set; } = "";
    public string Username { get; set; } = "";
    public string Model { get; set; } = "classic";
    /// <summary>最近更新时间（skins.json 的 updatedAt；旧数据缺失为 default）。</summary>
    public DateTimeOffset UpdatedAt { get; set; }
    /// <summary>皮肤 PNG 字节数（skins.json 的 bytes；旧数据缺失为 0）。</summary>
    public long Bytes { get; set; }
}

/// <summary>皮肤存储服务（platform 提供）；Set 失败返回错误码，成功返回 null。</summary>
public interface ISkinStore
{
    IReadOnlyList<SkinInfo> List();
    bool TryGetByUuid(string uuid, out SkinInfo? skin);
    bool TryGetByUsername(string username, out SkinInfo? skin);
    byte[]? ReadBytes(string uuid);
    string? Set(string username, byte[] png, string model);
    bool Delete(string uuid);
    /// <summary>返回 textures 属性（base64 的 textures JSON）；无皮肤返回 null。</summary>
    string? GetTexturesProperty(string username);
    /// <summary>PNG 魔术/尺寸(64x64 或 64x32)/大小(≤256KB) 校验；成功返回 true，失败给出 error。</summary>
    bool ValidatePng(byte[] bytes, out string? error);
}

/// <summary>封禁条目（bans.json 一行）。</summary>
public sealed class BanEntry
{
    public string Username { get; set; } = "";
    public string Reason { get; set; } = "";
    /// <summary>到期时间；null = 永久封禁（旧 bans.json 的 expiresAt=0）。</summary>
    public DateTimeOffset? ExpiresAt { get; set; }
    /// <summary>封禁时间（旧 bans.json 的 bannedAt，Unix 秒）。</summary>
    public DateTimeOffset? CreatedAt { get; set; }
    /// <summary>执行封禁时的来源 IP（旧 bans.json 的 byIp；旧数据缺失为空串）。</summary>
    public string ByIp { get; set; } = "";
}

/// <summary>封禁规则常量（与旧 FeatureBans 一致）。</summary>
public static class BanRules
{
    /// <summary>原因长度上限（字符数）。</summary>
    public const int MaxReasonLength = 200;
    /// <summary>时长下限（分钟）。</summary>
    public const int MinDurationMinutes = 5;
    /// <summary>时长上限（分钟，525600 = 365 天）；永久用 0 表示。</summary>
    public const int MaxDurationMinutes = 525600;
}

/// <summary>封禁服务（feat.admin 提供，bansx/doctor 等经 Resolve 读）。</summary>
public interface IBanStore
{
    IReadOnlyList<BanEntry> List();
    bool IsBanned(string username);
    void Ban(string username, string? reason, DateTimeOffset? expiresAt);
    bool Unban(string username);

    // ↓ 增量：bans 功能页需要的完整写操作（语义对齐旧 BanStore；不改变上面已有成员的语义）
    /// <summary>该用户名当前生效的封禁；没有或只剩过期条目返回 null。</summary>
    BanEntry? FindActive(string username);
    /// <summary>新增或覆盖一条封禁；durationMinutes ≤ 0 表示永久。同名条目整体替换。</summary>
    bool TryAdd(string username, string reason, int durationMinutes, string byIp, out BanEntry? entry, out string error);
    /// <summary>解封；found=false 表示该用户名不在封禁表里。</summary>
    bool TryLift(string username, out bool found, out string error);
    /// <summary>延长到期时间（永久封禁保持永久）；found=false 表示不在封禁表里。</summary>
    bool TryExtend(string username, int extraMinutes, out BanEntry? entry, out bool found, out string error);
}

/// <summary>Mojang 元数据上游下载内核（Down.mgr 提供，App 注册为宿主服务）；返回原始 JSON 文本，失败返回 null。</summary>
public interface IMetaDownloader
{
    Task<string?> FetchManifestAsync(CancellationToken ct = default);
    Task<string?> FetchVersionJsonAsync(string versionId, CancellationToken ct = default);
}

/// <summary>登录失败限流（Web 层实现，App 注册为宿主服务）；feature.security 通过 Resolve 配置。</summary>
public interface IRateLimiter
{
    int MaxFailures { get; }
    int WindowSeconds { get; }
    int ActiveBuckets { get; }
    void Configure(int maxFailures, int windowSeconds);
}

/// <summary>令牌明细（会话管理/体检用）。</summary>
public sealed class TokenView
{
    public string Token { get; set; } = "";
    public string Username { get; set; } = "";
    public string Uuid { get; set; } = "";
    public DateTimeOffset IssuedAt { get; set; }
}
