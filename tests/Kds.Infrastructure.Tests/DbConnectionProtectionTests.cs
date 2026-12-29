namespace Kds.Infrastructure.Tests;

using System.Text;
using Kds.Infrastructure.Setup;
using Xunit;

/// <summary>
/// 路由自检-卡8 / 设计 §10.3 / §13 G 组 B90：DPAPI LocalMachine 加密（DbConnectionProtection）往返与失败路径。
/// </summary>
/// <remarks>
/// 只在 Windows 实跑（DPAPI 是 Win32 crypt32）：CI / 本机 Win11 满足；非 Windows 环境整类跳过。
/// </remarks>
public sealed class DbConnectionProtectionTests
{
    /// <summary>B90：Protect → TryUnprotect 明文一致；密文不是明文本身。</summary>
    [Fact]
    public void Protect_ThenTryUnprotect_RoundTripsPlaintext()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        const string plaintext = "p@ss";

        var protectedBase64 = DbConnectionProtection.Protect(plaintext);

        Assert.False(string.IsNullOrWhiteSpace(protectedBase64));
        Assert.NotEqual(plaintext, protectedBase64);
        // 输出是 Base64（可解码且解码后有字节）
        Assert.True(Convert.FromBase64String(protectedBase64).Length > 0);

        var ok = DbConnectionProtection.TryUnprotect(protectedBase64, out var roundTripped, out var error);

        Assert.True(ok);
        Assert.Equal(plaintext, roundTripped);
        Assert.Null(error);
    }

    /// <summary>B90：空串 → 空串；null / 空串解出来 true + 空（空密码允许，见 §10.2）。</summary>
    [Fact]
    public void Protect_EmptyOrNull_AndTryUnprotect_Empty_ReturnsEmptyTrue()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Equal(string.Empty, DbConnectionProtection.Protect(null));
        Assert.Equal(string.Empty, DbConnectionProtection.Protect(string.Empty));

        Assert.True(DbConnectionProtection.TryUnprotect(null, out var fromNull, out var nullError));
        Assert.Equal(string.Empty, fromNull);
        Assert.Null(nullError);

        Assert.True(DbConnectionProtection.TryUnprotect(string.Empty, out var fromEmpty, out var emptyError));
        Assert.Equal(string.Empty, fromEmpty);
        Assert.Null(emptyError);

        Assert.True(DbConnectionProtection.TryUnprotect("   ", out var fromBlank, out _));
        Assert.Equal(string.Empty, fromBlank);
    }

    /// <summary>B90：两次 Protect 密文不同（DPAPI 随机盐）但都能解回同一明文。</summary>
    [Fact]
    public void Protect_Twice_ProducesDifferentCiphertext_BothDecrypt()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var first = DbConnectionProtection.Protect("S3cret!");
        var second = DbConnectionProtection.Protect("S3cret!");

        Assert.NotEqual(first, second);
        Assert.True(DbConnectionProtection.TryUnprotect(first, out var p1, out _));
        Assert.True(DbConnectionProtection.TryUnprotect(second, out var p2, out _));
        Assert.Equal("S3cret!", p1);
        Assert.Equal("S3cret!", p2);
    }

    /// <summary>B90：篡改密文 1 字节 → 解密失败，error 带 Win32 错误码（含 “Win32”），不抛异常。</summary>
    [Fact]
    public void TryUnprotect_TamperedCiphertext_ReturnsFalse_WithWin32Code()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var protectedBase64 = DbConnectionProtection.Protect("tamper-me");
        var bytes = Convert.FromBase64String(protectedBase64);
        bytes[^1] ^= 0xFF;
        var tampered = Convert.ToBase64String(bytes);

        var ok = DbConnectionProtection.TryUnprotect(tampered, out var plaintext, out var error);

        Assert.False(ok);
        Assert.Equal(string.Empty, plaintext);
        Assert.NotNull(error);
        Assert.Contains("Win32", error, StringComparison.Ordinal);
    }

    /// <summary>B90：非法 Base64 → 解密失败（指明 Base64），不抛异常。</summary>
    [Fact]
    public void TryUnprotect_InvalidBase64_ReturnsFalse_WithError()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var ok = DbConnectionProtection.TryUnprotect("not-base64!!", out var plaintext, out var error);

        Assert.False(ok);
        Assert.Equal(string.Empty, plaintext);
        Assert.NotNull(error);
        Assert.Contains("Base64", error, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>B90：随机字节（合法 Base64 但不是 DPAPI blob）→ 解密失败，error 含 Win32 码。</summary>
    [Fact]
    public void TryUnprotect_RandomBytes_ReturnsFalse_WithError()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var random = Convert.ToBase64String(Encoding.UTF8.GetBytes("this-is-not-a-dpapi-blob-0123456789"));

        var ok = DbConnectionProtection.TryUnprotect(random, out _, out var error);

        Assert.False(ok);
        Assert.NotNull(error);
        Assert.Contains("Win32", error, StringComparison.Ordinal);
    }

    /// <summary>§10.3：固定 16 字节 entropy + 描述常量（LocalMachine 作用域），常量不许改。</summary>
    [Fact]
    public void Constants_AreFixed_MachineScopedDescriptionAnd16ByteEntropy()
    {
        Assert.Equal("Kds.DbConnection", DbConnectionProtection.Description);
        Assert.Equal(16, DbConnectionProtection.EntropyLength);
        Assert.Equal(16, DbConnectionProtection.EntropyForTests.Length);
        Assert.Equal(0x4 | 0x1, DbConnectionProtection.FlagsForTests);
    }
}
