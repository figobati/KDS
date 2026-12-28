namespace Kds.Api.Reporting;

using System.Globalization;
using System.Text.Json;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// 报表聚合口径版本（设计 <c>docs/Design/reporting.md</c> §3.1 <c>CalcVersion</c>）。
/// 口径变更 → <see cref="Current"/> 递增 → T5 回填据此发现旧行并重算（保留 <c>Uid</c>）。
/// </summary>
public static class ReportCalcVersion
{
    /// <summary>
    /// 当前口径版本。v1 = 首版（<c>DoneCount</c> / <c>CancelledAmountCount</c> / <c>VoidAmountCount</c> / <c>P50ElapsedSeconds</c>）；
    /// v2 = 跨日计数产出（<c>CrossDayOpenCount</c> / <c>CrossDayClosedCount</c>，设计 <c>docs/Design/archive-businessday-logs.md</c> §9.8 C11）。
    /// </summary>
    public const int Current = 2;
}

/// <summary>
/// 报表 L3 聚合的唯一口径函数（设计 <c>docs/Design/reporting.md</c> §3.1 / §3.2 / §4.2）。
/// <para>
/// <b>纯函数</b>：不读库、不读时钟（时刻走 <see cref="ReportDayInput.BuiltAt"/>）、不生成随机数
/// （<c>Uid</c> 一律留 <see cref="Guid.Empty"/>，由 <c>ReportAggregator</c> 落库时填）。
/// </para>
/// <para>
/// 输入顺序无关：所有维度先分桶再累加，最终按「维度序号（1→10）→ <c>DimKey</c> 序」输出；
/// 同一输入两次调用结果逐字段相等（快照比对 / 幂等测试可逐字段断言）。
/// </para>
/// </summary>
public static class ReportStatBuilder
{
    public const int CalcVersion = ReportCalcVersion.Current;

    /// <summary>跨日清理原因：自动清理（设计 §9.8）。</summary>
    private const string ClosedReasonCrossDayAutoClose = "CrossDayAutoClose";

    /// <summary>跨日清理原因：手工清理（设计 §9.8）。</summary>
    private const string ClosedReasonCrossDayManual = "CrossDayManual";

