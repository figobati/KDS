namespace Kds.Api.Contracts;

/// <summary>
/// 聚合报表端点（<c>GET /api/Admin/Reports/Summary</c>）响应（设计 <c>docs/Design/reporting.md</c> §6.2 / §6.3）。
/// </summary>
/// <remarks>
/// <para>
/// 一份响应装下整页（B-04 日报 / B-05 区间）：KPI、对比、损耗、四榜、时段分布、餐段对比。
/// JSON 一律 PascalCase；时间 ISO 8601 带时区（秒级）；比率 0~1 四位小数（<c>Round4</c>）。
/// </para>
/// <para>
/// <c>HasData=false</c> 时 <see cref="Kpis"/> 数值全 0、金额与均值 <see langword="null"/>；
/// 前端以 <see cref="HasData"/> 判 <c>--</c>（不看数值是否为 0）。
/// </para>
/// </remarks>
/// <param name="ErrorCode">线上错误码（成功为 <c>OK</c>）。</param>
/// <param name="Range">归一化后的时间范围 token：<c>today|prev|5d|7d|30d|3m|custom</c>。</param>
/// <param name="Mode"><c>SingleDay</c> 或 <c>Range</c>（由解析后跨度派生）。</param>
/// <param name="FromDate">窗口首日（营业日，含）。</param>
/// <param name="ToDate">窗口尾日（营业日，含）。</param>
/// <param name="MealPeriod">回显归一化后的餐别枚举名（<c>Breakfast|Lunch|Dinner|LateNight|Closed</c>）或 <see langword="null"/>（全部）。</param>
/// <param name="HasData">窗口内（按当前餐别筛选后）是否存在明细（<c>Σ DetailCount &gt; 0</c>）。</param>
/// <param name="Today">当前营业日。</param>
/// <param name="PrevBusinessDate"><see cref="FromDate"/> 之前最近的营业日（无 → <see langword="null"/>）。</param>
/// <param name="CalcVersion">聚合口径版本（<c>ReportCalcVersion.Current</c>）。</param>
/// <param name="DataUpdatedAt">快照生成时刻（秒级，带偏移）；卡 8 接快照后为 slot 生成时刻，当前为请求时刻。</param>
/// <param name="Kpis">窗口 KPI 汇总。</param>
/// <param name="Comparison">对比块（固定 7 项指标）。</param>
/// <param name="Loss">损耗总览。</param>
/// <param name="Rankings">四张排行榜（退单 / 催单 / 易超时 / 热销）。</param>
/// <param name="HourDistribution">24 小时时段分布（恒 24 条，0..23 升序铺满）。</param>
/// <param name="MealPeriodComparison">餐段对比（不受 <c>mealPeriod</c> 筛选影响；无数据为空数组）。</param>
public sealed record ReportSummaryDto(
    string ErrorCode,
    string Range,
    string Mode,
    DateOnly FromDate,
    DateOnly ToDate,
    string? MealPeriod,
    bool HasData,
    DateOnly Today,
    DateOnly? PrevBusinessDate,
    int CalcVersion,
    DateTimeOffset DataUpdatedAt,
    ReportKpisDto Kpis,
    ReportComparisonDto Comparison,
    ReportLossDto Loss,
    ReportRankingsDto Rankings,
    IReadOnlyList<ReportHourPointDto> HourDistribution,
    IReadOnlyList<ReportMealPeriodPointDto> MealPeriodComparison);

