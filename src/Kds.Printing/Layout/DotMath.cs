namespace Kds.Printing.Layout;

/// <summary>
/// 宽度收敛与 dots 取整工具（设计 §3.3 H2，写死）。
/// <para>
/// 全链路只用 <see cref="decimal"/> 与 <see cref="Round3(decimal)"/> 收敛后的值做比较：
/// 禁止 <c>Math.Abs(a - b) &lt; eps</c>、禁止 <c>double</c> 直接比较。
/// </para>
/// </summary>
public static class DotMath
{
    /// <summary>按 §3.3 H2 把 double 宽度收敛到 3 位小数（<c>AwayFromZero</c>）。</summary>
    /// <param name="dots">原始宽度（dots）。</param>
    /// <returns>3 位小数 decimal。</returns>
    public static decimal Round3(double dots) => Math.Round((decimal)dots, 3, MidpointRounding.AwayFromZero);

    /// <summary>把 decimal 宽度收敛到 3 位小数（<c>AwayFromZero</c>）。</summary>
    /// <param name="dots">宽度（dots）。</param>
    /// <returns>3 位小数 decimal。</returns>
    public static decimal Round3(decimal dots) => Math.Round(dots, 3, MidpointRounding.AwayFromZero);

    /// <summary>
    /// 多段求和（§3.3 H2 第 2 条）：<b>先各自 Round3 再相加，最后再 Round3 一次</b>。
    /// </summary>
    /// <param name="widths">各段宽度（可未收敛）。</param>
    /// <returns>收敛后的总宽。</returns>
    public static decimal SumRound3(IEnumerable<decimal> widths)
    {
        ArgumentNullException.ThrowIfNull(widths);
        decimal sum = 0m;
        foreach (var width in widths)
            sum += Round3(width);
        return Round3(sum);
    }

    /// <summary>
    /// 折行判定（§3.3 H2 第 3/4 条）：<c>fits ⟺ Round3(width) &lt;= budgetDots</c>；刚好满宽算放得下。
    /// </summary>
    /// <param name="widthDots">前缀宽度（dots，可未收敛）。</param>
    /// <param name="budgetDots">预算（整数 dots）。</param>
    /// <returns>放得下为 <see langword="true"/>。</returns>
    public static bool Fits(decimal widthDots, decimal budgetDots) => Round3(widthDots) <= budgetDots;

    /// <summary>居中偏移：<c>x = Round3((budget - width) / 2)</c>（§3.3 H2 第 5 条）。</summary>
    /// <param name="budgetDots">列盒/行预算（dots）。</param>
    /// <param name="widthDots">已收敛宽度（dots）。</param>
    /// <returns>已 Round3 的 x。</returns>
    public static decimal CenterX(decimal budgetDots, decimal widthDots) => Round3((budgetDots - widthDots) / 2m);

    /// <summary>右对齐偏移：<c>x = Round3(budget - width)</c>（§3.3 H2 第 5 条）。</summary>
    /// <param name="budgetDots">列盒/行预算（dots）。</param>
    /// <param name="widthDots">已收敛宽度（dots）。</param>
    /// <returns>已 Round3 的 x。</returns>
    public static decimal RightX(decimal budgetDots, decimal widthDots) => Round3(budgetDots - widthDots);

    /// <summary>
    /// 绘制前整数像素取整（§3.3 H2 第 5 条，写死为 <c>(int)Math.Floor(Round3(x) + 0.5m)</c>）。
    /// </summary>
    /// <param name="x">偏移（dots，可未收敛）。</param>
    /// <returns>整数 dots。</returns>
    public static int ToPixel(decimal x) => (int)Math.Floor(Round3(x) + 0.5m);
}
