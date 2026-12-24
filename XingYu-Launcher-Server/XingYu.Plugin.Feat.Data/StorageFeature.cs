// StorageFeature.cs —— 功能 storage：存储与磁盘余量看板（迁移自旧 FeatureStorage.cs，纯只读）。
// 只做 Directory.Exists / EnumerateFileSystemInfos / FileInfo.Length / DriveInfo 元信息读取；
// 单目录统计有文件数/子目录数闸门，不跟进符号链接/联接点，逐项 try/catch 降级。
// 说明：容量/根目录盘点经 AppContext.BaseDirectory 只读扫描（IStore 无根目录/容量接口，已记 gaps）；其余功能的数据读写一律经 IStore。
using XingYu.Sdk;

namespace XingYu.Plugins.Feat.Data;

internal sealed class StorageFeature
{
    private const string PagePath = "/admin/storage";
    private const string ApiPath = "/api/v1/admin/storage";
    private const long Giga = 1024L * 1024 * 1024;
    private const long FreeErrBytes = 1 * Giga;
    private const long FreeWarnBytes = 5 * Giga;
    private const int MaxScanFiles = 5000;
    private const int MaxScanDirs = 2000;

    /// <summary>需要统计的目录（相对运行目录，保留末尾斜杠便于阅读）。</summary>
    private static readonly string[] DirList = { "backups/", "trash/", "cache/", "skins/", "skinpool/" };

    /// <summary>需要统计的单文件（相对运行目录）。</summary>
    private static readonly string[] FileList =
    {
        "users.json", "skins.json", "audit.jsonl", "audit.jsonl.1", "notices.json", "bans.json",
        "messages.json", "access.json", "tasks.json", "schedule.json", "report.json",
        "maintenance.json", "skinupload.json",
    };

    private readonly DataServices _s;

    public StorageFeature(DataServices s) => _s = s;

    public void Register(IPluginContext ctx)
    {
        ctx.Feature("storage", "存储余量", PagePath);
        ctx.Nav("数据与备份", PagePath, "存储余量");
        ctx.Page(PagePath, "storage");
        ctx.Route("GET", ApiPath, ApiStorage);
    }

    private async Task ApiStorage(ReqCtx req)
    {
        if (!await DataCommon.RequireAdminAsync(_s, req)) return;

        var baseDir = "";
        try { baseDir = AppContext.BaseDirectory; }
        catch (Exception ex) { _s.Log.Warn($"存储看板读取运行目录失败: {ex.Message}"); }

        var disk = ReadDisk(baseDir);
        var baseScan = ScanDir("", "");

        var dirs = new List<object>(DirList.Length);
        foreach (var rel in DirList)
        {
            var one = ScanDir(rel, rel);
            dirs.Add(new
            {
                path = one.RelPath,
                bytes = one.Bytes,
                files = one.Files,
                exists = one.Exists,
                truncated = one.Truncated,
                unreadable = one.Unreadable,
            });
        }

        var files = new List<object>(FileList.Length);
        foreach (var name in FileList)
        {
            var (bytes, exists) = ScanFile(name);
            files.Add(new { name, bytes, exists });
        }

        var usedBytes = disk.TotalBytes > disk.FreeBytes ? disk.TotalBytes - disk.FreeBytes : 0;

        await req.WriteOkAsync(new
        {
            disk = new
            {
                name = disk.Name,
                totalBytes = disk.TotalBytes,
                freeBytes = disk.FreeBytes,
                usedBytes,
                freePercent = disk.FreePercent,
                level = LevelOf(disk),
                readable = disk.Readable,
            },
            dirs,
            files,
            baseDir,
            totalBytes = baseScan.Bytes,
            pending = new
            {
                totalFiles = baseScan.Files,
                truncated = baseScan.Truncated,
                unreadable = baseScan.Unreadable,
            },
            warning = WarningOf(disk),
        });
    }

    // ------------------------------ 磁盘 ------------------------------

    private sealed record DiskInfo(string Name, long TotalBytes, long FreeBytes, double FreePercent, bool Readable);

    private DiskInfo ReadDisk(string baseDir)
    {
        var name = "";
        try
        {
            var root = "";
            if (!string.IsNullOrEmpty(baseDir))
            {
                try { root = Path.GetPathRoot(baseDir) ?? ""; }
                catch (Exception ex) { _s.Log.Warn($"存储看板解析盘符失败: {ex.Message}"); }
            }

            if (string.IsNullOrEmpty(root))
            {
                _s.Log.Warn("存储看板取不到运行目录所在卷，磁盘信息降级为不可读");
                return new DiskInfo("", 0, 0, 0, false);
            }

            name = root.TrimEnd('\\', '/');
            if (name.Length == 0) name = root;

            var di = new DriveInfo(root);
            if (!di.IsReady)
            {
                _s.Log.Warn($"存储看板: 卷 {name} 未就绪（可能是离线的可移动盘）");
                return new DiskInfo(name, 0, 0, 0, false);
            }

            var total = di.TotalSize;
            var free = di.AvailableFreeSpace;
            if (total <= 0 || free < 0)
            {
                _s.Log.Warn($"存储看板: 卷 {name} 容量数据异常（total={total}, free={free}）");
                return new DiskInfo(name, 0, 0, 0, false);
            }
            if (free > total) free = total;

            var percent = Math.Round(free * 100.0 / total, 2);
            return new DiskInfo(name, total, free, percent, true);
        }
        catch (DriveNotFoundException ex)
        {
            _s.Log.Warn($"存储看板: 盘不存在或已离线 [{name}]: {ex.Message}");
            return new DiskInfo(name, 0, 0, 0, false);
        }
        catch (IOException ex)
        {
            _s.Log.Warn($"存储看板: 读取磁盘信息 IO 失败 [{name}]: {ex.Message}");
            return new DiskInfo(name, 0, 0, 0, false);
        }
        catch (UnauthorizedAccessException ex)
        {
            _s.Log.Warn($"存储看板: 无权读取磁盘信息 [{name}]: {ex.Message}");
            return new DiskInfo(name, 0, 0, 0, false);
        }
        catch (Exception ex)
        {
            _s.Log.Error($"存储看板: 读取磁盘信息未预期失败 [{name}]: {ex.Message}");
            return new DiskInfo(name, 0, 0, 0, false);
        }
    }