/// <summary>
/// 窗口 KPI（§6.2 字段集；§5.4 可加字段直接相加，均值与分位数单独按口径重算）。
/// </summary>
/// <param name="OrderCount">订单数（<c>Σ OrderCount</c>）。</param>
/// <param name="DetailCount">明细条数（<c>Σ DetailCount</c>）。</param>
/// <param name="TotalQty">下单份数（含赠菜、含已退份数）。</param>
/// <param name="OutputQty">已出品份数。</param>
/// <param name="CancelledQty">退单份数。</param>
/// <param name="CancelledCount">退菜明细条数。</param>
/// <param name="RemindQty">催单份数（每行只计一次）。</param>
/// <param name="RemindCount">催单次数。</param>
/// <param name="TimeoutQty">超时份数。</param>
/// <param name="TimeoutCount">超时明细条数。</param>
/// <param name="VoidQty">报损份数。</param>
/// <param name="VoidCount">报损明细条数。</param>
/// <param name="GiftQty">赠菜份数。</param>
/// <param name="GiftCount">赠菜明细条数。</param>
/// <param name="GuestCount">客数合计。</param>
/// <param name="TableCount">桌台数合计。</param>
/// <param name="CancelledAmount">退菜金额合计；金额样本数 0 → <see langword="null"/>（缺失 ≠ 0）。</param>
/// <param name="VoidAmount">报损金额合计；金额样本数 0 → <see langword="null"/>。</param>
/// <param name="AvgProducedSeconds">平均出品秒数（<c>ΣSumElapsed / ΣElapsedCount</c>，加权平均）；无样本 <see langword="null"/>。</param>
/// <param name="P50ElapsedSeconds">P50 出品秒数（单日取日值 / 区间全店按直方图重算 / 区间餐别筛选 <see langword="null"/>）。</param>
/// <param name="P90ElapsedSeconds">P90 出品秒数（同 P50 口径）。</param>
/// <param name="MaxElapsedSeconds">最大出品秒数（全店窗口取最大；餐别筛选无此列 → <see langword="null"/>）。</param>
/// <param name="TimeoutRate">超时率 = <c>TimeoutQty / OutputQty</c>（4 位）。</param>
/// <param name="CancelledRate">退单率 = <c>CancelledQty / TotalQty</c>（4 位）。</param>
/// <param name="VoidRate">报损率 = <c>VoidQty / OutputQty</c>（4 位）。</param>
/// <param name="SkipDoneCount">越级完成明细条数（V1 恒 0）。</param>
/// <param name="DoneCount">完成明细条数。</param>
/// <param name="SkipDoneRate">越级完成率 = <c>DoneCount &gt; 0 ? Round4(SkipDoneCount / DoneCount) : null</c>。</param>
public sealed record ReportKpisDto(
    int OrderCount,
    int DetailCount,
    decimal TotalQty,
    decimal OutputQty,
    decimal CancelledQty,
    int CancelledCount,
    decimal RemindQty,
    int RemindCount,
    decimal TimeoutQty,
    int TimeoutCount,
    decimal VoidQty,
    int VoidCount,
    decimal GiftQty,
    int GiftCount,
    int GuestCount,
    int TableCount,
    decimal? CancelledAmount,
    decimal? VoidAmount,
    int? AvgProducedSeconds,
    int? P50ElapsedSeconds,
    int? P90ElapsedSeconds,
    int? MaxElapsedSeconds,
    decimal TimeoutRate,
    decimal CancelledRate,
    decimal VoidRate,
    int SkipDoneCount,
    int DoneCount,
    decimal? SkipDoneRate);

/// <summary>对比块（§5.3 / §6.2；<see cref="Metrics"/> 恒 7 条、顺序固定）。</summary>
/// <param name="Mode"><c>SingleDay</c> 或 <c>Range</c>。</param>
/// <param name="DivisorMode">分母模式：<c>EffectiveDays</c> / <c>FixedSeven</c>。</param>
/// <param name="CompareDivisor">实际分母：单日 = 前 7 个营业日中有数据的天数（或 7）；区间恒 1（比合计）。</param>
/// <param name="BaselineFrom">基线首日（无基线 → <see langword="null"/>）。</param>
/// <param name="BaselineTo">基线尾日（无基线 → <see langword="null"/>）。</param>
/// <param name="Comparable">是否可比（<c>!isNewStore &amp;&amp; 有基线</c>）。</param>
/// <param name="NotComparableReason"><c>NewStore</c> / <c>NoBaseline</c> / <see langword="null"/>（可比时）。</param>
/// <param name="Metrics">固定 7 项：<c>OutputQty / CancelledQty / RemindQty / TimeoutQty / VoidQty / CancelledAmount / AvgProducedSeconds</c>。</param>
public sealed record ReportComparisonDto(
    string Mode,
    string DivisorMode,
    int CompareDivisor,
    DateOnly? BaselineFrom,
    DateOnly? BaselineTo,
    bool Comparable,
    string? NotComparableReason,
    IReadOnlyList<ReportMetricDeltaDto> Metrics);

