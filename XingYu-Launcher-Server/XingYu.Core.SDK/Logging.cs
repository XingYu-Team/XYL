// Logging.cs —— 日志总线：分级、控制台 + UTF-8 文件、插件 id 前缀、环形缓冲与订阅（LogTee）。
// 行格式沿用旧版 "[yyyy-MM-dd HH:mm:ss] LEVEL 正文"；插件日志在正文前加 "[pluginId] " 前缀。
using System.Globalization;
using System.Text;
using XingYu.Sdk;

namespace XingYu.Core.Sdk;

/// <summary>日志级别（ACCESS 为访问日志伪级别，与旧版一致用于面板过滤）。</summary>
public enum LogLevel
{
    Debug = 0,
    Info = 1,
    Warn = 2,
    Error = 3,
    Access = 4,
}

/// <summary>环形缓冲中的一行日志。</summary>
public sealed record LogLine(long Seq, string Time, string Level, string Text, string Source)
{
    /// <summary>解析旧格式行 "[ts] LEVEL 正文"；失败返回 null。</summary>
    public static LogLine TryParse(string line, long seq = 0)
    {
        if (string.IsNullOrEmpty(line)) return null;
        try
        {
            var s = line.TrimStart();
            if (!s.StartsWith('[')) return new LogLine(seq, "", "RAW", line, "host");
            var close = s.IndexOf(']');
            if (close < 0) return new LogLine(seq, "", "RAW", line, "host");
            var ts = s.Substring(1, close - 1);
            var rest = s.Substring(close + 1).TrimStart();
            var sp = rest.IndexOf(' ');
            var level = sp < 0 ? rest : rest.Substring(0, sp);
            var text = sp < 0 ? "" : rest.Substring(sp + 1).TrimStart();
            if (level.Length == 0) level = "RAW";
            return new LogLine(seq, ts, level, text, "host");
        }
        catch
        {
            return new LogLine(seq, "", "RAW", line, "host");
        }
    }
}

/// <summary>一页日志查询结果（供 feat-observe·logs 使用）。</summary>
public sealed record LogQueryResult(IReadOnlyList<LogLine> Lines, long NextSeq, long Total, long Dropped);

/// <summary>内存日志环形缓冲（容量默认 2000，与旧版一致）；线程安全，永不抛异常。</summary>
public sealed class LogRing
{
    public const int DefaultCapacity = 2000;

    private readonly object _gate = new();
    private readonly LinkedList<LogLine> _ring = new();
    private readonly int _capacity;
    private long _seq;
    private long _total;
    private long _dropped;

    public LogRing(int capacity = DefaultCapacity)
    {
        _capacity = capacity < 1 ? DefaultCapacity : capacity;
    }

    public int Capacity => _capacity;

    public long Total { get { lock (_gate) return _total; } }

    public long Dropped { get { lock (_gate) return _dropped; } }

    public long NextSeq { get { lock (_gate) return _seq; } }

    public void Add(LogLine line)
    {
        if (line is null) return;
        try
        {
            lock (_gate)
            {
                _seq++;
                _total++;
                _ring.AddLast(line with { Seq = _seq });
                while (_ring.Count > _capacity)
                {
                    _ring.RemoveFirst();
                    _dropped++;
                }
            }
        }
        catch
        {
            // 入队失败不得影响日志主流程。
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _ring.Clear();
            _dropped = 0;
        }
    }

    /// <summary>按 after（seq 大于 after）/ level（空或 ALL 不过滤）/ keyword（正文子串，忽略大小写）过滤，升序返回。</summary>
    public IReadOnlyList<LogLine> Query(long after = 0, string level = null, string keyword = null, int limit = 500)
    {
        if (limit <= 0) limit = 500;
        var all = level is null or "" or "ALL" or "all";
        var kw = string.IsNullOrEmpty(keyword) ? null : keyword;
        var result = new List<LogLine>();
        lock (_gate)
        {
            foreach (var line in _ring)
            {
                if (line.Seq <= after) continue;
                if (!all && !string.Equals(line.Level.Trim(), level, StringComparison.OrdinalIgnoreCase)) continue;
                if (kw is not null && line.Text.IndexOf(kw, StringComparison.OrdinalIgnoreCase) < 0) continue;
                result.Add(line);
                if (result.Count >= limit) break;
            }
        }
        return result;
    }

