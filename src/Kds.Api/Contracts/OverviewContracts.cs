namespace Kds.Api.Contracts;

/// <summary>
/// 概览看板 B-03 响应（<c>GET /api/Admin/overview</c>）：走 L3 汇总表（<c>DailyStoreStat</c> / <c>DailyDimStat</c>），
/// 毫秒级、与明细是否已归档无关（PRD 10 §13.6.7 / PRD UI 清单 §4.2）。
/// </summary>
/// <remarks>
/// <para>
/// <b>KPI 口径（PRD 10 §13.6.7 / PRD 03 §2.17.3）</b>：
/// <see cref="TimeoutCount"/> / <see cref="CancelledCount"/> / <see cref="VoidCount"/> 均为**份数**（不是条数）；
/// <see cref="AvgProducedSeconds"/> = <c>ΣSumElapsedSeconds / ΣElapsedCount</c>（加权平均，起菜→制作完成），
/// 不是「日均再平均」。
/// </para>
/// <para>
/// <see cref="Range"/> 是前端选择的时间控件 token（<c>today|5d|7d|30d|3m</c>），
/// 界面上不得出现「营业日 / 营业月」字样（PRD 10 §13.6.8 ①）——后台一律按营业日筛选。
/// </para>
/// </remarks>
/// <param name="ErrorCode">线上错误码（成功为 <c>OK</c>）。</param>
/// <param name="Range">归一化后的时间范围 token：<c>today</c> / <c>5d</c> / <c>7d</c> / <c>30d</c> / <c>3m</c>。</param>
/// <param name="FromDate">起始营业日（含）。</param>
/// <param name="ToDate">结束营业日（含）；「今日」时等于当前营业日。</param>
/// <param name="HasData">所选范围内是否存在 L3 汇总行（无数据时界面显示 <c>--</c>，PRD 10 §13.6.8 ④）。</param>
/// <param name="PendingCount">待制作：当前在制行的剩余份数合计（内存投影实时值，0 查明细）。</param>
/// <param name="AvgProducedSeconds">平均出品：总出品时长（起菜 <c>LastFireAt</c> → 制作完成 <c>ProducedAt</c>）加权平均秒数；无样本为 <see langword="null"/>。</param>
/// <param name="TimeoutCount">超时数（份数）：<c>Σ TimeoutQty</c>。</param>
/// <param name="TimeoutRate">超时率 = <c>Σ TimeoutQty / Σ OutputQty</c>（0~1）。</param>
/// <param name="CancelledCount">退单数（份数）：<c>Σ CancelledQty</c>。</param>
/// <param name="CancelledRate">退单率 = <c>Σ CancelledQty / Σ TotalQty</c>（0~1）。</param>
/// <param name="VoidCount">报损数（份数）：<c>Σ VoidQty</c>（PRD 03 §2.17.3 KPI 口径）。</param>
/// <param name="VoidRate">报损率 = <c>Σ VoidQty / Σ OutputQty</c>（0~1）。</param>
/// <param name="VoidAmount">报损金额合计（依赖 POS 推送 <c>Amount</c>；缺失为 0）。</param>
/// <param name="ProducedTrend">近 7 个营业日的出品趋势（止于 <see cref="ToDate"/>，无数据日补 0）。</param>
/// <param name="StationLoad">所选日期各档口负荷百分比（<c>DailyDimStat.Dimension = Station</c>）。</param>
/// <param name="Alerts">异常提醒（固定 6 项，count 为 0 表示正常；第 6 项 <c>RoutingSelfCheckErrors</c> 读最近一次路由快照的 Error 条数）。</param>
/// <param name="Comparison">对比口径（单日比前 7 日均值 / 区间比上一等长周期；分母取 <c>CompareDivisorMode</c>）。</param>
/// <param name="UpdatedAt">数据更新时间（ISO 8601 带时区；前端显示 <c>数据更新于 HH:MM:SS</c>）。</param>
public sealed record OverviewDto(
    string ErrorCode,
    string Range,
    DateOnly FromDate,
    DateOnly ToDate,
    bool HasData,
    decimal PendingCount,
    int? AvgProducedSeconds,
    decimal TimeoutCount,
    decimal TimeoutRate,
    decimal CancelledCount,
    decimal CancelledRate,
    decimal VoidCount,
    decimal VoidRate,
    decimal VoidAmount,
    IReadOnlyList<ProducedTrendPointDto> ProducedTrend,
    IReadOnlyList<StationLoadDto> StationLoad,
    IReadOnlyList<OverviewAlertDto> Alerts,
    OverviewComparisonDto Comparison,
    DateTimeOffset UpdatedAt);