    /// <summary>从一天的明细事实算一次：DailyStoreStat + DailyDimStat（与落库行同构，字段逐一对齐 §3.1/§3.2）。</summary>
    public static ReportDayStat Build(ReportDayInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var details = input.Details;
        var orders = input.Orders;
        var stageLogs = input.StageLogs;

        // ── 全店（§3.1）：R 的一次行扫描 ─────────────────────────────────────────
        var storeAcc = new Bucket();
        foreach (var row in details)
        {
            storeAcc.Add(row);
        }

        var guestCount = 0;
        foreach (var order in orders)
        {
            guestCount += order.GuestCount ?? 0;
        }

        var store = new DailyStoreStat
        {
            Uid = Guid.Empty,
            StoreId = input.StoreId,
            StatDate = input.StatDate,
            OrderCount = orders.Count,
            DetailCount = storeAcc.DetailCount,
            TotalQty = storeAcc.TotalQty,
            OutputQty = storeAcc.OutputQty,
            CancelledCount = storeAcc.CancelledCount,
            CancelledQty = storeAcc.CancelledQty,
            CancelledAmount = storeAcc.CancelledAmount,
            CancelledAmountCount = storeAcc.CancelledAmountCount,
            RemindCount = storeAcc.RemindCount,
            RemindQty = storeAcc.RemindQty,
            GiftCount = storeAcc.GiftCount,
            GiftQty = storeAcc.GiftQty,
            GuestCount = guestCount,
            TableCount = storeAcc.TableCount,
            AvgElapsedSeconds = storeAcc.AvgElapsedSecondsOrZero(),
            SumElapsedSeconds = storeAcc.SumElapsedSeconds,
            ElapsedCount = storeAcc.ElapsedCount,
            P50ElapsedSeconds = storeAcc.Percentile50(),
            P90ElapsedSeconds = storeAcc.Percentile90(),
            MaxElapsedSeconds = storeAcc.MaxElapsedSeconds,
            ElapsedBuckets = storeAcc.ElapsedBucketsJson(),
            TimeoutCount = storeAcc.TimeoutCount,
            TimeoutQty = storeAcc.TimeoutQty,
            TimeoutRate = storeAcc.TimeoutRate(),
            SumWaitBeforeBumpSeconds = null,   // C17：不产出
            SkipDoneCount = storeAcc.SkipDoneCount,
            VoidCount = storeAcc.VoidCount,
            VoidQty = storeAcc.VoidQty,
            VoidAmount = storeAcc.VoidAmount,
            VoidAmountCount = storeAcc.VoidAmountCount,
            UndoCount = 0,                     // C17：不产出（恒 0）
            UndoRate = 0m,                     // C17：不产出（恒 0）
            CrossDayOpenCount = storeAcc.CrossDayOpenCount,     // 卡9 / §9.8：仍挂着的跨日明细数（只落 L3）
            CrossDayClosedCount = storeAcc.CrossDayClosedCount, // 卡9 / §9.8：被跨日清理的明细数（只落 L3）
            HqUploadedAt = null,               // 新行 null；已有行由 Aggregator 保留旧值
            DoneCount = storeAcc.DoneCount,
            CreatedAt = input.BuiltAt,         // TruncateToSeconds 由调用方完成；Builder 原样写入
            CalcVersion = CalcVersion,
        };

        // ── 维度（§3.2）：同一组字段算子，只是「先按维度分桶再累加」 ─────────────────
        var buckets = CreateDimensionBuckets();

        foreach (var row in details)
        {
            var mealPeriod = MealPeriodKey(row.MealPeriod);
            var hour = HourKey(row.OrderCreateLocalHour);
            var area = AreaKey(input.AreaNames, row.OrderId, row.TableId);

            Accumulate(buckets[DimensionOrderType], row.OrderType.ToString(), fixedName: null, row);
            Accumulate(buckets[DimensionMealPeriod], mealPeriod, fixedName: null, row);
            Accumulate(buckets[DimensionArea], area, fixedName: area, row);
            Accumulate(buckets[DimensionHour], hour, fixedName: null, row);
            Accumulate(buckets[DimensionHourMealPeriod], hour + "#" + mealPeriod, fixedName: null, row);

            if (row.DishItemId is { } dishItemId)
            {
                var dishKey = dishItemId.ToString("D");
                AccumulateDish(buckets[DimensionItem], dishKey, dishItemId, row);
                AccumulateDish(buckets[DimensionItemMealPeriod], dishKey + "#" + mealPeriod, dishItemId, row);
            }
        }

        // 档口系维度（Station / StationStage / ItemStation）：行归属来自 S（StageLog），指标取对应明细行的行级口径。
        // C16：同一明细经过 2 个档口 → 两个档口各得一份（「档口负荷 = 产出占比」）；
        // 同一桶内同一明细只计一次（同档口多阶段也只是一份产出），保证「输入顺序无关」与明细级语义。
        var detailById = new Dictionary<Guid, ReportDetailFact>(details.Count);
        foreach (var row in details)
        {
            detailById[row.DetailId] = row;
        }

        var seenStation = new HashSet<(string Key, Guid DetailId)>();
        var seenStationStage = new HashSet<(string Key, Guid DetailId)>();
        var seenItemStation = new HashSet<(string Key, Guid DetailId)>();

        foreach (var log in stageLogs)
        {
            if (log.StationId is not { } stationId || stationId == Guid.Empty)
            {
                continue;
            }

            if (!detailById.TryGetValue(log.DetailId, out var row))
            {
                continue;
            }

            var stationKey = stationId.ToString("D");
            var stationName = input.StationNames.TryGetValue(stationId, out var name) && !string.IsNullOrWhiteSpace(name)
                ? name
                : null;

            if (seenStation.Add((stationKey, row.DetailId)))
            {
                Accumulate(buckets[DimensionStation], stationKey, stationName, row);
            }

            var stationStageKey = stationKey + "#" + log.Stage;
            if (seenStationStage.Add((stationStageKey, row.DetailId)))
            {
                Accumulate(buckets[DimensionStationStage], stationStageKey, stationName, row);
            }

            if (row.DishItemId is { } stationDishId)
            {
                var itemStationKey = stationDishId.ToString("D") + "#" + stationKey;
                if (seenItemStation.Add((itemStationKey, row.DetailId)))
                {
                    AccumulateDish(buckets[DimensionItemStation], itemStationKey, stationDishId, row);
                }
            }
        }

        // ── 输出：维度序号（1→10）再 DimKey 序（Ordinal）────────────────────────
        var dimStats = new List<DailyDimStat>();
        foreach (var dimension in DimensionOrderList)
        {
            var byKey = buckets[dimension];
            if (byKey.Count == 0)
            {
                continue;   // 空维度不写行
            }

            var keys = new List<string>(byKey.Keys);
            keys.Sort(StringComparer.Ordinal);

            foreach (var dimKey in keys)
            {
                var acc = byKey[dimKey];
                dimStats.Add(ToDimStat(input, dimension, dimKey, ResolveName(acc, input.DishNames), acc.Bucket));
            }
        }

        return new ReportDayStat(store, dimStats);
    }

