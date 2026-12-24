// 用途：插件 ILog 实现：转发进程日志总线（带插件 id 前缀）并写入本插件最近日志环（管理面展示用）。
using XingYu.Core.Sdk;
using XingYu.Sdk;

namespace XingYu.PluginSystem;

/// <summary>插件日志门面（实现 SDK ILog）：LogBus 落盘/控制台 + 本插件环形缓冲。</summary>
public sealed class PluginLog : ILog
{
    private readonly LogBus _bus;
    private readonly string _pluginId;
    private readonly PluginLogRing _ring;

    public PluginLog(LogBus bus, string pluginId, PluginLogRing ring)
    {
        _bus = bus ?? LogBus.Shared;
        _pluginId = string.IsNullOrWhiteSpace(pluginId) ? "host" : pluginId;
        _ring = ring ?? new PluginLogRing();
    }

    public PluginLogRing Ring => _ring;

    public string PluginId => _pluginId;

    public void Debug(string message) => Write(LogLevel.Debug, "DEBUG", message);

    public void Info(string message) => Write(LogLevel.Info, "INFO", message);

    public void Warn(string message) => Write(LogLevel.Warn, "WARN", message);

    public void Error(string message) => Write(LogLevel.Error, "ERROR", message);

    /// <summary>宿主代记一行（如装载错误、热重载结果），同样进入最近日志环。</summary>
    public void Host(string level, string message)
    {
        var lv = (level ?? "INFO").ToUpperInvariant();
        var mapped = lv switch
        {
            "DEBUG" => LogLevel.Debug,
            "WARN" => LogLevel.Warn,
            "ERROR" => LogLevel.Error,
            _ => LogLevel.Info,
        };
        Write(mapped, lv, message);
    }

    private void Write(LogLevel level, string levelName, string message)
    {
        _bus.Write(level, _pluginId, message ?? "", null);
        try
        {
            _ring.Add($"{DateTime.Now:HH:mm:ss} {levelName} {message}");
        }
        catch
        {
            // 环形缓冲失败不影响日志主流程。
        }
    }
}