/// <summary>单项对比指标（§5.3）。</summary>
/// <param name="Metric">指标名。</param>
/// <param name="Current">当前窗口值（不可比时也给出；缺样本为 <see langword="null"/>）。</param>
/// <param name="Baseline">基线值（不可比 / 无基线 → <see langword="null"/>）。</param>
/// <param name="Delta"><c>Current − Baseline</c>（二者皆非空才有）。</param>
/// <param name="DeltaPercent"><c>(Current != null &amp;&amp; Baseline &gt; 0) ? Round4(Delta / Baseline) : null</c>。</param>
public sealed record ReportMetricDeltaDto(
    string Metric,
    decimal? Current,
    decimal? Baseline,
    decimal? Delta,
    decimal? DeltaPercent);

/// <summary>损耗总览（§6.3；<c>TotalQty = CancelledQty + VoidQty</c>；金额缺失 <c>AmountMissing=true</c>）。</summary>
/// <param name="CancelledQty">退菜份数。</param>
/// <param name="CancelledCount">退菜明细条数。</param>
/// <param name="CancelledAmount">退菜金额合计；无金额样本 <see langword="null"/>。</param>
/// <param name="VoidQty">报损份数。</param>
/// <param name="VoidCount">报损明细条数。</param>
/// <param name="VoidAmount">报损金额合计；无金额样本 <see langword="null"/>。</param>
/// <param name="TotalQty">损耗合计份数 = <c>CancelledQty + VoidQty</c>。</param>
/// <param name="TotalCount">损耗合计条数 = <c>CancelledCount + VoidCount</c>。</param>
/// <param name="TotalAmount">损耗合计金额（<c>AmountMissing</c> 或两金额皆空 → <see langword="null"/>）。</param>
/// <param name="AmountMissing">存在退菜/报损份数但缺金额样本（前端显示「—」并提示）。</param>
public sealed record ReportLossDto(
    decimal CancelledQty,
    int CancelledCount,
    decimal? CancelledAmount,
    decimal VoidQty,
    int VoidCount,
    decimal? VoidAmount,
    decimal TotalQty,
    int TotalCount,
    decimal? TotalAmount,
    bool AmountMissing);

/// <summary>四张排行榜容器（<c>Rankings.{Cancelled,Remind,Timeout,Hot}</c>）。</summary>
/// <param name="Cancelled">退单菜品 TOP10。</param>
/// <param name="Remind">催单菜品 TOP10。</param>
/// <param name="Timeout">易超时菜品 TOP10。</param>
/// <param name="Hot">热销菜品 TOP10。</param>
public sealed record ReportRankingsDto(
    ReportRankingDto Cancelled,
    ReportRankingDto Remind,
    ReportRankingDto Timeout,
    ReportRankingDto Hot);

/// <summary>单张排行榜（§6.3：<see cref="Total"/> = 全店总份数，不是 TOP10 之和）。</summary>
/// <param name="Total">分母：窗口切片对应指标总份数（<c>CancelledQty / RemindQty / TimeoutQty / OutputQty</c>）。</param>
/// <param name="Items">降序前 10（同值按 <c>DishItemId</c> ordinal 升序）；不足 10 条有多少给多少；无数据为空数组。</param>
public sealed record ReportRankingDto(
    decimal Total,
    IReadOnlyList<ReportRankingItemDto> Items);