    // ── 常量 ───────────────────────────────────────────────────────────────────

    private const string DimensionStation = "Station";
    private const string DimensionStationStage = "StationStage";
    private const string DimensionItem = "Item";
    private const string DimensionItemStation = "ItemStation";
    private const string DimensionOrderType = "OrderType";
    private const string DimensionMealPeriod = "MealPeriod";
    private const string DimensionArea = "Area";
    private const string DimensionHour = "Hour";
    private const string DimensionItemMealPeriod = "ItemMealPeriod";
    private const string DimensionHourMealPeriod = "HourMealPeriod";
    private const string Unspecified = "Unspecified";

    /// <summary>维度序号（§3.2 表 1→10）——输出行序的唯一真值。</summary>
    private static readonly string[] DimensionOrderList =
    [
        DimensionStation,
        DimensionStationStage,
        DimensionItem,
        DimensionItemStation,
        DimensionOrderType,
        DimensionMealPeriod,
        DimensionArea,
        DimensionHour,
        DimensionItemMealPeriod,
        DimensionHourMealPeriod,
    ];

    // ── 维度辅助 ───────────────────────────────────────────────────────────────

    private sealed class DimAccumulator
    {
        public Bucket Bucket { get; } = new();

        /// <summary>固定快照名（档口名 / 区域名 = DimKey）；<see langword="null"/> 表示无名称或走品名解析。</summary>
        public string? Name { get; init; }

        /// <summary>非空表示该桶快照名 = <c>DishItem.ItemName</c>（缺 → 该组按 DetailId 升序首行 <c>DishName</c>）。</summary>
        public Guid? DishItemId { get; set; }

        public Guid? FallbackDetailId { get; set; }

        public string? FallbackDishName { get; set; }
    }

    private static Dictionary<string, Dictionary<string, DimAccumulator>> CreateDimensionBuckets()
    {
        var map = new Dictionary<string, Dictionary<string, DimAccumulator>>(StringComparer.Ordinal);
        foreach (var dimension in DimensionOrderList)
        {
            map[dimension] = new Dictionary<string, DimAccumulator>(StringComparer.Ordinal);
        }

        return map;
    }

    private static void Accumulate(
        Dictionary<string, DimAccumulator> buckets,
        string key,
        string? fixedName,
        ReportDetailFact row)
    {
        if (!buckets.TryGetValue(key, out var acc))
        {
            acc = new DimAccumulator { Name = fixedName };
            buckets.Add(key, acc);
        }

        acc.Bucket.Add(row);
    }

