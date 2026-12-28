// Program.cs —— xyl_server 主进程入口：离线参数 → 单实例锁 → 配置/首启口令 → 装配（插件宿主/Web/命令/下载/任务）→ 启动 → 优雅关停。
// 宿主零业务：业务路由全部由插件注册；内建路由仅 /、/api/v1/health、/api/v1/admin/features、/admin/plugins、/api/v1/admin/plugins。
using System.Runtime.InteropServices;
using XingYu.Commands;
using XingYu.Core.Sdk;
using XingYu.Downloads;
using XingYu.PluginSystem;
using XingYu.Sdk;
using XingYu.Tasks;
using XingYu.Web.Server;
using XingYu.Web.Server.Core;
using TaskScheduler = XingYu.Tasks.TaskScheduler;

namespace XingYu.Server.App;

internal static class Program
{
    private const string HostOwner = "host";

    public static async Task<int> Main(string[] args)
    {
        var baseDir = AppContext.BaseDirectory;

        // 0) 运行时形态守卫（离线参数也先经过）：FDD/自包含混用、self-contained 经 dotnet host、非 x64 进程
        //    一律 stderr 中文错误 + 退出码 2；只读检测，不写文件/不建目录/不启动服务。
        var runtimeForm = RuntimeFormGuard.Check(baseDir, System.Console.Error);
        if (!runtimeForm.Allowed)
            return runtimeForm.ExitCode;

        // 1) 离线参数优先（--help / --hash-password / --gen-cert，不启动服务；委托 Command.System）
        var offline = new OfflineCommandHost(baseDir, System.Console.Out, System.Console.Error);
        if (offline.TryRun(args, out var offlineExit) == OfflineOutcome.Handled)
            return offlineExit;

        var paths = AppPaths.FromBaseDir(baseDir);

        // 2) 单实例进程锁（同一部署目录只能有一个实例写数据文件）
        using var instanceLock = SingleInstanceLock.TryAcquire(paths.BaseDir);
        if (!instanceLock.Acquired)
        {
            AppLog.Error("检测到同一部署目录已有 xyl_server 实例在运行；本次启动终止");
            return 1;
        }

        LogBus logBus = null;
        PluginHost pluginHost = null;
        WebServer webServer = null;
        TaskScheduler scheduler = null;
        XingYu.Console.ConsoleHost consoleHost = null;
        try
        {
            // A10 日志留存：先读 server.json 的 logRetentionDays（缺省 30；0=永久；非法值由 AppConfig.Load 统一 WARN），
            // 再建 LogBus；LogBus 构造时与跨天 rollover 时清理旧 server-*.log。
            var logRetentionDays = XingYu.Core.Sdk.AppConfig.ReadLogRetentionDays(paths.BaseDir, out _);
            logBus = new LogBus(paths.BaseDir, console: true, file: true, retentionDays: logRetentionDays);
            AppLog.Bind(logBus);

            AppLog.Info($"运行目录: {paths.BaseDir}");
            if (runtimeForm.Info is not null)
                AppLog.Info(runtimeForm.Info.ToLogLine());
            AppLog.Info($"xyl_server {BuildInfo.Version} 启动中…");

            // 3) 配置（Core.SDK 解析 server.json；缺失/非法回落默认）+ 运行态注入
            var startedAt = DateTimeOffset.Now;
            var config = XingYu.Core.Sdk.AppConfig.Load(paths.BaseDir, logBus);
            config.Version = BuildInfo.Version;
            config.StartedAt = startedAt;

            // 4) 首启随机管理员口令（写 admin.password、日志一次性打印；旧出厂口令（SHA-256 命中）→ WARN）
            var provision = AdminPasswordProvisioner.Ensure(config, paths);
            if (config.AdminEnabled)
                AppLog.Info($"管理台已启用: /admin（管理员令牌有效期 {config.AdminTokenMinutes} 分钟，凭据来源={config.AdminPasswordSource}）");
            else
                AppLog.Warn("未配置管理员凭据，管理台已禁用（/admin 页面与 /api/v1/admin/* 均不可用）");
            if (provision == AdminProvisionResult.Generated)
                AppLog.Info("请记下上方一次性口令；此后不再显示，可随时改写 admin.password 后重启");

            // 5) 装配：路由表/命令表/任务调度/下载内核/限流器 → 插件宿主 → 内建路由 → Web 管线/服务 → 控制台
            var routes = new RouteTable(logBus);
            var commands = new CommandRegistry();
            scheduler = new TaskScheduler(new TaskSchedulerOptions(), (level, message) => OnTaskLog(logBus, level, message));
            var metaService = new MojangMetaService(
                new MojangMetaOptions { Origin = config.Origin },
                paths.CacheDir,
                (level, message) => OnMetaLog(logBus, level, message));
            var rateLimiter = new FileRateLimiter(
                Path.Combine(paths.BaseDir, "ratelimit.json"),
                log: message => logBus.Warn(message, "web"));
            // N1：文案本地化器（zh-CN/en）作为宿主服务注册；Web 管线/内建路由/插件共用同一实例。
            var localizer = new Localizer();

            pluginHost = new PluginHost(new PluginHostOptions
            {
                PluginsDirectory = paths.PluginsDir,
                StateFilePath = paths.PluginsState,
                LogBus = logBus,
                Routes = routes,
                Commands = commands,
                Tasks = scheduler,
                Config = config,
                CreateStore = pluginId => new FileStore(paths.BaseDir, pluginId, StorePolicy.Default, logBus),
                HostServiceResolver = (requester, type) =>
                {
                    if (type == typeof(IMetaDownloader)) return metaService;
                    if (type == typeof(IRateLimiter)) return rateLimiter;
                    if (type == typeof(ILoginRateLimiter)) return rateLimiter;
                    if (type == typeof(ILocalizer)) return localizer;
                    return null;
                },
            });

            scheduler.Start();

            var report = pluginHost.Start();
            foreach (var w in report.Warnings) AppLog.Warn("插件宿主: " + w);
            foreach (var e in report.Errors) AppLog.Error("插件宿主: " + e);
            foreach (var e in report.FatalErrors) AppLog.Error("插件宿主(致命): " + e);
            if (report.Fatal)
            {
                AppLog.Error("插件宿主启动失败（T1/T2 必需包缺失/损坏或 A 级路径校验失败），终止启动");
                return 1;
            }
            AppLog.Info($"插件装载完成: {report.Loaded.Count} 个已装载" +
                        (report.Skipped.Count > 0 ? $"，{report.Skipped.Count} 个跳过" : ""));

            // 6) 宿主内建路由（插件装载后登记：与插件路由冲突时宿主优先，继承旧版核心路由优先语义）
            var gateway = new PluginHostGateway(pluginHost);
            var builtIn = new BuiltInRoutes(new HostAdminGuard(pluginHost), gateway, startedAt.ToUnixTimeSeconds(), localizer);
            builtIn.Map(new RouteTableRouteSink(routes));

            // 7) Web 层：管线（CORS/安全头/ALI 由 Web.Server 统一追加）+ 双监听
            // Pre 链恢复旧语义：T3（maintenance/bans/access 等）先于 T2/T1；platform 的路径参数 Pre 排最后。
            var dispatcher = new RouteTableDispatcher(routes, id => pluginHost.GetPlugin(id)?.Tier ?? 0);
            var pipeline = new WebPipeline(dispatcher, rateLimiter, message => OnWebLog(logBus, message), localizer);
            var webOptions = new WebServerOptions
            {
                Bind = config.Bind,
                Port = config.Port,
                HttpsEnabled = config.HttpsEnabled,
                HttpsPort = config.HttpsPort,
                CertPath = config.CertPath ?? "",
                CertPassword = config.CertPassword ?? "",
                AllowLegacyTls = config.AllowLegacyTls,
                TrustedProxies = config.TrustedProxies,
                SecurityHeaders = config.SecurityHeaders,
            };
            webServer = new WebServer(webOptions, pipeline, message => OnWebLog(logBus, message));
            try
            {
                await webServer.StartAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppLog.Error($"Web 服务启动失败: {ex.Message}");
                return 1;
            }
            config.HttpsProbeOk = webServer.HttpsActive && webServer.TlsProbe is { Ran: true, Ok: true };
            if (webServer.HttpsActive && !config.HttpsProbeOk)
                AppLog.Error("HTTPS 自检未通过：本机 SslStream 不能以 TLS 1.2 握手；请改用反代终结 TLS 或仅用 HTTP（详见上方自检日志）");

            AppLog.Info($"xyl_server 就绪，监听 {config.Bind}:{webServer.HttpPort}" +
                        (webServer.HttpsActive ? $" 与 https:{webServer.HttpsPort}" : "") +
                        $"，重写基址 {config.Origin}");
            AppLog.Info("Yggdrasil 端点前缀: /api/yggdrasil/");

            // 8) 关停信号：Ctrl+C / SIGTERM / SIGINT / 控制台 exit|quit
            using var shutdown = new CancellationTokenSource();
            System.Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                try { shutdown.Cancel(); } catch { /* 已取消 */ }
            };
            using var sigTerm = TryRegisterSignal(PosixSignal.SIGTERM, shutdown);
            using var sigInt = TryRegisterSignal(PosixSignal.SIGINT, shutdown);

            // 9) 宿主内建命令 + XingYu> 控制台（后台运行，不阻塞宿主；非交互输入不启动）
            HostCommands.RegisterWithDelegates(commands, pluginHost, async (operation, id, ct) =>
            {
                XingYu.Server.App.PluginOperationResult r;
                switch (operation)
                {
                    case "reload": r = await gateway.ReloadAsync(id, ct).ConfigureAwait(false); break;
                    case "enable": r = await gateway.EnableAsync(id, ct).ConfigureAwait(false); break;
                    case "disable": r = await gateway.DisableAsync(id, false, ct).ConfigureAwait(false); break;
                    default: return PluginControlResult.Failure($"未知操作: {operation}");
                }
                return new PluginControlResult(r.Ok, r.Message);
            }, () =>
            {
                try { shutdown.Cancel(); } catch { /* 已取消 */ }
            });

            if (!System.Console.IsInputRedirected)
            {
                var commandDispatcher = new CommandDispatcher(commands, (name, a, raw) => new ConsoleCtx(
                    name, a, raw,
                    line => System.Console.Out.WriteLine(line),
                    line => System.Console.Error.WriteLine(line)));
                consoleHost = new XingYu.Console.ConsoleHost(commandDispatcher);
                consoleHost.Start();
            }
            else
            {
                AppLog.Info("标准输入被重定向，未启动 XingYu> 交互控制台（服务仍正常运行）");
            }

            // 10) 等待关停信号（空无限等待，不忙轮询）
            try
            {
                await Task.Delay(Timeout.Infinite, shutdown.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 正常关停
            }
            AppLog.Info("收到关停信号，开始优雅关闭…");
            return 0;
        }
        catch (Exception ex)
        {
            AppLog.Error($"启动失败: {ex}");
            return 1;
        }
        finally
        {
            // 关停顺序：控制台 → Web（等在途请求）→ 插件（摘路由/卸载 ALC）→ 调度器（等在跑任务）
            try { consoleHost?.Stop(); } catch { }
            try { consoleHost?.Dispose(); } catch { }
            if (webServer is not null)
            {
                try { await webServer.StopAsync().ConfigureAwait(false); } catch { }
            }
            if (pluginHost is not null)
            {
                try { pluginHost.Shutdown(); } catch { }
            }
            if (scheduler is not null)
            {
                try { await scheduler.StopAsync().ConfigureAwait(false); } catch { }
            }
            AppLog.Info("已退出");
        }
    }

