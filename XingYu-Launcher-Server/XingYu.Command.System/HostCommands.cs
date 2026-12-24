// HostCommands —— 宿主内建控制台命令：help、plugins、reload/enable/disable、exit/quit
// 由 Server.App 装配时注册到 CommandRegistry（属主固定 host）；插件命令由 Plugin.System 以插件 id 为属主注册。
using XingYu.Sdk;

namespace XingYu.Commands;

/// <summary>宿主内建命令注册器。</summary>
public static class HostCommands
{
    /// <summary>宿主内建命令的属主标识。</summary>
    public const string Owner = "host";

    /// <summary>
    /// 注册宿主内建命令。
    /// </summary>
    /// <param name="registry">命令登记表。</param>
    /// <param name="catalog">插件目录（plugins 命令用；可为 null）。</param>
    /// <param name="control">插件操作入口（reload/enable/disable 用；可为 null）。</param>
    /// <param name="requestExit">exit/quit 触发（通常通知宿主优雅关停；可为 null）。</param>
    public static void Register(
        CommandRegistry registry,
        IPluginCatalog catalog,
        IPluginControl control,
        Action requestExit)
    {
        if (control is null)
        {
            RegisterWithDelegates(registry, catalog, null, requestExit);
            return;
        }
        RegisterWithDelegates(registry, catalog, (operation, id, _) => operation switch
        {
            "reload" => control.ReloadAsync(id),
            "enable" => control.EnableAsync(id),
            "disable" => control.DisableAsync(id),
            _ => Task.FromResult(PluginControlResult.Failure($"未知操作: {operation}")),
        }, requestExit);
    }

    /// <summary>
    /// 用委托注册宿主内建命令（不要求实现 IPluginControl；Server.App 可把 Plugin.System 的任意重载/启用入口适配成委托）。
    /// operate 参数为 (操作名 reload|enable|disable, 插件 id, 取消令牌)。
    /// </summary>
    public static void RegisterWithDelegates(
        CommandRegistry registry,
        IPluginCatalog catalog,
        Func<string, string, CancellationToken, Task<PluginControlResult>> operate,
        Action requestExit)
    {
        if (registry is null) throw new ArgumentNullException(nameof(registry));

        registry.Register(Owner, "help", "显示可用命令（help <命令> 查看单条）", ctx => RunHelpAsync(registry, ctx));
        registry.Register(Owner, "plugins", "列出插件（id / 名称 / 版本 / 层级 / 状态）", ctx => RunPluginsAsync(catalog, ctx));
        registry.Register(Owner, "reload", "热重载插件：reload <id>", ctx => RunOperationAsync(operate, ctx, "reload"));
        registry.Register(Owner, "enable", "启用插件：enable <id>", ctx => RunOperationAsync(operate, ctx, "enable"));
        registry.Register(Owner, "disable", "停用插件：disable <id>", ctx => RunOperationAsync(operate, ctx, "disable"));
        registry.Register(Owner, "exit", "退出控制台并请求宿主关停", ctx => RunExitAsync(ctx, requestExit));
        registry.Register(Owner, "quit", "退出控制台并请求宿主关停", ctx => RunExitAsync(ctx, requestExit));
    }

    private static Task RunHelpAsync(CommandRegistry registry, ConsoleCtx ctx)
    {
        var all = registry.List();
        if (ctx.Args.Length > 0)
        {
            var name = ctx.Args[0];
            if (!registry.TryGet(name, out var one))
            {
                ctx.WriteError($"未找到命令: {name}");
                return Task.CompletedTask;
            }
            ctx.WriteLine($"{one.Name} —— {one.Summary}（属主: {one.Owner}）");
            return Task.CompletedTask;
        }

        ctx.WriteLine("可用命令:");
        foreach (var c in all)
        {
            var owner = c.Owner == Owner ? "" : $"  [{c.Owner}]";
            ctx.WriteLine($"  {c.Name.PadRight(12)} {c.Summary}{owner}");
        }
        ctx.WriteLine("提示: help <命令> 查看单条；exit / quit 退出控制台。");
        return Task.CompletedTask;
    }

    private static Task RunPluginsAsync(IPluginCatalog catalog, ConsoleCtx ctx)
    {
        if (catalog is null)
        {
            ctx.WriteError("插件目录未接线（IPluginCatalog 不可用）。");
            return Task.CompletedTask;
        }
        var list = catalog.GetAll();
        if (list.Count == 0)
        {
            ctx.WriteLine("(没有已装载的插件)");
            return Task.CompletedTask;
        }
        ctx.WriteLine($"插件清单（共 {list.Count} 个）:");
        foreach (var p in list)
        {
            var state = p.Enabled ? "启用" : "停用";
            ctx.WriteLine($"  {p.Id.PadRight(20)} {p.Name}  v{p.Version}  tier={p.Tier}  {state}");
        }
        return Task.CompletedTask;
    }

    private static async Task RunOperationAsync(Func<string, string, CancellationToken, Task<PluginControlResult>> operate, ConsoleCtx ctx, string operation)
    {
        if (operate is null)
        {
            ctx.WriteError($"插件操作入口未接线，无法执行 {operation}。");
            return;
        }
        if (ctx.Args.Length == 0 || string.IsNullOrWhiteSpace(ctx.Args[0]))
        {
            ctx.WriteError($"用法: {operation} <插件id>");
            return;
        }
        var id = ctx.Args[0].Trim();
        PluginControlResult result;
        try
        {
            result = await operate(operation, id, CancellationToken.None);
            result ??= PluginControlResult.Failure($"{operation} {id} 未返回结果");
        }
        catch (Exception ex)
        {
            result = PluginControlResult.Failure($"{operation} {id} 失败: {ex.Message}");
        }
        if (result.Ok)
        {
            ctx.WriteLine(string.IsNullOrEmpty(result.Message) ? $"{operation} {id} 完成" : result.Message);
        }
        else
        {
            ctx.WriteError(string.IsNullOrEmpty(result.Message) ? $"{operation} {id} 失败" : result.Message);
        }
    }

    private static Task RunExitAsync(ConsoleCtx ctx, Action requestExit)
    {
        ctx.WriteLine("正在退出…");
        requestExit?.Invoke();
        return Task.CompletedTask;
    }
}
