using Kds.Core.Domain.Enums;

namespace Kds.Core.Engine;

/// <summary>
/// 超时判定输入（设计文档 §3.6）：一行（明细行）参与总出品时长判定所需的全部字段。
/// </summary>
/// <param name="DetailId">明细行主键（诊断用）。</param>
/// <param name="LastFireAt">最近一次起菜时刻 = **计时起点**（不是点菜时间，05 §4.4.1 规则 1）。</param>
/// <param name="OrderCreateTime">下单时刻；仅在 <paramref name="TreatPlacedAsFired"/> 生效时代替起菜时刻。</param>
/// <param name="ProducedAt">制作完成时刻；非空 = **定格**（之后传菜耗时不再累加）。</param>
/// <param name="ProducedSeconds">定格时长快照（秒）；为空时按 <c>ProducedAt − 起点</c> 退算。</param>
/// <param name="IsHold">是否等叫；等叫期间已用时长归 0（05 §4.4.1 规则 2）。</param>
/// <param name="Stage">主状态（判定「停留 Pending」用）。</param>
/// <param name="NotifyState">通知状态（判定「已下单 Placed」用）。</param>
/// <param name="TreatPlacedAsFired">门店配置 <c>TreatPlacedAsFired</c>：停留 Pending/Placed 时把下单时刻当起菜时刻。</param>
public readonly record struct LineTimeoutInput(
    Guid DetailId,
    DateTimeOffset? LastFireAt,
    DateTimeOffset OrderCreateTime,
    DateTimeOffset? ProducedAt,
    int? ProducedSeconds,
    bool IsHold,
    WorkflowStage Stage,
    NotifyState NotifyState,
    bool TreatPlacedAsFired);

/// <summary>
/// 超时阈值快照（设计文档 §1.3）：下单时按「菜品 → 类别 → 门店」追溯结果落到
/// <c>OrderDetail.TotalTimeoutSeconds</c>，之后改配置不影响进行中订单（05 §4.4.2）。
/// </summary>
/// <param name="TotalTimeoutSeconds">总超时阈值（秒）；<c>0</c> = 未配置（不判超时）。</param>
/// <param name="Source">阈值来自哪一级。</param>
/// <param name="WarnRatio">预警比例（默认 0.8，不单独配时间）。</param>
public readonly record struct TimeoutThreshold(int TotalTimeoutSeconds, TimeoutSource Source, decimal WarnRatio);

/// <summary>
/// 超时判定（设计文档 §3.6，即 MergeKey 的 <c>IsTimeoutNow</c> 输入依赖）。
/// </summary>
/// <remarks>
/// 口径（写死，05 §4.4.1/§4.4.2）：计时起点 = <c>LastFireAt</c>；<c>Held</c> → 已用 = 0；
/// <c>ProducedAt</c> 非空 → 定格；超时 ⟺ 已用 **&gt;** 阈值（严格大于）；预警 ⟺ 已用 **≥** 阈值 × <c>WarnRatio</c>；
/// 停留 Pending/Placed 且 <c>TreatPlacedAsFired</c> → 起点取 <c>OrderCreateTime</c>。
/// 阈值 ≤ 0 视为未配置：不预警、不超时（0 不是「立刻超时」）。
/// <c>IsWarn</c> 与 <c>IsTimeout</c> 按两条公式**各自独立**计算，同时命中时都为 true；
/// 界面按 05 §4.4.3 取展示优先级（超时红 &gt; 预警橙黄），由前端/Workflow 裁决，本策略不合并两者。
/// </remarks>
public static class TimeoutPolicy
{
    /// <summary>默认预警比例（05 §4.4.2：预警 = 超时 × WarnRatio，默认 0.8）。</summary>
    public const decimal DefaultWarnRatio = 0.8m;

    /// <summary>一次实时判定的结果（纯计算，不改任何状态）。</summary>
    /// <param name="IsWarn">是否进入预警区（≥ 阈值 × WarnRatio）。</param>
    /// <param name="IsTimeout">是否已超时（&gt; 阈值，严格大于）。</param>
    /// <param name="Elapsed">已用总出品时长（定格 / 等叫已处理）。</param>
    /// <param name="TimeoutAt">超时边界时刻 = 起点 + 阈值；无起点/无阈值时为 <c>null</c>。</param>
    /// <param name="WarnAt">预警边界时刻 = 起点 + 阈值 × WarnRatio；无起点/无阈值时为 <c>null</c>。</param>
    public readonly record struct TimeoutState(
        bool IsWarn,
        bool IsTimeout,
        TimeSpan Elapsed,
        DateTimeOffset? TimeoutAt,
        DateTimeOffset? WarnAt);

