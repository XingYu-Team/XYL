// SingleInstanceLock.cs —— 单实例进程锁（按部署目录区分，04 §2 单实例假设 / 07 §6）。
// 用命名 Mutex：同一目录的第二个 xyl_server 立即失败退出，避免两个进程同时写 users.json。
using System.Security.Cryptography;
using System.Text;

namespace XingYu.Server.App;

/// <summary>
/// 单实例锁。锁名由运行目录哈希得出（不同部署目录可并行；同一目录只能一个实例）。
/// 持有到进程退出：Dispose 时释放；进程被强杀时 Mutex 由系统回收（AbandonedMutex 视为获得）。
/// </summary>
internal sealed class SingleInstanceLock : IDisposable
{
    private Mutex _mutex;

    public bool Acquired { get; private set; }

    private SingleInstanceLock() { }

    /// <summary>尝试获取单实例锁。失败时 Acquired=false，调用方应记录 ERROR 并以非 0 退出。</summary>
    public static SingleInstanceLock TryAcquire(string baseDir)
    {
        var instance = new SingleInstanceLock();
        var name = BuildName(baseDir);
        try
        {
            var mutex = new Mutex(initiallyOwned: false, name);
            bool got;
            try
            {
                got = mutex.WaitOne(TimeSpan.Zero);
            }
            catch (AbandonedMutexException)
            {
                // 上一个持有者被强杀：系统把所有权交给本进程，视为获得。
                got = true;
            }
            if (got)
            {
                instance._mutex = mutex;
                instance.Acquired = true;
            }
            else
            {
                mutex.Dispose();
            }
        }
        catch (Exception ex)
        {
            // 命名 Mutex 在受限环境不可用时：WARN 并降级为「不加锁」继续启动，不因锁机制阻断服务。
            AppLog.Warn($"单实例锁不可用（{ex.Message}），本次不启用实例互斥");
            instance.Acquired = true;
        }
        return instance;
    }

    private static string BuildName(string baseDir)
    {
        var norm = Path.GetFullPath(baseDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(norm));
        var shortId = Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
        return $"Global\\XingYu-XYL-Server-{shortId}";
    }

    public void Dispose()
    {
        if (_mutex is null) return;
        try
        {
            if (Acquired) _mutex.ReleaseMutex();
        }
        catch
        {
            // 非持有线程或已释放：忽略
        }
        finally
        {
            _mutex.Dispose();
            _mutex = null;
            Acquired = false;
        }
    }
}
