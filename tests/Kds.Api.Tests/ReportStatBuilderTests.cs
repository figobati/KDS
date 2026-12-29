namespace Kds.Api.Tests;

using System.Text.Json;
using Kds.Api.Reporting;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence.Entities;
using Xunit;

/// <summary>
/// 报表-卡2：聚合器核心 <see cref="ReportStatBuilder"/>（pure）单测。
/// 覆盖设计 <c>docs/Design/reporting.md</c> §3.1 逐字段口径、§3.2 十个维度与 DimKey/Name 规则、
/// §4.2 纯函数约定（两次相等 / 输入顺序无关 / Uid 留空），以及 §3.2 维度产出不变量（B55）。
/// </summary>
public sealed class ReportStatBuilderTests
{
    private static readonly DateOnly StatDate = new(2026, 12, 26);
    private static readonly DateTimeOffset BuiltAt = new(2026, 12, 27, 6, 30, 0, TimeSpan.FromHours(8));

    private static readonly Guid S1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid S2 = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid S3 = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private static readonly Guid D1 = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid D2 = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
    private static readonly Guid D3 = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000003");

    private static readonly Guid O1 = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly Guid O2 = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private static readonly Guid O3 = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000003");

    private static readonly Guid T1 = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
    private static readonly Guid T2 = Guid.Parse("cccccccc-0000-0000-0000-000000000002");
    private static readonly Guid T3 = Guid.Parse("cccccccc-0000-0000-0000-000000000003");

    private static readonly Guid R1 = Guid.Parse("dddddddd-0000-0000-0000-000000000001");
    private static readonly Guid R2 = Guid.Parse("dddddddd-0000-0000-0000-000000000002");
    private static readonly Guid R3 = Guid.Parse("dddddddd-0000-0000-0000-000000000003");
    private static readonly Guid R4 = Guid.Parse("dddddddd-0000-0000-0000-000000000004");
    private static readonly Guid R5 = Guid.Parse("dddddddd-0000-0000-0000-000000000005");

    private static readonly string[] DimensionOrder =
    [
        "Station", "StationStage", "Item", "ItemStation", "OrderType",
        "MealPeriod", "Area", "Hour", "ItemMealPeriod", "HourMealPeriod",
    ];

    // ── 空数据（B2 的 Builder 侧）──────────────────────────────────────────────────

    [Fact]
    public void Empty_input_yields_zero_store_and_no_dimension_rows()
    {
        var result = ReportStatBuilder.Build(MakeInput());
        var s = result.StoreStat;

        Assert.Empty(result.DimStats);
        Assert.Equal(Guid.Empty, s.Uid);
        Assert.Equal("S1", s.StoreId);
        Assert.Equal(StatDate, s.StatDate);

        Assert.Equal(0, s.OrderCount);
        Assert.Equal(0, s.DetailCount);
        Assert.Equal(0m, s.TotalQty);
        Assert.Equal(0m, s.OutputQty);
        Assert.Equal(0, s.CancelledCount);
        Assert.Equal(0m, s.CancelledQty);
        Assert.Equal(0m, s.CancelledAmount);
        Assert.Equal(0, s.CancelledAmountCount);
        Assert.Equal(0, s.RemindCount);
        Assert.Equal(0m, s.RemindQty);
        Assert.Equal(0, s.GiftCount);
        Assert.Equal(0m, s.GiftQty);
        Assert.Equal(0, s.GuestCount);
        Assert.Equal(0, s.TableCount);
        Assert.Equal(0, s.AvgElapsedSeconds);
        Assert.Equal(0L, s.SumElapsedSeconds);
        Assert.Equal(0, s.ElapsedCount);
        Assert.Null(s.P50ElapsedSeconds);
        Assert.Null(s.P90ElapsedSeconds);
        Assert.Null(s.MaxElapsedSeconds);
        Assert.Null(s.ElapsedBuckets);
        Assert.Equal(0, s.TimeoutCount);
        Assert.Equal(0m, s.TimeoutQty);
        Assert.Equal(0m, s.TimeoutRate);
        Assert.Equal(0, s.DoneCount);
        Assert.Equal(0, s.SkipDoneCount);
        Assert.Equal(0, s.VoidCount);
        Assert.Equal(0m, s.VoidQty);
        Assert.Equal(0m, s.VoidAmount);
        Assert.Equal(0, s.VoidAmountCount);

        // C17：不产出（UndoCount/UndoRate 仍恒 0；跨日两计数卡9 起产出，空输入仍为 0）
        Assert.Equal(0, s.UndoCount);
        Assert.Equal(0m, s.UndoRate);
        Assert.Null(s.SumWaitBeforeBumpSeconds);
        Assert.Equal(0, s.CrossDayOpenCount);
        Assert.Equal(0, s.CrossDayClosedCount);

        Assert.Null(s.HqUploadedAt);
        Assert.Equal(BuiltAt, s.CreatedAt);
        Assert.Equal(2, s.CalcVersion);   // 卡9：CalcVersion 1 → 2（跨日计数产出）
        Assert.Equal(ReportStatBuilder.CalcVersion, s.CalcVersion);
        Assert.Equal(ReportCalcVersion.Current, s.CalcVersion);
    }

    // ── §3.1 全店逐字段 ───────────────────────────────────────────────────────────