/// <summary>排行榜条目。</summary>
/// <param name="Rank">排名 1..N。</param>
/// <param name="DishItemId">品项主键（<c>DimKey</c> 前半段）。</param>
/// <param name="DishName">品项名称快照（<c>DimNameSnapshot</c>；空 → <see langword="null"/>）。</param>
/// <param name="Qty">该品项的指标份数。</param>
/// <param name="Share"><c>Total &gt; 0 ? Round4(Qty / Total) : null</c>。</param>
public sealed record ReportRankingItemDto(
    int Rank,
    string DishItemId,
    string? DishName,
    decimal Qty,
    decimal? Share);

/// <summary>时段分布点（<c>HourDistribution[]</c>，恒 24 条，0..23 升序）。</summary>
/// <param name="Hour">本地小时（0..23）。</param>
/// <param name="OrderCount">该小时订单数。</param>
/// <param name="DetailCount">该小时明细条数。</param>
/// <param name="TotalQty">该小时下单份数。</param>
/// <param name="OutputQty">该小时出品份数。</param>
/// <param name="CancelledQty">该小时退单份数。</param>
/// <param name="RemindQty">该小时催单份数。</param>
/// <param name="TimeoutQty">该小时超时份数。</param>
/// <param name="VoidQty">该小时报损份数。</param>
public sealed record ReportHourPointDto(
    int Hour,
    int OrderCount,
    int DetailCount,
    decimal TotalQty,
    decimal OutputQty,
    decimal CancelledQty,
    decimal RemindQty,
    decimal TimeoutQty,
    decimal VoidQty);

/// <summary>餐段对比点（<c>MealPeriodComparison[]</c>；不受 <c>mealPeriod</c> 筛选影响）。</summary>
/// <param name="MealPeriod">餐段名：<c>Breakfast|Lunch|Dinner|LateNight|Closed|Unspecified</c>。</param>
/// <param name="OrderCount">该餐段订单数。</param>
/// <param name="DetailCount">该餐段明细条数。</param>
/// <param name="TotalQty">该餐段下单份数。</param>
/// <param name="OutputQty">该餐段出品份数。</param>
/// <param name="CancelledQty">该餐段退单份数。</param>
/// <param name="RemindQty">该餐段催单份数。</param>
/// <param name="TimeoutQty">该餐段超时份数。</param>
/// <param name="VoidQty">该餐段报损份数。</param>
/// <param name="OutputShare">出品占比 = <c>OutputQty / Σ窗口全餐段 OutputQty</c>（分母 0 → <see langword="null"/>）。</param>
/// <param name="BaselineOutputQty">基线出品份数（单日 ÷ 分母 / 区间合计；不可比 → <see langword="null"/>）。</param>
/// <param name="OutputDeltaPercent">出品变化率（可比的且基线 &gt; 0 时 <c>Round4((Current − Baseline) / Baseline)</c>，否则 <see langword="null"/>）。</param>
public sealed record ReportMealPeriodPointDto(
    string MealPeriod,
    int OrderCount,
    int DetailCount,
    decimal TotalQty,
    decimal OutputQty,
    decimal CancelledQty,
    decimal RemindQty,
    decimal TimeoutQty,
    decimal VoidQty,
    decimal? OutputShare,
    decimal? BaselineOutputQty,
    decimal? OutputDeltaPercent);

