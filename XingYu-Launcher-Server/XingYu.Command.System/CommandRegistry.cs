// CommandRegistry —— 命令登记表：CopyOnWrite 快照、按属主整体注销（插件热重载/停用语义）
// 实现 SDK 的 ICommandRegistry（Register / UnregisterOwner / Unregister / TryGet / List）；命令名全进程唯一。
using System.Text.RegularExpressions;
using XingYu.Sdk;

namespace XingYu.Commands;

/// <summary>命令登记表（COW：注册/注销生成新快照，分发读取无锁）。</summary>
public sealed class CommandRegistry : ICommandRegistry
{
    private static readonly Regex ValidName = new("^[a-z][a-z0-9_-]*$", RegexOptions.Compiled);

    private readonly object _gate = new();
    private volatile CommandDescriptor[] _entries = Array.Empty<CommandDescriptor>();

    /// <summary>注册命令；同名同属主 = 替换处理器；同名异属主 = 抛出异常（不静默覆盖）。</summary>
    public void Register(string owner, string name, string summary, Func<ConsoleCtx, Task> run)
    {
        owner = NormalizeOwner(owner);
        name = NormalizeName(name);
        if (run is null) throw new ArgumentNullException(nameof(run));

        lock (_gate)
        {
            var current = _entries;
            var index = Array.FindIndex(current, e => e.Name == name);
            if (index >= 0 && current[index].Owner != owner)
                throw new InvalidOperationException($"命令 '{name}' 已被属主 '{current[index].Owner}' 注册，不能被 '{owner}' 覆盖");

            var next = new CommandDescriptor[current.Length + (index >= 0 ? 0 : 1)];
            Array.Copy(current, next, current.Length);
            var entry = new CommandDescriptor(name, summary, owner, run);
            if (index >= 0) next[index] = entry;
            else next[^1] = entry;
            _entries = next;
        }
    }

    /// <summary>注销指定属主的单条命令；不存在返回 false。</summary>
    public bool Unregister(string owner, string name)
    {
        owner = NormalizeOwner(owner);
        var key = SafeNormalizeName(name);
        if (key.Length == 0) return false;

        lock (_gate)
        {
            var current = _entries;
            var index = Array.FindIndex(current, e => e.Name == key && e.Owner == owner);
            if (index < 0) return false;
            var next = new CommandDescriptor[current.Length - 1];
            Array.Copy(current, 0, next, 0, index);
            Array.Copy(current, index + 1, next, index, current.Length - index - 1);
            _entries = next;
            return true;
        }
    }

    /// <summary>接口显式实现：注销属主全部命令（忽略摘除条数）。</summary>
    void ICommandRegistry.UnregisterOwner(string owner) => _ = UnregisterOwner(owner);

    /// <summary>整体注销某属主的全部命令（插件停用/热重载/注销时调用），返回摘除条数。</summary>
    public int UnregisterOwner(string owner)
    {
        owner = NormalizeOwner(owner);
        lock (_gate)
        {
            var current = _entries;
            var kept = Array.FindAll(current, e => e.Owner != owner);
            if (kept.Length == current.Length) return 0;
            _entries = kept;
            return current.Length - kept.Length;
        }
    }

    /// <summary>按命令名查找（大小写不敏感）；返回 SDK 只读视图（含 Run 委托）。</summary>
    public bool TryGet(string name, out CommandInfo command)
    {
        if (TryGetDescriptor(name, out var d))
        {
            command = ToInfo(d);
            return true;
        }
        command = null;
        return false;
    }

    /// <summary>当前命令快照（按名字排序，供 help / 探测使用）。</summary>
    public IReadOnlyList<CommandInfo> List()
    {
        var snapshot = _entries;
        var sorted = new CommandDescriptor[snapshot.Length];
        Array.Copy(snapshot, sorted, snapshot.Length);
        Array.Sort(sorted, static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        var result = new CommandInfo[sorted.Length];
        for (var i = 0; i < sorted.Length; i++) result[i] = ToInfo(sorted[i]);
        return result;
    }

    /// <summary>内部查找（分发器直接拿描述对象，避免重复包装）。</summary>
    internal bool TryGetDescriptor(string name, out CommandDescriptor descriptor)
    {
        var key = SafeNormalizeName(name);
        if (key.Length > 0)
        {
            foreach (var e in _entries)
            {
                if (e.Name == key)
                {
                    descriptor = e;
                    return true;
                }
            }
        }
        descriptor = null;
        return false;
    }

    private static CommandInfo ToInfo(CommandDescriptor d) => new()
    {
        Owner = d.Owner,
        Name = d.Name,
        Summary = d.Summary,
        Run = ctx => d.RunAsync(ctx),
    };

    private static string NormalizeOwner(string owner)
    {
        if (string.IsNullOrWhiteSpace(owner)) throw new ArgumentException("命令属主不能为空", nameof(owner));
        return owner.Trim();
    }

    private static string NormalizeName(string name)
    {
        var key = SafeNormalizeName(name);
        if (key.Length == 0 || !ValidName.IsMatch(key))
            throw new ArgumentException($"非法命令名 '{name}'：须小写字母开头，仅含小写字母、数字、下划线和连字符", nameof(name));
        return key;
    }

    private static string SafeNormalizeName(string name) => (name ?? "").Trim().ToLowerInvariant();
}
