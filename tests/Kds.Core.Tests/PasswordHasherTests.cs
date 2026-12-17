using System.Security.Cryptography;
using System.Text;
using Kds.Core.Auth;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// 权限门禁方案 §3.9：<see cref="PasswordHasher"/> 的 PBKDF2-HMAC-SHA256 口令哈希/验证。
/// </summary>
public sealed class PasswordHasherTests
{
    [Fact]
    public void Hash_ProducesContractStorageFormat()
    {
        var (hash, salt, iterations) = PasswordHasher.Hash("Zq9!Vault");

        Assert.StartsWith("pbkdf2-sha256$", hash, StringComparison.Ordinal);
        Assert.Equal(58, hash.Length);
        Assert.Equal(24, salt.Length);
        Assert.Equal(PasswordHasher.DefaultIterations, iterations);
        Assert.Equal(210_000, iterations);
        Assert.Equal(32, Convert.FromBase64String(hash["pbkdf2-sha256$".Length..]).Length);
        Assert.Equal(16, Convert.FromBase64String(salt).Length);
    }

    [Fact]
    public void Hash_ThenVerify_RoundTrips()
    {
        var (hash, salt, iterations) = PasswordHasher.Hash("Zq9!Vault");

        Assert.True(PasswordHasher.Verify("Zq9!Vault", hash, salt, iterations));
    }

    [Fact]
    public void Verify_WrongPassword_ReturnsFalse()
    {
        var (hash, salt, iterations) = PasswordHasher.Hash("Zq9!Vault");

        Assert.False(PasswordHasher.Verify("Zq9!Vaultx", hash, salt, iterations));
        Assert.False(PasswordHasher.Verify(string.Empty, hash, salt, iterations));
    }

    [Fact]
    public void Hash_SaltIsRandomPerCall()
    {
        var first = PasswordHasher.Hash("Zq9!Vault");
        var second = PasswordHasher.Hash("Zq9!Vault");

        Assert.NotEqual(first.Salt, second.Salt);
        Assert.NotEqual(first.Hash, second.Hash);
        Assert.True(PasswordHasher.Verify("Zq9!Vault", first.Hash, first.Salt, first.Iterations));
        Assert.True(PasswordHasher.Verify("Zq9!Vault", second.Hash, second.Salt, second.Iterations));
    }

    [Fact]
    public void Verify_UnknownPrefix_ReturnsFalse()
    {
        var (_, salt, _) = PasswordHasher.Hash("Zq9!Vault");
        var forged = "argon2id$" + Convert.ToBase64String(new byte[32]);

        Assert.False(PasswordHasher.Verify("Zq9!Vault", forged, salt, PasswordHasher.DefaultIterations));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void Verify_NonPositiveIterations_ReturnsFalse(int iterations)
    {
        var (hash, salt, _) = PasswordHasher.Hash("Zq9!Vault");

        Assert.False(PasswordHasher.Verify("Zq9!Vault", hash, salt, iterations));
    }

    [Fact]
    public void Verify_NullIterations_UsesDefaultIterations()
    {
        var (hash, salt, iterations) = PasswordHasher.Hash("Zq9!Vault");

        Assert.Equal(PasswordHasher.DefaultIterations, iterations);
        Assert.True(PasswordHasher.Verify("Zq9!Vault", hash, salt, null));
    }

    [Theory]
    [InlineData(null, "AAAAAAAAAAAAAAAAAAAAAA==")]
    [InlineData("", "AAAAAAAAAAAAAAAAAAAAAA==")]
    [InlineData("pbkdf2-sha256", "AAAAAAAAAAAAAAAAAAAAAA==")]
    [InlineData("pbkdf2-sha256$", "AAAAAAAAAAAAAAAAAAAAAA==")]
    [InlineData("pbkdf2-sha256$not-base64!!", "AAAAAAAAAAAAAAAAAAAAAA==")]
    [InlineData("pbkdf2-sha256$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=", null)]
    [InlineData("pbkdf2-sha256$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=", "")]
    [InlineData("pbkdf2-sha256$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=", "not-base64!!")]
    public void Verify_MalformedStoredValues_ReturnFalseWithoutThrowing(string? storedHash, string? storedSalt)
    {
        Assert.False(PasswordHasher.Verify("Zq9!Vault", storedHash, storedSalt, PasswordHasher.DefaultIterations));
    }

    [Fact]
    public void Verify_PasswordUsesUtf8WithoutUnicodeNormalization()
    {
        var precomposed = "caf\u00e9";
        var decomposed = "cafe\u0301";
        var (hash, salt, iterations) = PasswordHasher.Hash(precomposed);

        Assert.True(PasswordHasher.Verify(precomposed, hash, salt, iterations));
        Assert.False(PasswordHasher.Verify(decomposed, hash, salt, iterations));
    }
}

/// <summary>
/// 权限门禁方案 §3.9：<see cref="SessionTokens"/> 的令牌生成与哈希。
/// </summary>
public sealed class SessionTokensTests
{
    [Fact]
    public void CreateToken_IsBase64UrlWithoutPadding_43Chars()
    {
        var token = SessionTokens.CreateToken();

        Assert.Equal(43, token.Length);
        Assert.DoesNotContain('=', token);
        Assert.DoesNotContain('+', token);
        Assert.DoesNotContain('/', token);
    }

    [Fact]
    public void CreateToken_IsRandomPerCall()
    {
        var first = SessionTokens.CreateToken();
        var second = SessionTokens.CreateToken();

        Assert.NotEqual(first, second);
    }

    [Fact]
    public void HashToken_IsLowerCaseSha256Hex_64Chars()
    {
        var hash = SessionTokens.HashToken("abc");

        Assert.Equal(64, hash.Length);
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", hash);
        Assert.Equal(hash.ToLowerInvariant(), hash);
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("abc"))).ToLowerInvariant(),
            hash);
    }
}
