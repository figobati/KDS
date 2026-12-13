namespace Kds.Core;

/// <summary>
/// 数量运算唯一入口（设计 §0.4）：策略内禁止直接 <c>==</c> 比较两个 <see cref="decimal"/> 数量。
/// </summary>
public static class QtyMath
{
    /// <summary>数量比较容差（设计 §0.4：<c>1e-6</c>）。</summary>
    public const decimal Tolerance = 0.000001m;

    /// <summary>数量精度（PRD DDL 口径 <c>decimal(18,3)</c>）。</summary>
    public const int Scale = 3;

    /// <summary>四舍五入到 3 位小数（远离零）。</summary>
    public static decimal Normalize(decimal value) => decimal.Round(value, Scale, MidpointRounding.AwayFromZero);

    /// <summary>是否为零（<c>|v| &lt;= Tolerance</c>）。</summary>
    public static bool IsZero(decimal value) => Math.Abs(value) <= Tolerance;

    /// <summary>是否为正数（<c>v &gt; Tolerance</c>）。</summary>
    public static bool IsPositive(decimal value) => value > Tolerance;

    /// <summary>
    /// 是否为步长的整数倍（设计 §0.4 / PRD 05 §4.6.2）：
    /// <c>value &gt; 0 &amp;&amp; step &gt; 0 &amp;&amp; (|value % step| &lt;= Tolerance || |value % step - step| &lt;= Tolerance)</c>。
    /// </summary>
    public static bool IsMultipleOf(decimal value, decimal step)
    {
        if (value <= 0m || step <= 0m)
        {
            return false;
        }

        var remainder = value % step;
        return Math.Abs(remainder) <= Tolerance || Math.Abs(remainder - step) <= Tolerance;
    }

    /// <summary>剩余待制作份数 = <c>Normalize(qty - cancelledQty - completedQty)</c>。</summary>
    public static decimal Remaining(decimal qty, decimal cancelledQty, decimal completedQty)
        => Normalize(qty - cancelledQty - completedQty);
}
