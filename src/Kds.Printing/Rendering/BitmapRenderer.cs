namespace Kds.Printing.Rendering;

using Kds.Printing.Fonts;
using Kds.Printing.Layout;
using SkiaSharp;

/// <summary>
/// 1bpp 单色位图（设计 §3.2：行内 <b>MSB first</b>，<b>bit=1 为黑点</b>）。
/// <para>
/// 行字节数 <c>RowBytes = (Width + 7) / 8</c>；<see cref="Data"/> 按行优先排列（第 y 行起点 = <c>y × RowBytes</c>）。
/// WidthDots 为 8 的倍数（384/480/576）时无需补位（行字节 48/60/72）。
/// </para>
/// </summary>
public sealed class OneBppBitmap
{
    /// <summary>构造 1bpp 位图（校验数据长度 = <c>RowBytes × Height</c>）。</summary>
    /// <param name="width">宽（dots，≥0）。</param>
    /// <param name="height">高（dots，≥0）。</param>
    /// <param name="data">按行优先的打包字节。</param>
    public OneBppBitmap(int width, int height, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (width < 0)
            throw new ArgumentOutOfRangeException(nameof(width), width, "位图宽不能为负。");
        if (height < 0)
            throw new ArgumentOutOfRangeException(nameof(height), height, "位图高不能为负。");

        Width = width;
        Height = height;
        RowBytes = (width + 7) / 8;
        if (data.Length != RowBytes * height)
            throw new ArgumentException($"1bpp 数据长度应为 RowBytes×Height = {RowBytes * height}，实际 {data.Length}。", nameof(data));

        Data = data;
    }

    /// <summary>宽（dots）。</summary>
    public int Width { get; }

    /// <summary>高（dots / 行数）。</summary>
    public int Height { get; }

    /// <summary>行字节数 = <c>(Width + 7) / 8</c>。</summary>
    public int RowBytes { get; }

    /// <summary>按行优先打包的 1bpp 字节（MSB first，bit=1 黑点）。</summary>
    public byte[] Data { get; }

    /// <summary>取某点为黑点（bit=1）还是白点（bit=0）。</summary>
    /// <param name="x">列（dots，0 ≤ x &lt; Width）。</param>
    /// <param name="y">行（0 ≤ y &lt; Height）。</param>
    /// <returns>黑点为 <see langword="true"/>。</returns>
    public bool GetPixel(int x, int y)
    {
        if (x < 0 || x >= Width)
            throw new ArgumentOutOfRangeException(nameof(x), x, "列越界。");
        if (y < 0 || y >= Height)
            throw new ArgumentOutOfRangeException(nameof(y), y, "行越界。");

        return (Data[(y * RowBytes) + (x >> 3)] & (0x80 >> (x & 7))) != 0;
    }
}

/// <summary>
/// 位图渲染器（设计 §3.2 / §3.7）：<see cref="LayoutPage"/> → <see cref="SKBitmap"/>（Gray8，抗锯齿灰度）
/// → Floyd–Steinberg 误差扩散（固定从左到右，确定性）→ 阈值 128 → 1bpp（MSB first，bit=1 黑点）。
/// <para>
/// 预览与打印共用同一 <c>LayoutEngine + BitmapRenderer</c>：打印产物 = 1bpp 字节（交给 <see cref="GsV0Encoder"/>），
/// 预览产物 = PNG（<see cref="SKImage.Encode"/>）；本类不写任何 <c>PrintJob</c>。
/// </para>
/// <para>
/// 绘制按 §3.2 锁死：<c>SKFont</c> 走 <see cref="TextWidthMeasurer.CreateFont"/>（Hinting=Normal、Subpixel=false、
/// Edging=Antialias、EmbeddedBitmaps=false）；<c>ScaleX</c> 用 <c>canvas.Scale</c> 横拉（不拉伸位图字形）；
/// 坐标取整走 <see cref="DotMath.ToPixel"/>（H2）；渲染过程无静态可变状态，每次调用新建 Skia 对象并释放。
/// </para>
/// </summary>
public sealed class BitmapRenderer
{
    /// <summary>误差扩散的二值化阈值（设计 §3.2：阈值 128；灰度值 &lt; 128 判黑点，≥ 128 判白点）。</summary>
    public const int DitherThreshold = 128;

    /// <summary>Floyd–Steinberg 误差扩散权重分母。</summary>
    public const int DitherWeightDenominator = 16;

    private readonly FontResolver _resolver;