    [Fact]
    public void Store_stat_matches_section_3_1_field_by_field()
    {
        var details = new[]
        {
            // A：部分退 1 份、已出品(2 份)、超时、完成、催单 2 次（Amount=90 整行不折算 → B10）
            Fact(detailId: R1, orderId: O1, tableId: T1, dishItemId: D1, dishName: "宫保鸡丁",
                qty: 3m, cancelledQty: 1m, amount: 90m, remindCount: 2, isRemind: true,
                producedAtSet: true, producedSeconds: 200, isTimeout: true, stage: WorkflowStage.Done),
            // B：赠菜 2 份、已出品(2 份)、报损 1 份、跳过阶段完成（B19 / B57）
            Fact(detailId: R2, orderId: O2, tableId: T2, dishItemId: D2, dishName: "鱼香肉丝",
                qty: 2m, giftQty: 2m, isGift: true, amount: 50m, voidQty: 1m,
                producedAtSet: true, producedSeconds: 400, stage: WorkflowStage.Done, skippedStages: "Cook"),
            // C：部分划单未出品（B14）
            Fact(detailId: R3, orderId: O1, tableId: T1, dishItemId: D1, dishName: "宫保鸡丁",
                qty: 1m, amount: null, producedAtSet: false, producedSeconds: null, stage: WorkflowStage.Cook),
        };
        var orders = new[]
        {
            new ReportOrderFact(O1, OrderType.DineIn, 2),
            new ReportOrderFact(O2, OrderType.Takeaway, null),
        };

        var s = ReportStatBuilder.Build(MakeInput(details: details, orders: orders)).StoreStat;

        Assert.Equal(2, s.OrderCount);            // COUNT(H)
        Assert.Equal(3, s.DetailCount);
        Assert.Equal(6m, s.TotalQty);             // 3 + 2 + 1
        Assert.Equal(4m, s.OutputQty);            // (3-1) + (2-0)；C 未出品不计
        Assert.Equal(1, s.CancelledCount);
        Assert.Equal(1m, s.CancelledQty);
        Assert.Equal(90m, s.CancelledAmount);     // B10：整行 Amount，不折算
        Assert.Equal(1, s.CancelledAmountCount);
        Assert.Equal(2, s.RemindCount);           // Σ RemindCount
        Assert.Equal(3m, s.RemindQty);            // 每行只计一次 → 3
        Assert.Equal(1, s.GiftCount);             // 行数，不是份数
        Assert.Equal(2m, s.GiftQty);
        Assert.Equal(2, s.GuestCount);            // 2 + (null → 0)
        Assert.Equal(2, s.TableCount);            // DISTINCT TableId（T1 / T2）
        Assert.Equal(600L, s.SumElapsedSeconds);  // 200 + 400
        Assert.Equal(2, s.ElapsedCount);
        Assert.Equal(300, s.AvgElapsedSeconds);   // 600 / 2
        Assert.Equal(200, s.P50ElapsedSeconds);   // ceil(0.5·2)=1 → 升序第 1 个
        Assert.Equal(400, s.P90ElapsedSeconds);   // ceil(0.9·2)=2 → 升序第 2 个
        Assert.Equal(400, s.MaxElapsedSeconds);
        Assert.Equal("[0,1,1,0,0,0,0,0,0,0,0,0]", s.ElapsedBuckets);   // 200 → [120,300)；400 → [300,480)
        Assert.Equal(1, s.TimeoutCount);
        Assert.Equal(2m, s.TimeoutQty);           // PQ(A) = 3 − 1
        Assert.Equal(0.5m, s.TimeoutRate);        // Round4(2 / 4)
        Assert.Equal(2, s.DoneCount);
        Assert.Equal(1, s.SkipDoneCount);
        Assert.Equal(1, s.VoidCount);
        Assert.Equal(1m, s.VoidQty);
        Assert.Equal(50m, s.VoidAmount);
        Assert.Equal(1, s.VoidAmountCount);
        Assert.Equal(BuiltAt, s.CreatedAt);
        Assert.Equal(2, s.CalcVersion);   // 卡9：CalcVersion 1 → 2
    }

    [Fact]
    public void Gift_count_counts_rows_and_gift_qty_sums_qty()
    {
        var details = new[]
        {
            Fact(detailId: R1, qty: 2m, giftQty: 2m, isGift: true),
            Fact(detailId: R2, qty: 3m, giftQty: 1m, isGift: true),
            Fact(detailId: R3, qty: 1m, giftQty: 0m, isGift: false),
        };

        var s = ReportStatBuilder.Build(MakeInput(details: details)).StoreStat;

        Assert.Equal(2, s.GiftCount);
        Assert.Equal(3m, s.GiftQty);
        Assert.Equal(6m, s.TotalQty);   // 赠菜计入 TotalQty
    }

    [Fact]
    public void Amount_columns_ignore_null_amount_and_count_only_samples()
    {
        var details = new[]
        {
            Fact(detailId: R1, qty: 2m, cancelledQty: 1m, amount: null),   // 退菜但金额缺失 → 不计样本（B11）
            Fact(detailId: R2, qty: 2m, cancelledQty: 1m, amount: 0m),     // 金额真 0 → 计样本（B12）
            Fact(detailId: R3, qty: 1m, voidQty: 1m, amount: null),        // 报损但金额缺失 → 不计样本
            Fact(detailId: R4, qty: 1m, voidQty: 1m, amount: 30m),         // 报损金额 30
        };

        var s = ReportStatBuilder.Build(MakeInput(details: details)).StoreStat;

        Assert.Equal(2, s.CancelledCount);
        Assert.Equal(2m, s.CancelledQty);
        Assert.Equal(0m, s.CancelledAmount);
        Assert.Equal(1, s.CancelledAmountCount);   // 只有 Amount=0 那行算样本
        Assert.Equal(2, s.VoidCount);
        Assert.Equal(2m, s.VoidQty);
        Assert.Equal(30m, s.VoidAmount);
        Assert.Equal(1, s.VoidAmountCount);
    }

    [Fact]
    public void Cancel_and_void_are_independent_and_timeout_qty_uses_net_qty()
    {
        var details = new[]
        {
            Fact(detailId: R1, qty: 2m, cancelledQty: 1m, producedAtSet: true, amount: 20m),     // 退 1 → 出品 1
            Fact(detailId: R2, qty: 2m, isTimeout: true, producedAtSet: true, producedSeconds: 1200), // 超时 2 份
        };

        var s = ReportStatBuilder.Build(MakeInput(details: details)).StoreStat;

        Assert.Equal(4m, s.TotalQty);
        Assert.Equal(3m, s.OutputQty);          // 1 + 2
        Assert.Equal(1, s.CancelledCount);
        Assert.Equal(1m, s.CancelledQty);
        Assert.Equal(0, s.VoidCount);
        Assert.Equal(1, s.TimeoutCount);
        Assert.Equal(2m, s.TimeoutQty);
        Assert.Equal(0.6667m, s.TimeoutRate);   // Round4(2 / 3)
    }

    // ── 时长：桶边界 / 分位数 / 均值取整 ─────────────────────────────────────────

    [Fact]
    public void Elapsed_buckets_honor_left_closed_right_open_edges()
    {
        int[] samples = [0, 119, 120, 299, 300, 479, 480, 599, 600, 899, 900, 1199, 1200, 1499,
            1500, 1799, 1800, 2699, 2700, 3599, 3600, 5399, 5400, 99_999];
        var details = samples
            .Select((seconds, index) => Fact(
                detailId: DetailId(index),
                producedAtSet: true,
                producedSeconds: seconds))
            .ToArray();

        var s = ReportStatBuilder.Build(MakeInput(details: details)).StoreStat;

        Assert.Equal(samples.Length, s.ElapsedCount);
        Assert.Equal("[2,2,2,2,2,2,2,2,2,2,2,2]", s.ElapsedBuckets);
        Assert.Equal(99_999, s.MaxElapsedSeconds);
    }

