namespace Kds.Core.Auth;

using System.Security.Cryptography;
using System.Text;

/// <summary>
/// 口令哈希：PBKDF2-HMAC-SHA256 + 每账号独立盐；<c>PasswordHash</c> 自描述前缀便于日后升算法。
/// <para>纯函数、无 IO（权限门禁方案 §3.9）。口令按 UTF-8 字节参与，不做 Unicode 归一化。</para>
/// </summary>
public static class PasswordHasher
{
    /// <summary>哈希算法自描述前缀。</summary>
    public const string Scheme = "pbkdf2-sha256";

    /// <summary>默认迭代次数（PRD 下限 100,000）。</summary>
    public const int DefaultIterations = 210_000;

    /// <summary>盐长度（字节）。</summary>
    public const int SaltSize = 16;

    /// <summary>派生哈希长度（字节）。</summary>
    public const int HashSize = 32;

    /// <summary>生成哈希三元组（直接落 <c>UserAccount.PasswordHash / PasswordSalt / PasswordIterations</c>）。</summary>
    public static (string Hash, string Salt, int Iterations) Hash(string password)
    {
        ArgumentNullException.ThrowIfNull(password);

        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var derived = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            DefaultIterations,
            HashAlgorithmName.SHA256,
            HashSize);

        var hash = Scheme + "$" + Convert.ToBase64String(derived);
        return (hash, Convert.ToBase64String(salt), DefaultIterations);
    }

    /// <summary>按存储的盐与迭代数验证（结构不合法或未知前缀 → false，不抛异常）。</summary>
    public static bool Verify(string password, string? storedHash, string? storedSalt, int? storedIterations)
    {
        if (password is null || string.IsNullOrEmpty(storedHash) || string.IsNullOrEmpty(storedSalt))
        {
            return false;
        }

        var iterations = storedIterations ?? DefaultIterations;
        if (iterations <= 0)
        {
            return false;
        }

        var separator = storedHash.IndexOf('$');
        if (separator <= 0 || storedHash.IndexOf('$', separator + 1) >= 0)
        {
            return false;
        }

        var scheme = storedHash[..separator];
        if (!string.Equals(scheme, Scheme, StringComparison.Ordinal))
        {
            return false;
        }

        byte[] expected;
        byte[] salt;
        try
        {
            expected = Convert.FromBase64String(storedHash[(separator + 1)..]);
            salt = Convert.FromBase64String(storedSalt);
        }
        catch (FormatException)
        {
            return false;
        }

        if (expected.Length != HashSize || salt.Length == 0)
        {
            return false;
        }

        var derived = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            HashSize);

        return CryptographicOperations.FixedTimeEquals(derived, expected);
    }
}
