// TlsProbe.cs —— HTTPS 启动握手自检结果（供日志与 /admin/security 的 https-protocol 项展示）。
namespace XingYu.Web.Server;

/// <summary>HTTPS 自检结果：启动服务后真实连本机 HTTPS 端口做一次 TLS 1.2 握手。</summary>
public sealed class TlsProbeResult
{
    /// <summary>是否执行过自检。</summary>
    public bool Ran { get; set; }

    /// <summary>握手是否成功。</summary>
    public bool Ok { get; set; }

    /// <summary>协商出的协议（如 Tls12）。</summary>
    public string Protocol { get; set; } = "";

    /// <summary>失败原因（成功为空）。</summary>
    public string Error { get; set; } = "";

    /// <summary>自检时间（本地时间字符串）。</summary>
    public string Time { get; set; } = "";

    /// <summary>实际尝试次数（1 = 首次即成功；2 = 重试一次；0 = 未执行/证书缺失等）。</summary>
    public int Attempts { get; set; }

    /// <summary>最大尝试次数（当前 2：首次 + 一次重试）。</summary>
    public int MaxAttempts { get; set; }

    /// <summary>重试次数（= Attempts - 1，最小 0）。</summary>
    public int RetryCount { get; set; }

    /// <summary>单次握手超时（毫秒；当前 10000）。</summary>
    public int AttemptTimeoutMs { get; set; }

    /// <summary>首次尝试前的冷启动预热等待（毫秒；当前 300）。</summary>
    public int WarmupMs { get; set; }
}

/// <summary>最近一次 HTTPS 自检结果（进程级；供宿主/日志使用，插件经宿主服务桥接）。</summary>
public static class HttpsProbe
{
    /// <summary>最近一次自检结果（未执行过为默认对象）。</summary>
    public static TlsProbeResult Last { get; internal set; } = new();
}