/// <summary>
/// 明细报表端点（<c>GET /api/Admin/Reports/Details</c>，<c>export</c> 缺省）响应（设计
/// <c>docs/Design/reporting.md</c> §7.2）。JSON 一律 PascalCase；时间 ISO 8601 带偏移（秒级）。
/// </summary>
/// <param name="ErrorCode">线上错误码（成功为 <c>OK</c>）。</param>
/// <param name="Type">归一化后的类型：<c>Cancel|Remind|Timeout|Void|All</c>。</param>
/// <param name="FromDate">解析后的窗口首日（含）。</param>
/// <param name="ToDate">解析后的窗口尾日（含）。</param>
/// <param name="MealPeriod">回显归一化后的餐别枚举名或 <see langword="null"/>（全部）。</param>
/// <param name="Keyword">回显 Trim 后的关键字或 <see langword="null"/>。</param>
/// <param name="Page">夹取后的页码（≥1）。</param>
/// <param name="PageSize">夹取后的每页条数（1..200）。</param>
/// <param name="Total">筛选条件下总行数（<c>COUNT(*)</c>，与 <c>page</c> 无关）。</param>
/// <param name="DataUpdatedAt">数据生成时刻（秒级，带偏移）。</param>
/// <param name="Coverage">覆盖范围（跨归档夹取时 <c>Partial=true</c>）。</param>
/// <param name="Summary">全量筛选的 COUNT/SUM（不是当前页之和，不随页变）。</param>
/// <param name="Rows">当前页（<c>Total=0</c> 或 <c>page</c> 超末页 → 空数组）。</param>
public sealed record ReportDetailPageDto(
    string ErrorCode,
    string Type,
    DateOnly FromDate,
    DateOnly ToDate,
    string? MealPeriod,
    string? Keyword,
    int Page,
    int PageSize,
    int Total,
    DateTimeOffset DataUpdatedAt,
    ReportCoverageDto Coverage,
    ReportDetailSummaryDto Summary,
    IReadOnlyList<ReportDetailRowDto> Rows);

/// <summary>
/// 明细查询覆盖范围（§7.2 / §7.6）。本期归档卷未实现：存在归档段 → 夹取主库段 +
/// <see cref="Partial"/>=<see langword="true"/> + <see cref="Notice"/>=<c>ArchiveUnavailable</c>，仍 200。
/// </summary>
/// <param name="MainFrom">主库段首日（无主库覆盖 → <see langword="null"/>）。</param>
/// <param name="MainTo">主库段尾日（无主库覆盖 → <see langword="null"/>）。</param>
/// <param name="ArchiveFrom">归档段首日（本期恒 <see langword="null"/>）。</param>
/// <param name="ArchiveTo">归档段尾日（本期恒 <see langword="null"/>）。</param>
/// <param name="Partial">是否存在未覆盖区间（前端必须渲染黄条提示）。</param>
/// <param name="UncoveredFrom">未覆盖区间首日（无未覆盖 → <see langword="null"/>）。</param>
/// <param name="UncoveredTo">未覆盖区间尾日（无未覆盖 → <see langword="null"/>）。</param>
/// <param name="Notice">提示码：<c>ArchiveUnavailable</c>（本期）/ <c>ArchiveVolumeMissing</c> / <c>ArchiveVolumeCorrupted</c>（阶段⑥）或 <see langword="null"/>。</param>
public sealed record ReportCoverageDto(
    DateOnly? MainFrom,
    DateOnly? MainTo,
    DateOnly? ArchiveFrom,
    DateOnly? ArchiveTo,
    bool Partial,
    DateOnly? UncoveredFrom,
    DateOnly? UncoveredTo,
    string? Notice);

/// <summary>明细 <c>Summary</c>（§7.4；全量筛选，不随页变）。</summary>
/// <param name="Count">全量筛选行数（= <c>Total</c>）。</param>
/// <param name="Qty">全量筛选份数合计（按 type 口径：Cancel→<c>Σ CancelledQty</c>、Remind/All→<c>Σ Qty</c>、Timeout→<c>Σ(Qty−CancelledQty)</c>、Void→<c>Σ VoidQty</c>）。</param>
/// <param name="Amount">全量筛选金额合计（金额样本数 0 → <see langword="null"/>，缺失 ≠ 0）。</param>
/// <param name="AmountCount">金额样本行数（<c>&lt; Count</c> 表示部分行缺金额）。</param>
public sealed record ReportDetailSummaryDto(
    int Count,
    decimal Qty,
    decimal? Amount,
    int AmountCount);