    [Fact]
    public void Percentiles_use_nearest_rank_without_interpolation()
    {
        // N = 10 → P50 rank = ceil(5.0) = 5 → 50；P90 rank = ceil(9.0) = 9 → 90
        var ten = Enumerable.Range(1, 10)
            .Select(i => Fact(detailId: DetailId(i), producedAtSet: true, producedSeconds: i * 10))
            .ToArray();
        var s10 = ReportStatBuilder.Build(MakeInput(details: ten)).StoreStat;
        Assert.Equal(50, s10.P50ElapsedSeconds);
        Assert.Equal(90, s10.P90ElapsedSeconds);
        Assert.Equal(55, s10.AvgElapsedSeconds);

        // N = 3（乱序输入）→ P50 rank = ceil(1.5) = 2 → 200；P90 rank = ceil(2.7) = 3 → 1000
        var three = new[]
        {
            Fact(detailId: DetailId(1), producedAtSet: true, producedSeconds: 1000),
            Fact(detailId: DetailId(2), producedAtSet: true, producedSeconds: 100),
            Fact(detailId: DetailId(3), producedAtSet: true, producedSeconds: 200),
        };
        var s3 = ReportStatBuilder.Build(MakeInput(details: three)).StoreStat;
        Assert.Equal(200, s3.P50ElapsedSeconds);
        Assert.Equal(1000, s3.P90ElapsedSeconds);
        Assert.Equal(433, s3.AvgElapsedSeconds);   // 1300 / 3 = 433.33… → 433
    }

    [Theory]
    [InlineData(new[] { 1, 2 }, 2)]      // 1.5 → AwayFromZero → 2
    [InlineData(new[] { 2, 3 }, 3)]      // 2.5 → AwayFromZero → 3
    [InlineData(new[] { 1, 1, 2 }, 1)]   // 1.33 → 1
    public void Average_elapsed_rounds_half_away_from_zero(int[] samples, int expectedAverage)
    {
        var details = samples
            .Select((seconds, index) => Fact(detailId: DetailId(index), producedAtSet: true, producedSeconds: seconds))
            .ToArray();

        var s = ReportStatBuilder.Build(MakeInput(details: details)).StoreStat;

        Assert.Equal(expectedAverage, s.AvgElapsedSeconds);
    }

    [Fact]
    public void Elapsed_without_samples_reports_zero_average_and_null_percentiles()
    {
        var details = new[]
        {
            Fact(detailId: R1, qty: 2m, producedAtSet: true, producedSeconds: null, stage: WorkflowStage.Done),
        };

        var stat = ReportStatBuilder.Build(MakeInput(details: details));
        var s = stat.StoreStat;

        Assert.Equal(0, s.SumElapsedSeconds);
        Assert.Equal(0, s.ElapsedCount);
        Assert.Equal(0, s.AvgElapsedSeconds);
        Assert.Null(s.P50ElapsedSeconds);
        Assert.Null(s.P90ElapsedSeconds);
        Assert.Null(s.MaxElapsedSeconds);
        Assert.Null(s.ElapsedBuckets);
        Assert.Equal(1, s.DoneCount);

        var dim = Dim(stat, "MealPeriod", "Lunch");
        Assert.Equal(0, dim.SumElapsedSeconds);
        Assert.Equal(0, dim.ElapsedCount);
        Assert.Null(dim.AvgElapsedSeconds);   // 维度侧无样本 → null（不是 0）
        Assert.Null(dim.P50ElapsedSeconds);
        Assert.Null(dim.P90ElapsedSeconds);
    }

    [Fact]
    public void Timeout_rate_rounds_to_four_decimals_away_from_zero()
    {
        // 32 行，1 行超时 → 1 / 32 = 0.03125 → Round4(AwayFromZero) = 0.0313
        var details = Enumerable.Range(0, 32)
            .Select(i => Fact(
                detailId: DetailId(i),
                qty: 1m,
                producedAtSet: true,
                isTimeout: i == 0))
            .ToArray();

        var s = ReportStatBuilder.Build(MakeInput(details: details)).StoreStat;

        Assert.Equal(32m, s.OutputQty);
        Assert.Equal(1m, s.TimeoutQty);
        Assert.Equal(0.0313m, s.TimeoutRate);
    }

    // ── 维度：十个维度 + 输出顺序 + DimKey / DimNameSnapshot ─────────────────────

    [Fact]
    public void Ten_dimensions_are_emitted_in_fixed_order_then_by_dim_key()
    {
        var stat = ReportStatBuilder.Build(MixedInput());

        var seenDimensions = stat.DimStats.Select(d => d.Dimension).Distinct().ToArray();
        Assert.Equal(DimensionOrder, seenDimensions);

        // 维度序号（1→10）再 DimKey 序（Ordinal）
        foreach (var dimension in DimensionOrder)
        {
            var keys = Dims(stat, dimension).Select(d => d.DimKey).ToArray();
            var expected = keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
            Assert.Equal(expected, keys);
        }

        var expectedCounts = new[]
        {
            ("Station", 2), ("StationStage", 4), ("Item", 3), ("ItemStation", 3), ("OrderType", 3),
            ("MealPeriod", 3), ("Area", 2), ("Hour", 3), ("ItemMealPeriod", 4), ("HourMealPeriod", 3),
        };
        Assert.Equal(expectedCounts, DimensionOrder.Select(d => (d, Dims(stat, d).Count)).ToArray());
    }

