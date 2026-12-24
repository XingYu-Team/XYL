// AppConfig.cs —— server.json 解析与 IAppConfig 默认实现（旧字段全保留 + plugins{} 节 + 运行态注入）。
// 语义对齐旧版 ServerConfig.Load：缺失/非法回落默认；https 仅在证书存在时启用；adminPasswordFile 内容覆盖 adminPassword。
using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using XingYu.Sdk;

namespace XingYu.Core.Sdk;

/// <summary>
/// server.json 只读配置视图（实现 <see cref="IAppConfig"/>）。
/// App 负责首启随机口令等运行态决策，经 <see cref="ApplyAdminPassword"/> 与
/// <see cref="HttpsProbeOk"/>/<see cref="StartedAt"/> 注入；本类本身只做解析与默认值。
/// </summary>
public sealed class AppConfig : IAppConfig
{
    private readonly LogBus _log;
    private readonly Dictionary<string, Dictionary<string, string>> _plugins =
        new(StringComparer.OrdinalIgnoreCase);

    private AppConfig(string baseDirectory, string serverJsonPath, LogBus log)
    {
        BaseDirectory = baseDirectory;
        ServerJsonPath = serverJsonPath;
        _log = log ?? LogBus.Shared;
    }

    /// <summary>数据根目录（server.json 所在目录）。</summary>
    public string BaseDirectory { get; }

    public string ServerJsonPath { get; }

    public string Bind { get; private set; } = "127.0.0.1";

    public int Port { get; private set; } = 7010;

    public bool HttpsEnabled { get; private set; }

    public int HttpsPort { get; private set; } = 7011;

    public int AdminTokenMinutes { get; private set; } = 120;

    public bool SecurityHeaders { get; private set; } = true;

    /// <summary>日志留存天数默认值（30 天）。</summary>
    public const int DefaultLogRetentionDays = 30;

    /// <summary>日志留存天数（A10）：0=永久保留；默认 30；负数/非数字回落 30 并 WARN。</summary>
    public int LogRetentionDays { get; private set; } = DefaultLogRetentionDays;

    public IReadOnlyList<string> TrustedProxies { get; private set; } = Array.Empty<string>();

    /// <summary>服务版本（默认 0.2.0，App 可注入）。</summary>
    public string Version { get; set; } = "0.2.0";

    /// <summary>进程启动时刻（App 可注入）。</summary>
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.Now;

    public string AdminPassword { get; private set; }

    public string AdminPasswordFile { get; private set; }

    /// <summary>none / server.json / file / generated（对齐 SDK 注释）。</summary>
    public string AdminPasswordSource { get; private set; } = "none";

    public bool AdminEnabled => !string.IsNullOrEmpty(AdminPassword);

    public string CertPath { get; private set; }

    public string CertPassword { get; private set; }

    public bool AllowLegacyTls { get; private set; }

    /// <summary>启动时真实 SslStream 握手自检结果（App 注入；未启用 HTTPS 时 false）。</summary>
    public bool HttpsProbeOk { get; set; }

    /// <summary>下游重写与 Origin 使用的主机名：绑定通配地址时回落到 127.0.0.1。</summary>
    public string RewriteHost =>
        string.IsNullOrEmpty(Bind) || Bind == "0.0.0.0" || Bind == "::" ? "127.0.0.1" : Bind;

    public string Origin => $"http://{RewriteHost}:{Port}";

