namespace Kds.App.Tests.Printing;

using Kds.App.Printing;
using Xunit;

/// <summary>分块纯函数（设计 §4.5.2 步骤 3 / §8.2 T12）。</summary>
public sealed class WinSpoolChunkingTests
{
    // T12：Payload=2500B, ChunkBytes=512 → 5 块（512/512/512/512/452），拼接 == 原字节
    [Fact]
    public void T12_Split_ProducesExpectedChunkSizesAndPreservesBytes()
    {
        var payload = new byte[2500];
        new Random(42).NextBytes(payload);

        var chunks = WinSpoolChunking.Split(payload, 512);

        Assert.Equal(5, chunks.Count);
        Assert.Equal(new[] { 512, 512, 512, 512, 452 }, chunks.Select(c => c.Length).ToArray());
        Assert.Equal(payload, chunks.SelectMany(c => c).ToArray());

        // 边界：整除 / 空载荷 / 非法块大小
        Assert.Equal(new[] { 1024, 1024 }, WinSpoolChunking.Split(new byte[2048], 1024).Select(c => c.Length).ToArray());
        Assert.Empty(WinSpoolChunking.Split([], 512));
        Assert.Throws<ArgumentOutOfRangeException>(() => WinSpoolChunking.Split(payload, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => WinSpoolChunking.Split(payload, -1));
    }
}
