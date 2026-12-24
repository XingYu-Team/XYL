// 用途：单个已装载插件运行态（ALC + 实例 + 影子登记批次 + 日志/Store/最近日志环），仅供宿主内部使用。
using System.Runtime.CompilerServices;
using XingYu.Sdk;

namespace XingYu.PluginSystem;

/// <summary>插件运行态。</summary>
internal sealed class PluginRuntime
{
    public PluginPackage Package { get; set; } = null!;
    public PluginManifest Manifest { get; set; } = null!;
    public PluginLoadContext Alc { get; set; } = null!;
    public IWebPlugin Instance { get; set; } = null!;
    public PluginRegistrationBatch Batch { get; set; } = null!;
    public PluginContext Context { get; set; } = null!;
    public PluginLog Log { get; set; } = null!;
    public PluginLogRing LogRing { get; set; } = null!;
    public WeakReference AlcWeak { get; set; } = null!;
    public string EntryTypeName { get; set; } = "";
    public DateTimeOffset LoadedAt { get; set; }

    public string Id => Manifest.Id;


    /// <summary>
    /// 卸载 ALC 并触发 GC；返回该 ALC 是否已被回收（用于日志/测试）。
    /// 先清空本对象对 ALC 内类型/委托的强引用（Alc/Instance/Context/Batch/Package/Manifest/Log/LogRing），
    /// 否则调用方还持有本对象时 ALC 永远不会被回收（缓存目录也无法删除）。
    /// </summary>
    public bool Unload()
    {
        InitiateUnload();
        return CollectAndCheck();
    }

    /// <summary>在独立栈帧中放弃全部 ALC 强引用并调用 Unload()；返回后该帧消失，GC 才可能真正回收。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void InitiateUnload()
    {
        var alc = Alc;
        Alc = null;
        Instance = null;
        Context = null;
        Batch = null;
        Package = null;
        Manifest = null;
        Log = null;
        LogRing = null;
        try
        {
            alc?.Unload();
        }
        catch
        {
            // 忽略：继续尝试 GC 判定。
        }
    }

    /// <summary>独立栈帧中强制 GC 并检查 ALC 弱引用（Debug 下栈帧局部变量不会被提前丢弃）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool CollectAndCheck()
    {
        // 可收集 ALC 的卸载不是一次 GC 就完成（实测 resolve 过 SDK 的 ALC 需多轮 GC 才回收）；最多 12 轮，回收即停。
        for (var i = 0; i < 12; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
            GC.WaitForPendingFinalizers();
            try
            {
                if (!AlcWeak.IsAlive) break;
            }
            catch
            {
                break;
            }
        }
        try
        {
            return !AlcWeak.IsAlive;
        }
        catch
        {
            return false;
        }
    }
}