    [Fact]
    public void Dimension_keys_and_name_snapshots_follow_section_3_2()
    {
        var stat = ReportStatBuilder.Build(MixedInput());

        // 1 Station：{StationId:D}，名称 = Station.Name（字典缺 → null）
        var station1 = Dim(stat, "Station", $"{S1:D}");
        Assert.Equal("热菜", station1.DimNameSnapshot);
        var station2 = Dim(stat, "Station", $"{S2:D}");
        Assert.Null(station2.DimNameSnapshot);

        // 2 StationStage：{StationId:D}#{Stage}，名称 = Station.Name
        var stage = Dim(stat, "StationStage", $"{S1:D}#Cook");
        Assert.Equal("热菜", stage.DimNameSnapshot);

        // 3 Item：{DishItemId:D}，名称 = DishItem.ItemName
        var item = Dim(stat, "Item", $"{D1:D}");
        Assert.Equal("宫保鸡丁", item.DimNameSnapshot);

        // 4 ItemStation：{DishItemId:D}#{StationId:D}，名称 = DishItem.ItemName
        var itemStation = Dim(stat, "ItemStation", $"{D1:D}#{S1:D}");
        Assert.Equal("宫保鸡丁", itemStation.DimNameSnapshot);

        // 5 OrderType：枚举名，无名称快照
        Assert.Null(Dim(stat, "OrderType", "DineIn").DimNameSnapshot);
        Assert.Null(Dim(stat, "OrderType", "Takeaway").DimNameSnapshot);
        Assert.Null(Dim(stat, "OrderType", "Pickup").DimNameSnapshot);

        // 6 MealPeriod：枚举名 / null → Unspecified，无名称快照
        Assert.Equal(2, Dim(stat, "MealPeriod", "Lunch").DetailCount);
        Assert.Equal(2, Dim(stat, "MealPeriod", "Dinner").DetailCount);
        Assert.Equal(1, Dim(stat, "MealPeriod", "Unspecified").DetailCount);
        Assert.Null(Dim(stat, "MealPeriod", "Lunch").DimNameSnapshot);

        // 7 Area：DimKey = AreaNameSnapshot，DimNameSnapshot = DimKey；空/缺 → Unspecified
        var area = Dim(stat, "Area", "1F-A");
        Assert.Equal("1F-A", area.DimNameSnapshot);
        Assert.Equal(2, area.DetailCount);
        var unspecifiedArea = Dim(stat, "Area", "Unspecified");
        Assert.Equal("Unspecified", unspecifiedArea.DimNameSnapshot);
        Assert.Equal(3, unspecifiedArea.DetailCount);   // R3/R5 (O2,T2)=null 与 R4 (O3,T3)=字典缺 同桶

        // 8 Hour：00..23 两位，按订单头本地小时；无名称快照
        Assert.Null(Dim(stat, "Hour", "12").DimNameSnapshot);
        Assert.Equal(2, Dim(stat, "Hour", "12").DetailCount);
        Assert.Equal(2, Dim(stat, "Hour", "18").DetailCount);
        Assert.Equal(1, Dim(stat, "Hour", "23").DetailCount);

        // 9 ItemMealPeriod：{DishItemId:D}#{MealPeriod}，名称 = DishItem.ItemName
        var itemMeal = Dim(stat, "ItemMealPeriod", $"{D3:D}#Dinner");
        Assert.Equal("酸辣汤", itemMeal.DimNameSnapshot);
        Assert.Equal(1, itemMeal.DetailCount);

        // 10 HourMealPeriod：{HH}#{MealPeriod}，无名称快照
        var hourMeal = Dim(stat, "HourMealPeriod", "23#Unspecified");
        Assert.Null(hourMeal.DimNameSnapshot);
        Assert.Equal(1, hourMeal.DetailCount);
        Assert.Equal(2, Dim(stat, "HourMealPeriod", "12#Lunch").DetailCount);
    }

    [Fact]
    public void Hour_bucket_uses_order_create_local_hour_and_writes_only_present_hours()
    {
        var details = new[]
        {
            Fact(detailId: R1, hour: 23, producedAtSet: true),
            Fact(detailId: R2, hour: 0, producedAtSet: true),
            Fact(detailId: R3, hour: 7, producedAtSet: true),
            Fact(detailId: R4, hour: 23, producedAtSet: true),
        };

        var stat = ReportStatBuilder.Build(MakeInput(details: details));
        var hours = Dims(stat, "Hour");

        Assert.Equal(new[] { "00", "07", "23" }, hours.Select(h => h.DimKey).ToArray());   // 不写 24 行零
        Assert.Equal(2, Dim(stat, "Hour", "23").DetailCount);
    }

    [Fact]
    public void Null_or_blank_meal_period_and_area_fall_back_to_unspecified()
    {
        var details = new[]
        {
            Fact(detailId: R1, orderId: O1, tableId: T1, dishItemId: D1, mealPeriod: null, hour: 9),
            Fact(detailId: R2, orderId: O2, tableId: T2, dishItemId: D1, mealPeriod: MealPeriod.Breakfast, hour: 9),
        };
        var areaNames = new Dictionary<(Guid OrderId, Guid TableId), string?>
        {
            [(O1, T1)] = "   ",     // 空白 → Unspecified
            [(O2, T2)] = null,      // null → Unspecified
        };

        var stat = ReportStatBuilder.Build(MakeInput(
            details: details,
            dishNames: new Dictionary<Guid, string> { [D1] = "豆浆" },
            areaNames: areaNames));

        var mealUnspecified = Dim(stat, "MealPeriod", "Unspecified");
        Assert.Equal(1, mealUnspecified.DetailCount);
        Assert.NotNull(Dim(stat, "MealPeriod", "Breakfast"));
        Assert.Equal($"{D1:D}#Unspecified", Dims(stat, "ItemMealPeriod").Single(k => k.DimKey.EndsWith("#Unspecified")).DimKey);
        Assert.Equal("09#Unspecified", Dims(stat, "HourMealPeriod").Single(k => k.DimKey.EndsWith("#Unspecified")).DimKey);

        var areaUnspecified = Dim(stat, "Area", "Unspecified");
        Assert.Equal(2, areaUnspecified.DetailCount);
        Assert.Equal("Unspecified", areaUnspecified.DimNameSnapshot);
        Assert.Single(Dims(stat, "Area"));
    }

    [Fact]
    public void Item_name_falls_back_to_group_first_row_dish_name_when_dictionary_missing()
    {
        var dishId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000099");
        var smallDetail = Guid.Parse("dddddddd-0000-0000-0000-000000000001");
        var largeDetail = Guid.Parse("dddddddd-0000-0000-0000-000000000009");

        // 输入里「DetailId 大」的行排在前面：兜底仍取该组 DetailId 最小行的 DishName（输入顺序无关）
        var details = new[]
        {
            Fact(detailId: largeDetail, dishItemId: dishId, dishName: "旧名-后行", qty: 1m),
            Fact(detailId: smallDetail, dishItemId: dishId, dishName: "宫保鸡丁-首行", qty: 2m),
        };

        var withoutDictionary = ReportStatBuilder.Build(MakeInput(details: details));
        var item = Dim(withoutDictionary, "Item", $"{dishId:D}");
        Assert.Equal("宫保鸡丁-首行", item.DimNameSnapshot);
        Assert.Equal(2, item.DetailCount);
        Assert.Equal(3m, item.TotalQty);

        // 字典命中优先于 DishName 兜底
        var withDictionary = ReportStatBuilder.Build(MakeInput(
            details: details,
            dishNames: new Dictionary<Guid, string> { [dishId] = "字典品名" }));
        Assert.Equal("字典品名", Dim(withDictionary, "Item", $"{dishId:D}").DimNameSnapshot);
        Assert.Equal("字典品名", Dim(withDictionary, "ItemMealPeriod", $"{dishId:D}#Lunch").DimNameSnapshot);
    }

