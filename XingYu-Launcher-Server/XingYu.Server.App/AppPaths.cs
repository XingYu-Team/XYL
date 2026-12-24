// AppPaths.cs —— 运行目录与数据/配置文件路径。旧版全部数据落在 exe 同级（04 §2），这里不改变物理布局。
namespace XingYu.Server.App;

/// <summary>宿主侧路径解析：所有相对路径一律相对运行目录（AppContext.BaseDirectory）。</summary>
internal sealed class AppPaths
{
    private AppPaths(string baseDir)
    {
        BaseDir = baseDir;
    }

    /// <summary>运行目录（exe 所在目录）。</summary>
    public string BaseDir { get; }

    public string ServerJson => Path.Combine(BaseDir, "server.json");
    public string AdminPassword => Path.Combine(BaseDir, "admin.password");
    public string PluginsDir => Path.Combine(BaseDir, "plugins");
    public string PluginsState => Path.Combine(BaseDir, "plugins-state.json");
    public string UsersJson => Path.Combine(BaseDir, "users.json");
    public string CacheDir => Path.Combine(BaseDir, "cache");

    /// <summary>按运行目录构造；末尾分隔符统一去掉，便于做单实例锁的稳定键。</summary>
    public static AppPaths FromBaseDir(string baseDir)
    {
        var full = Path.GetFullPath(baseDir);
        if (full.Length > 3) full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return new AppPaths(full);
    }

    /// <summary>把配置里的相对路径解析到运行目录；绝对路径原样返回。</summary>
    public static string Resolve(string baseDir, string spec) =>
        Path.IsPathRooted(spec) ? spec : Path.Combine(baseDir, spec);
}
