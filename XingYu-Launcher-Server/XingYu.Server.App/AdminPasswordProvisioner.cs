// AdminPasswordProvisioner.cs —— 首启随机管理员口令（06 §6 / 04 §3 / A4：出厂不再含旧版公开口令）。
// 规则：server.json 无 adminPassword/adminPasswordFile 时；admin.password 存在则沿用，否则生成随机口令，
// 以明文写入 admin.password（收紧权限），并只在启动日志打印一次（lead 决策 2026-12-24）。
// 配置解析由 Core.SDK 的 AppConfig 完成；本类只做运行态决策并经 ApplyAdminPassword 回写。
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XingYu.Core.Sdk;

namespace XingYu.Server.App;

/// <summary>首启管理员凭据处理结果。</summary>
internal enum AdminProvisionResult
{
    /// <summary>server.json 已配置凭据，未改动。</summary>
    Configured,
    /// <summary>沿用已有 admin.password。</summary>
    ReusedFile,
    /// <summary>首次生成随机口令并写入 admin.password。</summary>
    Generated,
    /// <summary>server.json 显式配置了 adminPasswordFile 但读取失败：管理台不可用（旧语义，不覆盖用户配置）。</summary>
    ConfiguredButUnavailable,
    /// <summary>server.json 中仍是旧版公开的出厂口令（SHA-256 命中）：已 WARN，等待用户改密。</summary>
    LegacyFactoryPassword,
}

internal static class AdminPasswordProvisioner
{
    /// <summary>
    /// 旧版公开仓库暴露过的出厂口令的 SHA-256（小写十六进制）。
    /// 只保存摘要、不保存明文；判定时对配置里的明文值计算 SHA-256 后常量时间比较。
    /// </summary>
    private const string LegacyFactoryPasswordSha256 = "0c1ed914eb396cd93e1d65347c4aa16af463da346e9a801183de579f1b1de5c4";