    /// <summary>注册 POSIX 终止信号（Windows 上若不可用则忽略；Ctrl+C 已单独处理）。</summary>
    private static IDisposable TryRegisterSignal(PosixSignal signal, CancellationTokenSource cts)
    {
        try
        {
            return PosixSignalRegistration.Create(signal, ctx =>
            {
                ctx.Cancel = true;
                try { cts.Cancel(); } catch { /* 已取消 */ }
            });
        }
        catch
        {
            return null;
        }
    }

    private static void OnTaskLog(LogBus bus, TaskLogLevel level, string message)
    {
        switch (level)
        {
            case TaskLogLevel.Warn: bus.Warn(message, "task"); break;
            case TaskLogLevel.Error: bus.Error(message, "task"); break;
            default: bus.Info(message, "task"); break;
        }
    }

    private static void OnMetaLog(LogBus bus, MetaLogLevel level, string message)
    {
        switch (level)
        {
            case MetaLogLevel.Warn: bus.Warn(message, "meta"); break;
            case MetaLogLevel.Error: bus.Error(message, "meta"); break;
            default: bus.Info(message, "meta"); break;
        }
    }

    private static void OnWebLog(LogBus bus, string message)
    {
        if (string.IsNullOrEmpty(message)) return;
        // Web 层日志自带 "[INFO]/[WARN]/[ERROR] " 前缀；剥掉后再交给日志总线，避免 "[web] [INFO]" 双前缀。
        var text = message;
        if (text.StartsWith("[ERROR]", StringComparison.Ordinal)) { bus.Error(text.Substring(7).TrimStart(), "web"); return; }
        if (text.StartsWith("[WARN]", StringComparison.Ordinal)) { bus.Warn(text.Substring(6).TrimStart(), "web"); return; }
        if (text.StartsWith("[INFO]", StringComparison.Ordinal)) { bus.Info(text.Substring(6).TrimStart(), "web"); return; }
        bus.Info(text, "web");
    }
}