/// <summary>出品趋势点（近 7 个营业日；每日出品数 = <c>OutputQty</c>，平均时长 = 加权平均总出品时长）。</summary>
/// <param name="Date">营业日。</param>
/// <param name="ProducedQty">已出品份数（<c>DailyStoreStat.OutputQty</c>）。</param>
/// <param name="AvgProducedSeconds">当日平均出品时长（秒）；无样本为 <see langword="null"/>。</param>
public sealed record ProducedTrendPointDto(
    DateOnly Date,
    decimal ProducedQty,
    int? AvgProducedSeconds);

/// <summary>档口负荷条目（今日横条）。</summary>
/// <param name="StationId">档口主键（<c>DailyDimStat.DimKey</c>）。</param>
/// <param name="StationName">档口名称快照（<c>DimNameSnapshot</c>，为空回落主键）。</param>
/// <param name="OutputQty">该档口出品份数。</param>
/// <param name="LoadPercent">负荷百分比（0~100，保留 1 位小数）= 本档口产出 ÷ 全部档口产出合计。</param>
public sealed record StationLoadDto(
    string StationId,
    string StationName,
    decimal OutputQty,
    decimal LoadPercent);

/// <summary>异常提醒条目。</summary>
/// <param name="Type">
/// 类型（固定 6 种，只增不改）：<c>CrossDayOpen</c>（跨日未完成）/ <c>SoldOutPending</c>（沽清待确认）/
/// <c>PrintBacklog</c>（打印积压）/ <c>ArchiveFailed</c>（归档失败）/ <c>OutboxDeadLetter</c>（Outbox 死信）/
/// <c>RoutingSelfCheckErrors</c>（路由自检错误：最近一次路由快照 Findings 中 Level == Error 条数，未建快照为 0）。
/// </param>
/// <param name="Count">当前条数。</param>
public sealed record OverviewAlertDto(
    string Type,
    int Count);

/// <summary>
/// 概览对比块（PRD 10 §13.6.8 ②）：
/// 单日（<c>today</c> / 自选单日）比「前 7 个营业日日均」，区间比「上一等长营业日区间的合计」。
/// </summary>
/// <param name="Mode"><c>SingleDay</c> 或 <c>Range</c>。</param>
/// <param name="DivisorMode">分母模式：<c>EffectiveDays</c>（前 7 日中实际有数据的天数）/ <c>FixedSeven</c>（固定 7）。</param>
/// <param name="Divisor">
/// 实际使用的分母：单日 = 前 7 日中有数据的天数（<c>EffectiveDays</c>）或 7（<c>FixedSeven</c>）；
/// 区间 = 上一等长区间的天数 N（区间模式比较合计，不除）。
/// </param>
/// <param name="Metrics">四项可比指标的当前值 / 基准值 / 变化率。</param>
public sealed record OverviewComparisonDto(
    string Mode,
    string DivisorMode,
    int Divisor,
    IReadOnlyList<MetricComparisonDto> Metrics);

/// <summary>单项指标对比。</summary>
/// <param name="Metric">指标键：<c>AvgProducedSeconds</c> / <c>TimeoutCount</c> / <c>CancelledCount</c> / <c>VoidCount</c>。</param>
/// <param name="Current">当前值（无数据为 <see langword="null"/>）。</param>
/// <param name="Baseline">对比基准值（无历史 / 新店不足 3 天为 <see langword="null"/>）。</param>
/// <param name="DeltaRate">变化率 = (Current - Baseline) / Baseline；基准为 0 或缺失时为 <see langword="null"/>。</param>
public sealed record MetricComparisonDto(
    string Metric,
    decimal? Current,
    decimal? Baseline,
    decimal? DeltaRate);