    /// <summary>plugins{} 节的只读快照（插件 id → 键值）。</summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Plugins
    {
        get
        {
            var copy = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in _plugins)
                copy[kv.Key] = new ReadOnlyDictionary<string, string>(
                    new Dictionary<string, string>(kv.Value, StringComparer.OrdinalIgnoreCase));
            return new ReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>(copy);
        }
    }

    // ---------- 构造/解析 ----------

    /// <summary>
    /// 只读取 &lt;baseDirectory&gt;/server.json 的 logRetentionDays（供 App 在创建 LogBus 之前取用）。
    /// 语义与 Load 一致：缺省/读取失败 → 30；0 = 永久；负数/非数字 → 30 并给出 warning（本方法不输出日志）。
    /// </summary>
    public static int ReadLogRetentionDays(string baseDirectory, out string warning)
    {
        warning = null;
        try
        {
            var dir = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
            var path = Path.Combine(Path.GetFullPath(dir), "server.json");
            if (!File.Exists(path)) return DefaultLogRetentionDays;
            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return DefaultLogRetentionDays;
            if (!root.TryGetProperty("logRetentionDays", out var el)) return DefaultLogRetentionDays;
            return ParseLogRetentionDays(el, out warning);
        }
        catch (Exception ex)
        {
            warning = "读取 logRetentionDays 失败（" + ex.Message + "），使用默认 " + DefaultLogRetentionDays + " 天";
            return DefaultLogRetentionDays;
        }
    }

    /// <summary>validate logRetentionDays：整数且 ≥0 才接受；0=永久；负数/非数字回落默认并给出 warning。</summary>
    private static int ParseLogRetentionDays(JsonElement el, out string warning)
    {
        warning = null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var v))
        {
            if (v < 0)
            {
                warning = $"logRetentionDays 为负数（{v}），回退默认 {DefaultLogRetentionDays} 天";
                return DefaultLogRetentionDays;
            }
            return v;
        }
        warning = $"logRetentionDays 不是整数（{el.GetRawText()}），回退默认 {DefaultLogRetentionDays} 天";
        return DefaultLogRetentionDays;
    }

    /// <summary>从 &lt;baseDirectory&gt;/server.json 加载；baseDirectory 缺省 = exe 目录。</summary>
    public static AppConfig Load(string baseDirectory = null, LogBus log = null)
    {
        var dir = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
        dir = Path.GetFullPath(dir);
        var cfg = new AppConfig(dir, Path.Combine(dir, "server.json"), log ?? LogBus.Shared);
        cfg.LoadCore();
        return cfg;
    }

    /// <summary>从指定 server.json 路径加载（路径可为相对，按当前目录解析）。</summary>
    public static AppConfig LoadFromFile(string serverJsonPath, LogBus log = null)
    {
        var full = Path.GetFullPath(serverJsonPath ?? "server.json");
        var dir = Path.GetDirectoryName(full) ?? ".";
        var cfg = new AppConfig(dir, full, log ?? LogBus.Shared);
        cfg.LoadCore();
        return cfg;
    }

    /// <summary>无文件默认配置（测试/兜底）。</summary>
    public static AppConfig CreateDefault(string baseDirectory = null, LogBus log = null)
    {
        var dir = Path.GetFullPath(string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory);
        return new AppConfig(dir, Path.Combine(dir, "server.json"), log);
    }

    /// <summary>注入生效的管理员口令（App 首启随机口令或读取 admin.password 后调用）。</summary>
    public void ApplyAdminPassword(string password, string source, string filePath = null)
    {
        var p = (password ?? string.Empty).Trim();
        if (p.Length == 0)
        {
            AdminPassword = null;
            AdminPasswordSource = "none";
            AdminPasswordFile = null;
            return;
        }
        AdminPassword = p;
        AdminPasswordSource = string.IsNullOrWhiteSpace(source) ? "server.json" : source.Trim();
        AdminPasswordFile = string.IsNullOrWhiteSpace(filePath) ? null : Path.GetFullPath(filePath);
    }

    private void LoadCore()
    {
        if (!File.Exists(ServerJsonPath))
        {
            _log.Info("未找到 server.json，使用默认配置 127.0.0.1:7010");
            return;
        }
        try
        {
            var text = File.ReadAllText(ServerJsonPath, Encoding.UTF8);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                _log.Warn("server.json 根不是对象，改用默认配置");
                return;
            }

            // ---- 端口 / 绑定 ----
            var port = 7010;
            if (root.TryGetProperty("port", out var pe) && pe.ValueKind == JsonValueKind.Number)
            {
                if (pe.TryGetInt32(out var v) && v is >= 1 and <= 65535) port = v;
                else _log.Warn("server.json 的 port 越界，回退 7010");
            }
            var bind = root.TryGetProperty("bind", out var be) && be.ValueKind == JsonValueKind.String
                ? be.GetString()
                : null;

            // ---- 管理员凭据（server.json 明文/哈希 或 adminPasswordFile） ----
            string admin = null;
            string source = "none";
            string adminFile = null;
            if (root.TryGetProperty("adminPassword", out var ae) && ae.ValueKind == JsonValueKind.String)
            {
                var s = (ae.GetString() ?? string.Empty).Trim();
                if (s.Length > 0)
                {
                    admin = s;
                    source = "server.json";
                }
            }
            if (root.TryGetProperty("adminPasswordFile", out var af) && af.ValueKind == JsonValueKind.String)
            {
                var fileSpec = (af.GetString() ?? string.Empty).Trim();
                if (fileSpec.Length > 0)
                {
                    var full = Path.IsPathRooted(fileSpec) ? fileSpec : Path.Combine(BaseDirectory, fileSpec);
                    try
                    {
                        var fromFile = File.Exists(full) ? File.ReadAllText(full, Encoding.UTF8).Trim() : "";
                        if (fromFile.Length > 0)
                        {
                            admin = fromFile;
                            source = "file";
                            adminFile = Path.GetFullPath(full);
                        }
                        else
                        {
                            _log.Warn(fromFile.Length == 0 && !File.Exists(full)
                                ? "adminPasswordFile 不存在: " + full
                                : "adminPasswordFile 内容为空: " + full);
                        }
                    }
                    catch (Exception ex)
                    {
                        _log.Warn("读取 adminPasswordFile 失败（" + ex.Message + "），管理台将不可用");
                    }
                }
            }

            // ---- HTTPS ----
            var httpsEnabled = false;
            var httpsPort = 7011;
            var certPath = "";
            var certPassword = "";
            var allowLegacyTls = false;
            if (root.TryGetProperty("https", out var he) && he.ValueKind == JsonValueKind.Object)
            {
                if (he.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.True)
                    httpsEnabled = true;
                if (he.TryGetProperty("port", out var hp) && hp.ValueKind == JsonValueKind.Number)
                {
                    if (hp.TryGetInt32(out var v) && v is >= 1 and <= 65535 && v != port) httpsPort = v;
                    else _log.Warn("https.port 非法或与 port 冲突，回退 7011");
                }
                if (he.TryGetProperty("certPath", out var cp) && cp.ValueKind == JsonValueKind.String)
                    certPath = (cp.GetString() ?? string.Empty).Trim();
                if (he.TryGetProperty("certPassword", out var cw) && cw.ValueKind == JsonValueKind.String)
                    certPassword = cw.GetString() ?? string.Empty;
                if (he.TryGetProperty("allowLegacyTls", out var lg) && lg.ValueKind == JsonValueKind.True)
                    allowLegacyTls = true;
            }

            string certFull = null;
            if (httpsEnabled)
            {
                if (certPath.Length == 0)
                {
                    _log.Warn("https.enabled=true 但未配置 https.certPath，HTTPS 监听已跳过（可用 --gen-cert 生成自签证书）");
                    httpsEnabled = false;
                }
                else
                {
                    var full = Path.IsPathRooted(certPath) ? certPath : Path.Combine(BaseDirectory, certPath);
                    if (!File.Exists(full))
                    {
                        _log.Warn("HTTPS 证书不存在: " + full + "，HTTPS 监听已跳过");
                        httpsEnabled = false;
                    }
                    else
                    {
                        certFull = Path.GetFullPath(full);
                    }
                }
            }

            // ---- 受信代理 ----
            var proxies = new List<string>();
            if (root.TryGetProperty("trustedProxies", out var tp) && tp.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in tp.EnumerateArray())
                {
                    if (e.ValueKind != JsonValueKind.String) continue;
                    var s = (e.GetString() ?? string.Empty).Trim();
                    if (s.Length > 0) proxies.Add(s);
                }
            }

            // ---- 管理员令牌 TTL ----
            var ttl = 120;
            if (root.TryGetProperty("adminTokenMinutes", out var tm) && tm.ValueKind == JsonValueKind.Number)
            {
                if (tm.TryGetInt32(out var v) && v is >= 5 and <= 1440) ttl = v;
                else _log.Warn("adminTokenMinutes 越界（5-1440），回退 120");
            }

            // ---- 安全响应头 ----
            var secHeaders = true;
            if (root.TryGetProperty("securityHeaders", out var sh) &&
                (sh.ValueKind == JsonValueKind.True || sh.ValueKind == JsonValueKind.False))
                secHeaders = sh.ValueKind == JsonValueKind.True;

            // ---- 日志留存（A10）：缺省 30 天；0=永久；负数/非数字回落默认并 WARN ----
            var logRetentionDays = DefaultLogRetentionDays;
            if (root.TryGetProperty("logRetentionDays", out var lre))
            {
                logRetentionDays = ParseLogRetentionDays(lre, out var lrWarning);
                if (!string.IsNullOrEmpty(lrWarning)) _log.Warn(lrWarning);
            }

            // ---- plugins{} 节（每插件一个子节；标量转字符串，嵌套值保留 JSON 原文） ----
            var plugins = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("plugins", out var pl) && pl.ValueKind == JsonValueKind.Object)
            {
                foreach (var section in pl.EnumerateObject())
                {
                    if (section.Value.ValueKind != JsonValueKind.Object) continue;
                    var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var item in section.Value.EnumerateObject())
                    {
                        map[item.Name] = item.Value.ValueKind switch
                        {
                            JsonValueKind.String => item.Value.GetString() ?? string.Empty,
                            JsonValueKind.True => "true",
                            JsonValueKind.False => "false",
                            JsonValueKind.Null => null,
                            _ => item.Value.GetRawText(),
                        };
                    }
                    plugins[section.Name] = map;
                }
            }

            // 全部解析成功后再落字段（解析中途异常 = 保留默认，旧语义）。
            Port = port;
            Bind = string.IsNullOrEmpty(bind) ? "127.0.0.1" : bind;
            AdminPassword = admin;
            AdminPasswordSource = source;
            AdminPasswordFile = adminFile;
            HttpsEnabled = httpsEnabled;
            HttpsPort = httpsPort;
            CertPath = certFull;
            CertPassword = string.IsNullOrEmpty(certPassword) ? null : certPassword;
            AllowLegacyTls = allowLegacyTls;
            AdminTokenMinutes = ttl;
            TrustedProxies = proxies.AsReadOnly();
            SecurityHeaders = secHeaders;
            LogRetentionDays = logRetentionDays;
            _plugins.Clear();
            foreach (var kv in plugins) _plugins[kv.Key] = kv.Value;

            _log.Info($"已加载 server.json: bind={Bind} port={Port}" +
                      (HttpsEnabled ? $" https={HttpsPort}" : "") +
                      $" 管理员凭据={AdminPasswordSource}");
            if (source == "server.json" && admin is not null && !LooksHashed(admin))
                _log.Warn("管理员密码以**明文**存在 server.json；建议改用 --hash-password 生成哈希串，或把密码放进 adminPasswordFile 并限制文件权限");
            if (source == "file")
                _log.Warn("管理员密码来自独立文件 adminPasswordFile（建议限制该文件权限，且不要提交进版本库）");
        }
        catch (Exception ex)
        {
            _log.Warn($"server.json 解析失败（{ex.Message}），改用默认配置");
        }
    }

    // ---------- IAppConfig ----------

    public string GetPluginValue(string pluginId, string key)
    {
        if (string.IsNullOrWhiteSpace(pluginId) || string.IsNullOrWhiteSpace(key)) return null;
        return _plugins.TryGetValue(pluginId, out var section) &&
               section.TryGetValue(key, out var value)
            ? value
            : null;
    }

    public IReadOnlyDictionary<string, string> GetPluginSection(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId) || !_plugins.TryGetValue(pluginId, out var section))
            return new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        return new ReadOnlyDictionary<string, string>(
            new Dictionary<string, string>(section, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>是否 PBKDF2-SHA256 哈希串（前缀 pbkdf2-sha256$；与旧 PasswordVault.LooksHashed 一致）。</summary>
    public static bool LooksHashed(string stored) =>
        stored is not null && stored.StartsWith("pbkdf2-sha256$", StringComparison.Ordinal);
}
