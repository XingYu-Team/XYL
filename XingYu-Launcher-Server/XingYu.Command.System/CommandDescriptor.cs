// CommandDescriptor —— 一条已注册命令的只读描述（名字/摘要/属主/处理器）
using XingYu.Sdk;

namespace XingYu.Commands;

/// <summary>一条已注册命令的只读描述；处理器不对外暴露可变状态。</summary>
public sealed class CommandDescriptor
{
    /// <summary>命令名（小写、无空白）。</summary>
    public string Name { get; }

    /// <summary>一行说明，供 help 展示。</summary>
    public string Summary { get; }

    /// <summary>属主：host=宿主内建；插件 id=插件经 IPluginContext.Command 注册。</summary>
    public string Owner { get; }

    private readonly Func<ConsoleCtx, Task> _run;

    /// <summary>创建命令描述（一般由 CommandRegistry 内部调用）。</summary>
    public CommandDescriptor(string name, string summary, string owner, Func<ConsoleCtx, Task> run)
    {
        Name = name;
        Summary = summary ?? "";
        Owner = owner ?? "";
        _run = run ?? throw new ArgumentNullException(nameof(run));
    }

    /// <summary>执行命令；异常由调用方（分发器）负责捕获并转成错误输出。</summary>
    public Task RunAsync(ConsoleCtx ctx) => _run(ctx);
}