    private static void AccumulateDish(
        Dictionary<string, DimAccumulator> buckets,
        string key,
        Guid dishItemId,
        ReportDetailFact row)
    {
        if (!buckets.TryGetValue(key, out var acc))
        {
            acc = new DimAccumulator { DishItemId = dishItemId };
            buckets.Add(key, acc);
        }

        acc.Bucket.Add(row);

        // 兜底 DishName 取「该组按 DetailId 升序首行」——输入顺序无关的确定性选择
        if (acc.FallbackDetailId is null || row.DetailId.CompareTo(acc.FallbackDetailId.Value) < 0)
        {
            acc.FallbackDetailId = row.DetailId;
            acc.FallbackDishName = row.DishName;
        }
    }

    private static string? ResolveName(DimAccumulator acc, IReadOnlyDictionary<Guid, string> dishNames)
    {
        if (acc.DishItemId is not { } dishItemId)
        {
            return acc.Name;
        }

        if (dishNames.TryGetValue(dishItemId, out var itemName) && !string.IsNullOrWhiteSpace(itemName))
        {
            return itemName;
        }

        return acc.FallbackDishName;
    }

    private static DailyDimStat ToDimStat(ReportDayInput input, string dimension, string dimKey, string? name, Bucket b) =>
        new()
        {
            Uid = Guid.Empty,
            StoreId = input.StoreId,
            StatDate = input.StatDate,
            Dimension = dimension,
            DimKey = dimKey,
            DimNameSnapshot = name,
            OrderCount = b.DistinctOrderCount,
            DetailCount = b.DetailCount,
            TotalQty = b.TotalQty,
            OutputQty = b.OutputQty,
            CancelledQty = b.CancelledQty,
            CancelledCount = b.CancelledCount,
            CancelledAmount = b.CancelledAmount,
            CancelledAmountCount = b.CancelledAmountCount,
            RemindCount = b.RemindCount,
            RemindQty = b.RemindQty,
            TimeoutQty = b.TimeoutQty,
            TimeoutCount = b.TimeoutCount,
            VoidQty = b.VoidQty,
            VoidAmount = b.VoidAmount,
            VoidAmountCount = b.VoidAmountCount,
            GiftCount = b.GiftCount,
            GiftQty = b.GiftQty,
            SumElapsedSeconds = b.SumElapsedSeconds,
            ElapsedCount = b.ElapsedCount,
            AvgElapsedSeconds = b.AvgElapsedSecondsOrNull(),
            P50ElapsedSeconds = b.Percentile50(),
            P90ElapsedSeconds = b.Percentile90(),
            DoneCount = b.DoneCount,
            HqUploadedAt = null,
            CreatedAt = input.BuiltAt,
            CalcVersion = CalcVersion,
        };

    private static string MealPeriodKey(MealPeriod? mealPeriod) =>
        mealPeriod is { } value ? value.ToString() : Unspecified;

    private static string HourKey(int orderCreateLocalHour)
    {
        var normalized = ((orderCreateLocalHour % 24) + 24) % 24;   // 00..23；越界脏数据按 24 取模
        return normalized.ToString("00", CultureInfo.InvariantCulture);
    }

    private static string AreaKey(
        IReadOnlyDictionary<(Guid OrderId, Guid TableId), string?> areaNames,
        Guid orderId,
        Guid tableId)
    {
        if (areaNames.TryGetValue((orderId, tableId), out var area) && !string.IsNullOrWhiteSpace(area))
        {
            return area;
        }

        return Unspecified;
    }

    // ── 行级累加器（§3.1 的唯一字段算子；全店与维度共用）───────────────────────

    private sealed class Bucket
    {
        private const int ElapsedBucketCount = 12;

        /// <summary>12 桶上界（左闭右开；第 12 桶无上界），§3.1 唯一真值。</summary>
        private static readonly int[] ElapsedUpperBounds = [120, 300, 480, 600, 900, 1200, 1500, 1800, 2700, 3600, 5400];

        private readonly HashSet<Guid> _orderIds = [];
        private readonly HashSet<Guid> _tableIds = [];
        private readonly List<int> _elapsedSamples = [];
        private readonly int[] _elapsedBuckets = new int[ElapsedBucketCount];

        public int DistinctOrderCount => _orderIds.Count;

        public int TableCount => _tableIds.Count;

        public int DetailCount { get; private set; }

