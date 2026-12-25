namespace Kds.Printing;

/// <summary>
/// 13 档字号表中的一档（设计 §3.4）。
/// </summary>
/// <param name="Size">枚举值 0–12（模板 JSON 的 <c>size</c> 字段即此值）。</param>
/// <param name="Meaning">含义（正常 / 两倍高 / 两倍宽 / 两倍大 …）。</param>
/// <param name="WidthFactor">EscPos <c>GS ! n</c> 的宽度倍数 <c>wx</c>（1..5）；也即 CJK 位图宽 = 24 × wx dots。</param>
/// <param name="HeightFactor">高度倍数 <c>hy</c>（1..5）。</param>
/// <param name="BitmapHeightDots">位图字高 <c>24 × hy</c>（dots）。</param>
/// <param name="FontPx">主字号 <c>SKFont.Size = 24 × hy</c>。</param>
/// <param name="EscPosGsBangN"><c>GS ! n</c> 参数 <c>n = ((wx - 1) &lt;&lt; 4) | (hy - 1)</c>。</param>
/// <param name="HorizontalScale">
/// 绘制水平缩放因子 <c>wx / hy</c>（用于 <c>canvas.Scale(HorizontalScale, 1)</c>）。
/// <para>
/// 为什么不是直接 <c>WidthFactor</c>：<c>FontPx = 24 × hy</c> 已把字形等比放大（宽度随之 ×hy），
/// 若再 × wx 会得到 ×(wx·hy)（两倍大变成 4 倍宽、两倍高也变两倍宽），与「含义」列和 EscPos
/// <c>GS ! n</c> 语义（宽度只由 wx 决定）矛盾。乘 <c>wx / hy</c> 后：
/// 位图 CJK 宽 = <c>24 × hy × (wx / hy) = 24 × wx</c>，与 EscPos 两模式同档同宽；
/// 两倍高（wx=1,hy=2）→ 0.5（只加高），两倍大（wx=2,hy=2）→ 1（等比放大），
/// 纯宽度档 2/5/8/11 → 2/3/4/5，纯高度档 1/4/7/10 → 0.5、1/3、0.25、0.2。
/// </para>
/// </param>
public sealed record FontSizeEntry(
    int Size,
    string Meaning,
    int WidthFactor,
    int HeightFactor,
    int BitmapHeightDots,
    int FontPx,
    byte EscPosGsBangN,
    decimal HorizontalScale);

/// <summary>
/// 13 档字号表（设计 §3.4）：枚举值 0–12 ↔ <c>WidthFactor</c> / <c>HeightFactor</c> ↔
/// 位图字高 <c>24 × hy</c> ↔ EscPos <c>GS ! n</c>。
/// </summary>
public static class FontSizeTable
{
    /// <summary>最小档位。</summary>
    public const int MinSize = 0;

    /// <summary>最大档位。</summary>
    public const int MaxSize = 12;

    /// <summary>档位总数（0..12 共 13 档）。</summary>
    public const int Count = 13;

    /// <summary>正常档字高基准（dots）。</summary>
    public const int BaseFontPx = 24;

    /// <summary>副语言派生字号缩放（设计 D6 / §3.4：<c>SecFontPx = Round(24 × hy × 0.75)</c>）。</summary>
    public const decimal DualSecondaryScale = 0.75m;

    // 表体逐行照抄设计 §3.4（顺序固定 0..12）。
    private static readonly (int Size, string Meaning, int WidthFactor, int HeightFactor)[] Rows =
    [
        (0, "正常", 1, 1),
        (1, "两倍高", 1, 2),
        (2, "两倍宽", 2, 1),
        (3, "两倍大", 2, 2),
        (4, "三倍高", 1, 3),
        (5, "三倍宽", 3, 1),
        (6, "三倍大", 3, 3),
        (7, "四倍高", 1, 4),
        (8, "四倍宽", 4, 1),
        (9, "四倍大", 4, 4),
        (10, "五倍高", 1, 5),
        (11, "五倍宽", 5, 1),
        (12, "五倍大", 5, 5),
    ];

    /// <summary>全部 13 档（下标即枚举值 0–12）。</summary>
    public static IReadOnlyList<FontSizeEntry> All { get; } = Build();

    /// <summary>按枚举值取档位；非法值（&lt;0 或 &gt;12）抛 <see cref="ArgumentOutOfRangeException"/>。</summary>
    /// <param name="size">字号枚举值 0–12。</param>
    /// <returns>对应档位。</returns>
    public static FontSizeEntry Get(int size)
    {
        if (!TryGet(size, out var entry))
            throw new ArgumentOutOfRangeException(nameof(size), size, $"字号枚举值范围 {MinSize}–{MaxSize}。");
        return entry;
    }

    /// <summary>按枚举值取档位；非法值返回 <see langword="false"/>（不抛）。</summary>
    /// <param name="size">字号枚举值。</param>
    /// <param name="entry">命中时返回档位；否则为 <see langword="null"/>。</param>
    /// <returns>是否在 0–12 内。</returns>
    public static bool TryGet(int size, out FontSizeEntry entry)
    {
        if (size < MinSize || size > MaxSize)
        {
            entry = null!;
            return false;
        }

        entry = All[size];
        return true;
    }

    /// <summary>
    /// 取位图 <c>FontPx = Round(24 × hy × fontScale)</c>（<c>AwayFromZero</c> 取整）。
    /// 主字号 <paramref name="fontScale"/> = 1；副语言 0.75（设计 D6）。
    /// </summary>
    /// <param name="size">字号枚举值 0–12。</param>
    /// <param name="fontScale">额外缩放（默认 1）。</param>
    /// <returns>整数 dots。</returns>
    public static int FontPxFor(int size, decimal fontScale = 1m)
    {
        if (fontScale <= 0m)
            throw new ArgumentOutOfRangeException(nameof(fontScale), fontScale, "FontScale 必须为正数。");
        var entry = Get(size);
        return (int)Math.Round(BaseFontPx * entry.HeightFactor * fontScale, 0, MidpointRounding.AwayFromZero);
    }

    /// <summary>取副语言派生位图字高 <c>Round(24 × hy × 0.75)</c>（设计 §3.4：size 0→18、3→36、6→54）。</summary>
    /// <param name="size">主语言字号枚举值 0–12。</param>
    /// <returns>整数 dots。</returns>
    public static int SecondaryFontPx(int size) => FontPxFor(size, DualSecondaryScale);

    /// <summary>取 EscPos <c>GS ! n</c> 参数 <c>n = ((wx - 1) &lt;&lt; 4) | (hy - 1)</c>。</summary>
    /// <param name="size">字号枚举值 0–12。</param>
    /// <returns>指令字节。</returns>
    public static byte EscPosGsBangNFor(int size) => Get(size).EscPosGsBangN;

    private static IReadOnlyList<FontSizeEntry> Build()
    {
        var all = new FontSizeEntry[Rows.Length];
        foreach (var row in Rows)
        {
            var heightDots = BaseFontPx * row.HeightFactor;
            var gsBangN = (byte)(((row.WidthFactor - 1) << 4) | (row.HeightFactor - 1));
            all[row.Size] = new FontSizeEntry(
                row.Size,
                row.Meaning,
                row.WidthFactor,
                row.HeightFactor,
                heightDots,
                heightDots,
                gsBangN,
                (decimal)row.WidthFactor / row.HeightFactor);
        }

        return all;
    }
}
