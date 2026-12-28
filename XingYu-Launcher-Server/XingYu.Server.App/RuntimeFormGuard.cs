// RuntimeFormGuard.cs —— 启动前的运行时形态守卫（FDD/自包含混用、self-contained 经 dotnet host、非 x64 进程）。
// 只读入口目录与 runtimeconfig（不写文件、不建目录、不启动服务）；拒绝时向 stderr 输出中文可读错误并返回退出码 2。
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace XingYu.Server.App;

/// <summary>运行时形态（来自入口程序集同目录的 *.runtimeconfig.json）。</summary>
internal enum RuntimeForm
{
    /// <summary>framework-dependent：runtimeconfig 含 framework。</summary>
    FrameworkDependent,

    /// <summary>self-contained：runtimeconfig 含 includedFrameworks。</summary>
    SelfContained,
}

/// <summary>启动宿主：apphost 或 .NET Host（dotnet / dotnet.exe）。</summary>
internal enum LaunchHostKind
{
    /// <summary>直接运行部署目录下的 apphost（xyl_server.exe）。</summary>
    AppHost,

    /// <summary>经 .NET Host（dotnet / dotnet.exe）启动。</summary>
    DotNetHost,
}

/// <summary>守卫通过后带到启动日志里的运行时形态/架构/宿主信息（不含凭据或用户数据）。</summary>
internal sealed class RuntimeFormInfo
{
    public RuntimeForm Form { get; init; }
    public LaunchHostKind Host { get; init; }
    public string ProcessArchitecture { get; init; } = "";
    public string OsArchitecture { get; init; } = "";
    public string RuntimeConfigPath { get; init; } = "";

    /// <summary>一行启动日志：进程架构 / runtime 形态 / 启动宿主。</summary>
    public string ToLogLine()
    {
        var form = Form == RuntimeForm.SelfContained ? "self-contained" : "framework-dependent";
        var host = Host == LaunchHostKind.DotNetHost ? "dotnet host" : "apphost";
        return $"运行时形态: {form}；进程架构: {ProcessArchitecture}；启动宿主: {host}";
    }
}

/// <summary>守卫结果：Allowed=false 时 ExitCode=2（<see cref="RuntimeFormGuard.RejectExitCode"/>）。</summary>
internal sealed class RuntimeFormGuardResult
{
    public bool Allowed { get; init; }
    public int ExitCode { get; init; }
    public RuntimeFormInfo Info { get; init; }

    internal static RuntimeFormGuardResult Pass(RuntimeFormInfo info) => new() { Allowed = true, ExitCode = 0, Info = info };
    internal static RuntimeFormGuardResult Fail() => new() { Allowed = false, ExitCode = RuntimeFormGuard.RejectExitCode };
}

/// <summary>
/// 运行时形态守卫：在 Program.Main 取到 baseDir 之后、离线参数之前执行（离线参数也先过守卫）。
/// 判定矩阵：
///  1) 进程架构必须为 X64（x86/ARM64 apphost、x86 dotnet host 等一律拒绝；对两种形态都生效）；
///  2) 读取入口程序集同目录的 &lt;入口程序集名&gt;.runtimeconfig.json（正常为 xyl_server.runtimeconfig.json，
///     基于 AppContext.BaseDirectory，不依赖当前工作目录）：必须且只能含 runtimeOptions.framework（FDD）
///     或 runtimeOptions.includedFrameworks（self-contained）之一；缺失/读取失败/JSON 损坏/二者兼有/都无 → fail-closed；
///  3) FDD + 部署根目录存在 app-local 运行时文件（hostfxr.dll、hostpolicy.dll、coreclr.dll、clrjit.dll、
///     System.Private.CoreLib.dll，大小写不敏感）→ 拒绝并列出命中文件（提示用干净 build\out-fdd 重建，不自动删文件）；
///  4) self-contained + 经 dotnet/dotnet.exe 启动 → 拒绝（纵深防御；self-contained 必须直接运行 xyl_server.exe）。
/// 合法 x64 self-contained apphost、干净 x64 FDD（apphost 或 dotnet host）放行。
/// 只读检测；守卫自身异常按 fail-closed（stderr + 2），不泄漏凭据。
/// </summary>
internal static class RuntimeFormGuard
{
    /// <summary>守卫拒绝（触及运行时形态/架构约束或守卫内部错误）时使用的进程退出码。</summary>
    public const int RejectExitCode = 2;

    /// <summary>app-local 运行时文件名单（部署根目录出现即视为混入自包含运行时；大小写不敏感）。</summary>
    private static readonly string[] AppLocalRuntimeFiles =
    {
        "hostfxr.dll",
        "hostpolicy.dll",
        "coreclr.dll",
        "clrjit.dll",
        "System.Private.CoreLib.dll",
    };

