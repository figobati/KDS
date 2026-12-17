namespace Kds.Core.Auth;

using System.Security.Cryptography;
using System.Text;

/// <summary>
/// 会话令牌：32 字节随机 → Base64Url（无填充，43 字符）；服务端只存 SHA-256 小写 hex（64 字符）。
/// <para>纯函数、无 IO（权限门禁方案 §3.9）。</para>
/// </summary>
public static class SessionTokens
{
    /// <summary>令牌随机字节数。</summary>
    public const int TokenBytes = 32;

    /// <summary>生成新的会话令牌（Base64Url，无填充）。</summary>
    public static string CreateToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(TokenBytes);
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    /// <summary>令牌 → SHA-256 小写十六进制（落 <c>UserSession.TokenHash</c>）。</summary>
    public static string HashToken(string token)
    {
        ArgumentNullException.ThrowIfNull(token);

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