    // ── 档口系维度（C16：行归属来自 StageLog）─────────────────────────────────────

    [Fact]
    public void Station_dimensions_follow_stage_logs_and_count_each_station_once_per_detail()
    {
        var details = new[]
        {
            Fact(detailId: R1, orderId: O1, tableId: T1, dishItemId: D1, dishName: "宫保鸡丁",
                qty: 3m, cancelledQty: 1m, producedAtSet: true, producedSeconds: 200,
                isTimeout: true, stage: WorkflowStage.Done),
            Fact(detailId: R2, orderId: O2, tableId: T2, dishItemId: null, dishName: "赠品",
                qty: 1m, producedAtSet: false, stage: WorkflowStage.Cook),
        };
        var stageLogs = new[]
        {
            new ReportStageFact(R1, S1, "Prep"),
            new ReportStageFact(R1, S1, "Cook"),   // 同档口同明细的第二段 → Station 桶仍只计一次
            new ReportStageFact(R1, S2, "Cook"),   // 同一明细经过第二个档口 → 该档口再得一份
            new ReportStageFact(R2, S3, "Cook"),
            new ReportStageFact(R1, null, "Cook"), // 无档口 → 跳过
            new ReportStageFact(Guid.Parse("dddddddd-0000-0000-0000-000000000099"), S1, "Cook"), // 未知明细 → 忽略
        };

        var stat = ReportStatBuilder.Build(MakeInput(
            details: details,
            stageLogs: stageLogs,
            stationNames: new Dictionary<Guid, string> { [S1] = "热菜", [S3] = "传菜" },
            dishNames: new Dictionary<Guid, string> { [D1] = "宫保鸡丁" }));

        // Station：S1 / S2 / S3，各 1 行
        var stations = Dims(stat, "Station");
        Assert.Equal(new[] { $"{S1:D}", $"{S2:D}", $"{S3:D}" }, stations.Select(x => x.DimKey).ToArray());

        var station1 = Dim(stat, "Station", $"{S1:D}");
        Assert.Equal("热菜", station1.DimNameSnapshot);
        Assert.Equal(1, station1.DetailCount);           // 两条 StageLog（Prep+Cook）只算一份
        Assert.Equal(1, station1.OrderCount);
        Assert.Equal(3m, station1.TotalQty);
        Assert.Equal(2m, station1.OutputQty);            // PQ(R1) = 3 − 1
        Assert.Equal(1m, station1.CancelledQty);
        Assert.Equal(1, station1.CancelledCount);
        Assert.Equal(1, station1.TimeoutCount);
        Assert.Equal(2m, station1.TimeoutQty);
        Assert.Equal(200L, station1.SumElapsedSeconds);
        Assert.Equal(1, station1.ElapsedCount);
        Assert.Equal(200, station1.AvgElapsedSeconds);
        Assert.Equal(200, station1.P50ElapsedSeconds);
        Assert.Equal(1, station1.DoneCount);

        var station2 = Dim(stat, "Station", $"{S2:D}");
        Assert.Null(station2.DimNameSnapshot);
        Assert.Equal(1, station2.DetailCount);
        Assert.Equal(2m, station2.OutputQty);

        var station3 = Dim(stat, "Station", $"{S3:D}");
        Assert.Equal("传菜", station3.DimNameSnapshot);
        Assert.Equal(1, station3.DetailCount);
        Assert.Equal(0m, station3.OutputQty);            // R2 未出品
        Assert.Equal(1m, station3.TotalQty);

        // StationStage：{StationId:D}#{Stage}，同档口不同阶段各自成桶
        var stationStages = Dims(stat, "StationStage");
        Assert.Equal(
            new[] { $"{S1:D}#Cook", $"{S1:D}#Prep", $"{S2:D}#Cook", $"{S3:D}#Cook" },
            stationStages.Select(x => x.DimKey).ToArray());
        Assert.Equal(2m, Dim(stat, "StationStage", $"{S1:D}#Prep").OutputQty);
        Assert.Equal(2m, Dim(stat, "StationStage", $"{S1:D}#Cook").OutputQty);
        Assert.Equal("热菜", Dim(stat, "StationStage", $"{S1:D}#Cook").DimNameSnapshot);

        // ItemStation：仅 DishItemId 非空的明细；名称 = 品名
        var itemStations = Dims(stat, "ItemStation");
        Assert.Equal(new[] { $"{D1:D}#{S1:D}", $"{D1:D}#{S2:D}" }, itemStations.Select(x => x.DimKey).ToArray());
        Assert.Equal("宫保鸡丁", Dim(stat, "ItemStation", $"{D1:D}#{S2:D}").DimNameSnapshot);
        Assert.Equal(1, Dim(stat, "ItemStation", $"{D1:D}#{S1:D}").DetailCount);
    }

    // ── 不变量（B55）──────────────────────────────────────────────────────────────

    [Fact]
    public void Meal_period_and_hour_dimension_sums_equal_store_stat_field_by_field()
    {
        var stat = ReportStatBuilder.Build(MixedInput());
        var store = FromStore(stat.StoreStat);

        Assert.Equal(store, SumDims(Dims(stat, "MealPeriod")));
        Assert.Equal(store, SumDims(Dims(stat, "Hour")));
        Assert.Equal(store, SumDims(Dims(stat, "OrderType")));
        Assert.Equal(store, SumDims(Dims(stat, "Area")));

        // Item 维度少于全店：少了 DishItemId 为空的明细行（本造数里是 R4）
        var itemSum = SumDims(Dims(stat, "Item"));
        Assert.Equal(store.DetailCount - 1, itemSum.DetailCount);
        Assert.Equal(store.TotalQty - 1m, itemSum.TotalQty);
        Assert.Equal(store.OutputQty - 1m, itemSum.OutputQty);
        Assert.Equal(store.SumElapsedSeconds - 50L, itemSum.SumElapsedSeconds);
    }

