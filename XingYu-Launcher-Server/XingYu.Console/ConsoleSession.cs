// ConsoleSession —— XingYu> 交互式读行循环：输出提示符、读行、调用命令分发、exit/quit 退出
// 只负责交互，不阻塞宿主；可由 ConsoleHost 放到后台线程运行。
using XingYu.Commands;

namespace XingYu.Console;

/// <summary>交互式控制台会话：读行 → 分发 → 退出判定。</summary>
public sealed class ConsoleSession
{
    private readonly CommandDispatcher _dispatcher;
    private readonly TextReader _input;
    private readonly TextWriter _output;
    private readonly TextWriter _error;
    private readonly string _prompt;

    /// <summary>创建会话。</summary>
    public ConsoleSession(CommandDispatcher dispatcher, TextReader input, TextWriter output, TextWriter error, string prompt = "XingYu> ")
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _input = input ?? TextReader.Null;
        _output = output ?? TextWriter.Null;
        _error = error ?? TextWriter.Null;
        _prompt = prompt ?? "XingYu> ";
    }

    /// <summary>运行读行循环；输入结束（EOF）或 exit/quit 时返回 true（exit/quit）或 false（EOF/取消）。</summary>
    public async Task<bool> RunAsync(CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            _output.Write(_prompt);
            _output.Flush();

            string line;
            try
            {
                line = await _input.ReadLineAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (IOException)
            {
                break;
            }

            if (line is null) break;   // EOF：输入流结束

            var tokens = CommandLine.Split(line);
            if (tokens.Length == 0) continue;

            var name = tokens[0].ToLowerInvariant();
            try
            {
                await _dispatcher.ExecuteAsync(line);
            }
            catch (Exception ex)
            {
                // 分发器已兜底；这里只防意外，保证控制台循环不因单条命令崩溃。
                _error.WriteLine($"命令执行异常: {ex.Message}");
            }
            _output.Flush();
            _error.Flush();

            if ((name == "exit" || name == "quit") && _dispatcher.HasCommand(name))
                return true;
        }
        return false;
    }
}