    /// <summary>查询并附带游标/统计信息。</summary>
    public LogQueryResult QueryPage(long after = 0, string level = null, string keyword = null, int limit = 500)
    {
        var lines = Query(after, level, keyword, limit);
        long next = lines.Count > 0 ? lines[^1].Seq : after;
        lock (_gate) return new LogQueryResult(lines, next, _total, _dropped);
    }
}

/// <summary>
/// 进程级日志总线：控制台 + 追加 UTF-8 文件 + 内存环形缓冲 + 订阅者（LogTee）。
/// 插件通过 <see cref="ScopedLog"/> 使用（带插件 id 前缀）；宿主可直接调 Info/Warn/Error/Access。
/// </summary>
public sealed class LogBus
{
    private readonly object _gate = new();
    private readonly List<Action<string>> _subscribers = new();
    private readonly bool _console;
    private readonly bool _file;
    private readonly string _logDirectory;
    private readonly LogRing _ring;
    private readonly int _retentionDays;          // 0 = 永久保留
    private DateTime _lastRetentionDay = DateTime.MinValue;  // 上次执行留存清理的日期（跨天 rollover）

    [ThreadStatic] private static bool _inTee;

    /// <summary>默认日志目录：&lt;exe 目录&gt;/logs。</summary>
    public static string DefaultLogDirectory =>
        Path.Combine(AppContext.BaseDirectory, "logs");

    /// <summary>
    /// 构造日志总线。
    /// </summary>
    /// <param name="logDirectory">日志文件目录；null = &lt;exe 目录&gt;/logs。</param>
    /// <param name="console">是否输出控制台。</param>
    /// <param name="file">是否写日志文件（server-yyyyMMdd.log）。</param>
    /// <param name="ring">共享环形缓冲；null = 新建 2000 行。</param>
    /// <param name="retentionDays">
    /// 日志留存天数（A10）：默认 30；0 = 永久保留；负数按 0（永久）处理。
    /// 启动时与跨天 rollover 时清理目录下超过留存的 server-*.log（不删当天、不删非 server-*.log）。
    /// </param>
    public LogBus(string logDirectory = null, bool console = true, bool file = true, LogRing ring = null,
                  int retentionDays = 30)
    {
        _logDirectory = string.IsNullOrWhiteSpace(logDirectory) ? DefaultLogDirectory : logDirectory;
        _console = console;
        _file = file;
        _ring = ring ?? new LogRing();
        _retentionDays = retentionDays < 0 ? 0 : retentionDays;
        if (_file)
        {
            // 启动时清理；RunLogRetention 会把 _lastRetentionDay 置为今天后再写 INFO 行，
            // 因此内部 Write 不会再次触发清理（见 Write 中的跨天判断）。
            RunLogRetention(DateTime.Now);
        }
    }

    /// <summary>进程级共享实例（宿主未显式构造时使用）。</summary>
    public static LogBus Shared { get; } = new();

    public LogRing Ring => _ring;

    public string LogDirectory => _logDirectory;

    /// <summary>生效的日志留存天数（0 = 永久保留）。</summary>
    public int LogRetentionDays => _retentionDays;

    public void Debug(string message, string source = "host") => Write(LogLevel.Debug, source, message, null);

    public void Info(string message, string source = "host") => Write(LogLevel.Info, source, message, null);

    public void Warn(string message, string source = "host") => Write(LogLevel.Warn, source, message, null);

    public void Error(string message, string source = "host", Exception exception = null) =>
        Write(LogLevel.Error, source, message, exception);

    /// <summary>访问日志：旧格式 "METHOD path status ms"。</summary>
    public void Access(string method, string path, int status, long ms, string source = "host") =>
        Write(LogLevel.Access, source, $"{method} {path} {status} {ms}ms", null);