    /// <summary>free &lt; 1GB → err；&lt; 5GB → warn；其余 ok。读不到磁盘按 err 处理。</summary>
    private static string LevelOf(DiskInfo disk)
    {
        if (!disk.Readable) return "err";
        if (disk.FreeBytes < FreeErrBytes) return "err";
        if (disk.FreeBytes < FreeWarnBytes) return "warn";
        return "ok";
    }

    private static string WarningOf(DiskInfo disk)
    {
        if (!disk.Readable)
        {
            return "读不到运行目录所在磁盘的容量信息（可能是可移动盘已拔出、卷未就绪或权限不足）。"
                 + "在确认磁盘状态之前，请先假定写入可能失败：建号 / 改密 / 删号都依赖落盘。";
        }
        var level = LevelOf(disk);
        if (level == "ok") return "";

        var head = level == "err" ? "磁盘快满了：" : "磁盘余量偏低：";
        return head
             + $"运行目录所在卷 {disk.Name} 只剩 {DataCommon.Bytes(disk.FreeBytes)} 可用（占总容量 {disk.FreePercent}%）。"
             + "磁盘写满后 Accounts.Save() 会返回 false，建号 / 改密 / 删号会全部失败，"
             + "而日志里只会留一行 ERROR，面板其他地方看不到原因。"
             + "建议尽快腾空间：清理旧备份（backups/，最多保留 30 份）、"
             + "清空删号快照（trash/，最多 50 份）、清理版本缓存（cache/），"
             + "并检查 audit.jsonl 是否该轮转。";
    }

    // ------------------------------ 目录 / 文件统计 ------------------------------

    private sealed record DirUsage(string RelPath, long Bytes, int Files, bool Exists, bool Truncated, int Unreadable);

    private DirUsage ScanDir(string rel, string label)
    {
        var files = 0;
        var unreadable = 0;
        long bytes = 0;
        var truncated = false;

        string full;
        try
        {
            full = rel.Length == 0 ? AppContext.BaseDirectory : Path.Combine(AppContext.BaseDirectory, rel);
        }
        catch (Exception ex)
        {
            _s.Log.Warn($"存储看板: 拼路径失败 [{label}]: {ex.Message}");
            return new DirUsage(label, 0, 0, false, false, 0);
        }

        var exists = false;
        try { exists = Directory.Exists(full); }
        catch (Exception ex)
        {
            _s.Log.Warn($"存储看板: 目录探测失败 [{label}]: {ex.Message}");
            return new DirUsage(label, 0, 0, false, false, 0);
        }
        if (!exists) return new DirUsage(label, 0, 0, false, false, 0);

        var pending = new Queue<string>();
        pending.Enqueue(full);
        var dirsSeen = 0;

        while (pending.Count > 0)
        {
            if (files > MaxScanFiles || dirsSeen > MaxScanDirs)
            {
                truncated = true;
                break;
            }

            var cur = pending.Dequeue();
            dirsSeen++;

            IEnumerable<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(cur).EnumerateFileSystemInfos(); }
            catch (Exception ex)
            {
                unreadable++;
                _s.Log.Warn($"存储看板: 无法枚举目录 [{cur}]: {ex.Message}");
                continue;
            }

            try
            {
                foreach (var entry in entries)
                {
                    if (files > MaxScanFiles)
                    {
                        truncated = true;
                        break;
                    }

                    FileAttributes attr;
                    try { attr = entry.Attributes; }
                    catch (Exception)
                    {
                        unreadable++;
                        continue;
                    }

                    if ((attr & FileAttributes.ReparsePoint) != 0) continue;

                    if ((attr & FileAttributes.Directory) != 0)
                    {
                        pending.Enqueue(entry.FullName);
                        continue;
                    }

                    files++;
                    var fi = entry as FileInfo;
                    if (fi is null) continue;
                    try { bytes += fi.Length; }
                    catch (Exception ex)
                    {
                        unreadable++;
                        _s.Log.Warn($"存储看板: 读文件大小失败 [{fi.FullName}]: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                unreadable++;
                _s.Log.Warn($"存储看板: 枚举目录中断 [{cur}]: {ex.Message}");
            }
        }

        return new DirUsage(label, bytes, files, true, truncated, unreadable);
    }

    private (long Bytes, bool Exists) ScanFile(string name)
    {
        try
        {
            var fi = new FileInfo(Path.Combine(AppContext.BaseDirectory, name));
            if (!fi.Exists) return (0, false);
            return (fi.Length, true);
        }
        catch (Exception ex)
        {
            _s.Log.Warn($"存储看板: 读文件信息失败 [{name}]: {ex.Message}");
            return (0, false);
        }
    }
}
