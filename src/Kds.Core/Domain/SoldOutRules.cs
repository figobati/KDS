namespace Kds.Core.Domain;

/// <summary>沽清状态机与判定（设计 docs/Design/sold-out-void.md §4；0 IO，纯函数）。</summary>
/// <remarks>
/// <para>唯一真值：允许的迁移见设计 §4.1；本类只做判定，不写库、不读时钟、无隐藏状态。</para>
/// <para>状态/类型/结束原因取值与设计 §4.4 契约字面量逐字一致（只增不改）。</para>
/// </remarks>
public static class SoldOutRules
{
    public const string StatusRequested = "Requested";
    public const string StatusActive = "Active";
    public const string StatusRejected = "Rejected";
    public const string StatusEnded = "Ended";
    public const string TypeUntilManual = "UntilManual";
    public const string TypeUntilTime = "UntilTime";
    public const string TypeLimitedQty = "LimitedQty";
    public const string EndManual = "Manual";
    public const string EndAutoTime = "AutoTime";
    public const string EndLimitReached = "LimitReached";
    public const string EndCrossDay = "CrossDay";

    /// <summary>Approve：仅 Requested → Active 合法。</summary>
    public static bool CanApprove(string? from) => string.Equals(from, StatusRequested, StringComparison.Ordinal);

    /// <summary>Release：Requested 或 Active → Ended 合法。</summary>
    public static bool CanRelease(string? from) =>
        string.Equals(from, StatusRequested, StringComparison.Ordinal)
        || string.Equals(from, StatusActive, StringComparison.Ordinal);

    /// <summary>限量是否耗尽（非限量恒 false）。</summary>
    /// <remarks>
    /// 仅 <see cref="TypeLimitedQty"/> 判耗尽；<paramref name="limitQty"/> 为 <see langword="null"/> 的脏数据
    /// 一律 <see langword="false"/>（不抛、不当作已沽清）。耗尽口径 <c>SoldQty ≥ LimitQty</c>（不封顶）。
    /// </remarks>
    public static bool IsExhausted(string soldOutType, decimal? limitQty, decimal soldQty) =>
        string.Equals(soldOutType, TypeLimitedQty, StringComparison.Ordinal)
        && limitQty.HasValue
        && soldQty >= limitQty.Value;

    /// <summary>该记录当前是否「导致已沽清」= Status=Active &amp;&amp; !(LimitedQty &amp;&amp; !Exhausted)。</summary>
    public static bool IsEffective(string status, string soldOutType, decimal? limitQty, decimal soldQty)
    {
        if (!string.Equals(status, StatusActive, StringComparison.Ordinal))
        {
            return false;
        }

        // Active 的限量记录在未耗尽前不导致已沽清（B8 / B38）
        var limited = string.Equals(soldOutType, TypeLimitedQty, StringComparison.Ordinal);
        return !(limited && !IsExhausted(soldOutType, limitQty, soldQty));
    }

    /// <summary>批量重算：任一 Active 且 IsEffective → true。</summary>
    /// <exception cref="ArgumentNullException"><paramref name="logs"/> 为 <see langword="null"/>。</exception>
    public static bool ShouldFlipIsSoldOut(IEnumerable<(string Status, string SoldOutType, decimal? LimitQty, decimal SoldQty)> logs)
    {
        ArgumentNullException.ThrowIfNull(logs);
        foreach (var log in logs)
        {
            if (IsEffective(log.Status, log.SoldOutType, log.LimitQty, log.SoldQty))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>入站 Ended 收口截止时刻 = item.EndAt ?? 信封 Timestamp；只收口 StartAt ≤ cutoff。</summary>
    /// <remarks>
    /// 相等算收口（B32/B33：迟到回传的 <c>StartAt &gt; cutoff</c> 不误关新沽清）。
    /// 比较的是瞬时时刻（<see cref="DateTimeOffset"/> 自带偏移，跨偏移同刻相等）。
    /// </remarks>
    public static bool ShouldCloseOnEnded(DateTimeOffset logStartAt, DateTimeOffset cutoff) => logStartAt <= cutoff;

    /// <summary>入站 Ended 未给 EndReason 时的推断：LimitedQty 且已耗尽 → LimitReached；否则 Manual。</summary>
    /// <param name="provided">调用方是否在本条载荷里显式给了 EndReason。</param>
    /// <param name="payload">载荷里的 EndReason 原文（<paramref name="provided"/> 为 <see langword="false"/> 时忽略）。</param>
    /// <remarks>
    /// 显式且非空白 → 原样返回（优先于耗尽推断，B33）。
    /// <paramref name="provided"/> 为 <see langword="true"/> 但 <paramref name="payload"/> 为 null/空白视为未给，走推断
    /// （保证返回值恒非空，对应 §6.2 C「<c>EndReason=item.EndReason ?? SoldOutRules.InferEndReason(...)</c>」，B34）。
    /// </remarks>
    public static string InferEndReason(bool provided, string? payload, string soldOutType, decimal? limitQty, decimal soldQty)
    {
        if (provided && !string.IsNullOrWhiteSpace(payload))
        {
            return payload;
        }

        return IsExhausted(soldOutType, limitQty, soldQty) ? EndLimitReached : EndManual;
    }
}