    /// <summary>统一写入口。永远不抛异常（日志失败不得影响业务）。</summary>
    public void Write(LogLevel level, string source, string message, Exception exception = null)
    {
        try
        {
            var now = DateTime.Now;
            var src = string.IsNullOrWhiteSpace(source) ? "host" : source.Trim();
            var text = message ?? string.Empty;
            if (exception is not null)
                text += " | " + exception.GetType().Name + ": " + exception.Message;
            var line = FormatLine(now, level, src, text);
            lock (_gate)
            {
                EmitConsole(line);
                // 跨天 rollover：当天第一条日志前做一次留存清理（目录内旧 server-*.log）。
                if (_file && now.Date != _lastRetentionDay)
                {
                    RunLogRetention(now);
                }
                EmitFile(now, line);
            }
            _ring.Add(new LogLine(0, now.ToString("yyyy-MM-dd HH:mm:ss"), LevelName(level), text, src));
            Notify(line);
        }
        catch
        {
            // 日志通道故障静默忽略。
        }
    }

    /// <summary>格式化一整行；插件 id 非 host 时在正文前加 "[pluginId] "。</summary>
    public static string FormatLine(DateTime now, LogLevel level, string sourceId, string message)
    {
        var prefix = string.IsNullOrWhiteSpace(sourceId) || string.Equals(sourceId, "host", StringComparison.OrdinalIgnoreCase)
            ? ""
            : "[" + sourceId + "] ";
        return $"[{now:yyyy-MM-dd HH:mm:ss}] {LevelName(level),-5} {prefix}{message}";
    }

    public static string LevelName(LogLevel level) => level switch
    {
        LogLevel.Debug => "DEBUG",
        LogLevel.Info => "INFO",
        LogLevel.Warn => "WARN",
        LogLevel.Error => "ERROR",
        LogLevel.Access => "ACCESS",
        _ => "INFO",
    };

    /// <summary>解析级别名；未知返回 null。</summary>
    public static LogLevel? ParseLevel(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        return name.Trim().ToUpperInvariant() switch
        {
            "DEBUG" => LogLevel.Debug,
            "INFO" => LogLevel.Info,
            "WARN" or "WARNING" => LogLevel.Warn,
            "ERROR" or "ERR" => LogLevel.Error,
            "ACCESS" => LogLevel.Access,
            _ => null,
        };
    }

    /// <summary>订阅日志行（已格式化的整行，带时间戳与级别）。返回的句柄 Dispose = 退订。</summary>
    public IDisposable Subscribe(Action<string> tee)
    {
        if (tee is null) return new NoopDisposable();
        lock (_gate) _subscribers.Add(tee);
        return new Subscription(this, tee);
    }

    private void Unsubscribe(Action<string> tee)
    {
        lock (_gate) _subscribers.Remove(tee);
    }

    /// <summary>通知订阅者（锁外执行；失败不影响主流程；防递归）。</summary>
    private void Notify(string line)
    {
        if (_inTee) return;
        Action<string>[] snapshot;
        lock (_gate)
        {
            if (_subscribers.Count == 0) return;
            snapshot = _subscribers.ToArray();
        }
        _inTee = true;
        try
        {
            foreach (var tee in snapshot)
            {
                try { tee(line); } catch { /* 订阅者异常隔离 */ }
            }
        }
        finally
        {
            _inTee = false;
        }
    }

    private static readonly bool ConsoleRedirected = Console.IsOutputRedirected;
    private static readonly Stream RawStdout = ConsoleRedirected ? Console.OpenStandardOutput() : null;

    private void EmitConsole(string line)
    {
        if (!_console) return;
        try
        {
            if (!ConsoleRedirected)
            {
                // 真实控制台：.NET 直接按 Unicode 写，不碰代码页（旧版实测约束）。
                Console.WriteLine(line);
                return;
            }
            // 重定向到文件/管道：显式写 UTF-8 字节，避免默认代码页（936）写出 GBK。
            var bytes = Json.Utf8NoBom.GetBytes(line + "\n");
            RawStdout.Write(bytes, 0, bytes.Length);
            RawStdout.Flush();
        }
        catch
        {
            // 输出不可写时静默忽略。
        }
    }