    [Fact]
    public void Item_meal_period_sums_match_meal_period_bucket_except_details_without_dish_item_id()
    {
        var stat = ReportStatBuilder.Build(MixedInput());
        var itemMealRows = Dims(stat, "ItemMealPeriod");

        // Lunch / Dinner：所有明细都有 DishItemId → Σ(ItemMealPeriod(meal)) == MealPeriod(meal)（可加字段逐字段；
        // OrderCount 是「桶内去重 OrderId」，同一单点两道菜时各桶各计 1 → 不可加，不参与比较）
        foreach (var meal in new[] { "Lunch", "Dinner" })
        {
            var expected = FromDim(Dim(stat, "MealPeriod", meal)) with { OrderCount = 0 };
            var sliced = itemMealRows.Where(d => d.DimKey.EndsWith($"#{meal}", StringComparison.Ordinal));
            Assert.Equal(expected, SumDims(sliced) with { OrderCount = 0 });
        }

        // Unspecified：唯一一行（R4）无 DishItemId → ItemMealPeriod 无该餐别行，MealPeriod 行只含这一行
        Assert.DoesNotContain(itemMealRows, d => d.DimKey.EndsWith("#Unspecified", StringComparison.Ordinal));
        var unspecified = Dim(stat, "MealPeriod", "Unspecified");
        Assert.Equal(1, unspecified.DetailCount);
        Assert.Equal(1m, unspecified.TotalQty);
        Assert.Equal(1m, unspecified.OutputQty);
        Assert.Equal(50L, unspecified.SumElapsedSeconds);
        Assert.Equal(1, unspecified.ElapsedCount);
        Assert.Equal(50, unspecified.P50ElapsedSeconds);
        Assert.Equal(1, unspecified.DoneCount);
        Assert.Equal(1, unspecified.OrderCount);

        // 少的就是那一行：Σ(ItemMealPeriod 全部) == store − R4 贡献
        var allItemMeal = SumDims(itemMealRows);
        var store = FromStore(stat.StoreStat);
        Assert.Equal(store.DetailCount - 1, allItemMeal.DetailCount);
        Assert.Equal(store.TotalQty - 1m, allItemMeal.TotalQty);
        Assert.Equal(store.OutputQty - 1m, allItemMeal.OutputQty);
        Assert.Equal(store.SumElapsedSeconds - 50L, allItemMeal.SumElapsedSeconds);
        Assert.Equal(store.DoneCount - 1, allItemMeal.DoneCount);
    }

    [Fact]
    public void Dimension_rows_carry_store_identity_created_at_and_calc_version_with_empty_uid()
    {
        var stat = ReportStatBuilder.Build(MixedInput());

        Assert.NotEmpty(stat.DimStats);
        foreach (var dim in stat.DimStats)
        {
            Assert.Equal(Guid.Empty, dim.Uid);                  // Uid 留 ReportAggregator 填
            Assert.Equal("S1", dim.StoreId);
            Assert.Equal(StatDate, dim.StatDate);
            Assert.Equal(BuiltAt, dim.CreatedAt);
            Assert.Equal(2, dim.CalcVersion);   // 卡9：CalcVersion 1 → 2
            Assert.Null(dim.HqUploadedAt);
            Assert.True(dim.DetailCount > 0);
            Assert.True(dim.DimKey.Length <= 120, "DimKey ≤ 120");
            Assert.True(dim.Dimension.Length <= 32, "Dimension ≤ 32");
        }

        var keys = stat.DimStats.Select(d => (d.Dimension, d.DimKey)).ToArray();
        Assert.Equal(keys.Length, keys.Distinct().Count());     // (Dimension, DimKey) 唯一
    }

    [Fact]
    public void Dimension_average_elapsed_is_null_when_no_samples_and_rounds_away_from_zero()
    {
        var details = new[]
        {
            Fact(detailId: R1, dishItemId: D1, mealPeriod: MealPeriod.Lunch, producedAtSet: true, producedSeconds: 1),
            Fact(detailId: R2, dishItemId: D1, mealPeriod: MealPeriod.Lunch, producedAtSet: true, producedSeconds: 2),
            Fact(detailId: R3, dishItemId: D1, mealPeriod: MealPeriod.Dinner, producedAtSet: true, producedSeconds: null),
        };

        var stat = ReportStatBuilder.Build(MakeInput(
            details: details,
            dishNames: new Dictionary<Guid, string> { [D1] = "面" }));

        var lunch = Dim(stat, "MealPeriod", "Lunch");
        Assert.Equal(3L, lunch.SumElapsedSeconds);
        Assert.Equal(2, lunch.ElapsedCount);
        Assert.Equal(2, lunch.AvgElapsedSeconds);    // 3 / 2 = 1.5 → AwayFromZero → 2
        Assert.Equal(1, lunch.P50ElapsedSeconds);    // ceil(0.5·2) = 1 → 1
        Assert.Equal(2, lunch.P90ElapsedSeconds);

        var dinner = Dim(stat, "MealPeriod", "Dinner");
        Assert.Equal(0, dinner.ElapsedCount);
        Assert.Null(dinner.AvgElapsedSeconds);
        Assert.Null(dinner.P50ElapsedSeconds);
        Assert.Null(dinner.P90ElapsedSeconds);
    }

    // ── 跨日计数（卡9 / 设计 archive-businessday-logs.md §9.8）─────────────────────

    [Fact]
    public void Cross_day_open_counts_only_unfinished_crossday_rows()
    {
        var details = new[]
        {
            Fact(detailId: R1, stage: WorkflowStage.Prep, isCrossDay: true),        // 仍挂着的跨日行 → Open
            Fact(detailId: R2, stage: WorkflowStage.Cook, isCrossDay: true),        // 仍挂着的跨日行 → Open
            Fact(detailId: R3, stage: WorkflowStage.Done, isCrossDay: true),        // 已完成（曾跨日）→ 不计
            Fact(detailId: R4, stage: WorkflowStage.Prep, isCrossDay: false),       // 非跨日 → 不计
            Fact(detailId: R5, stage: WorkflowStage.Cancelled, isCrossDay: true),   // 终态 → 不计 Open
            Fact(detailId: DetailId(6), stage: WorkflowStage.Void, isCrossDay: true), // 终态 → 不计 Open
        };

        var s = ReportStatBuilder.Build(MakeInput(details: details)).StoreStat;

        Assert.Equal(2, s.CrossDayOpenCount);
        Assert.Equal(0, s.CrossDayClosedCount);
    }

