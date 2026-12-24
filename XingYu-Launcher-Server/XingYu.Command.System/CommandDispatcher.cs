// CommandDispatcher —— 一行文本 -> 拆分 -> 查表 -> 构造 ConsoleCtx -> 执行（异常兜底为错误输出）
using XingYu.Sdk;

namespace XingYu.Commands;

/// <summary>命令分发器：解析一行文本并执行对应处理器。</summary>
public sealed class CommandDispatcher
{
    private readonly CommandRegistry _registry;
    private readonly Func<string, string[], string, ConsoleCtx> _contextFactory;

    /// <summary>创建分发器。</summary>
    /// <param name="registry">命令登记表。</param>
    /// <param name="contextFactory">按 (命令名, 参数, 原始行) 构造 ConsoleCtx（由宿主决定输出通道）。</param>
    public CommandDispatcher(CommandRegistry registry, Func<string, string[], string, ConsoleCtx> contextFactory)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
    }

    /// <summary>命令是否已注册（控制台用于判断 exit/quit 是否可用）。</summary>
    public bool HasCommand(string name) => _registry.TryGet(name, out _);

    /// <summary>执行一行命令；返回 0 表示成功（含空行），1 表示未知命令/执行失败。</summary>
    public async Task<int> ExecuteAsync(string rawLine)
    {
        rawLine ??= "";
        var tokens = CommandLine.Split(rawLine);
        if (tokens.Length == 0) return 0;

        var name = tokens[0].ToLowerInvariant();
        var args = tokens.Length > 1 ? tokens[1..] : Array.Empty<string>();

        if (!_registry.TryGetDescriptor(name, out var command))
        {
            var unknown = _contextFactory(name, args, rawLine);
            unknown.WriteError($"未知命令: {name}（输入 help 查看可用命令）");
            return 1;
        }

        var context = _contextFactory(command.Name, args, rawLine);
        try
        {
            await command.RunAsync(context);
            return 0;
        }
        catch (Exception ex)
        {
            context.WriteError($"命令 {command.Name} 执行失败: {ex.Message}");
            return 1;
        }
    }
}
