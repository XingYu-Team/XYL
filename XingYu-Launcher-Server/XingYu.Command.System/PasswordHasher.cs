// PasswordHasher —— 管理员密码 PBKDF2-SHA256 哈希与校验（离线 --hash-password 与宿主共用）
// 格式与旧版 PasswordVault 逐位一致：pbkdf2-sha256$<iterations>$<saltB64>$<hashB64>；120000 次、16 字节盐、32 字节密钥。
using System.Security.Cryptography;
using System.Text;

namespace XingYu.Commands;

/// <summary>管理员密码的哈希与校验（PBKDF2-SHA256），兼容旧版存储格式。</summary>
public static class PasswordHasher
{
    /// <summary>哈希串前缀，用来区分"哈希"与历史遗留的明文。</summary>
    public const string Prefix = "pbkdf2-sha256$";

    private const int Iterations = 120_000;
    private const int SaltBytes = 16;
    private const int KeyBytes = 32;

    /// <summary>把明文密码转成可写进 server.json 的哈希串。</summary>
    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, KeyBytes);
        return Prefix + Iterations + "$" +
               Convert.ToBase64String(salt) + "$" + Convert.ToBase64String(key);
    }

    /// <summary>判断存储串是否为本模块生成的哈希串（false 表示历史遗留明文）。</summary>
    public static bool LooksHashed(string? stored) =>
        stored is not null && stored.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>校验密码；stored 可为 PBKDF2 哈希或历史遗留明文，比较均为定时安全。</summary>
    public static bool Verify(string password, string stored)
    {
        if (stored.Length == 0) return false;

        if (LooksHashed(stored))
        {
            var parts = stored.Split('$');
            if (parts.Length != 4) return false;
            if (!int.TryParse(parts[1], out var iter) || iter is < 1000 or > 5_000_000) return false;
            byte[] salt, want;
            try
            {
                salt = Convert.FromBase64String(parts[2]);
                want = Convert.FromBase64String(parts[3]);
            }
            catch (FormatException)
            {
                return false;
            }
            if (salt.Length < 8 || want.Length < 16) return false;
            var got = Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(password), salt, iter, HashAlgorithmName.SHA256, want.Length);
            return CryptographicOperations.FixedTimeEquals(got, want);
        }

        return FixedTimeEquals(password, stored);
    }

    private static bool FixedTimeEquals(string a, string b) =>
        a.Length == b.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}
