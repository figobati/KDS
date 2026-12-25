using Kds.Printing.Rendering;
using Xunit;

namespace Kds.Printing.Tests;

/// <summary>
/// <c>GS v 0</c> 分带编码测试（设计 §3.2 / §7.3）：指令头 <c>1D 76 30 00 xL xH yL yH</c> 编码、
/// 每带 ≤256 行、数据逐行搬运、末尾 <c>ESC d 4</c>（不带切刀）。
/// </summary>
public sealed class GsV0EncoderTests
{
    private static OneBppBitmap Bitmap(int width, int height, params (int X, int Y)[] blackPixels)
    {
        var rowBytes = (width + 7) / 8;
        var data = new byte[rowBytes * height];
        foreach (var (x, y) in blackPixels)
            data[(y * rowBytes) + (x >> 3)] |= (byte)(0x80 >> (x & 7));
        return new OneBppBitmap(width, height, data);
    }

    [Fact]
    public void Encode_SingleBand_HeaderEncodesWidthBytesLittleEndian()
    {
        // 58mm：384 dots → 48 字节/行 → xL=0x30 xH=0x00；4 行 → yL=0x04 yH=0x00
        var bitmap = Bitmap(384, 4);

        var bytes = GsV0Encoder.Encode(bitmap);

        Assert.Equal([0x1D, 0x76, 0x30, 0x00, 0x30, 0x00, 0x04, 0x00], bytes.Take(8).ToArray());
        Assert.Equal(8 + (48 * 4) + 3, bytes.Length);
    }

    [Theory]
    [InlineData(384, 48)]   // Mm58
    [InlineData(480, 60)]   // Mm76
    [InlineData(576, 72)]   // Mm80
    public void Encode_PaperWidths_RowBytesMatchDesign(int widthDots, int expectedRowBytes)
    {
        var bitmap = Bitmap(widthDots, 2);

        var bytes = GsV0Encoder.Encode(bitmap);

        Assert.Equal(0x00, bytes[3]);                   // m = 0
        Assert.Equal((byte)expectedRowBytes, bytes[4]); // xL
        Assert.Equal(0x00, bytes[5]);                   // xH
        Assert.Equal(expectedRowBytes, bitmap.RowBytes);
    }

    [Fact]
    public void Encode_RowBytesAbove255_UsesHighByte()
    {
        // 2400 dots → 300 字节/行 → xL=0x2C, xH=0x01
        var bitmap = Bitmap(2400, 1);

        var bytes = GsV0Encoder.Encode(bitmap);

        Assert.Equal(0x2C, bytes[4]);
        Assert.Equal(0x01, bytes[5]);
    }

    [Fact]
    public void Encode_256Rows_SingleBand_YHighByteOne()
    {
        var bitmap = Bitmap(384, 256);

        var bytes = GsV0Encoder.Encode(bitmap);

        // 256 行：yL=0x00, yH=0x01；单带
        Assert.Equal(0x00, bytes[6]);
        Assert.Equal(0x01, bytes[7]);
        Assert.Equal(8 + (48 * 256) + 3, bytes.Length);
    }

    [Fact]
    public void Encode_257Rows_SplitsIntoTwoBands_256Plus1()
    {
        var bitmap = Bitmap(384, 257);

        var bytes = GsV0Encoder.Encode(bitmap);

        // 带 1：头 8 字节 + 256×48；带 2：头 8 字节 + 1×48；末尾 3 字节 ESC d 4
        Assert.Equal(8 + (48 * 256) + 8 + 48 + 3, bytes.Length);
        Assert.Equal(0x00, bytes[6]);
        Assert.Equal(0x01, bytes[7]);

        var band2 = 8 + (48 * 256);
        Assert.Equal([0x1D, 0x76, 0x30, 0x00, 0x30, 0x00, 0x01, 0x00], bytes.Skip(band2).Take(8).ToArray());
    }

    [Fact]
    public void Encode_300Rows_SecondBandCarriesRemainder44()
    {
        var bitmap = Bitmap(384, 300);

        var bands = GsV0Encoder.EncodeBands(bitmap);

        Assert.Equal((8 + (48 * 256)) + (8 + (48 * 44)), bands.Length);
        var band2 = 8 + (48 * 256);
        Assert.Equal(0x2C, bands[band2 + 6]); // 44 (0x2C) 行
        Assert.Equal(0x00, bands[band2 + 7]);
    }

    [Fact]
    public void Encode_ZeroRows_OnlyFeed4()
    {
        var bitmap = Bitmap(384, 0);

        var bytes = GsV0Encoder.Encode(bitmap);

        Assert.Equal(new byte[] { 0x1B, 0x64, 0x04 }, bytes);
        Assert.Empty(GsV0Encoder.EncodeBands(bitmap));
    }

    [Fact]
    public void Encode_AlwaysEndsWithEscD4_AndHasNoCutCommand()
    {
        var bitmap = Bitmap(384, 300);

        var bytes = GsV0Encoder.Encode(bitmap);

        Assert.Equal(new byte[] { 0x1B, 0x64, 0x04 }, bytes[^3..]);
        Assert.DoesNotContain((byte)0x1C, bytes); // 无 FS (切刀) 指令
    }

    [Fact]
    public void Encode_CopiesBandDataVerbatim_ByteForByte()
    {
        var bitmap = Bitmap(384, 300, (0, 0), (383, 0), (7, 255), (0, 256), (383, 299));

        var bands = GsV0Encoder.EncodeBands(bitmap);

        var band1Data = bands.Skip(8).Take(48 * 256).ToArray();
        Assert.Equal(bitmap.Data.Take(48 * 256).ToArray(), band1Data);
        var band2Start = 8 + (48 * 256) + 8;
        Assert.Equal(bitmap.Data.Skip(48 * 256).ToArray(), bands.Skip(band2Start).ToArray());
    }

    [Fact]
    public void Encode_EncodeEqualsBandsPlusFeed4()
    {
        var bitmap = Bitmap(480, 40);

        var full = GsV0Encoder.Encode(bitmap);
        var bands = GsV0Encoder.EncodeBands(bitmap);

        Assert.Equal(bands.Concat(new byte[] { 0x1B, 0x64, 0x04 }).ToArray(), full);
    }

    [Fact]
    public void OneBppBitmap_RejectsWrongDataLength()
    {
        var ex = Assert.Throws<ArgumentException>(() => new OneBppBitmap(16, 2, new byte[3]));
        Assert.Contains("RowBytes", ex.Message, StringComparison.Ordinal);
    }
}