    /// <summary>
    /// 执行守卫检查。通过返回 Allowed=true（Info 供启动日志）；拒绝时已向 <paramref name="stderr"/> 写中文错误，
    /// 返回 Allowed=false / ExitCode=2。不会抛出未处理异常，不会写文件或创建目录。
    /// </summary>
    /// <param name="baseDir">部署根目录（通常为 AppContext.BaseDirectory）。</param>
    /// <param name="stderr">错误输出（通常为 Console.Error）。</param>
    public static RuntimeFormGuardResult Check(string baseDir, TextWriter stderr)
    {
        try
        {
            var dir = string.IsNullOrWhiteSpace(baseDir) ? AppContext.BaseDirectory : baseDir;
            var procArch = RuntimeInformation.ProcessArchitecture;
            var osArch = RuntimeInformation.OSArchitecture;

            // 1) 产品仅支持 win-x64 进程：x86 apphost、x86 dotnet host、ARM64 等都拒绝。
            if (procArch != Architecture.X64)
            {
                WriteError(stderr,
                    "[运行时形态守卫] 仅支持 win-x64：当前进程架构为 " + procArch +
                    "，操作系统架构为 " + osArch +
                    "。请使用 win-x64 apphost（xyl_server.exe）或 D:\\Backup\\dotnet-x64\\dotnet.exe 启动。");
                return RuntimeFormGuardResult.Fail();
            }

            // 2) 识别启动宿主（apphost / dotnet host）：仅进程文件名，不看 DOTNET_ROOT/PATH 指向。
            if (!TryDetectHost(out var host, out var hostError))
            {
                WriteError(stderr,
                    "[运行时形态守卫] 无法识别启动宿主（" + hostError + "）；已按 fail-closed 拒绝启动。");
                return RuntimeFormGuardResult.Fail();
            }

            // 3) 运行时形态：只读入口程序集同目录的 runtimeconfig（基于 baseDir，不依赖当前工作目录）。
            var rcPath = ResolveRuntimeConfigPath(dir);
            if (!TryReadRuntimeForm(rcPath, out var form, out var formError))
            {
                WriteError(stderr,
                    "[运行时形态守卫] 无法确认运行时形态：" + formError + "。runtimeconfig: " + rcPath +
                    "。请确认部署完整（应存在合法的 xyl_server.runtimeconfig.json），或使用干净的 build\\out / build\\out-fdd 重新部署。");
                return RuntimeFormGuardResult.Fail();
            }

            var info = new RuntimeFormInfo
            {
                Form = form,
                Host = host,
                ProcessArchitecture = procArch.ToString(),
                OsArchitecture = osArch.ToString(),
                RuntimeConfigPath = rcPath,
            };

            if (form == RuntimeForm.FrameworkDependent)
            {
                // 4A) FDD 目录不得混入 app-local 自包含运行时文件（只检测、不自动删除）。
                var hits = FindAppLocalRuntimeFiles(dir);
                if (hits.Count > 0)
                {
                    WriteError(stderr,
                        "[运行时形态守卫] 检测到 framework-dependent（FDD）目录混入了自包含运行时文件：" +
                        string.Join(", ", hits) +
                        "（部署目录: " + dir + "）。请使用干净的 build\\out-fdd 重新构建/部署；" +
                        "不要用删除文件的破坏性操作自动修复。");
                    return RuntimeFormGuardResult.Fail();
                }
            }
            else if (host == LaunchHostKind.DotNetHost)
            {
                // 4B) self-contained 必须直接运行 xyl_server.exe，不能经 dotnet/dotnet.exe 启动。
                WriteError(stderr,
                    "[运行时形态守卫] 当前为 self-contained 部署，但检测到经 .NET Host（dotnet / dotnet.exe）启动。" +
                    "self-contained 必须直接运行部署目录下的 xyl_server.exe（apphost）；" +
                    ".NET Host 本身通常会在更早阶段拒绝这类 DLL。请改用 xyl_server.exe 启动。");
                return RuntimeFormGuardResult.Fail();
            }

            return RuntimeFormGuardResult.Pass(info);
        }
        catch (Exception ex)
        {
            // 守卫自身异常也必须 fail-closed，不能让未处理异常冒到 Main。
            WriteError(stderr,
                "[运行时形态守卫] 内部错误，已按 fail-closed 拒绝启动：" + ex.GetType().Name + ": " + ex.Message);
            return RuntimeFormGuardResult.Fail();
        }
    }

    // ------------------------------ 内部实现 ------------------------------

