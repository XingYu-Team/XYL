// AppLog.cs —— 宿主启动期日志出口。未绑定日志总线前直接写控制台；绑定后统一走 LogBus（环形缓冲/文件/控制台）。
using System.Text;
using XingYu.Core.Sdk;

namespace XingYu.Server.App;

/// <summary>
/// 宿主启动/关闭期日志。真实控制台走 Console.WriteLine（Unicode 直写，不改代码页）；
/// 重定向到文件/管道时显式写 UTF-8 无 BOM 字节，避免中文按代码页乱码（继承旧版 Log 的实测结论）。
/// 启动早期（server.json 解析/首启口令）尚未创建日志总线，此时用本地输出；Bind 后统一由 LogBus 输出。
/// </summary>
internal static class AppLog
{
    private static readonly object Gate = new();
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly bool Redirected = System.Console.IsOutputRedirected;
    private static readonly Stream RawStdout = Redirected ? System.Console.OpenStandardOutput() : null;
    private static readonly List<Action<string>> Tees = new();

    [ThreadStatic] private static bool _inTee;

    /// <summary>绑定宿主日志总线后，所有 AppLog 行进入 LogBus（环形缓冲 + 文件 + 控制台）。</summary>
    public static void Bind(LogBus bus)
    {
        lock (Gate) _bus = bus;
    }

    private static volatile LogBus _bus;

    /// <summary>订阅日志行（未绑定日志总线时的 tee）。</summary>
    public static void AddTee(Action<string> tee)
    {
        lock (Gate) Tees.Add(tee);
    }

    public static void Info(string msg)
    {
        var bus = _bus;
        if (bus is not null) { bus.Info(msg, "host"); return; }
        Raw("INFO ", msg);
    }

    public static void Warn(string msg)
    {
        var bus = _bus;
        if (bus is not null) { bus.Warn(msg, "host"); return; }
        Raw("WARN ", msg);
    }

    public static void Error(string msg)
    {
        var bus = _bus;
        if (bus is not null) { bus.Error(msg, "host"); return; }
        Raw("ERROR", msg);
    }

    /// <summary>
    /// 敏感信息一次性打印：只写控制台标准输出，不进 LogBus（环形缓冲/日志文件/日志页），
    /// 仅用于首启随机管理员口令（06 §6：日志一次性打印、此后不再显示）。
    /// </summary>
    public static void Secret(string msg)
    {
        Raw("INFO ", msg);
    }
    public static void Access(string method, string path, int status, long ms)
    {
        var bus = _bus;
        if (bus is not null) { bus.Access(method, path, status, ms, "host"); return; }
        Raw("ACCESS", $"{method} {path} {status} {ms}ms");
    }

    private static void Raw(string level, string msg)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {level} {msg}";
        lock (Gate) EmitLocked(line);
        Notify(line);
    }

    private static void EmitLocked(string line)
    {
        if (!Redirected)
        {
            System.Console.WriteLine(line);
            return;
        }
        try
        {
            var bytes = Utf8NoBom.GetBytes(line + "\n");
            var stream = RawStdout!;
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
        }
        catch
        {
            // 输出不可写时静默忽略，不影响服务启动
        }
    }

    private static void Notify(string line)
    {
        if (_inTee) return;
        Action<string>[] snapshot;
        lock (Gate)
        {
            if (Tees.Count == 0) return;
            snapshot = Tees.ToArray();
        }
        _inTee = true;
        try
        {
            foreach (var tee in snapshot)
            {
                try { tee(line); } catch { /* 订阅者出错不影响日志主流程 */ }
            }
        }
        finally
        {
            _inTee = false;
        }
    }
}