        public decimal TotalQty { get; private set; }

        public decimal OutputQty { get; private set; }

        public int CancelledCount { get; private set; }

        public decimal CancelledQty { get; private set; }

        public decimal CancelledAmount { get; private set; }

        public int CancelledAmountCount { get; private set; }

        public int RemindCount { get; private set; }

        public decimal RemindQty { get; private set; }

        public int GiftCount { get; private set; }

        public decimal GiftQty { get; private set; }

        public long SumElapsedSeconds { get; private set; }

        public int ElapsedCount { get; private set; }

        public int? MaxElapsedSeconds { get; private set; }

        public int TimeoutCount { get; private set; }

        public decimal TimeoutQty { get; private set; }

        public int DoneCount { get; private set; }

        public int CrossDayOpenCount { get; private set; }

        public int CrossDayClosedCount { get; private set; }

        public int SkipDoneCount { get; private set; }

        public int VoidCount { get; private set; }

        public decimal VoidQty { get; private set; }

        public decimal VoidAmount { get; private set; }

        public int VoidAmountCount { get; private set; }

        /// <summary>DQ(r) = Qty − CancelledQty（该行份数）。</summary>
        private static decimal NetQty(ReportDetailFact r) => r.Qty - r.CancelledQty;

        public void Add(ReportDetailFact r)
        {
            _orderIds.Add(r.OrderId);
            if (r.TableId != Guid.Empty)
            {
                _tableIds.Add(r.TableId);
            }

            DetailCount++;
            TotalQty += r.Qty;

            // OutputQty：已出品份数（ProducedAtSet）——三阶段菜也只计 1 份（B13）
            if (r.ProducedAtSet)
            {
                OutputQty += NetQty(r);
            }

            // 退菜（B10：整行 Amount，不折算；Amount 缺失不计样本）
            if (r.CancelledQty > 0m)
            {
                CancelledCount++;
                CancelledQty += r.CancelledQty;
                if (r.Amount is { } cancelledAmount)
                {
                    CancelledAmount += cancelledAmount;
                    CancelledAmountCount++;
                }
            }

            // 催单：次数求和、份数每行只计一次（C13 / B17）
            RemindCount += r.RemindCount;
            if (r.RemindCount > 0)
            {
                RemindQty += r.Qty;
            }

            // 超时：按份数（B16）
            if (r.IsTimeout)
            {
                TimeoutCount++;
                TimeoutQty += NetQty(r);
            }

            // 报损：与退菜分开（B18）
            if (r.VoidQty > 0m)
            {
                VoidCount++;
                VoidQty += r.VoidQty;
                if (r.Amount is { } voidAmount)
                {
                    VoidAmount += voidAmount;
                    VoidAmountCount++;
                }
            }

            // 赠菜（B19）：GiftCount 是行数，不是份数
            if (r.GiftQty > 0m)
            {
                GiftCount++;
                GiftQty += r.GiftQty;
            }

            // 时长样本：ProducedSeconds 非空
            if (r.ProducedSeconds is { } elapsed)
            {
                SumElapsedSeconds += elapsed;
                ElapsedCount++;
                _elapsedSamples.Add(elapsed);
                if (MaxElapsedSeconds is null || elapsed > MaxElapsedSeconds.Value)
                {
                    MaxElapsedSeconds = elapsed;
                }

                _elapsedBuckets[ElapsedBucketIndex(elapsed)]++;
            }

            // 完成（B57：Done 且 SkippedStages 非空 → SkipDone）
            if (r.WorkflowStage == WorkflowStage.Done)
            {
                DoneCount++;
                if (!string.IsNullOrWhiteSpace(r.SkippedStages))
                {
                    SkipDoneCount++;
                }
            }

            // 跨日计数（卡9 / §9.8）：仅门店级 L3（DailyDimStat 不消费这两值）
            if (r.IsCrossDay
                && r.WorkflowStage is not (WorkflowStage.Done or WorkflowStage.Cancelled or WorkflowStage.Void or WorkflowStage.Closed))
            {
                CrossDayOpenCount++;
            }

            if (r.WorkflowStage == WorkflowStage.Closed
                && r.ClosedReason is ClosedReasonCrossDayAutoClose or ClosedReasonCrossDayManual)
            {
                CrossDayClosedCount++;
            }
        }

