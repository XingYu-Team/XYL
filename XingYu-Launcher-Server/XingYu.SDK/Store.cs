namespace XingYu.Sdk;

/// <summary>插件数据存储：路径相对部署目录，宿主按 allow-list 强制隔离；写为原子写，坏文件自动隔离。</summary>
public interface IStore
{
    Task<bool> ExistsAsync(string relativePath);
    Task<string?> ReadTextAsync(string relativePath);
    Task<byte[]?> ReadBytesAsync(string relativePath);
    Task WriteTextAsync(string relativePath, string text);
    Task WriteBytesAsync(string relativePath, byte[] bytes);
    Task<bool> DeleteAsync(string relativePath);
    Task<IReadOnlyList<string>> ListAsync(string relativeDir, string searchPattern = "*");
}

/// <summary>分级日志（带插件 id 前缀）。</summary>
public interface ILog
{
    void Debug(string message);
    void Info(string message);
    void Warn(string message);
    void Error(string message);
}

/// <summary>server.json 只读视图 + 本插件 plugins:{id} 节。</summary>
public interface IAppConfig
{
    string Bind { get; }
    int Port { get; }
    bool HttpsEnabled { get; }
    int HttpsPort { get; }
    int AdminTokenMinutes { get; }
    bool SecurityHeaders { get; }
    IReadOnlyList<string> TrustedProxies { get; }
    string Version { get; }
    DateTimeOffset StartedAt { get; }
    /// <summary>生效的管理员口令（明文或 pbkdf2-sha256$ 哈希串，由 App 解析 server.json/admin.password 后注入；未配置为 null）。</summary>
    string? AdminPassword { get; }
    /// <summary>生效的管理员口令文件路径（无则 null）。</summary>
    string? AdminPasswordFile { get; }
    /// <summary>生效的管理员口令来源：none / server.json / file / generated（仅诊断与自检展示用）。</summary>
    string? AdminPasswordSource { get; }
    /// <summary>管理台是否启用（存在生效的管理员口令 = true）。</summary>
    bool AdminEnabled { get; }
    /// <summary>HTTPS 证书文件绝对路径（未启用/未配置为 null）；certlife 读取有效期与重签用。</summary>
    string? CertPath { get; }
    /// <summary>HTTPS 证书口令（可能为空串；敏感，仅 certlife 使用）。</summary>
    string? CertPassword { get; }
    /// <summary>是否允许回退 TLS 1.0（默认 false = 只提供 TLS 1.2）；security/configview/deploy 展示用。</summary>
    bool AllowLegacyTls { get; }
    /// <summary>启动时真实 SslStream 握手自检是否通过（未启用 HTTPS 时为 false）。</summary>
    bool HttpsProbeOk { get; }
    /// <summary>对外 origin（如 http://127.0.0.1:7010；bind 0.0.0.0 时按 127.0.0.1 计算）。</summary>
    string Origin { get; }
    string? GetPluginValue(string pluginId, string key);
    IReadOnlyDictionary<string, string> GetPluginSection(string pluginId);
}
