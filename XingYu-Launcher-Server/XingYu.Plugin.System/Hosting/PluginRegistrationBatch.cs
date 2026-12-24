// 用途：单个插件在 Register() 阶段产生的登记批次（影子登记）：路由/页面/导航/钩子/任务/命令，提交前不触碰线上表。
using XingYu.Sdk;

namespace XingYu.PluginSystem;

/// <summary>一条路由登记。</summary>
public sealed class RouteRegistration
{
    public string Method { get; set; } = "GET";
    public string Path { get; set; } = "";
    public Func<ReqCtx, Task> Handler { get; set; } = _ => Task.CompletedTask;
}

/// <summary>一条页面登记（路径 + 模板 id + 可选模型）。</summary>
public sealed class PageRegistration
{
    public string Path { get; set; } = "";
    public string TemplateId { get; set; } = "";
    public PageData? Model { get; set; }
}

/// <summary>一条导航登记。</summary>
public sealed class NavRegistration
{
    public string Group { get; set; } = "";
    public string Href { get; set; } = "";
    public string Label { get; set; } = "";
}

/// <summary>一条命令登记（随属主摘除）。</summary>
public sealed class CommandRegistration
{
    public string Name { get; set; } = "";
    public string Summary { get; set; } = "";
    public Func<ConsoleCtx, Task> Run { get; set; } = _ => Task.CompletedTask;
}

/// <summary>一条面板功能登记（37 条功能目录 /api/v1/admin/features 的来源）。</summary>
public sealed class FeatureRegistration
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Href { get; set; } = "";
}

/// <summary>一条服务登记（Provide<T>；随属主摘除）。</summary>
public sealed class ProvidedService
{
    public Type ServiceType { get; set; } = typeof(object);
    public object Instance { get; set; } = null!;
}

/// <summary>一条计划任务登记（随属主摘除）。</summary>
public sealed class ScheduleRegistration
{
    public string Name { get; set; } = "";
    public ScheduleSpec Spec { get; set; } = null!;
    public Action<PluginScope> Job { get; set; } = _ => { };
}

/// <summary>
/// 一个插件实例一次 Register() 的完整登记批次。重载时先在新 ALC 中构建批次（影子），
/// 成功后才有原子切换；失败则整批丢弃，线上表与旧实例不受影响。
/// </summary>
public sealed class PluginRegistrationBatch
{
    public string Owner { get; }

    public List<RouteRegistration> Routes { get; } = new();
    public List<PageRegistration> Pages { get; } = new();
    public List<NavRegistration> Navs { get; } = new();
    public List<Func<ReqCtx, Task<bool>>> Pres { get; } = new();
    public List<Action<ReqCtx, long>> Observes { get; } = new();
    public List<Action<string>> LogTees { get; } = new();
    public List<ScheduleRegistration> Schedules { get; } = new();
    public List<CommandRegistration> Commands { get; } = new();
    public List<FeatureRegistration> Features { get; } = new();
    public List<ProvidedService> ProvidedServices { get; } = new();

    public PluginRegistrationBatch(string owner)
    {
        Owner = owner;
    }

    public int TotalCount => Routes.Count + Pages.Count + Navs.Count + Pres.Count + Observes.Count + LogTees.Count + Schedules.Count + Commands.Count + Features.Count + ProvidedServices.Count;

    public void Clear()
    {
        Routes.Clear();
        Pages.Clear();
        Navs.Clear();
        Pres.Clear();
        Observes.Clear();
        LogTees.Clear();
        Schedules.Clear();
        Commands.Clear();
        Features.Clear();
        ProvidedServices.Clear();
    }
}