/// <summary>明细行（§7.2；缺失字段为 <see langword="null"/>，不写 0 占位）。</summary>
/// <param name="Seq">跨页连续序号 <c>(Page−1)×PageSize + i + 1</c>（CSV 为 1..Total）。</param>
/// <param name="DetailId">明细主键。</param>
/// <param name="OrderId">订单主键。</param>
/// <param name="PosOrderNo">POS 单号。</param>
/// <param name="LineNo">POS 行号。</param>
/// <param name="BusinessDate">营业日。</param>
/// <param name="TableNo">台号。</param>
/// <param name="WaiterName">服务员。</param>
/// <param name="DishName">菜品名。</param>
/// <param name="IsGift">是否赠菜。</param>
/// <param name="Qty">下单份数（部分退菜不折算）。</param>
/// <param name="UnitPrice">单价（缺失 → <see langword="null"/>）。</param>
/// <param name="Amount">小计（缺失 → <see langword="null"/>）。</param>
/// <param name="OrderCreateTime">下单时间。</param>
/// <param name="MealPeriod">餐别枚举名（未配置 → <see langword="null"/>）。</param>
/// <param name="Stage">工序（主状态 <c>WorkflowStage</c> 名：<c>Pending|Prep|Cook|Expo|Done|Cancelled|Void|Closed</c>）。</param>
/// <param name="ProducedAt">制作完成时间。</param>
/// <param name="ProducedSeconds">出品耗时秒数。</param>
/// <param name="TotalTimeoutSeconds">超时阈值秒数。</param>
/// <param name="IsTimeout">是否超时。</param>
/// <param name="TimeoutSeconds">超时秒数（未超时 → <see langword="null"/>）。</param>
/// <param name="CancelledQty">退菜份数。</param>
/// <param name="CancelAt">退菜时间。</param>
/// <param name="CancelBy">退菜人（合成值原样，如 <c>PosEvent:Item.Remove</c>）。</param>
/// <param name="CancelReason">退菜原因。</param>
/// <param name="RemindCount">催单次数（累计值）。</param>
/// <param name="RemindAt">最近催单时间。</param>
/// <param name="RemindBy">催单人。</param>
/// <param name="VoidQty">报损份数。</param>
/// <param name="VoidReasonCode">报损原因数字码（<see langword="null"/> = 待归因；CSV 回本地化文案）。</param>
/// <param name="VoidRemark">报损备注。</param>
/// <param name="VoidAt">报损时间。</param>
/// <param name="VoidBy">报损人。</param>
/// <param name="ElapsedSeconds">按 type 的时长秒数：Cancel=(CancelAt−OrderCreateTime)、Remind=(RemindAt−OrderCreateTime)、Timeout=TimeoutSeconds、Void/All=ProducedSeconds。</param>
/// <param name="Source">数据源段：<c>Main</c>（本期恒 <c>Main</c>；归档实现后为 <c>Archive</c>）。</param>
public sealed record ReportDetailRowDto(
    int Seq,
    Guid DetailId,
    Guid OrderId,
    string PosOrderNo,
    int LineNo,
    DateOnly BusinessDate,
    string? TableNo,
    string? WaiterName,
    string DishName,
    bool IsGift,
    decimal Qty,
    decimal? UnitPrice,
    decimal? Amount,
    DateTimeOffset? OrderCreateTime,
    string? MealPeriod,
    string? Stage,
    DateTimeOffset? ProducedAt,
    int? ProducedSeconds,
    int TotalTimeoutSeconds,
    bool IsTimeout,
    int? TimeoutSeconds,
    decimal CancelledQty,
    DateTimeOffset? CancelAt,
    string? CancelBy,
    string? CancelReason,
    int RemindCount,
    DateTimeOffset? RemindAt,
    string? RemindBy,
    decimal VoidQty,
    int? VoidReasonCode,
    string? VoidRemark,
    DateTimeOffset? VoidAt,
    string? VoidBy,
    int? ElapsedSeconds,
    string Source);