        /// <summary>全店 <c>AvgElapsedSeconds</c>：无样本为 0（AwayFromZero）。</summary>
        public int AvgElapsedSecondsOrZero() => ElapsedCount > 0 ? RoundedAverage() : 0;

        /// <summary>维度 <c>AvgElapsedSeconds</c>：无样本为 <see langword="null"/>（AwayFromZero）。</summary>
        public int? AvgElapsedSecondsOrNull() => ElapsedCount > 0 ? RoundedAverage() : null;

        /// <summary>nearest-rank P50：<c>ceil(0.50·N)</c>，1-based，整数秒，不插值。</summary>
        public int? Percentile50() => NearestRank((ElapsedCount + 1) / 2);

        /// <summary>nearest-rank P90：<c>ceil(0.90·N)</c>，1-based，整数秒，不插值。</summary>
        public int? Percentile90() => NearestRank((9 * ElapsedCount + 9) / 10);

        /// <summary><c>OutputQty &gt; 0 ? Round4(TimeoutQty / OutputQty) : 0</c>。</summary>
        public decimal TimeoutRate() =>
            OutputQty > 0m ? Math.Round(TimeoutQty / OutputQty, 4, MidpointRounding.AwayFromZero) : 0m;

        /// <summary>12 桶 JSON（<c>int[12]</c>）；<c>ElapsedCount = 0</c> → <see langword="null"/>。</summary>
        public string? ElapsedBucketsJson() =>
            ElapsedCount > 0 ? JsonSerializer.Serialize(_elapsedBuckets) : null;

        private int RoundedAverage() =>
            (int)Math.Round((decimal)SumElapsedSeconds / ElapsedCount, 0, MidpointRounding.AwayFromZero);

        private int? NearestRank(int rank)
        {
            if (ElapsedCount == 0)
            {
                return null;
            }

            var sorted = _elapsedSamples.ToArray();
            Array.Sort(sorted);
            var index = Math.Clamp(rank, 1, sorted.Length) - 1;
            return sorted[index];
        }

        private static int ElapsedBucketIndex(int seconds)
        {
            for (var i = 0; i < ElapsedUpperBounds.Length; i++)
            {
                if (seconds < ElapsedUpperBounds[i])
                {
                    return i;
                }
            }

            return ElapsedBucketCount - 1;
        }
    }
}

public sealed record ReportDayInput(
    string StoreId, DateOnly StatDate, DateTimeOffset BuiltAt,
    IReadOnlyList<ReportDetailFact> Details, IReadOnlyList<ReportOrderFact> Orders,
    IReadOnlyList<ReportStageFact> StageLogs,
    IReadOnlyDictionary<Guid, string> StationNames,
    IReadOnlyDictionary<Guid, string> DishNames,
    IReadOnlyDictionary<(Guid OrderId, Guid TableId), string?> AreaNames);

public sealed record ReportDetailFact(
    Guid DetailId, Guid OrderId, Guid TableId, Guid? DishItemId, string DishName,
    decimal Qty, decimal CancelledQty, decimal GiftQty, bool IsGift,
    decimal? UnitPrice, decimal? Amount, int RemindCount, bool IsRemind,
    decimal VoidQty, bool ProducedAtSet, int? ProducedSeconds, bool IsTimeout,
    WorkflowStage WorkflowStage, string? SkippedStages,
    MealPeriod? MealPeriod, OrderType OrderType, int OrderCreateLocalHour,
    bool IsCrossDay = false, string? ClosedReason = null);

public sealed record ReportOrderFact(Guid OrderId, OrderType OrderType, int? GuestCount);

public sealed record ReportStageFact(Guid DetailId, Guid? StationId, string Stage);

public sealed record ReportDayStat(
    DailyStoreStat StoreStat, IReadOnlyList<DailyDimStat> DimStats);
