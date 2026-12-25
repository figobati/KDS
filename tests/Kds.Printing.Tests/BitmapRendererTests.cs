using Kds.Printing;
using Kds.Printing.Fonts;
using Kds.Printing.Layout;
using Kds.Printing.Rendering;
using Kds.Printing.Templates;
using SkiaSharp;
using Xunit;

namespace Kds.Printing.Tests;

/// <summary>
/// 位图渲染器测试（设计 §3.2 / §3.7）：Gray8 抗锯齿灰度 → Floyd–Steinberg → 1bpp（MSB first，bit=1 黑点）、
/// 预览 PNG（SKImage.Encode）、ScaleX 横拉与确定性。
/// </summary>
public sealed class BitmapRendererTests
{
    private static readonly BitmapRenderer Renderer = new(LayoutTestFixtures.Resolver);

    private static SKBitmap GrayBitmap(int width, int height, byte fill = 255)
    {
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Gray8, SKAlphaType.Opaque));
        // Gray8 下 SetPixel 写灰度值（R=G=B=value）；GetPixelSpan() 只读。
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
                bitmap.SetPixel(x, y, new SKColor(fill, fill, fill));
        }

        return bitmap;
    }

    // ── 1bpp 打包（MSB first，bit=1 黑点）───────────────────────────────────

    [Fact]
    public void DitherAndPack_AllWhite_IsAllZeroBits()
    {
        using var gray = GrayBitmap(16, 2, 255);

        var result = BitmapRenderer.DitherAndPack(gray);

        Assert.Equal(16, result.Width);
        Assert.Equal(2, result.Height);
        Assert.Equal(2, result.RowBytes);
        Assert.All(result.Data, b => Assert.Equal(0x00, b));
        Assert.False(result.GetPixel(0, 0));
    }

    [Fact]
    public void DitherAndPack_AllBlack_IsAllOneBits()
    {
        using var gray = GrayBitmap(16, 2, 0);

        var result = BitmapRenderer.DitherAndPack(gray);

        Assert.Equal(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF }, result.Data);
        Assert.True(result.GetPixel(0, 0));
        Assert.True(result.GetPixel(15, 1));
    }

    [Fact]
    public void DitherAndPack_RowBitOrder_IsMsbFirst()
    {
        // 第一行只黑第 0 列 → 第一行首字节 0x80（MSB first）；其余全白。
        using var gray = GrayBitmap(16, 1, 255);
        gray.SetPixel(0, 0, SKColors.Black);

        var result = BitmapRenderer.DitherAndPack(gray);

        // 误差扩散会让右侧邻域略暗，但阈值判白（255 - 111 = 144 ≥ 128）。
        Assert.Equal(0x80, result.Data[0]);
        Assert.Equal(0x00, result.Data[1]);
        Assert.True(result.GetPixel(0, 0));
        Assert.False(result.GetPixel(1, 0));
    }

    [Fact]
    public void DitherAndPack_LastColumnOfByte_IsLowestBit()
    {
        using var gray = GrayBitmap(16, 1, 255);
        gray.SetPixel(7, 0, SKColors.Black);

        var result = BitmapRenderer.DitherAndPack(gray);

        Assert.Equal(0x01, result.Data[0]);
        Assert.Equal(0x00, result.Data[1]);
        Assert.True(result.GetPixel(7, 0));
        Assert.False(result.GetPixel(8, 0));
    }

    [Fact]
    public void DitherAndPack_WidthNotMultipleOf8_PadsLowBitsWithZero()
    {
        using var gray = GrayBitmap(10, 1, 255);
        gray.SetPixel(9, 0, SKColors.Black);

        var result = BitmapRenderer.DitherAndPack(gray);

        // 宽 10 → 行字节 2；第 9 列在第二字节 bit1（0x80 >> 1 = 0x40）；补位 bit 恒 0。
        Assert.Equal(2, result.RowBytes);
        Assert.Equal(0x00, result.Data[0]);
        Assert.Equal(0x40, result.Data[1]);
        Assert.True(result.GetPixel(9, 0));
    }

    [Fact]
    public void DitherAndPack_Threshold128_BelowIsBlack_AtOrAboveIsWhite()
    {
        using var below = GrayBitmap(8, 1, 255);
        below.SetPixel(0, 0, new SKColor(127, 127, 127));
        using var at = GrayBitmap(8, 1, 255);
        at.SetPixel(0, 0, new SKColor(128, 128, 128));

        var belowResult = BitmapRenderer.DitherAndPack(below);
        var atResult = BitmapRenderer.DitherAndPack(at);

        Assert.True(belowResult.GetPixel(0, 0));  // 127 < 128 → 黑点
        Assert.False(atResult.GetPixel(0, 0));    // 128 ≥ 128 → 白点
    }

    [Fact]
    public void DitherAndPack_UniformMidGray_SpreadsError()
    {
        // 均匀灰 96：纯阈值会全黑（96 < 128）；Floyd–Steinberg 必须把误差扩散成黑白混合。
        using var gray = GrayBitmap(16, 16, 96);

        var result = BitmapRenderer.DitherAndPack(gray);

        var black = 0;
        for (var y = 0; y < result.Height; y++)
        for (var x = 0; x < result.Width; x++)
        {
            if (result.GetPixel(x, y))
                black++;
        }

        // 稳态黑白比例 ≈ 输出均值 96 → 白占比 96/255 → 黑占比 ≈ 0.624（256 点 ≈ 160）。
        Assert.InRange(black, 140, 180);
    }

    [Fact]
    public void DitherAndPack_IsDeterministic()
    {
        using var gray = GrayBitmap(24, 12, 96);
        for (var x = 0; x < 24; x++)
            gray.SetPixel(x, 3, new SKColor((byte)(x * 10), (byte)(x * 10), (byte)(x * 10)));

        var first = BitmapRenderer.DitherAndPack(gray);
        var second = BitmapRenderer.DitherAndPack(gray);

        Assert.Equal(first.Data, second.Data);
    }

    [Fact]
    public void DitherAndPack_RejectsNonGray8()
    {
        using var rgb = new SKBitmap(new SKImageInfo(8, 8, SKColorType.Bgra8888, SKAlphaType.Opaque));

        var ex = Assert.Throws<ArgumentException>(() => BitmapRenderer.DitherAndPack(rgb));
        Assert.Contains("Gray8", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DitherAndPack_EmptyBitmap_ProducesEmpty()
    {
        using var gray = GrayBitmap(16, 0);

        var result = BitmapRenderer.DitherAndPack(gray);

        Assert.Equal(16, result.Width);
        Assert.Equal(0, result.Height);
        Assert.Empty(result.Data);
    }

    // ── LayoutPage → Gray8 灰度 → 1bpp ──────────────────────────────────────

    [Fact]
    public void RenderGray_DimensionsMatchLayoutPage_AndAntialiasProducesIntermediateGrays()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "Text", "Props": { "Key": "print.title.orderSummary", "Size": 1, "Align": "Center" } }""",
            "OrderSummary");
        var doc = LayoutTestFixtures.Document(tree, TemplateKind.OrderSummary);
        var page = LayoutTestFixtures.Layout(doc);
        Assert.True(page.HeightDots > 0);

        using var gray = Renderer.RenderGray(page);

        Assert.Equal(page.WidthDots, gray.Width);
        Assert.Equal(page.HeightDots, gray.Height);
        Assert.Equal(SKColorType.Gray8, gray.ColorType);

        var pixels = gray.GetPixelSpan();
        var intermediate = 0;
        var dark = 0;
        for (var i = 0; i < pixels.Length; i++)
        {
            if (pixels[i] == 0)
                dark++;
            else if (pixels[i] < 255)
                intermediate++;
        }

        Assert.True(dark > 0, "页内应有黑色文字像素");
        Assert.True(intermediate > 0, "抗锯齿灰阶应出现 0<v<255 的中间灰");
    }

    [Fact]
    public void Render_ProducesOneBppWithInk_AndExactRowBytes()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "Text", "Props": { "Key": "print.title.orderSummary", "Size": 1, "Align": "Center" } }""",
            "OrderSummary");
        var doc = LayoutTestFixtures.Document(tree, TemplateKind.OrderSummary);
        var page = LayoutTestFixtures.Layout(doc);

        var oneBpp = Renderer.Render(page);

        Assert.Equal(384, oneBpp.Width);
        Assert.Equal(page.HeightDots, oneBpp.Height);
        Assert.Equal(page.WidthDots / 8, oneBpp.RowBytes);
        Assert.Equal(oneBpp.RowBytes * oneBpp.Height, oneBpp.Data.Length);

        var black = 0;
        for (var y = 0; y < oneBpp.Height; y++)
        for (var x = 0; x < oneBpp.Width; x++)
        {
            if (oneBpp.GetPixel(x, y))
                black++;
        }

        Assert.True(black > 0, "标题文字应落成黑点");
    }

    [Fact]
    public void Render_EmptyPage_ProducesZeroRows()
    {
        var page = new LayoutPage("Mm58", 384, 0, [], []);

        var oneBpp = Renderer.Render(page);

        Assert.Equal(384, oneBpp.Width);
        Assert.Equal(0, oneBpp.Height);
        Assert.Empty(oneBpp.Data);
    }

    [Fact]
    public void Render_IsDeterministic()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "Text", "Props": { "Key": "print.label.orderNo", "Args": { "no": "PosOrderNo" }, "Align": "Left" } }""",
            "OrderSummary");
        var doc = LayoutTestFixtures.Document(tree, TemplateKind.OrderSummary);
        var page = LayoutTestFixtures.Layout(doc);

        var first = Renderer.Render(page);
        var second = Renderer.Render(page);

        Assert.Equal(first.Data, second.Data);
    }

    // ── ScaleX 横拉（§3.2：canvas.Scale(WidthFactor, 1)，不拉伸位图）──────────

    [Fact]
    public void RenderGray_HorizontalScale_WidensInk()
    {
        var normalPage = SingleRunPage(scaleX: 1m);
        var widePage = SingleRunPage(scaleX: 2m);

        using var normal = Renderer.RenderGray(normalPage);
        using var wide = Renderer.RenderGray(widePage);

        var normalMaxX = MaxInkX(normal);
        var wideMaxX = MaxInkX(wide);

        Assert.True(normalMaxX > 0, "正常宽度应有墨迹");
        Assert.True(wideMaxX > normalMaxX * 3 / 2, $"横向缩放 2× 应明显更宽：normal={normalMaxX}, wide={wideMaxX}");
    }

    [Fact]
    public void RenderGray_UnknownFontId_FallsBackToBundledFontWithoutThrowing()
    {
        var page = new LayoutPage(
            "Mm58",
            384,
            32,
            [new LayoutRow(0, 32, 24, 8, 24, [new LayoutRun("甲", "NoSuchFont", 24, 1m, 0m, 24, 24m, 0, false)])],
            []);

        using var gray = Renderer.RenderGray(page);

        Assert.True(MaxInkX(gray) > 0);
    }

    // ── 预览 PNG（SKImage.Encode）────────────────────────────────────────────

    [Fact]
    public void RenderPng_ProducesPngWithPageDimensions_AndIsDeterministic()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "Text", "Props": { "Key": "print.title.orderSummary", "Size": 1, "Align": "Center" } }""",
            "OrderSummary");
        var doc = LayoutTestFixtures.Document(tree, TemplateKind.OrderSummary);
        var page = LayoutTestFixtures.Layout(doc);

        var png = Renderer.RenderPng(page);

        Assert.Equal([0x89, 0x50, 0x4E, 0x47], png.Take(4).ToArray());
        using var decoded = SKBitmap.Decode(png);
        Assert.NotNull(decoded);
        Assert.Equal(page.WidthDots, decoded!.Width);
        Assert.Equal(page.HeightDots, decoded.Height);

        var again = Renderer.RenderPng(page);
        Assert.Equal(png, again);
    }

    [Fact]
    public void EncodePng_GrayBitmap_RoundTrips()
    {
        using var gray = GrayBitmap(8, 4, 200);

        var png = BitmapRenderer.EncodePng(gray);

        using var decoded = SKBitmap.Decode(png);
        Assert.NotNull(decoded);
        Assert.Equal(8, decoded!.Width);
        Assert.Equal(4, decoded.Height);
    }

    private static LayoutPage SingleRunPage(decimal scaleX)
    {
        var width = (decimal)24 * scaleX;
        var row = new LayoutRow(
            0,
            32,
            24,
            8,
            24,
            [new LayoutRun("测试", FontCatalog.NotoSansSC, 24, scaleX, 0m, 24, width, 0, false)]);
        return new LayoutPage("Mm58", 384, 32, [row], []);
    }

    private static int MaxInkX(SKBitmap gray)
    {
        var pixels = gray.GetPixelSpan();
        var max = -1;
        for (var y = 0; y < gray.Height; y++)
        {
            for (var x = 0; x < gray.Width; x++)
            {
                if (pixels[(y * gray.Width) + x] < 250)
                    max = Math.Max(max, x);
            }
        }

        return max;
    }
}