    /// <summary>写中文错误到 stderr；写失败不再抛出（保持守卫永不因输出失败而崩溃）。</summary>
    private static void WriteError(TextWriter stderr, string text)
    {
        try
        {
            (stderr ?? System.Console.Error).WriteLine(text);
        }
        catch
        {
            // 输出失败也保持 fail-closed 的返回值；不再抛出。
        }
    }

    /// <summary>
    /// 识别启动宿主：看当前进程可执行文件名（Environment.ProcessPath；失败回退进程主模块/进程名）。
    /// 仅文件名等于 dotnet / dotnet.exe 才判为 .NET Host；其余（如 xyl_server.exe）视为 apphost。
    /// </summary>
    private static bool TryDetectHost(out LaunchHostKind host, out string error)
    {
        host = LaunchHostKind.AppHost;
        error = "";
        string name = "";
        try
        {
            var path = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(path))
            {
                name = Path.GetFileNameWithoutExtension(path) ?? "";
            }
        }
        catch
        {
            name = "";
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            try
            {
                using var proc = Process.GetCurrentProcess();
                try
                {
                    var file = proc.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(file))
                    {
                        name = Path.GetFileNameWithoutExtension(file) ?? "";
                    }
                }
                catch
                {
                    // 取 MainModule 可能因权限失败；继续用 ProcessName 兜底。
                }
                if (string.IsNullOrWhiteSpace(name))
                {
                    name = proc.ProcessName ?? "";
                }
            }
            catch
            {
                name = "";
            }
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            error = "Environment.ProcessPath 与进程名均不可用";
            return false;
        }

        host = string.Equals(name, "dotnet", StringComparison.OrdinalIgnoreCase)
            ? LaunchHostKind.DotNetHost
            : LaunchHostKind.AppHost;
        return true;
    }

    /// <summary>入口程序集同目录的 runtimeconfig 路径（正常为 &lt;baseDir&gt;\xyl_server.runtimeconfig.json）。</summary>
    private static string ResolveRuntimeConfigPath(string baseDir)
    {
        var entryName = "";
        try
        {
            entryName = Assembly.GetEntryAssembly()?.GetName().Name ?? "";
        }
        catch
        {
            entryName = "";
        }
        if (string.IsNullOrWhiteSpace(entryName))
        {
            entryName = "xyl_server";
        }
        return Path.Combine(baseDir, entryName + ".runtimeconfig.json");
    }

    /// <summary>
    /// 读取 runtimeconfig 判定形态：runtimeOptions.framework → FDD；runtimeOptions.includedFrameworks → self-contained。
    /// 二者兼有、都无、runtimeOptions 缺失、文件缺失/读取失败/JSON 损坏均返回 false 并给出原因。
    /// </summary>
    private static bool TryReadRuntimeForm(string path, out RuntimeForm form, out string error)
    {
        form = default;
        error = "";

        string text;
        try
        {
            if (!File.Exists(path))
            {
                error = "runtimeconfig 文件缺失";
                return false;
            }
            text = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            error = "runtimeconfig 读取失败（" + ex.Message + "）";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("runtimeOptions", out var ro) || ro.ValueKind != JsonValueKind.Object)
            {
                error = "runtimeconfig 缺少 runtimeOptions 对象";
                return false;
            }

            var hasFramework = ro.TryGetProperty("framework", out _);
            var hasIncluded = ro.TryGetProperty("includedFrameworks", out _);
            if (hasFramework && hasIncluded)
            {
                error = "runtimeconfig 同时包含 framework 与 includedFrameworks（无法判定部署形态）";
                return false;
            }
            if (!hasFramework && !hasIncluded)
            {
                error = "runtimeconfig 既无 framework 也无 includedFrameworks（无法识别 FDD 或 self-contained）";
                return false;
            }

            form = hasIncluded ? RuntimeForm.SelfContained : RuntimeForm.FrameworkDependent;
            return true;
        }
        catch (JsonException ex)
        {
            error = "runtimeconfig 不是合法 JSON（" + ex.Message + "）";
            return false;
        }
    }

    /// <summary>在部署根目录顶层查找 app-local 运行时文件（大小写不敏感）；只读枚举。</summary>
    private static List<string> FindAppLocalRuntimeFiles(string baseDir)
    {
        var hits = new List<string>();
        if (string.IsNullOrWhiteSpace(baseDir) || !Directory.Exists(baseDir))
        {
            return hits;
        }
        foreach (var file in Directory.EnumerateFiles(baseDir))
        {
            var name = Path.GetFileName(file);
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }
            for (var i = 0; i < AppLocalRuntimeFiles.Length; i++)
            {
                if (string.Equals(name, AppLocalRuntimeFiles[i], StringComparison.OrdinalIgnoreCase))
                {
                    hits.Add(name);
                    break;
                }
            }
        }
        hits.Sort(StringComparer.OrdinalIgnoreCase);
        return hits;
    }
}
