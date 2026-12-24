// OfflineCommandHost —— 离线参数解析（--hash-password / --gen-cert / --help，不启动服务）
// 语义对齐旧版 Program.TryRunCli：返回 NotHandled 表示"无匹配子命令"，由 Server.App 继续正常启动服务。
using System.Text;

namespace XingYu.Commands;

/// <summary>离线命令执行结果。</summary>
public enum OfflineOutcome
{
    /// <summary>首个参数不匹配任何离线命令（调用方应继续启动服务）。</summary>
    NotHandled,

    /// <summary>离线命令已执行（调用方应按 ExitCode 退出进程）。</summary>
    Handled,
}

/// <summary>离线命令解析与执行器：不启动服务即可运行安全工具；内置实现与旧版一致，支持追加自定义命令。</summary>
public sealed class OfflineCommandHost
{
    private sealed class Entry
    {
        public string Flag;
        public string Usage;
        public string Detail;
        public Func<string[], int> Handler;
    }

    private readonly string _baseDir;
    private readonly TextWriter _output;
    private readonly TextWriter _error;
    private readonly List<Entry> _entries = new();

    /// <summary>创建离线命令宿主。</summary>
    /// <param name="baseDir">相对路径基准（通常为 exe 所在目录）。</param>
    /// <param name="output">标准输出。</param>
    /// <param name="error">标准错误。</param>
    public OfflineCommandHost(string baseDir, TextWriter output, TextWriter error)
    {
        _baseDir = baseDir ?? AppContext.BaseDirectory;
        _output = output ?? TextWriter.Null;
        _error = error ?? TextWriter.Null;

        Add("--hash-password", "--hash-password <密码>",
            "生成 PBKDF2-SHA256 哈希串，填进 server.json 的 adminPassword\n      （也可以用 adminPasswordFile 指向一个只含密码的文件）",
            RunHashPassword);
        Add("--gen-cert", "--gen-cert <pfx路径> [密码] [SAN...]",
            "生成自签 TLS 证书（默认 SAN: localhost,127.0.0.1）\n      例: xyl_server.exe --gen-cert cert.pfx pfx-pass localhost 127.0.0.1 192.168.1.10",
            RunGenCert);
        Add("--help", "--help", "显示本帮助", RunHelp);
        Add("-h", "--help", "", RunHelp);
        Add("/?", "--help", "", RunHelp);
    }

    /// <summary>程序名（用于帮助与用法提示），默认 xyl_server.exe。</summary>
    public string ProgramName { get; set; } = "xyl_server.exe";

    /// <summary>追加一个离线命令（Server.App 可接线自有离线参数；--help 会自动列出）。</summary>
    public void Add(string flag, string usage, string detail, Func<string[], int> handler)
    {
        if (string.IsNullOrWhiteSpace(flag)) throw new ArgumentException("flag 不能为空", nameof(flag));
        if (handler is null) throw new ArgumentNullException(nameof(handler));
        _entries.Add(new Entry { Flag = flag.Trim(), Usage = usage ?? flag, Detail = detail ?? "", Handler = handler });
    }

    /// <summary>解析并执行离线命令；NotHandled 时退出码固定为 0 且不输出内容。</summary>
    public OfflineOutcome TryRun(string[] args, out int exitCode)
    {
        exitCode = 0;
        if (args is null || args.Length == 0) return OfflineOutcome.NotHandled;
        var cmd = args[0];
        if (string.IsNullOrEmpty(cmd)) return OfflineOutcome.NotHandled;
        foreach (var e in _entries)
        {
            if (!string.Equals(e.Flag, cmd, StringComparison.Ordinal)) continue;
            try
            {
                exitCode = e.Handler(args);
            }
            catch (Exception ex)
            {
                _error.WriteLine($"离线命令 {cmd} 执行失败: {ex.Message}");
                exitCode = 1;
            }
            return OfflineOutcome.Handled;
        }
        return OfflineOutcome.NotHandled;
    }

    private int RunHashPassword(string[] args)
    {
        if (args.Length < 2)
        {
            _error.WriteLine($"用法: {ProgramName} --hash-password <密码>");
            return 2;
        }
        _output.WriteLine(PasswordHasher.Hash(args[1]));
        _output.WriteLine("# 把上面这行填进 server.json 的 adminPassword 字段（该串以 pbkdf2-sha256$ 开头）");
        return 0;
    }

    private int RunGenCert(string[] args)
    {
        if (args.Length < 2)
        {
            _error.WriteLine($"用法: {ProgramName} --gen-cert <pfx路径> [密码] [SAN...]");
            return 2;
        }
        var pfx = Path.IsPathRooted(args[1]) ? args[1] : Path.Combine(_baseDir, args[1]);
        var pw = args.Length >= 3 ? args[2] : "";
        var sans = args.Length >= 4 ? args[3..] : new[] { "localhost", "127.0.0.1" };
        var ok = CertTool.Generate(pfx, pw, sans, out var message);
        _output.WriteLine(message);
        return ok ? 0 : 1;
    }

    private int RunHelp(string[] args)
    {
        var sb = new StringBuilder(1024);
        sb.AppendLine($"{ProgramName} —— XYL 服务端");
        sb.AppendLine();
        sb.AppendLine("启动（默认）:");
        sb.AppendLine($"  {ProgramName}");
        sb.AppendLine();
        sb.AppendLine("离线安全工具（不启动服务）:");
        foreach (var e in _entries)
        {
            if (string.IsNullOrEmpty(e.Detail)) continue;   // 别名不重复列出
            sb.AppendLine($"  {ProgramName} {e.Usage}");
            sb.AppendLine($"      {e.Detail}");
            sb.AppendLine();
        }
        sb.AppendLine("配置项（server.json）:");
        sb.AppendLine("  bind / port / adminPassword / adminPasswordFile /");
        sb.AppendLine("  https:{enabled,port,certPath,certPassword} /");
        sb.AppendLine("  trustedProxies:[...] / adminTokenMinutes / securityHeaders");
        sb.AppendLine();
        sb.AppendLine("控制台（启动后，XingYu> 提示符）:");
        sb.AppendLine("  help · plugins · reload <id> · enable <id> · disable <id> · exit / quit");
        _output.Write(sb.ToString());
        return 0;
    }
}
