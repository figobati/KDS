namespace Kds.Printing.Rules;

/// <summary>
/// <c>PrinterConfig.PaperWidth</c> 值域与列宽基线（设计 §3.5）：<c>Mm58</c> / <c>Mm76</c> / <c>Mm80</c>。
/// <para>
/// 值域扩 <c>Mm76</c>（§C2）只改校验与文档，<b>不改列定义</b>（列仍是 TEXT / nvarchar(8)，默认 <c>Mm58</c>）。
/// </para>
/// <para>
/// 计量单位统一为 dots：<c>1 列 = 12 dots</c>，位图宽 <c>WidthDots = Columns × ColDot</c>（均 8 的倍数，行字节无需补位）。
/// </para>
/// </summary>
public static class PrintPaperWidth
{
    /// <summary>58mm：32 列 / 384 dots。</summary>
    public const string Mm58 = "Mm58";

    /// <summary>76mm：40 列 / 480 dots。</summary>
    public const string Mm76 = "Mm76";

    /// <summary>80mm：48 列 / 576 dots。</summary>
    public const string Mm80 = "Mm80";

    /// <summary>每列宽（dots）：三种纸宽恒为 12。</summary>
    public const int ColDot = 12;

    /// <summary>全部允许值（默认 <c>Mm58</c>）。</summary>
    public static IReadOnlyList<string> Allowed { get; } = [Mm58, Mm76, Mm80];

    /// <summary>是否为允许的纸宽取值（严格：大小写敏感、不做 Trim）。</summary>
    /// <param name="paperWidth">取自 <c>PrinterConfig.PaperWidth</c> 的值。</param>
    /// <returns>在 <see cref="Allowed"/> 内为 <see langword="true"/>。</returns>
    public static bool IsAllowed(string? paperWidth)
        => paperWidth is not null && Allowed.Contains(paperWidth, StringComparer.Ordinal);

    /// <summary>取纸宽的列数（GBK 半角列）；非法值抛 <see cref="ArgumentOutOfRangeException"/>。</summary>
    /// <param name="paperWidth">纸宽取值。</param>
    /// <returns>32 / 40 / 48。</returns>
    public static int ColumnsOf(string paperWidth)
        => paperWidth switch
        {
            Mm58 => 32,
            Mm76 => 40,
            Mm80 => 48,
            _ => throw new ArgumentOutOfRangeException(nameof(paperWidth), paperWidth, "PaperWidth 值域：Mm58 / Mm76 / Mm80。"),
        };

    /// <summary>取位图宽度（dots）；非法值抛 <see cref="ArgumentOutOfRangeException"/>。</summary>
    /// <param name="paperWidth">纸宽取值。</param>
    /// <returns>384 / 480 / 576。</returns>
    public static int WidthDotsOf(string paperWidth) => ColumnsOf(paperWidth) * ColDot;
}