    [Fact]
    public void Cross_day_closed_counts_only_closed_rows_with_crossday_reason()
    {
        var details = new[]
        {
            Fact(detailId: R1, stage: WorkflowStage.Closed, closedReason: "CrossDayManual", isCrossDay: true),
            Fact(detailId: R2, stage: WorkflowStage.Closed, closedReason: "CrossDayAutoClose", isCrossDay: true),
            Fact(detailId: R3, stage: WorkflowStage.Closed, closedReason: "OtherReason", isCrossDay: true),   // 非跨日原因 → 不计
            Fact(detailId: R4, stage: WorkflowStage.Closed, closedReason: null, isCrossDay: true),             // 缺原因 → 不计
            Fact(detailId: R5, stage: WorkflowStage.Done, closedReason: "CrossDayManual", isCrossDay: true),   // 非 Closed → 不计
        };

        var s = ReportStatBuilder.Build(MakeInput(details: details)).StoreStat;

        Assert.Equal(0, s.CrossDayOpenCount);
        Assert.Equal(2, s.CrossDayClosedCount);
    }

    [Fact]
    public void Cross_day_counts_are_store_level_only_and_daily_dim_stat_has_no_such_columns()
    {
        var details = new[]
        {
            Fact(detailId: R1, dishItemId: D1, stage: WorkflowStage.Prep, isCrossDay: true),
            Fact(detailId: R2, dishItemId: D1, stage: WorkflowStage.Closed, closedReason: "CrossDayManual", isCrossDay: true),
            Fact(detailId: R3, dishItemId: D1, stage: WorkflowStage.Done),
        };

        var stat = ReportStatBuilder.Build(MakeInput(
            details: details,
            dishNames: new Dictionary<Guid, string> { [D1] = "宫保鸡丁" }));

        Assert.NotEmpty(stat.DimStats);
        Assert.Equal(1, stat.StoreStat.CrossDayOpenCount);
        Assert.Equal(1, stat.StoreStat.CrossDayClosedCount);

        // Q9 / 设计 §9.8：DailyDimStat 只存维度指标，不加这两列
        Assert.Null(typeof(DailyDimStat).GetProperty("CrossDayOpenCount"));
        Assert.Null(typeof(DailyDimStat).GetProperty("CrossDayClosedCount"));
    }

    // ── §4.2 纯函数约定 ───────────────────────────────────────────────────────────

    [Fact]
    public void Build_is_deterministic_and_independent_of_input_order()
    {
        var input = MixedInput();

        var first = ReportStatBuilder.Build(input);
        var second = ReportStatBuilder.Build(input);
        Assert.Equal(Snapshot(first), Snapshot(second));

        var reversed = new ReportDayInput(
            input.StoreId,
            input.StatDate,
            input.BuiltAt,
            input.Details.Reverse().ToList(),
            input.Orders.Reverse().ToList(),
            input.StageLogs.Reverse().ToList(),
            new Dictionary<Guid, string>(input.StationNames.Reverse()),
            new Dictionary<Guid, string>(input.DishNames.Reverse()),
            new Dictionary<(Guid OrderId, Guid TableId), string?>(input.AreaNames.Reverse()));

        var shuffled = ReportStatBuilder.Build(reversed);
        Assert.Equal(Snapshot(first), Snapshot(shuffled));

        // 输出里的 Uid 一律留空（Builder 不生成 Guid → 两次调用逐字段相等）
        Assert.Equal(Guid.Empty, first.StoreStat.Uid);
        Assert.All(first.DimStats, dim => Assert.Equal(Guid.Empty, dim.Uid));
    }

    // ── 造数辅助 ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// 混合日数据（3 单 / 5 行 / 4 条 StageLog），覆盖十个维度与全部 §3.1 字段：
    /// R1 部分退+超时+完成（Lunch / 12 点 / 1F-A）；R2 赠菜（Lunch / 12 点 / 1F-A）；R3 报损未出品（Dinner / 18 点 / Area=null）；
    /// R4 无 DishItemId + MealPeriod=null（Unspecified / 23 点 / Area 字典缺）；R5 跳阶段完成（Dinner / 18 点 / Area=null）。
    /// </summary>
    private static ReportDayInput MixedInput() => MakeInput(
        details:
        [
            Fact(detailId: R1, orderId: O1, tableId: T1, dishItemId: D1, dishName: "宫保鸡丁",
                qty: 3m, cancelledQty: 1m, amount: 90m, remindCount: 2, isRemind: true,
                producedAtSet: true, producedSeconds: 200, isTimeout: true,
                stage: WorkflowStage.Done, mealPeriod: MealPeriod.Lunch,
                orderType: OrderType.DineIn, hour: 12),
            Fact(detailId: R2, orderId: O1, tableId: T1, dishItemId: D2, dishName: "鱼香肉丝",
                qty: 2m, giftQty: 2m, isGift: true, amount: 60m,
                producedAtSet: true, producedSeconds: 400,
                stage: WorkflowStage.Done, mealPeriod: MealPeriod.Lunch,
                orderType: OrderType.DineIn, hour: 12),
            Fact(detailId: R3, orderId: O2, tableId: T2, dishItemId: D1, dishName: "宫保鸡丁",
                qty: 1m, voidQty: 1m, amount: 40m,
                producedAtSet: false, producedSeconds: null,
                stage: WorkflowStage.Cook, mealPeriod: MealPeriod.Dinner,
                orderType: OrderType.Takeaway, hour: 18),
            Fact(detailId: R4, orderId: O3, tableId: T3, dishItemId: null, dishName: "赠品",
                qty: 1m, producedAtSet: true, producedSeconds: 50,
                stage: WorkflowStage.Done, mealPeriod: null,
                orderType: OrderType.Pickup, hour: 23),
            Fact(detailId: R5, orderId: O2, tableId: T2, dishItemId: D3, dishName: "酸辣汤",
                qty: 2m, producedAtSet: true, producedSeconds: 1000,
                stage: WorkflowStage.Done, skippedStages: "Cook", mealPeriod: MealPeriod.Dinner,
                orderType: OrderType.Takeaway, hour: 18),
        ],
        orders:
        [
            new ReportOrderFact(O1, OrderType.DineIn, 2),
            new ReportOrderFact(O2, OrderType.Takeaway, 3),
            new ReportOrderFact(O3, OrderType.Pickup, null),
        ],
        stageLogs:
        [
            new ReportStageFact(R1, S1, "Cook"),
            new ReportStageFact(R2, S2, "Cook"),
            new ReportStageFact(R3, S1, "Prep"),
            new ReportStageFact(R5, S2, "Expo"),
        ],
        stationNames: new Dictionary<Guid, string> { [S1] = "热菜" },
        dishNames: new Dictionary<Guid, string> { [D1] = "宫保鸡丁", [D2] = "鱼香肉丝", [D3] = "酸辣汤" },
        areaNames: new Dictionary<(Guid OrderId, Guid TableId), string?>
        {
            [(O1, T1)] = "1F-A",
            [(O2, T2)] = null,
        });

