namespace Kds.Infrastructure.Tests.Voice;

using System.Buffers.Binary;
using System.Text;
using Kds.Infrastructure.Voice;
using Xunit;

/// <summary>
/// WAV 时长解析（设计 §4.2 实现口径 3 / §1.1 #14）：
/// 必须按 chunk 遍历（<c>fmt </c> 块实测 size=18，禁止写死偏移 44），<c>data</c> chunkSize / <c>nAvgBytesPerSec</c> × 1000；解析失败 → 0。
/// </summary>
public sealed class WavDurationParserTests
{
    [Fact]
    public void MeasuredSapiSample_HasFmtChunkSize18_AndDataAtOffset46_Not44()
    {
        var sample = WavTestSamples.MeasuredSapiWave();

        Assert.Equal(WavTestSamples.MeasuredTotalSize, sample.Length);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(sample, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(sample, 8, 4));
        Assert.Equal("fmt ", Encoding.ASCII.GetString(sample, 12, 4));
        Assert.Equal(18u, BinaryPrimitives.ReadUInt32LittleEndian(sample.AsSpan(16, 4)));
        // fmt 块数据从 20 开始、长 18 → "data" 在 38，data payload 从 46 开始（写死偏移 44 会错位）
        Assert.Equal("data", Encoding.ASCII.GetString(sample, 38, 4));
        Assert.Equal((uint)WavTestSamples.MeasuredDataSize, BinaryPrimitives.ReadUInt32LittleEndian(sample.AsSpan(42, 4)));
        Assert.Equal(46 + WavTestSamples.MeasuredDataSize, sample.Length);
    }

    [Fact]
    public void MeasuredSapiSample_Fmt18_Returns3184ms()
    {
        var sample = WavTestSamples.MeasuredSapiWave();

        Assert.True(WavDuration.HasRiffWaveHeader(sample));
        Assert.Equal(WavTestSamples.MeasuredExpectedDurationMs, WavDuration.TryReadDurationMs(sample));
        Assert.Equal(WavTestSamples.MeasuredExpectedDurationMs, WavDuration.ReadDurationMs(sample));
    }

    [Fact]
    public void FmtChunkSize16_DataAtOffset44_AlsoParsesToSameDuration()
    {
        // 偏移 44 的常规 WAV 同样能解析（不能只认 18，也不能只认 44）
        var sample = WavTestSamples.BuildWave(byteRate: 44100, dataSize: 140400, fmtChunkSize: 16);

        Assert.Equal("data", Encoding.ASCII.GetString(sample, 36, 4));
        Assert.Equal(44, sample.Length - WavTestSamples.MeasuredDataSize);
        Assert.Equal(3184, WavDuration.TryReadDurationMs(sample));
    }

    [Fact]
    public void ExtraChunksBeforeData_AreSkipped_ByWalkingChunkHeaders()
    {
        // fmt 之前有 LIST；fmt 与 data 之间有奇数长度 chunk（需按 RIFF 规范补 1 字节对齐）与 fact
        var sample = WavTestSamples.BuildWave(
            byteRate: 44100,
            dataSize: 88200,
            fmtChunkSize: 18,
            chunksBeforeFmt: [("LIST", Encoding.ASCII.GetBytes("INFO"))],
            chunksBeforeData:
            [
                ("fact", [0x01, 0x02, 0x03, 0x04]),
                ("junk", [0x00, 0x00, 0x00, 0x00, 0x00]),
            ]);

        Assert.Equal(2000, WavDuration.TryReadDurationMs(sample));
    }

    [Fact]
    public void Rounding_UsesMathRound()
    {
        // 1000 / 44100 * 1000 = 22.6757 → 23
        var up = WavTestSamples.BuildWave(byteRate: 44100, dataSize: 1000, fmtChunkSize: 18);
        Assert.Equal(23, WavDuration.TryReadDurationMs(up));

        // 44100 / 44100 * 1000 = 1000（整秒）
        var exact = WavTestSamples.BuildWave(byteRate: 44100, dataSize: 44100, fmtChunkSize: 18);
        Assert.Equal(1000, WavDuration.TryReadDurationMs(exact));

        // 1 / 44100 * 1000 = 0.0227 → 0
        var tiny = WavTestSamples.BuildWave(byteRate: 44100, dataSize: 1, fmtChunkSize: 18);
        Assert.Equal(0, WavDuration.TryReadDurationMs(tiny));
    }

    [Fact]
    public void HasRiffWaveHeader_RequiresRiffAt0_AndWaveAt8()
    {
        Assert.True(WavDuration.HasRiffWaveHeader(WavTestSamples.MeasuredSapiWave()));
        Assert.False(WavDuration.HasRiffWaveHeader([]));
        Assert.False(WavDuration.HasRiffWaveHeader(new byte[11]));
        Assert.False(WavDuration.HasRiffWaveHeader(Encoding.ASCII.GetBytes("RIFF1234AVI ")));
        Assert.False(WavDuration.HasRiffWaveHeader(Encoding.ASCII.GetBytes("RIFX1234WAVE")));
        Assert.False(WavDuration.HasRiffWaveHeader(new byte[140]));
    }

    [Fact]
    public void InvalidSamples_ReturnNull_AndReadDurationMsFallsBackToZero()
    {
        var noFmt = WavTestSamples.BuildWave(includeFmtChunk: false);
        var noData = WavTestSamples.BuildWave(includeDataChunk: false);
        var zeroByteRate = WavTestSamples.BuildWave(byteRate: 0, dataSize: 88200, fmtChunkSize: 18);
        var zeroData = WavTestSamples.BuildWave(byteRate: 44100, dataSize: 0, fmtChunkSize: 18);
        var notWave = Encoding.ASCII.GetBytes("RIFF1234AVI ");
        var truncatedFmt = WavTestSamples.BuildWave(fmtChunkSize: 18)[..30];
        var truncatedHeader = WavTestSamples.MeasuredSapiWave()[..8];

        // data 块只有 7 字节头（缺 size 字段最后一字节）→ 不能当有效 data 块
        var withoutData = WavTestSamples.BuildWave(includeDataChunk: false);
        var truncatedDataHeader = new byte[withoutData.Length + 7];
        withoutData.CopyTo(truncatedDataHeader, 0);
        Encoding.ASCII.GetBytes("data").CopyTo(truncatedDataHeader, withoutData.Length);
        truncatedDataHeader[^3] = 0x01;

        foreach (var broken in new[] { noFmt, noData, zeroByteRate, zeroData, notWave, truncatedFmt, truncatedHeader, truncatedDataHeader, [] })
        {
            Assert.Null(WavDuration.TryReadDurationMs(broken));
            Assert.Equal(0, WavDuration.ReadDurationMs(broken));
        }
    }

    [Fact]
    public void DeclaredDataSizeLargerThanBuffer_IsClampedToAvailableBytes_NoCrash()
    {
        // 声明 size 大于实际字节：按缓冲区实际剩余字节算（不得整数溢出、不得越界）
        var wellFormed = WavTestSamples.BuildWave(byteRate: 44100, dataPayload: new byte[2000], declaredDataSize: 2000);
        Assert.Equal(45, WavDuration.TryReadDurationMs(wellFormed));

        var huge = WavTestSamples.BuildWave(byteRate: 44100, dataPayload: new byte[2000], declaredDataSize: int.MaxValue);
        Assert.Equal(45, WavDuration.TryReadDurationMs(huge));
    }
}
