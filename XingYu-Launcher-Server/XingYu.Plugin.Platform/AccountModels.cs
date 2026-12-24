// AccountModels.cs —— 平台账号能力的内部数据模型（登录结果、用户摘要、令牌视图等）
// 说明：这些是插件内部类型；跨 ALC 暴露给其它插件的 DTO 以 XingYu.SDK 中的契约为准（见 gaps/T10.md）。
using System;

namespace XingYu.Plugins.Platform;

/// <summary>登录结果：区分参数非法(400)/凭据错误(401)/内部错误(500)。</summary>
internal sealed record AccountLoginResult(
    bool Ok, bool BadRequest, bool BadCredentials,
    string Message, string Username, string Uuid, string Token);

/// <summary>令牌主体（与旧版 Accounts.AccountTokenInfo 同义）。</summary>
internal sealed record AccountTokenInfo(string Username, string Uuid, long IssuedAt);

/// <summary>管理台用户列表项：Online = 当前是否有活跃令牌。</summary>
internal sealed record AccountUserSummary(string Username, string Uuid, long CreatedAt, bool Online);

/// <summary>用户详情（管理台用户页/会话页用）。</summary>
internal sealed record AccountUserDetail(string Username, string Uuid, long CreatedAt, int TokenCount);

/// <summary>令牌视图：含完整令牌串，仅管理台可见（用于“单令牌吊销”）。</summary>
internal sealed record AccountTokenView(string Token, string Username, string Uuid, long IssuedAt);

/// <summary>一条皮肤记录（与 skins.json 字段一一对应）。</summary>
internal sealed record SkinEntry(string Username, string Uuid, string Model, long UpdatedAt, long Bytes);

/// <summary>版本缓存条目（cache 列表用）。</summary>
internal sealed record VersionCacheEntry(string Id, long Bytes, long MtimeUnix);

/// <summary>账号库文件路径/写入回调；由 IStore 适配层注入。</summary>
internal sealed class AccountsPersistence
{
    /// <summary>账号库相对路径（allow-list 内固定为 users.json）。</summary>
    public string Path { get; init; } = "users.json";
    /// <summary>读取当前账号库文本；不存在返回 null。</summary>
    public Func<string> Load { get; init; }
    /// <summary>原子写入账号库文本；失败返回 false（不得抛出）。</summary>
    public Func<string, bool> Save { get; init; }
    /// <summary>日志（可选）。</summary>
    public Action<string, string> Log { get; init; }
}