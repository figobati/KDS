namespace Kds.Printing.Layout;

using Kds.Printing.Fonts;

/// <summary>
/// 文本 run 的度量样式（字号 / 语言 / 模板字体绑定 / 输出模式 / 额外缩放）。
/// </summary>
public sealed record TextRunStyle
{
    /// <summary>当前语言码（BCP-47；默认 <c>zh-CN</c>）。决定默认字体与回退链。</summary>
    public string Lang { get; init; } = FontCatalog.LangZhCn;

    /// <summary>字号枚举值 0–12（设计 §3.4）。</summary>
    public int Size { get; init; }

    /// <summary>
    /// 模板字体绑定（<c>FontBindingsJson</c> 反序列化结果，键为语言码或 <c>"*"</c>，值为 FontId）；
    /// <see langword="null"/> 等价于 <c>{}</c>（全部走 <c>DefaultForLang</c>）。
    /// </summary>
    public IReadOnlyDictionary<string, string>? FontBinding { get; init; }

    /// <summary>输出模式（默认 <see cref="PrintRenderMode.Image"/>）。</summary>
    public PrintRenderMode RenderMode { get; init; } = PrintRenderMode.Image;

    /// <summary>
    /// 额外字号缩放：主语言 1，副语言 0.75（设计 D6）；只缩放字号（<see cref="FontPx"/>），
    /// 水平缩放比由档位的 <c>wx / hy</c> 决定。
    /// </summary>
    public decimal FontScale { get; init; } = 1m;

    /// <summary>对应 13 档表项（非法 <see cref="Size"/> 在此抛 <see cref="ArgumentOutOfRangeException"/>）。</summary>
    public FontSizeEntry SizeEntry => FontSizeTable.Get(Size);

    /// <summary>位图字号 <c>FontPx = Round(24 × hy × FontScale)</c>（Skia <c>SKFont.Size</c>）。</summary>
    public int FontPx => FontSizeTable.FontPxFor(Size, FontScale);

    /// <summary>水平绘制缩放 <c>wx / hy</c>（<c>canvas.Scale(HorizontalScale, 1)</c>）。</summary>
    public decimal HorizontalScale => SizeEntry.HorizontalScale;

    /// <summary>EscPos/CJK 宽度倍数 <c>wx</c>。</summary>
    public int WidthFactor => SizeEntry.WidthFactor;

    /// <summary>高度倍数 <c>hy</c>。</summary>
    public int HeightFactor => SizeEntry.HeightFactor;
}