    /// <summary>
    /// 判断生效口令是否是旧版公开的出厂口令。PBKDF2 哈希串不参与判定
    /// （旧版只对明文字面量告警；旧哈希登录仍走正常校验路径，行为不变）。
    /// </summary>
    private static bool IsLegacyFactoryPassword(string stored)
    {
        if (string.IsNullOrEmpty(stored)) return false;
        if (AppConfig.LooksHashed(stored)) return false;
        var actual = SHA256.HashData(Encoding.UTF8.GetBytes(stored.Trim()));
        var expected = Convert.FromHexString(LegacyFactoryPasswordSha256);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    /// <summary>
    /// 在配置加载后调用，必要时生成/装载 admin.password 并回写 cfg。
    /// 返回结果供启动日志与测试断言；不抛异常（文件写失败时 WARN 并保持管理台关闭，不阻断服务）。
    /// </summary>
    public static AdminProvisionResult Ensure(AppConfig cfg, AppPaths paths)
    {
        // 1) 旧出厂口令：启动 WARN（server.json 明文或 admin.password 内容命中都算；按 SHA-256 摘要判定）
        if (cfg.AdminEnabled && IsLegacyFactoryPassword(cfg.AdminPassword))
        {
            AppLog.Warn("检测到公开仓库已暴露的旧出厂口令，请立即改密（--hash-password 生成哈希后填入 server.json，或改写 admin.password）");
            return AdminProvisionResult.LegacyFactoryPassword;
        }

        // 2) 已配置（adminPassword 或可读的 adminPasswordFile）
        if (cfg.AdminEnabled)
            return cfg.AdminPasswordSource == "file" ? AdminProvisionResult.ReusedFile : AdminProvisionResult.Configured;

        // server.json 显式配置了 adminPasswordFile 但内容读不到：不擅自覆盖用户配置，保持管理台关闭
        if (DeclaresAdminPasswordFile(paths.ServerJson))
        {
            AppLog.Warn("adminPasswordFile 已配置但不可用，管理台保持禁用（不自动生成 admin.password）");
            return AdminProvisionResult.ConfiguredButUnavailable;
        }

        // 3) 无任何配置：优先沿用已有 admin.password（避免 server.json 丢失时重置管理员口令）
        if (File.Exists(paths.AdminPassword))
        {
            try
            {
                var existing = File.ReadAllText(paths.AdminPassword).Trim();
                if (existing.Length > 0)
                {
                    cfg.ApplyAdminPassword(existing, "file", paths.AdminPassword);
                    AppLog.Info("检测到已有 admin.password，沿用其中管理员凭据（来源=file）");
                    return AdminProvisionResult.ReusedFile;
                }
                AppLog.Warn("admin.password 内容为空，将重新生成随机管理员口令");
            }
            catch (Exception ex)
            {
                AppLog.Warn($"读取 admin.password 失败（{ex.Message}），将重新生成随机管理员口令");
            }
        }

        // 4) 首次启动：生成随机口令，明文写入 admin.password（收紧权限），日志一次性打印
        try
        {
            var plain = GeneratePassword(18);
            WriteAtomic(paths.AdminPassword, plain + "\n");
            TryRestrictPermissions(paths.AdminPassword);
            cfg.ApplyAdminPassword(plain, "generated", paths.AdminPassword);
            AppLog.Info("首次启动：已生成随机管理员口令（口令仅本次显示，请立即妥善保存）");
            AppLog.Secret("管理员口令: " + plain);
            AppLog.Info("已写入 admin.password（已收紧权限；此后不再显示口令）；管理台已启用");
            return AdminProvisionResult.Generated;
        }
        catch (Exception ex)
        {
            AppLog.Error($"生成管理员口令失败（{ex.Message}），管理台将保持禁用；请手动创建 admin.password 后重启");
            return AdminProvisionResult.ConfiguredButUnavailable;
        }
    }

    /// <summary>server.json 是否显式声明了非空 adminPasswordFile（不管文件是否可读）。</summary>
    private static bool DeclaresAdminPasswordFile(string serverJsonPath)
    {
        try
        {
            if (!File.Exists(serverJsonPath)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(serverJsonPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (!doc.RootElement.TryGetProperty("adminPasswordFile", out var af)) return false;
            return af.ValueKind == JsonValueKind.String && (af.GetString() ?? "").Trim().Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>生成 18 字节随机数的 base64url 口令（24 字符）。</summary>
    private static string GeneratePassword(int bytes)
    {
        var raw = RandomNumberGenerator.GetBytes(bytes);
        return Convert.ToBase64String(raw).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>临时文件 + 覆盖改名，避免半写（04 §1 一次性、原子）。</summary>
    private static void WriteAtomic(string path, string content)
    {
        var tmp = path + ".tmp";
        var utf8 = new UTF8Encoding(false);
        File.WriteAllText(tmp, content, utf8);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>尽力收紧 admin.password 权限（仅当前用户可读写 + SYSTEM）；失败只 WARN，不影响功能。</summary>
    private static void TryRestrictPermissions(string filePath)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var user = Environment.UserDomainName + "\\" + Environment.UserName;
            var psi = new ProcessStartInfo("icacls")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add(filePath);
            psi.ArgumentList.Add("/inheritance:r");
            psi.ArgumentList.Add("/grant:r");
            psi.ArgumentList.Add(user + ":(R,W)");
            psi.ArgumentList.Add("/grant:r");
            psi.ArgumentList.Add("SYSTEM:(F)");
            using var p = Process.Start(psi);
            if (p is null) return;
            if (!p.WaitForExit(5000))
            {
                try { p.Kill(); } catch { }
                AppLog.Warn("收紧 admin.password 权限超时（icacls），建议手动限制该文件访问权限");
            }
            else if (p.ExitCode != 0)
            {
                AppLog.Warn($"收紧 admin.password 权限失败（icacls 退出码 {p.ExitCode}），建议手动限制该文件访问权限");
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"收紧 admin.password 权限失败（{ex.Message}），建议手动限制该文件访问权限");
        }
    }
}