    /// <summary>构造位图渲染器。</summary>
    /// <param name="resolver">字体解析器（按 <see cref="LayoutRun.FontId"/> 取 <c>SKTypeface</c>；不可用时回退随包 Noto）。</param>
    public BitmapRenderer(FontResolver resolver)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
    }

    /// <summary>
    /// 把布局页画成 Gray8 灰度位图（抗锯齿）：宽 = <see cref="LayoutPage.WidthDots"/>，
    /// 高 = <see cref="LayoutPage.HeightDots"/>（= 所有 Row 高度之和），白底黑字。
    /// </summary>
    /// <param name="page">布局页。</param>
    /// <returns>Gray8 位图（调用方 Dispose）。</returns>
    public SKBitmap RenderGray(LayoutPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (page.WidthDots <= 0)
            throw new ArgumentOutOfRangeException(nameof(page), page.WidthDots, "页宽必须为正数。");
        if (page.HeightDots < 0)
            throw new ArgumentOutOfRangeException(nameof(page), page.HeightDots, "页高不能为负。");

        var info = new SKImageInfo(page.WidthDots, page.HeightDots, SKColorType.Gray8, SKAlphaType.Opaque);
        var bitmap = new SKBitmap(info);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);

        foreach (var row in page.Rows)
        {
            foreach (var run in row.Runs)
            {
                if (string.IsNullOrEmpty(run.Text))
                    continue;

                var typeface = ResolveTypeface(run.FontId);
                using var font = TextWidthMeasurer.CreateFont(typeface, run.FontPx);
                using var paint = new SKPaint
                {
                    Color = SKColors.Black,
                    IsAntialias = true,
                    Style = SKPaintStyle.Fill,
                };

                var x = DotMath.ToPixel(run.X);
                canvas.Save();
                canvas.Translate(x, 0f);
                if (run.ScaleX != 1m)
                    canvas.Scale((float)run.ScaleX, 1f);
                canvas.DrawText(run.Text, 0f, run.BaselineY, SKTextAlign.Left, font, paint);
                canvas.Restore();
            }
        }

        canvas.Flush();
        return bitmap;
    }

    /// <summary>
    /// 把布局页渲染为 1bpp 位图：Gray8 灰度 → Floyd–Steinberg → 阈值 128 → 打包（MSB first，bit=1 黑点）。
    /// </summary>
    /// <param name="page">布局页。</param>
    /// <returns>1bpp 位图（可直接交 <see cref="GsV0Encoder"/>）。</returns>
    public OneBppBitmap Render(LayoutPage page)
    {
        using var gray = RenderGray(page);
        return DitherAndPack(gray);
    }

    /// <summary>
    /// Gray8 灰度位图 → Floyd–Steinberg 误差扩散（固定从左到右扫描、确定性整数运算）
    /// → 阈值 128 → 1bpp 打包（<b>MSB first，bit=1 黑点</b>）。
    /// <para>
    /// 误差分配（经典 Floyd–Steinberg）：右 7/16、左下 3/16、下 5/16、右下 1/16；
    /// 整数除法向零截断、邻域累加后钳制到 [0, 255]，保证同输入同字节。
    /// </para>
    /// </summary>
    /// <param name="gray">Gray8 灰度位图。</param>
    /// <returns>1bpp 位图。</returns>
    public static OneBppBitmap DitherAndPack(SKBitmap gray)
    {
        ArgumentNullException.ThrowIfNull(gray);
        if (gray.ColorType != SKColorType.Gray8)
            throw new ArgumentException($"仅支持 Gray8 灰度位图（实际 {gray.ColorType}）。", nameof(gray));

        var width = gray.Width;
        var height = gray.Height;
        var rowBytes = (width + 7) / 8;
        var packed = new byte[rowBytes * height];

        if (width == 0 || height == 0)
            return new OneBppBitmap(width, height, packed);

        var pixels = gray.GetPixelSpan();
        var buffer = new int[width * height];
        for (var i = 0; i < buffer.Length; i++)
            buffer[i] = pixels[i];

        for (var y = 0; y < height; y++)
        {
            var rowBase = y * width;
            for (var x = 0; x < width; x++)
            {
                var index = rowBase + x;
                var oldValue = buffer[index];
                var newValue = oldValue < DitherThreshold ? 0 : 255;
                if (newValue == 0)
                    packed[(y * rowBytes) + (x >> 3)] |= (byte)(0x80 >> (x & 7));

                var error = oldValue - newValue;
                if (error == 0)
                    continue;

                if (x + 1 < width)
                    AddClamped(buffer, index + 1, error * 7 / DitherWeightDenominator);

                if (y + 1 < height)
                {
                    if (x > 0)
                        AddClamped(buffer, index + width - 1, error * 3 / DitherWeightDenominator);
                    AddClamped(buffer, index + width, error * 5 / DitherWeightDenominator);
                    if (x + 1 < width)
                        AddClamped(buffer, index + width + 1, error / DitherWeightDenominator);
                }
            }
        }

        return new OneBppBitmap(width, height, packed);
    }

    /// <summary>
    /// 把 Gray8 位图编码为 PNG（预览产物，设计 §3.2：<c>SKImage.Encode</c>；不写 <c>PrintJob</c>）。
    /// </summary>
    /// <param name="gray">Gray8 位图。</param>
    /// <returns>PNG 字节。</returns>
    public static byte[] EncodePng(SKBitmap gray)
    {
        ArgumentNullException.ThrowIfNull(gray);
        using var image = SKImage.FromBitmap(gray);
        using var data = image.Encode(SKEncodedImageFormat.Png, quality: 100);
        if (data is null)
            throw new InvalidOperationException("PNG 编码失败。");
        return data.ToArray();
    }

    /// <summary>渲染页并编码为 PNG（预览：与打印共用 <c>LayoutEngine + BitmapRenderer</c>）。</summary>
    /// <param name="page">布局页。</param>
    /// <returns>PNG 字节。</returns>
    public byte[] RenderPng(LayoutPage page)
    {
        using var gray = RenderGray(page);
        return EncodePng(gray);
    }

    private SKTypeface ResolveTypeface(string fontId)
    {
        var resolved = _resolver.Resolve(fontId);
        if (resolved.IsAvailable && resolved.Typeface is not null)
            return resolved.Typeface;

        // 布局期已按回退链选过可用字体；这里只是防呆：回退随包 Noto SC → SKTypeface.Default。
        var noto = _resolver.Resolve(FontCatalog.NotoSansSC);
        if (noto.IsAvailable && noto.Typeface is not null)
            return noto.Typeface;

        return SKTypeface.Default;
    }

    private static void AddClamped(int[] buffer, int index, int delta)
    {
        var value = buffer[index] + delta;
        buffer[index] = value < 0 ? 0 : (value > 255 ? 255 : value);
    }
}