    /// <summary>
    /// 日志留存清理（A10）：只处理当前日志目录顶层的 server-*.log。
    /// 0=永久不删；默认 30 天；不删当天文件；不删非 server-*.log。
    /// 判定取较保守策略：文件名日期可解析时要求「文件名日期与 mtime 都早于截止日」才删；
    /// 文件名日期不可解析时只看 mtime。清理结果打一行 INFO（删除数量/保留数量）。
    /// </summary>
    private void RunLogRetention(DateTime now)
    {
        _lastRetentionDay = now.Date;
        try
        {
            if (_retentionDays <= 0)
            {
                Write(LogLevel.Info, "host", "日志留存: 永久保留（logRetentionDays=0），跳过清理", null);
                return;
            }
            if (!Directory.Exists(_logDirectory))
            {
                return; // 目录还不存在：没有可清理的文件，也不主动建目录/写日志
            }

            var today = now.Date;
            var cutoff = today.AddDays(-_retentionDays);
            int deleted = 0;
            int kept = 0;
            foreach (var path in Directory.EnumerateFiles(_logDirectory, "server-*.log", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var name = Path.GetFileName(path);
                    // 双保险：只认 server-前缀 + .log 后缀（Windows 通配大小写不敏感，其他平台也不放宽）。
                    if (!name.StartsWith("server-", StringComparison.OrdinalIgnoreCase) ||
                        !name.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    DateTime? nameDate = null;
                    // server-yyyyMMdd.log 解析文件名日期；其它 server-*.log 走 mtime 判定。
                    if (name.Length == "server-yyyyMMdd.log".Length &&
                        DateTime.TryParseExact(name.Substring(7, 8), "yyyyMMdd", CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out var parsed))
                    {
                        nameDate = parsed.Date;
                    }

                    var mtime = File.GetLastWriteTime(path).Date;
                    if (nameDate.HasValue)
                    {
                        // 保守：文件名日期与 mtime 都早于截止日才删；任一指向当天/截止日之后都保留。
                        if (nameDate.Value >= cutoff || mtime >= cutoff ||
                            nameDate.Value == today || mtime == today)
                        {
                            kept++;
                            continue;
                        }
                    }
                    else
                    {
                        if (mtime >= cutoff || mtime == today)
                        {
                            kept++;
                            continue;
                        }
                    }

                    File.Delete(path);
                    deleted++;
                }
                catch
                {
                    kept++; // 被占用/权限不足等：按保留处理，不能影响日志主流程
                }
            }

            Write(LogLevel.Info, "host",
                $"日志留存: 删除 {deleted} 个超过 {_retentionDays} 天的旧日志（保留 {kept} 个 server-*.log）", null);
        }
        catch
        {
            // 留存清理失败不得影响日志主流程
        }
    }

    private void EmitFile(DateTime now, string line)
    {
        if (!_file) return;
        try
        {
            Directory.CreateDirectory(_logDirectory);
            var path = Path.Combine(_logDirectory, $"server-{now:yyyyMMdd}.log");
            var bytes = Json.Utf8NoBom.GetBytes(line + "\n");
            using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            fs.Write(bytes, 0, bytes.Length);
        }
        catch
        {
            // 文件不可写时静默忽略。
        }
    }

    private sealed class Subscription : IDisposable
    {
        private LogBus _owner;
        private Action<string> _tee;
        public Subscription(LogBus owner, Action<string> tee) { _owner = owner; _tee = tee; }
        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            var tee = Interlocked.Exchange(ref _tee, null);
            if (owner is not null && tee is not null) owner.Unsubscribe(tee);
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { }
    }
}

/// <summary>带来源（插件 id）前缀的日志门面；Plugin.System 为每个插件创建一个。</summary>
public sealed class ScopedLog : ILog
{
    private readonly LogBus _bus;
    private readonly string _source;

    public ScopedLog(LogBus bus, string sourceId)
    {
        _bus = bus ?? LogBus.Shared;
        _source = string.IsNullOrWhiteSpace(sourceId) ? "host" : sourceId;
    }

    public string Source => _source;

    public LogBus Bus => _bus;

    public void Debug(string message) => _bus.Write(LogLevel.Debug, _source, message, null);

    public void Info(string message) => _bus.Write(LogLevel.Info, _source, message, null);

    public void Warn(string message) => _bus.Write(LogLevel.Warn, _source, message, null);

    public void Error(string message) => _bus.Write(LogLevel.Error, _source, message, null);

    public void Error(string message, Exception exception) => _bus.Write(LogLevel.Error, _source, message, exception);

    public void Write(LogLevel level, string message) => _bus.Write(level, _source, message, null);
}
