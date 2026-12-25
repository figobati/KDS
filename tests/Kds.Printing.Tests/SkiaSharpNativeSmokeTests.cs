namespace Kds.Printing.Tests;

using SkiaSharp;
using Xunit;

/// <summary>
/// SkiaSharp 3.x + 原生库（<c>SkiaSharp.NativeAssets.Win32</c>，仅 x64）可用性冒烟：
/// 证明锁定版本下 CPU 光栅（可建 Gray8 位图、可绘制、可编码 PNG）在本机真能跑，
/// 后续渲染卡不会卡在「包引了但原生库加载不了」。
/// </summary>
public sealed class SkiaSharpNativeSmokeTests
{
    [Fact]
    public void Gray8Bitmap_CanDrawAndEncodePng_WithWinX64NativeLibrary()
    {
        const int width = 16;
        const int height = 8;

        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Gray8, SKAlphaType.Opaque));
        Assert.Equal(width, bitmap.Width);
        Assert.Equal(height, bitmap.Height);

        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.White);
            using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = false };
            canvas.DrawRect(SKRect.Create(0, 0, 4, 4), paint);
            canvas.Flush();
        }

        // Gray8：白 = 255，黑 = 0；能读出像素说明原生 Skia 已链接
        Assert.Equal(0, bitmap.GetPixel(1, 1).Red);
        Assert.Equal(255, bitmap.GetPixel(12, 6).Red);

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, quality: 100);
        Assert.NotNull(data);
        Assert.True(data!.Size > 0);

        // PNG 魔数 89 50 4E 47
        var png = data.ToArray();
        Assert.Equal([0x89, 0x50, 0x4E, 0x47], png.Take(4).ToArray());
    }

    [Fact]
    public void NativeLibrary_IsResolvedFromWinX64Only()
    {
        var baseDirectory = AppContext.BaseDirectory;

        // 仅 x64：输出目录里只有一份 libSkiaSharp.dll，且是 win-x64 那份（不带 x86 / arm64 子目录）
        var native = Directory.GetFiles(baseDirectory, "libSkiaSharp.dll", SearchOption.AllDirectories);
        Assert.Single(native);
        Assert.DoesNotContain("x86", native[0], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("arm64", native[0], StringComparison.OrdinalIgnoreCase);
    }
}