    /// <summary>实时判定（薄函数：给定 <paramref name="now"/> 结果确定，不读时钟）。</summary>
    /// <param name="line">行输入。</param>
    /// <param name="totalTimeoutSeconds">该行的超时阈值（秒）；≤ 0 = 未配置。</param>
    /// <param name="warnRatio">预警比例。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    public static TimeoutState Evaluate(
        in LineTimeoutInput line,
        int totalTimeoutSeconds,
        decimal warnRatio,
        DateTimeOffset now)
    {
        if (line.IsHold)
        {
            // 等叫清零重算：已用时长归 0，不是冻结旧值（05 §4.4.1 规则 2 / M25）
            return new TimeoutState(false, false, TimeSpan.Zero, null, null);
        }

        var start = ResolveStart(in line);

        if (line.ProducedAt is { } producedAt)
        {
            // 制作完成即定格：用 ProducedSeconds 快照，缺失时按 ProducedAt − 起点退算
            var frozen = line.ProducedSeconds is { } producedSeconds
                ? TimeSpan.FromSeconds(producedSeconds)
                : NonNegative(start is { } firedAt ? producedAt - firedAt : TimeSpan.Zero);

            return Judge(frozen, start, totalTimeoutSeconds, warnRatio);
        }

        if (start is not { } startAt)
        {
            // 未起菜且未把「已下单」当起菜：未开始计时
            return new TimeoutState(false, false, TimeSpan.Zero, null, null);
        }

        return Judge(NonNegative(now - startAt), start, totalTimeoutSeconds, warnRatio);
    }

    /// <summary>
    /// 三级追溯（05 §4.4.2）：菜品 → 类别 → 门店；**空值与 0 都视为未配置**（0 不是「立刻超时」），负值同 0。
    /// </summary>
    /// <param name="itemSeconds">菜品特例（<c>DishItem.TotalTimeoutSeconds</c>，可空）。</param>
    /// <param name="typeSeconds">类别默认（<c>DishType.DefaultTotalTimeoutSeconds</c>，可空）。</param>
    /// <param name="storeSeconds">门店默认（<c>StoreConfig.DefaultTotalTimeoutSeconds</c>，必填兜底）。</param>
    /// <param name="warnRatio">预警比例（默认 <see cref="DefaultWarnRatio"/>）。</param>
    public static TimeoutThreshold Resolve(
        int? itemSeconds,
        int? typeSeconds,
        int storeSeconds,
        decimal warnRatio = DefaultWarnRatio)
    {
        if (itemSeconds is > 0)
        {
            return new TimeoutThreshold(itemSeconds.Value, TimeoutSource.Item, warnRatio);
        }

        if (typeSeconds is > 0)
        {
            return new TimeoutThreshold(typeSeconds.Value, TimeoutSource.Type, warnRatio);
        }

        return new TimeoutThreshold(storeSeconds > 0 ? storeSeconds : 0, TimeoutSource.Store, warnRatio);
    }

    private static DateTimeOffset? ResolveStart(in LineTimeoutInput line)
    {
        if (line.LastFireAt is { } lastFireAt)
        {
            return lastFireAt;
        }

        var staysUnfired = line.Stage == WorkflowStage.Pending || line.NotifyState == NotifyState.Placed;
        return line.TreatPlacedAsFired && staysUnfired ? line.OrderCreateTime : null;
    }

    private static TimeoutState Judge(
        TimeSpan elapsed,
        DateTimeOffset? start,
        int totalTimeoutSeconds,
        decimal warnRatio)
    {
        if (totalTimeoutSeconds <= 0)
        {
            return new TimeoutState(false, false, elapsed, null, null);
        }

        var timeoutSpan = TimeSpan.FromSeconds(totalTimeoutSeconds);
        var warnSpan = TimeSpan.FromSeconds((double)(totalTimeoutSeconds * warnRatio));

        return new TimeoutState(
            IsWarn: elapsed >= warnSpan,
            IsTimeout: elapsed > timeoutSpan,
            Elapsed: elapsed,
            TimeoutAt: start?.Add(timeoutSpan),
            WarnAt: start?.Add(warnSpan));
    }

    private static TimeSpan NonNegative(TimeSpan value) => value < TimeSpan.Zero ? TimeSpan.Zero : value;
}