    private static ReportDayInput MakeInput(
        IEnumerable<ReportDetailFact>? details = null,
        IEnumerable<ReportOrderFact>? orders = null,
        IEnumerable<ReportStageFact>? stageLogs = null,
        Dictionary<Guid, string>? stationNames = null,
        Dictionary<Guid, string>? dishNames = null,
        Dictionary<(Guid OrderId, Guid TableId), string?>? areaNames = null) =>
        new(
            "S1",
            StatDate,
            BuiltAt,
            details?.ToList() ?? [],
            orders?.ToList() ?? [],
            stageLogs?.ToList() ?? [],
            stationNames ?? [],
            dishNames ?? [],
            areaNames ?? []);

    private static ReportDetailFact Fact(
        Guid? detailId = null,
        Guid? orderId = null,
        Guid? tableId = null,
        Guid? dishItemId = null,
        string dishName = "宫保鸡丁",
        decimal qty = 1m,
        decimal cancelledQty = 0m,
        decimal giftQty = 0m,
        bool isGift = false,
        decimal? unitPrice = 10m,
        decimal? amount = 10m,
        int remindCount = 0,
        bool isRemind = false,
        decimal voidQty = 0m,
        bool producedAtSet = false,
        int? producedSeconds = null,
        bool isTimeout = false,
        WorkflowStage stage = WorkflowStage.Cook,
        string? skippedStages = null,
        MealPeriod? mealPeriod = MealPeriod.Lunch,
        OrderType orderType = OrderType.DineIn,
        int hour = 12,
        bool isCrossDay = false,
        string? closedReason = null) =>
        new(
            detailId ?? Guid.NewGuid(),
            orderId ?? O1,
            tableId ?? T1,
            dishItemId,
            dishName,
            qty,
            cancelledQty,
            giftQty,
            isGift,
            unitPrice,
            amount,
            remindCount,
            isRemind,
            voidQty,
            producedAtSet,
            producedSeconds,
            isTimeout,
            stage,
            skippedStages,
            mealPeriod,
            orderType,
            hour,
            isCrossDay,
            closedReason);

    private static Guid DetailId(int index) =>
        Guid.Parse($"eeeeeeee-0000-0000-0000-{index:D12}");

    private static IReadOnlyList<DailyDimStat> Dims(ReportDayStat stat, string dimension) =>
        stat.DimStats.Where(d => d.Dimension == dimension).ToList();

    private static DailyDimStat Dim(ReportDayStat stat, string dimension, string dimKey) =>
        stat.DimStats.Single(d => d.Dimension == dimension && d.DimKey == dimKey);

    private static string Snapshot(ReportDayStat stat) => JsonSerializer.Serialize(stat);

    // ── 不变量比较辅助（§3.1/§3.2 共有字段之和）──────────────────────────────────

    private sealed record Agg(
        int OrderCount, int DetailCount, decimal TotalQty, decimal OutputQty,
        int CancelledCount, decimal CancelledQty, decimal CancelledAmount, int CancelledAmountCount,
        int RemindCount, decimal RemindQty, int GiftCount, decimal GiftQty,
        long SumElapsedSeconds, int ElapsedCount, int TimeoutCount, decimal TimeoutQty,
        int DoneCount, decimal VoidQty, decimal VoidAmount, int VoidAmountCount);

    private static readonly Agg ZeroAgg = new(
        0, 0, 0m, 0m, 0, 0m, 0m, 0, 0, 0m, 0, 0m, 0L, 0, 0, 0m, 0, 0m, 0m, 0);

    private static Agg FromStore(DailyStoreStat s) => new(
        s.OrderCount, s.DetailCount, s.TotalQty, s.OutputQty,
        s.CancelledCount, s.CancelledQty, s.CancelledAmount, s.CancelledAmountCount,
        s.RemindCount, s.RemindQty, s.GiftCount, s.GiftQty,
        s.SumElapsedSeconds, s.ElapsedCount, s.TimeoutCount, s.TimeoutQty,
        s.DoneCount, s.VoidQty, s.VoidAmount, s.VoidAmountCount);

    private static Agg FromDim(DailyDimStat d) => new(
        d.OrderCount, d.DetailCount, d.TotalQty, d.OutputQty,
        d.CancelledCount, d.CancelledQty, d.CancelledAmount, d.CancelledAmountCount,
        d.RemindCount, d.RemindQty, d.GiftCount, d.GiftQty,
        d.SumElapsedSeconds, d.ElapsedCount, d.TimeoutCount, d.TimeoutQty,
        d.DoneCount, d.VoidQty, d.VoidAmount, d.VoidAmountCount);

    private static Agg SumDims(IEnumerable<DailyDimStat> rows)
    {
        var total = ZeroAgg;
        foreach (var d in rows)
        {
            var x = FromDim(d);
            total = new Agg(
                total.OrderCount + x.OrderCount,
                total.DetailCount + x.DetailCount,
                total.TotalQty + x.TotalQty,
                total.OutputQty + x.OutputQty,
                total.CancelledCount + x.CancelledCount,
                total.CancelledQty + x.CancelledQty,
                total.CancelledAmount + x.CancelledAmount,
                total.CancelledAmountCount + x.CancelledAmountCount,
                total.RemindCount + x.RemindCount,
                total.RemindQty + x.RemindQty,
                total.GiftCount + x.GiftCount,
                total.GiftQty + x.GiftQty,
                total.SumElapsedSeconds + x.SumElapsedSeconds,
                total.ElapsedCount + x.ElapsedCount,
                total.TimeoutCount + x.TimeoutCount,
                total.TimeoutQty + x.TimeoutQty,
                total.DoneCount + x.DoneCount,
                total.VoidQty + x.VoidQty,
                total.VoidAmount + x.VoidAmount,
                total.VoidAmountCount + x.VoidAmountCount);
        }

        return total;
    }
}
