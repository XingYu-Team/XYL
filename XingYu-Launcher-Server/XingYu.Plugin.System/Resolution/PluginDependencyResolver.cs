// 用途：插件依赖解析（拓扑排序；缺失依赖/依赖成环 → 该插件拒载，其余不受影响）。
namespace XingYu.PluginSystem;

/// <summary>依赖解析结果。</summary>
public sealed class PluginResolution
{
    /// <summary>可装载的插件 id，按依赖优先顺序排列。</summary>
    public List<string> LoadOrder { get; } = new();

    /// <summary>通过校验且可装载的包（id → 包）。</summary>
    public Dictionary<string, PluginPackage> Accepted { get; } = new(StringComparer.Ordinal);

    /// <summary>拒载原因（id → 原因；包含重复 id 的后者、依赖缺失、成环）。</summary>
    public Dictionary<string, string> Rejected { get; } = new(StringComparer.Ordinal);

    /// <summary>被拒载的包（与 Rejected 对应，保留完整包信息便于日志）。</summary>
    public List<PluginPackage> RejectedPackages { get; } = new();
}

/// <summary>插件依赖拓扑排序器。</summary>
public static class PluginDependencyResolver
{
    /// <summary>
    /// 解析依赖：校验失败/重复 id 的包直接拒载；依赖缺失或成环的插件连同其依赖者一起拒载。
    /// 结果顺序 = 依赖优先的稳定顺序（同层按 tier、id 排序）。
    /// </summary>
    public static PluginResolution Resolve(IReadOnlyList<PluginPackage> packages)
    {
        var result = new PluginResolution();

        // 1) 只接受校验通过的包；同一 id 出现多份 = 先出现者生效，后加载者拒载。
        foreach (var pkg in packages)
        {
            if (!pkg.IsValid)
            {
                var label = pkg.Manifest?.Id is { Length: > 0 } id0 ? id0 : pkg.PackageName;
                result.Rejected[label] = $"包校验失败：{string.Join("；", pkg.Errors)}";
                result.RejectedPackages.Add(pkg);
                continue;
            }
            var id = pkg.Manifest!.Id;
            if (result.Accepted.ContainsKey(id))
            {
                result.Rejected[id] = $"同一 id 出现多份插件包（{result.Accepted[id].PackageName} 与 {pkg.PackageName}），后者拒载";
                result.RejectedPackages.Add(pkg);
                continue;
            }
            result.Accepted[id] = pkg;
        }

        // 2) 依赖缺失检测（含依赖本身已被拒载/重复）。
        var candidates = new Dictionary<string, PluginPackage>(result.Accepted, StringComparer.Ordinal);
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var (id, pkg) in candidates.ToList())
            {
                var miss = pkg.Manifest!.Depends
                    .Where(d => !result.Accepted.ContainsKey(d))
                    .ToList();
                if (miss.Count > 0)
                {
                    result.Rejected[id] = $"依赖缺失：{string.Join(", ", miss)}";
                    result.RejectedPackages.Add(pkg);
                    candidates.Remove(id);
                    changed = true;
                }
            }
        }

        // 3) Kahn 拓扑排序；剩余节点即成环或其依赖成环。
        var indegree = candidates.Values.ToDictionary(
            p => p.Manifest!.Id,
            p => p.Manifest!.Depends.Count(d => candidates.ContainsKey(d)),
            StringComparer.Ordinal);

        var order = new List<PluginPackage>();
        var queue = new SortedSet<(int Tier, string Id)>(Comparer<(int Tier, string Id)>.Create((a, b) =>
        {
            var c = a.Tier.CompareTo(b.Tier);
            return c != 0 ? c : string.CompareOrdinal(a.Id, b.Id);
        }));
        foreach (var (id, pkg) in candidates)
        {
            if (indegree[id] == 0) queue.Add((pkg.Manifest!.Tier, id));
        }
        while (queue.Count > 0)
        {
            var (_, id) = queue.Min;
            queue.Remove(queue.Min);
            var pkg = candidates[id];
            order.Add(pkg);
            foreach (var dependent in candidates.Values)
            {
                if (!dependent.Manifest!.Depends.Contains(id)) continue;
                var depId = dependent.Manifest!.Id;
                if (--indegree[depId] == 0) queue.Add((dependent.Manifest!.Tier, depId));
            }
        }

        foreach (var (id, pkg) in candidates)
        {
            if (indegree[id] > 0)
            {
                result.Rejected[id] = "依赖成环（或依赖了成环的插件）";
                result.RejectedPackages.Add(pkg);
            }
        }

        // 4) 输出：只保留既未被拒、又完成了拓扑排序的插件。
        foreach (var pkg in order)
        {
            var id = pkg.Manifest!.Id;
            if (result.Rejected.ContainsKey(id)) continue;
            result.LoadOrder.Add(id);
        }
        return result;
    }
}