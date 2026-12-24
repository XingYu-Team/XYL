// ConsoleHost —— 控制台宿主：在后台 Task 上跑 ConsoleSession，不阻塞主进程；提供停止与退出事件
using XingYu.Commands;

namespace XingYu.Console;

/// <summary>后台控制台宿主（System.Console 输入输出）。</summary>
public sealed class ConsoleHost : IDisposable
{
    private readonly ConsoleSession _session;
    private readonly CancellationTokenSource _cts = new();
    private Task<bool> _runner;
    private bool _started;
    private bool _disposed;

    /// <summary>使用系统标准输入/输出创建控制台宿主。</summary>
    public ConsoleHost(CommandDispatcher dispatcher, string prompt = "XingYu> ")
        : this(dispatcher, System.Console.In, System.Console.Out, System.Console.Error, prompt)
    {
    }

    /// <summary>使用指定输入/输出创建控制台宿主（测试可注入 StringReader/StringWriter）。</summary>
    public ConsoleHost(CommandDispatcher dispatcher, TextReader input, TextWriter output, TextWriter error, string prompt = "XingYu> ")
    {
        _session = new ConsoleSession(dispatcher, input, output, error, prompt);
    }

    /// <summary>控制台因 exit/quit 而退出（宿主可按需优雅关停；事件在后台线程触发，回调须自行切线程/加锁）。</summary>
    public event Action Exited;

    /// <summary>会话是否因 exit/quit 退出（true）还是输入结束/被停止（false）。</summary>
    public bool ExitRequested { get; private set; }

    /// <summary>后台运行的任务（未启动时为 null）。</summary>
    public Task<bool> Runner => _runner;

    /// <summary>是否已启动。</summary>
    public bool IsRunning => _started && _runner is { IsCompleted: false };

    /// <summary>在后台启动控制台循环并立即返回（不阻塞宿主）。多次调用无副作用。</summary>
    public void Start()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ConsoleHost));
        if (_started) return;
        _started = true;
        _runner = Task.Run(async () =>
        {
            var exitRequested = false;
            try
            {
                exitRequested = await _session.RunAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 控制台异常不应拖垮宿主；退出码/日志由宿主决定。
            }
            finally
            {
                ExitRequested = exitRequested;
                try { Exited?.Invoke(); } catch { /* 回调异常不扩散 */ }
            }
            return exitRequested;
        });
    }

    /// <summary>请求停止读行循环（不会触发 Exited 的 exit 语义）。</summary>
    public void Stop()
    {
        if (_disposed) return;
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>停止并释放资源（不等待后台任务结束）。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        _cts.Dispose();
    }
}
