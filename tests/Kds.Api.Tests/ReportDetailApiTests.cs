namespace Kds.Api.Tests;

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 报表-卡7：明细报表端点 <c>GET /api/Admin/Reports/Details</c> + <c>export=csv</c> 契约测试
/// （设计 <c>docs/Design/reporting.md</c> §7 + §9；边界 B35–B42、B48–B53）。
/// </summary>
/// <remarks>
/// <para>
/// 走真宿主（真 Kestrel + 真 SQLite 迁移 + 真种子），用固定时钟 <see cref="Now"/>（本地 2026-12-15 12:03:20.789
/// → 当前营业日 2026-12-15）。明细行用 EF 直插隔离库；动态日期用 <see cref="Today"/> 计算。
/// </para>
/// <para>
/// 覆盖：Summary 全量不随页变 + 序号跨页连续（B35/B36）、page/pageSize 夹取（B37）、非法参数全套 Reason（B38）、
/// 跨月允许（B39）、92 天跨度上限（B40）、跨归档夹取与 Coverage（B41/B42）、SQLite decimal 文本陷阱（B48）、
/// keyword 通配符转义（B49）、CSV 全量 + BOM + 转义 + 列头（B50）、空结果（B51）、报损原因 JSON 数字码 / CSV 本地化 +
/// 备注（B52）、合成操作人原样（B53）、五类过滤/排序/ElapsedSeconds、餐别筛选、三语列头与鉴权 401/403/200。
/// </para>
/// </remarks>
public sealed class ReportDetailApiTests
{
    private const string DetailsPath = "/api/Admin/Reports/Details";
    private const string SummaryPath = "/api/Admin/Reports/Summary";
    private const string Password = "Passw0rd!2026";

    /// <summary>固定时钟：本地 2026-12-15 12:03:20.789（营业日开始 06:00 → 当前营业日 2026-12-15）。</summary>
    private static readonly DateTimeOffset Now = LocalTime(2026, 12, 15, 12, 3, 20, 789);

    private static readonly DateOnly Today = new(2026, 12, 15);

    // ── B35 ★ 明细 Summary 全量不随页变 ─────────────────────────────────────────

    [Fact]
    public async Task B35_Summary_is_full_set_and_independent_of_page()
    {
        await using var host = await StartHostAsync();
        var created = At(Today, 11, 0);
        var tableId = Guid.NewGuid();
        var orderId = await SeedOrderAsync(host, Today, "RD-B35-001", created, tableId);
        var specs = new List<DetailSpec>();
        for (var i = 0; i < 128; i++)
        {
            specs.Add(CancelSpec(cancelAt: created.AddMinutes(1)));
        }

        await SeedDetailsAsync(host, orderId, tableId, Today, specs, created);

        var first = await GetDetailsAsync(host, $"?type=Cancel&from={D(Today)}&to={D(Today)}&page=1&pageSize=50");
        var third = await GetDetailsAsync(host, $"?type=Cancel&from={D(Today)}&to={D(Today)}&page=3&pageSize=50");

        Assert.Equal("OK", first.ErrorCode);
        Assert.Equal("Cancel", first.Type);
        Assert.Equal(Today, first.FromDate);
        Assert.Equal(Today, first.ToDate);
        Assert.Null(first.MealPeriod);
        Assert.Null(first.Keyword);
        Assert.Equal(1, first.Page);
        Assert.Equal(50, first.PageSize);
        Assert.Equal(3, third.Page);
        Assert.Equal(TruncateToSeconds(Now), first.DataUpdatedAt);
        Assert.Equal(TruncateToSeconds(Now), third.DataUpdatedAt);
        Assert.False(first.Coverage.Partial);
        Assert.Equal(Today, first.Coverage.MainFrom);
        Assert.Equal(Today, first.Coverage.MainTo);
        Assert.Null(first.Coverage.Notice);

        Assert.Equal(128, first.Total);
        Assert.Equal(128, third.Total);
        Assert.Equal(first.Summary, third.Summary);
        Assert.Equal(128, first.Summary.Count);
        Assert.Equal(128m, first.Summary.Qty);
        Assert.Equal(1280m, first.Summary.Amount);
        Assert.Equal(128, first.Summary.AmountCount);

        Assert.Equal(50, first.Rows.Count);
        Assert.Equal(28, third.Rows.Count);
        Assert.Equal(1, first.Rows[0].Seq);
        Assert.Equal(50, first.Rows[^1].Seq);
        Assert.Equal(101, third.Rows[0].Seq);
        Assert.Equal(128, third.Rows[^1].Seq);
    }

    // ── B36 ★ 序号跨页连续 ────────────────────────────────────────────────────

    [Fact]
    public async Task B36_Seq_is_continuous_across_pages()
    {
        await using var host = await StartHostAsync();
        var created = At(Today, 11, 0);
        var tableId = Guid.NewGuid();
        var orderId = await SeedOrderAsync(host, Today, "RD-B36-001", created, tableId);
        var specs = Enumerable.Range(0, 101)
            .Select(_ => CancelSpec(cancelAt: created.AddMinutes(1)))
            .ToList();
        await SeedDetailsAsync(host, orderId, tableId, Today, specs, created);

        var second = await GetDetailsAsync(host, $"?type=Cancel&from={D(Today)}&to={D(Today)}&page=2&pageSize=50");
        Assert.Equal(101, second.Total);
        Assert.Equal(51, second.Rows[0].Seq);
        Assert.Equal(100, second.Rows[^1].Seq);

        var last = await GetDetailsAsync(host, $"?type=Cancel&from={D(Today)}&to={D(Today)}&page=3&pageSize=50");
        Assert.Single(last.Rows);
        Assert.Equal(101, last.Rows[0].Seq);
    }

    // ── B37 page/pageSize 夹取 ────────────────────────────────────────────────

    [Fact]
    public async Task B37_Page_and_pageSize_are_clamped()
    {
        await using var host = await StartHostAsync();
        var created = At(Today, 11, 0);
        var tableId = Guid.NewGuid();
        var orderId = await SeedOrderAsync(host, Today, "RD-B37-001", created, tableId);
        var specs = Enumerable.Range(0, 60)
            .Select(_ => CancelSpec(cancelAt: created.AddMinutes(1)))
            .ToList();
        await SeedDetailsAsync(host, orderId, tableId, Today, specs, created);

        var pageZero = await GetDetailsAsync(host, $"?type=Cancel&from={D(Today)}&to={D(Today)}&page=0&pageSize=10");
        Assert.Equal(1, pageZero.Page);
        Assert.Equal(10, pageZero.Rows.Count);
        Assert.Equal(1, pageZero.Rows[0].Seq);

        var bigSize = await GetDetailsAsync(host, $"?type=Cancel&from={D(Today)}&to={D(Today)}&pageSize=500");
        Assert.Equal(200, bigSize.PageSize);
        Assert.Equal(60, bigSize.Rows.Count);

        var zeroSize = await GetDetailsAsync(host, $"?type=Cancel&from={D(Today)}&to={D(Today)}&pageSize=0");
        Assert.Equal(50, zeroSize.PageSize);
        Assert.Equal(50, zeroSize.Rows.Count);

        var beyond = await GetDetailsAsync(host, $"?type=Cancel&from={D(Today)}&to={D(Today)}&page=99&pageSize=50");
        Assert.Equal(99, beyond.Page);
        Assert.Equal(60, beyond.Total);
        Assert.Empty(beyond.Rows);
    }

    // ── B38 ★ 非法参数（§7.1 Reason 集）──────────────────────────────────────

    [Fact]
    public async Task B38_Invalid_parameters_return_validation_errors()
    {
        await using var host = await StartHostAsync();
        var tooLongKeyword = new string('菜', 65);

        await AssertDetailErrorAsync(host, $"?from={D(Today)}&to={D(Today)}", "InvalidType");
        await AssertDetailErrorAsync(host, $"?type=&from={D(Today)}&to={D(Today)}", "InvalidType");
        await AssertDetailErrorAsync(host, $"?type=foo&from={D(Today)}&to={D(Today)}", "InvalidType");
        await AssertDetailErrorAsync(host, "?type=Cancel&range=foo", "InvalidRange");
        await AssertDetailErrorAsync(host, $"?type=Cancel&range=7d&from={D(Today)}", "DateRangeNotAllowed");
        await AssertDetailErrorAsync(host, $"?type=Cancel&range=today&from={D(Today)}&to={D(Today)}", "DateRangeNotAllowed");
        await AssertDetailErrorAsync(host, "?type=Cancel&range=today&date=2026/12/15", "InvalidDate");
        await AssertDetailErrorAsync(
            host, "?type=Cancel&range=custom&from=2026/07/01&to=2026-12-15", "InvalidFrom");
        await AssertDetailErrorAsync(
            host, "?type=Cancel&range=custom&from=2026-12-10&to=not-a-date", "InvalidTo");
        await AssertDetailErrorAsync(
            host, "?type=Cancel&range=custom&from=2026-12-10&to=2026-12-01", "InvalidDateRange");
        await AssertDetailErrorAsync(
            host, "?type=Cancel&range=custom&from=2026-12-10&to=2026-12-16", "DateInFuture");
        await AssertDetailErrorAsync(
            host, $"?type=Cancel&from={D(Today)}&to={D(Today)}&mealPeriod=brunch", "InvalidMealPeriod");
        await AssertDetailErrorAsync(
            host, $"?type=Cancel&from={D(Today)}&to={D(Today)}&keyword={Uri.EscapeDataString(tooLongKeyword)}",
            "KeywordTooLong");
        await AssertDetailErrorAsync(
            host, $"?type=Cancel&from={D(Today)}&to={D(Today)}&export=pdf", "InvalidExport");
        await AssertDetailErrorAsync(
            host, $"?type=Cancel&from={D(Today)}&to={D(Today)}&export=csv&lang=fr", "InvalidLang");

        // 非数字 page（模型绑定 400）
        using var badPage = await host.Client.GetAsync(DetailsPath + $"?type=Cancel&page=abc");
        Assert.Equal(HttpStatusCode.BadRequest, badPage.StatusCode);
    }

    // ── B39 跨月自定义区间（明细允许，Summary 拒绝）───────────────────────────

    [Fact]
    public async Task B39_Details_allows_cross_month_while_summary_rejects()
    {
        await using var host = await StartHostAsync();

        var details = await GetDetailsAsync(host, "?type=Cancel&range=custom&from=2026-11-20&to=2026-12-05");
        Assert.Equal("OK", details.ErrorCode);
        Assert.Equal(new DateOnly(2026, 11, 20), details.FromDate);
        Assert.Equal(new DateOnly(2026, 12, 5), details.ToDate);
        Assert.False(details.Coverage.Partial);

        using var response = await host.Client.GetAsync(
            SummaryPath + "?range=custom&from=2026-11-20&to=2026-12-05");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Equal("CrossMonthNotAllowed", error.Reason);
    }

    // ── B40 自定义跨度上限（明细 92 天，Summary 31 天）────────────────────────

    [Fact]
    public async Task B40_Details_span_cap_is_92_days()
    {
        await using var host = await StartHostAsync();
        // 保留期拉到 365 天：让 92 天/93 天都落在主库段内（默认 90 天时更早的日期走归档夹取，见 B41）
        await UpdateStoreConfigAsync(host, config => config.OrderRetentionDays = 365);

        var from92 = Today.AddDays(-91);
        var ok = await GetDetailsAsync(host, $"?type=Cancel&from={D(from92)}&to={D(Today)}");
        Assert.Equal("OK", ok.ErrorCode);
        Assert.Equal(from92, ok.FromDate);
        Assert.Equal(Today, ok.ToDate);

        var from93 = Today.AddDays(-92);
        await AssertDetailErrorAsync(
            host, $"?type=Cancel&from={D(from93)}&to={D(Today)}", "DateRangeTooLarge");

        var sumFrom = Today.AddDays(-31);
        using var response = await host.Client.GetAsync(
            SummaryPath + $"?range=custom&from={D(sumFrom)}&to={D(Today)}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
        Assert.Equal("DateRangeTooLarge", error.Reason);
    }

    // ── B41 ★ 跨归档卷查询（预留）：夹取主库段 + Coverage.Partial ─────────────

    [Fact]
    public async Task B41_Archive_gap_clamps_to_main_and_reports_coverage()
    {
        await using var host = await StartHostAsync();
        await UpdateStoreConfigAsync(host, config => config.OrderRetentionDays = 90);

        var archivedDate = Today.AddDays(-100);
        var mainDate = Today.AddDays(-10);
        var archivedTable = Guid.NewGuid();
        var archivedOrder = await SeedOrderAsync(host, archivedDate, "RD-B41-OLD", At(archivedDate, 11, 0), archivedTable);
        await SeedDetailAsync(host, archivedOrder, archivedTable, archivedDate, 1,
            CancelSpec(cancelAt: At(archivedDate, 11, 5)), At(archivedDate, 11, 0));
        var mainTable = Guid.NewGuid();
        var mainOrder = await SeedOrderAsync(host, mainDate, "RD-B41-NEW", At(mainDate, 11, 0), mainTable);
        await SeedDetailAsync(host, mainOrder, mainTable, mainDate, 1,
            CancelSpec(cancelAt: At(mainDate, 11, 5)), At(mainDate, 11, 0));

        var from = Today.AddDays(-120);
        var dto = await GetDetailsAsync(host, $"?type=Cancel&from={D(from)}&to={D(Today)}");

        Assert.Equal("OK", dto.ErrorCode);
        Assert.Equal(from, dto.FromDate);
        Assert.Equal(Today, dto.ToDate);
        Assert.True(dto.Coverage.Partial);
        Assert.Equal("ArchiveUnavailable", dto.Coverage.Notice);
        Assert.Equal(Today.AddDays(-90), dto.Coverage.MainFrom);
        Assert.Equal(Today, dto.Coverage.MainTo);
        Assert.Null(dto.Coverage.ArchiveFrom);
        Assert.Null(dto.Coverage.ArchiveTo);
        Assert.Equal(from, dto.Coverage.UncoveredFrom);
        Assert.Equal(Today.AddDays(-91), dto.Coverage.UncoveredTo);

        // Rows / Total / Summary 只含主库段（archivedDate 的行不计）
        Assert.Equal(1, dto.Total);
        Assert.Single(dto.Rows);
        Assert.Equal(mainDate, dto.Rows[0].BusinessDate);
        Assert.Equal("RD-B41-NEW", dto.Rows[0].PosOrderNo);
        Assert.Equal("Main", dto.Rows[0].Source);
        Assert.Equal(1, dto.Summary.Count);
        Assert.Equal(1m, dto.Summary.Qty);
    }

    // ── B42 主库段内无覆盖（全早于保留期）─────────────────────────────────────

    [Fact]
    public async Task B42_Range_entirely_before_retention_is_empty_with_uncovered_coverage()
    {
        await using var host = await StartHostAsync();
        await UpdateStoreConfigAsync(host, config => config.OrderRetentionDays = 90);

        var from = Today.AddDays(-200);
        var to = Today.AddDays(-150);
        var tableId = Guid.NewGuid();
        var orderId = await SeedOrderAsync(host, to, "RD-B42-001", At(to, 11, 0), tableId);
        await SeedDetailAsync(host, orderId, tableId, to, 1,
            CancelSpec(cancelAt: At(to, 11, 5)), At(to, 11, 0));

        var dto = await GetDetailsAsync(host, $"?type=Cancel&from={D(from)}&to={D(to)}");

        Assert.Equal("OK", dto.ErrorCode);
        Assert.True(dto.Coverage.Partial);
        Assert.Equal("ArchiveUnavailable", dto.Coverage.Notice);
        Assert.Null(dto.Coverage.MainFrom);
        Assert.Null(dto.Coverage.MainTo);
        Assert.Null(dto.Coverage.ArchiveFrom);
        Assert.Null(dto.Coverage.ArchiveTo);
        Assert.Equal(from, dto.Coverage.UncoveredFrom);
        Assert.Equal(to, dto.Coverage.UncoveredTo);
        Assert.Equal(0, dto.Total);
        Assert.Empty(dto.Rows);
        Assert.Equal(0, dto.Summary.Count);
        Assert.Equal(0m, dto.Summary.Qty);
        Assert.Null(dto.Summary.Amount);
        Assert.Equal(0, dto.Summary.AmountCount);
    }

    // ── B48 ★ SQLite decimal 文本陷阱 ──────────────────────────────────────────

    [Fact]
    public async Task B48_Sqlite_decimal_text_is_compared_numerically()
    {
        await using var host = await StartHostAsync();
        var created = At(Today, 11, 0);
        var tableId = Guid.NewGuid();
        var orderId = await SeedOrderAsync(host, Today, "RD-B48-001", created, tableId);

        await SeedDetailsAsync(host, orderId, tableId, Today,
        [
            // 退菜 0.5（含） / 退菜 0 但 CancelAt 非空（不含）
            CancelledSpec(cancelledQty: 0.5m, amount: 20.88m, cancelAt: created.AddMinutes(1)),
            CancelledSpec(cancelledQty: 0m, amount: 20.88m, cancelAt: created.AddMinutes(2)),
            // 报损 1（含） / 报损 0 但 VoidAt 非空（不含）
            VoidSpec(voidQty: 1m, amount: 20.88m, voidAt: created.AddMinutes(3)),
            VoidSpec(voidQty: 0m, amount: 20.88m, voidAt: created.AddMinutes(4)),
        ], created);

        var cancel = await GetDetailsAsync(host, $"?type=Cancel&from={D(Today)}&to={D(Today)}");
        Assert.Equal(1, cancel.Total);
        Assert.Single(cancel.Rows);
        Assert.Equal(0.5m, cancel.Rows[0].CancelledQty);
        Assert.Equal(20.88m, cancel.Rows[0].Amount);
        Assert.Equal(0.5m, cancel.Summary.Qty);
        Assert.Equal(20.88m, cancel.Summary.Amount);
        Assert.Equal(1, cancel.Summary.AmountCount);

        var voidRows = await GetDetailsAsync(host, $"?type=Void&from={D(Today)}&to={D(Today)}");
        Assert.Equal(1, voidRows.Total);
        Assert.Single(voidRows.Rows);
        Assert.Equal(1m, voidRows.Rows[0].VoidQty);
        Assert.Equal(1m, voidRows.Summary.Qty);
        Assert.Equal(20.88m, voidRows.Summary.Amount);
        Assert.Equal(1, voidRows.Summary.AmountCount);
    }

    // ── B49 keyword 通配符转义 + 三字段匹配 ───────────────────────────────────

    [Fact]
    public async Task B49_Keyword_wildcards_are_escaped_and_match_three_fields()
    {
        await using var host = await StartHostAsync();
        var created = At(Today, 11, 0);
        var tableId = Guid.NewGuid();
        var orderId = await SeedOrderAsync(host, Today, "RD-B49-001", created, tableId);
        await SeedDetailsAsync(host, orderId, tableId, Today,
        [
            CancelSpec(cancelAt: created.AddMinutes(1), dishName: "100%_辣", tableNo: "A01", waiterName: "张服务"),
            CancelSpec(cancelAt: created.AddMinutes(1), dishName: "1000辣", tableNo: "A02", waiterName: "李服务"),
            CancelSpec(cancelAt: created.AddMinutes(1), dishName: "普通菜", tableNo: "B03", waiterName: "王服务"),
        ], created);

        var literalPercent = await GetDetailsAsync(
            host, $"?type=Cancel&from={D(Today)}&to={D(Today)}&keyword={Uri.EscapeDataString("100%")}");
        Assert.Equal(1, literalPercent.Total);
        Assert.Equal("100%_辣", literalPercent.Rows[0].DishName);

        var onlyPercent = await GetDetailsAsync(
            host, $"?type=Cancel&from={D(Today)}&to={D(Today)}&keyword={Uri.EscapeDataString("%")}");
        Assert.Equal(1, onlyPercent.Total);
        Assert.Equal("100%_辣", onlyPercent.Rows[0].DishName);

        var onlyUnderscore = await GetDetailsAsync(
            host, $"?type=Cancel&from={D(Today)}&to={D(Today)}&keyword={Uri.EscapeDataString("_")}");
        Assert.Equal(1, onlyUnderscore.Total);
        Assert.Equal("100%_辣", onlyUnderscore.Rows[0].DishName);

        // keyword 命中 WaiterName / TableNo / DishName 任一
        var byWaiter = await GetDetailsAsync(
            host, $"?type=Cancel&from={D(Today)}&to={D(Today)}&keyword={Uri.EscapeDataString("张")}");
        Assert.Equal(1, byWaiter.Total);
        Assert.Equal("A01", byWaiter.Rows[0].TableNo);
        Assert.Equal("张", byWaiter.Keyword);

        var byTable = await GetDetailsAsync(host, $"?type=Cancel&from={D(Today)}&to={D(Today)}&keyword=A02");
        Assert.Equal(1, byTable.Total);
        Assert.Equal("1000辣", byTable.Rows[0].DishName);

        var byDish = await GetDetailsAsync(
            host, $"?type=Cancel&from={D(Today)}&to={D(Today)}&keyword={Uri.EscapeDataString("普通")}");
        Assert.Equal(1, byDish.Total);
        Assert.Equal("普通菜", byDish.Rows[0].DishName);

        // 前后空格 Trim 后匹配，并回显 Trim 值
        var trimmed = await GetDetailsAsync(
            host, $"?type=Cancel&from={D(Today)}&to={D(Today)}&keyword={Uri.EscapeDataString("  普通  ")}");
        Assert.Equal(1, trimmed.Total);
        Assert.Equal("普通", trimmed.Keyword);
    }

    // ── B50 ★ export=csv 全量 ─────────────────────────────────────────────────

    [Fact]
    public async Task B50_Export_csv_streams_all_rows_with_bom_headers_and_escaping()
    {
        await using var host = await StartHostAsync();
        var created = At(Today, 11, 0);
        var tableId = Guid.NewGuid();
        var orderId = await SeedOrderAsync(host, Today, "RD-B50-001", created, tableId);

        var specs = new List<DetailSpec>
        {
            // 特殊行：CancelAt 最新 → 排第 1 行；含逗号/引号菜名、金额 null、服务台空、单价 58.00
            new()
            {
                DishName = "招牌, \"烤鱼\"",
                Qty = 2m,
                CancelledQty = 2m,
                UnitPrice = 58.00m,
                Amount = null,
                CancelAt = created.AddHours(1),
                CancelBy = "admin",
                CancelReason = null,
                TableNo = "A05",
                WaiterName = null,
                QtyStepSnapshot = 1m,
            },
        };
        for (var i = 0; i < 127; i++)
        {
            specs.Add(CancelSpec(cancelAt: created.AddMinutes(1)));
        }

        await SeedDetailsAsync(host, orderId, tableId, Today, specs, created);

        using var response = await host.Client.GetAsync(
            DetailsPath + $"?type=Cancel&from={D(Today)}&to={D(Today)}&page=1&pageSize=50&export=csv");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("utf-8", response.Content.Headers.ContentType?.CharSet);

        var updatedAtHeader = Assert.Single(response.Headers.GetValues("X-Kds-DataUpdatedAt"));
        Assert.Equal(
            TruncateToSeconds(Now).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture),
            updatedAtHeader);
        Assert.Equal(
            "attachment; filename=\"report-Cancel-2026-12-15_2026-12-15.csv\"",
            response.Content.Headers.ContentDisposition?.ToString());
        Assert.True(response.Headers.CacheControl?.NoStore);

        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]);

        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.EndsWith("\r\n", text, StringComparison.Ordinal);
        var lines = text.Split("\r\n");
        Assert.Equal(string.Empty, lines[^1]);

        var header = lines[0];
        Assert.Equal(
            "序号,日期,单号,台号,服务员,菜品,数量,单价,小计,下单时间,退菜时间,退菜人,退菜原因,等待时长(秒)",
            header);

        var dataLines = lines[..^1];
        Assert.Equal(1 + 128, dataLines.Length);

        // Seq 从 1 连续到 128（不是只导当前页 50 行）
        for (var i = 1; i <= 128; i++)
        {
            var fields = CsvSplit(dataLines[i]);
            Assert.Equal(14, fields.Length);
            Assert.Equal(i.ToString(CultureInfo.InvariantCulture), fields[0]);
        }

        // 第 1 条 = 特殊行：逗号/引号转义、金额 null → 空单元格、小数去尾 0
        var special = CsvSplit(dataLines[1]);
        Assert.Equal("2026-12-15", special[1]);
        Assert.Equal("RD-B50-001", special[2]);
        Assert.Equal("A05", special[3]);
        Assert.Equal(string.Empty, special[4]);
        Assert.Equal("招牌, \"烤鱼\"", special[5]);
        Assert.Equal("2", special[6]);
        Assert.Equal("58", special[7]);
        Assert.Equal(string.Empty, special[8]);
        Assert.Equal("2026-12-15 11:00:00", special[9]);
        Assert.Equal("2026-12-15 12:00:00", special[10]);
        Assert.Equal("admin", special[11]);
        Assert.Equal(string.Empty, special[12]);
        Assert.Equal("3600", special[13]);

        // 原样文本含 CSV 引号 + 双写
        Assert.Contains("\"招牌, \"\"烤鱼\"\"\"", dataLines[1], StringComparison.Ordinal);

        // 普通行：金额 10（去尾 0）、退菜人合成值原样
        var normal = CsvSplit(dataLines[2]);
        Assert.Equal("10", normal[7]);
        Assert.Equal("10", normal[8]);
        Assert.Equal("PosEvent:Item.Remove", normal[11]);
        Assert.Equal("客人不要了", normal[12]);
        Assert.Equal("60", normal[13]);
    }

    // ── B51 明细空结果 ────────────────────────────────────────────────────────

    [Fact]
    public async Task B51_Empty_result_returns_zero_summary_and_header_only_csv()
    {
        await using var host = await StartHostAsync();

        var dto = await GetDetailsAsync(host, $"?type=Timeout&from={D(Today)}&to={D(Today)}");
        Assert.Equal("OK", dto.ErrorCode);
        Assert.Equal(0, dto.Total);
        Assert.Empty(dto.Rows);
        Assert.Equal(0, dto.Summary.Count);
        Assert.Equal(0m, dto.Summary.Qty);
        Assert.Null(dto.Summary.Amount);
        Assert.Equal(0, dto.Summary.AmountCount);
        Assert.False(dto.Coverage.Partial);

        using var response = await host.Client.GetAsync(
            DetailsPath + $"?type=Timeout&from={D(Today)}&to={D(Today)}&export=csv");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.Equal(
            "序号,日期,单号,台号,服务员,菜品,数量,单价,小计,下单时间,制作完成时间,出品耗时(秒),超时阈值(秒),超时秒数\r\n",
            text);
    }

    // ── B52 报损原因 / 备注（JSON 数字码 vs CSV 本地化文案）─────────────────────

    [Fact]
    public async Task B52_Void_reason_is_numeric_in_json_and_localized_in_csv()
    {
        await using var host = await StartHostAsync();
        var created = At(Today, 11, 0);
        var tableId = Guid.NewGuid();
        var orderId = await SeedOrderAsync(host, Today, "RD-B52-001", created, tableId);
        await SeedDetailsAsync(host, orderId, tableId, Today,
        [
            VoidSpec(voidQty: 1m, amount: 20m, voidAt: created.AddMinutes(30),
                voidBy: "admin", reasonCode: 99, remark: "客人不要了", qty: 1m, dishName: "宫保鸡丁"),
            VoidSpec(voidQty: 2m, amount: null, voidAt: created.AddMinutes(10),
                voidBy: "PosEvent:Item.Void", reasonCode: null, remark: null, qty: 2m, dishName: "水煮鱼"),
        ], created);

        var json = await GetDetailsAsync(host, $"?type=Void&from={D(Today)}&to={D(Today)}");
        Assert.Equal(2, json.Total);
        // Void 排序：VoidAt DESC → 30 分前的行在前
        Assert.Equal(99, json.Rows[0].VoidReasonCode);
        Assert.Equal("客人不要了", json.Rows[0].VoidRemark);
        Assert.Equal("admin", json.Rows[0].VoidBy);
        Assert.Null(json.Rows[1].VoidReasonCode);
        Assert.Null(json.Rows[1].VoidRemark);
        Assert.Equal("PosEvent:Item.Void", json.Rows[1].VoidBy);
        Assert.Equal(2, json.Summary.Count);
        Assert.Equal(3m, json.Summary.Qty);
        Assert.Equal(20m, json.Summary.Amount);
        Assert.Equal(1, json.Summary.AmountCount);

        using var response = await host.Client.GetAsync(
            DetailsPath + $"?type=Void&from={D(Today)}&to={D(Today)}&export=csv");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        var lines = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3).Split("\r\n");
        Assert.Equal(string.Empty, lines[^1]);
        lines = lines[..^1];
        Assert.Equal(
            "序号,日期,单号,台号,服务员,菜品,数量,报损份数,单价,小计,下单时间,报损时间,报损人,报损原因,备注",
            lines[0]);
        Assert.Equal(3, lines.Length);

        var first = CsvSplit(lines[1]);
        Assert.Equal(15, first.Length);
        Assert.Equal("宫保鸡丁", first[5]);
        Assert.Equal("1", first[7]);
        Assert.Equal("admin", first[12]);
        Assert.Equal("其他", first[13]);
        Assert.Equal("客人不要了", first[14]);

        var second = CsvSplit(lines[2]);
        Assert.Equal("水煮鱼", second[5]);
        Assert.Equal("2", second[7]);
        Assert.Equal(string.Empty, second[9]);
        Assert.Equal("PosEvent:Item.Void", second[12]);
        Assert.Equal(string.Empty, second[13]);
        Assert.Equal(string.Empty, second[14]);
    }

    // ── 三语列头 + void.reason.* 本地化 + 未知码回数字串 ───────────────────────

    [Fact]
    public async Task Csv_headers_and_void_reason_follow_lang()
    {
        await using var host = await StartHostAsync();
        var created = At(Today, 11, 0);
        var tableId = Guid.NewGuid();
        var orderId = await SeedOrderAsync(host, Today, "RD-LANG-001", created, tableId);
        await SeedDetailsAsync(host, orderId, tableId, Today,
        [
            VoidSpec(voidQty: 1m, amount: 10m, voidAt: created.AddMinutes(5),
                voidBy: "admin", reasonCode: 99, remark: "备注", qty: 1m),
            VoidSpec(voidQty: 1m, amount: 10m, voidAt: created.AddMinutes(4),
                voidBy: "admin", reasonCode: 123, remark: null, qty: 1m),
        ], created);

        var en = await GetCsvAsync(host, $"?type=Void&from={D(Today)}&to={D(Today)}&export=csv&lang=en-US");
        Assert.Equal(
            "#,Date,Order no.,Table,Waiter,Dish,Qty,Voided qty,Unit price,Amount,Ordered at,Voided at,Voided by,Void reason,Note",
            en[0]);
        Assert.Equal("Other", CsvSplit(en[1])[13]);
        Assert.Equal("123", CsvSplit(en[2])[13]);

        var tw = await GetCsvAsync(host, $"?type=Void&from={D(Today)}&to={D(Today)}&export=csv&lang=zh-TW");
        Assert.Equal(
            "序號,日期,單號,枱號,服務員,菜品,數量,報損份數,單價,小計,下單時間,報損時間,報損人,報損原因,備註",
            tw[0]);
        Assert.Equal("其他", CsvSplit(tw[1])[13]);

        var zh = await GetCsvAsync(host, $"?type=Void&from={D(Today)}&to={D(Today)}&export=csv&lang=zh-cn");
        Assert.Equal(
            "序号,日期,单号,台号,服务员,菜品,数量,报损份数,单价,小计,下单时间,报损时间,报损人,报损原因,备注",
            zh[0]);
        Assert.Equal("其他", CsvSplit(zh[1])[13]);

        // All 列头 17 列（zh-CN）
        var all = await GetCsvAsync(host, $"?type=All&from={D(Today)}&to={D(Today)}&export=csv");
        Assert.Equal(
            "序号,日期,单号,台号,服务员,菜品,数量,单价,小计,下单时间,工序,退菜份数,退菜原因,催单次数,超时秒数,报损份数,报损原因",
            all[0]);
    }

    // ── B53 合成操作人展示（JSON 原样 / CSV 原值）──────────────────────────────

    [Fact]
    public async Task B53_Synthesized_operator_is_returned_verbatim()
    {
        await using var host = await StartHostAsync();
        var created = At(Today, 11, 0);
        var tableId = Guid.NewGuid();
        var orderId = await SeedOrderAsync(host, Today, "RD-B53-001", created, tableId);
        await SeedDetailsAsync(host, orderId, tableId, Today,
        [
            CancelSpec(cancelAt: created.AddMinutes(5), cancelBy: "PosEvent:Item.Remove"),
            VoidSpec(voidQty: 1m, amount: 10m, voidAt: created.AddMinutes(6),
                voidBy: "admin", reasonCode: 20, remark: null, qty: 1m, dishName: "水煮鱼"),
        ], created);

        var cancel = await GetDetailsAsync(host, $"?type=Cancel&from={D(Today)}&to={D(Today)}");
        Assert.Equal("PosEvent:Item.Remove", cancel.Rows[0].CancelBy);

        var voidRows = await GetDetailsAsync(host, $"?type=Void&from={D(Today)}&to={D(Today)}");
        Assert.Equal("admin", voidRows.Rows[0].VoidBy);

        var csv = await GetCsvAsync(host, $"?type=Cancel&from={D(Today)}&to={D(Today)}&export=csv");
        Assert.Equal("PosEvent:Item.Remove", CsvSplit(csv[1])[11]);
    }

    // ── 五类过滤 / 排序 / ElapsedSeconds / 已删行排除 ──────────────────────────

    [Fact]
    public async Task Five_types_filter_sort_and_elapsed_seconds()
    {
        await using var host = await StartHostAsync();
        var created = At(Today, 11, 0);
        var tableId = Guid.NewGuid();
        var orderId = await SeedOrderAsync(host, Today, "RD-TYPES-001", created, tableId);
        await SeedDetailsAsync(host, orderId, tableId, Today,
        [
            // line1 退菜（CancelAt 11:05，Qty=3 部分退 1，不折算）
            new()
            {
                Qty = 3m, CancelledQty = 1m, Amount = 30m, UnitPrice = 10m,
                CancelAt = created.AddMinutes(5), CancelBy = "PosEvent:Item.Remove",
                CancelReason = "客人反馈不好吃", ProducedSeconds = null,
            },
            // line2 催单
            new()
            {
                Qty = 2m, Amount = 20m, UnitPrice = 10m,
                RemindCount = 4, RemindAt = created.AddMinutes(10), RemindBy = "PosEvent:Item.Remind",
            },
            // line3 超时（Qty=2，TimeoutSeconds=300）
            new()
            {
                Qty = 2m, Amount = 20m, UnitPrice = 10m,
                IsTimeout = true, TimeoutSeconds = 300, ProducedSeconds = 1200, TotalTimeoutSeconds = 900,
            },
            // line4 报损
            new()
            {
                Qty = 1m, VoidQty = 1m, Amount = 10m, UnitPrice = 10m,
                VoidAt = created.AddMinutes(20), VoidBy = "admin",
                VoidReasonCode = 10, VoidRemark = "上错", ProducedSeconds = 240,
            },
            // line5 普通行（仅 All 可见）
            new() { Qty = 1m, Amount = 10m, UnitPrice = 10m, ProducedSeconds = 90 },
            // line6 已删行（任何 type 都不含）
            new()
            {
                Qty = 1m, CancelledQty = 1m, Amount = 10m,
                CancelAt = created.AddMinutes(1), ProducedSeconds = 50, IsDeleted = true,
            },
            // line7 退菜（CancelAt 11:15 → Cancel 排序第一）
            new()
            {
                Qty = 1m, CancelledQty = 1m, Amount = 10m, UnitPrice = 10m,
                CancelAt = created.AddMinutes(15), CancelBy = "admin", CancelReason = "做错菜", ProducedSeconds = 80,
            },
        ], created);

        var cancel = await GetDetailsAsync(host, $"?type=Cancel&from={D(Today)}&to={D(Today)}");
        Assert.Equal(2, cancel.Total);
        Assert.Equal(7, cancel.Rows[0].LineNo);
        Assert.Equal(900, cancel.Rows[0].ElapsedSeconds);
        Assert.Equal(1, cancel.Rows[1].LineNo);
        Assert.Equal(300, cancel.Rows[1].ElapsedSeconds);
        Assert.Equal(3m, cancel.Rows[1].Qty);
        Assert.Equal(1m, cancel.Rows[1].CancelledQty);
        Assert.Equal(30m, cancel.Rows[1].Amount);
        Assert.Equal("Done", cancel.Rows[1].Stage);
        Assert.Equal("Lunch", cancel.Rows[1].MealPeriod);
        Assert.Equal("Main", cancel.Rows[1].Source);
        Assert.Equal(2, cancel.Summary.Count);
        Assert.Equal(2m, cancel.Summary.Qty);
        Assert.Equal(40m, cancel.Summary.Amount);

        var remind = await GetDetailsAsync(host, $"?type=Remind&from={D(Today)}&to={D(Today)}");
        Assert.Equal(1, remind.Total);
        Assert.Equal(4, remind.Rows[0].RemindCount);
        Assert.Equal(600, remind.Rows[0].ElapsedSeconds);
        Assert.Equal(created.AddMinutes(10), remind.Rows[0].RemindAt);
        Assert.Equal(2m, remind.Summary.Qty);
        Assert.Equal(20m, remind.Summary.Amount);

        var timeout = await GetDetailsAsync(host, $"?type=Timeout&from={D(Today)}&to={D(Today)}");
        Assert.Equal(1, timeout.Total);
        Assert.Equal(300, timeout.Rows[0].TimeoutSeconds);
        Assert.Equal(1200, timeout.Rows[0].ProducedSeconds);
        Assert.Equal(900, timeout.Rows[0].TotalTimeoutSeconds);
        Assert.True(timeout.Rows[0].IsTimeout);
        Assert.Equal(300, timeout.Rows[0].ElapsedSeconds);
        Assert.Equal(2m, timeout.Summary.Qty);

        var voidRows = await GetDetailsAsync(host, $"?type=Void&from={D(Today)}&to={D(Today)}");
        Assert.Equal(1, voidRows.Total);
        Assert.Equal(1m, voidRows.Rows[0].VoidQty);
        Assert.Equal(10, voidRows.Rows[0].VoidReasonCode);
        Assert.Equal(240, voidRows.Rows[0].ElapsedSeconds);
        Assert.Equal(1m, voidRows.Summary.Qty);

        var all = await GetDetailsAsync(host, $"?type=All&from={D(Today)}&to={D(Today)}");
        Assert.Equal(6, all.Total);
        Assert.Equal([1, 2, 3, 4, 5, 7], all.Rows.Select(row => row.LineNo).ToArray());
        var first = all.Rows[0];
        Assert.Equal("RD-TYPES-001", first.PosOrderNo);
        Assert.Equal(Today, first.BusinessDate);
        Assert.Null(first.ElapsedSeconds);
        Assert.Equal(1200, all.Rows[2].ElapsedSeconds);
        Assert.Equal(6, all.Summary.Count);
        Assert.Equal(10m, all.Summary.Qty);
    }

    // ── 餐别筛选 + 回显归一化 + 日期范围 token 与 Summary 一致 ──────────────────

    [Fact]
    public async Task Meal_period_filter_and_token_ranges_match_summary()
    {
        await using var host = await StartHostAsync();
        var created = At(Today, 11, 0);
        var tableId = Guid.NewGuid();
        var orderId = await SeedOrderAsync(host, Today, "RD-MEAL-001", created, tableId);
        await SeedDetailsAsync(host, orderId, tableId, Today,
        [
            CancelSpec(cancelAt: created.AddMinutes(1), mealPeriod: MealPeriod.Lunch, dishName: "午餐菜"),
            CancelSpec(cancelAt: created.AddMinutes(2), mealPeriod: MealPeriod.Dinner, dishName: "晚餐菜"),
        ], created);

        var lunch = await GetDetailsAsync(
            host, $"?type=Cancel&from={D(Today)}&to={D(Today)}&mealPeriod=lunch");
        Assert.Equal("Lunch", lunch.MealPeriod);
        Assert.Equal(1, lunch.Total);
        Assert.Equal("午餐菜", lunch.Rows[0].DishName);

        var dinner = await GetDetailsAsync(host, $"?type=Cancel&from={D(Today)}&to={D(Today)}&mealPeriod=DINNER");
        Assert.Equal("Dinner", dinner.MealPeriod);
        Assert.Equal(1, dinner.Total);
        Assert.Equal("晚餐菜", dinner.Rows[0].DishName);

        var all = await GetDetailsAsync(host, $"?type=Cancel&from={D(Today)}&to={D(Today)}");
        Assert.Equal(2, all.Total);
        Assert.Null(all.MealPeriod);

        // range/date token 与 Summary 得到完全一致的 FromDate/ToDate
        var summary = await host.GetAsync<ReportSummaryDto>(SummaryPath + "?range=7d");
        var details = await GetDetailsAsync(host, "?type=All&range=7d");
        Assert.Equal(summary.FromDate, details.FromDate);
        Assert.Equal(summary.ToDate, details.ToDate);
    }

    // ── 鉴权（§10：RequireAdminPermission(ViewReports)，export=csv 同策略）──────

    [Fact]
    public async Task Details_requires_admin_session_and_view_reports_permission()
    {
        await using var host = await StartHostAsync();
        await host.SeedAccountAsync("viewer1", Password, accountType: "Admin", role: "Viewer");
        await host.SeedAccountAsync("operator1", Password, accountType: "Admin", role: "Operator");
        var query = $"?type=Cancel&from={D(Today)}&to={D(Today)}";

        using var anonymous = host.CreateAnonymousClient();
        using (var response = await anonymous.GetAsync(DetailsPath + query))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("AUTH_REQUIRED", error.ErrorCode);
        }

        using (var csvResponse = await anonymous.GetAsync(DetailsPath + query + "&export=csv"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, csvResponse.StatusCode);
        }

        using var operatorClient = host.CreateAnonymousClient();
        Assert.Equal(HttpStatusCode.OK, await LoginAsync(operatorClient, "operator1"));
        using (var response = await operatorClient.GetAsync(DetailsPath + query))
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("FORBIDDEN", error.ErrorCode);
        }

        using var viewerClient = host.CreateAnonymousClient();
        Assert.Equal(HttpStatusCode.OK, await LoginAsync(viewerClient, "viewer1"));
        using (var response = await viewerClient.GetAsync(DetailsPath + query))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = KdsApiTestHost.Parse<ReportDetailPageDto>(await response.Content.ReadAsStringAsync());
            Assert.Equal("OK", body.ErrorCode);
        }

        using var ownerResponse = await host.Client.GetAsync(DetailsPath + query);
        Assert.Equal(HttpStatusCode.OK, ownerResponse.StatusCode);
    }

    // ── 公共辅助 ───────────────────────────────────────────────────────────────

    private static Task<KdsApiTestHost> StartHostAsync()
        => KdsApiTestHost.StartAsync(clock: new FixedClock(Now));

    private static DateTimeOffset LocalTime(int year, int month, int day, int hour, int minute, int second, int millisecond)
    {
        var local = new DateTime(year, month, day, hour, minute, second, millisecond, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    private static DateTimeOffset At(DateOnly date, int hour, int minute)
        => LocalTime(date.Year, date.Month, date.Day, hour, minute, 0, 0);

    private static string D(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var offset = value.Offset;
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(offset);
    }

    private static Task<ReportDetailPageDto> GetDetailsAsync(KdsApiTestHost host, string query)
        => host.GetAsync<ReportDetailPageDto>(DetailsPath + query);

    private static async Task<string[]> GetCsvAsync(KdsApiTestHost host, string query)
    {
        using var response = await host.Client.GetAsync(DetailsPath + query);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]);
        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        var lines = text.Split("\r\n");
        Assert.Equal(string.Empty, lines[^1]);
        return lines[..^1];
    }

    private static async Task AssertDetailErrorAsync(KdsApiTestHost host, string query, string expectedReason)
    {
        using var response = await host.Client.GetAsync(DetailsPath + query);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == HttpStatusCode.BadRequest,
            $"query={query} 期望 400，实际 {(int)response.StatusCode}：{body}");
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Equal(expectedReason, error.Reason);
    }

    private static async Task<HttpStatusCode> LoginAsync(HttpClient client, string userName)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/Login")
        {
            Content = JsonContent.Create(new AuthLoginRequest(userName, Password)),
        };
        request.Headers.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    /// <summary>按 CSV 规则拆一行（支持双引号包裹与内部 <c>""</c> 双写）。</summary>
    private static string[] CsvSplit(string line)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        var index = 0;
        while (index < line.Length)
        {
            var ch = line[index];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (index + 1 < line.Length && line[index + 1] == '"')
                    {
                        current.Append('"');
                        index += 2;
                        continue;
                    }

                    inQuotes = false;
                    index++;
                    continue;
                }

                current.Append(ch);
                index++;
                continue;
            }

            if (ch == '"')
            {
                inQuotes = true;
                index++;
                continue;
            }

            if (ch == ',')
            {
                fields.Add(current.ToString());
                current.Clear();
                index++;
                continue;
            }

            current.Append(ch);
            index++;
        }

        fields.Add(current.ToString());
        return [.. fields];
    }

    private static DetailSpec CancelSpec(
        DateTimeOffset? cancelAt = null,
        string? cancelBy = "PosEvent:Item.Remove",
        string? cancelReason = "客人不要了",
        string? dishName = "宫保鸡丁",
        string? tableNo = "T01",
        string? waiterName = "张服务",
        decimal qty = 1m,
        decimal cancelledQty = 1m,
        decimal? amount = 10m,
        MealPeriod? mealPeriod = MealPeriod.Lunch)
        => new()
        {
            DishName = dishName ?? "宫保鸡丁",
            TableNo = tableNo,
            WaiterName = waiterName,
            Qty = qty,
            CancelledQty = cancelledQty,
            Amount = amount,
            UnitPrice = amount,
            CancelAt = cancelAt,
            CancelBy = cancelBy,
            CancelReason = cancelReason,
            Meal = mealPeriod,
        };

    private static DetailSpec CancelledSpec(decimal cancelledQty, decimal? amount, DateTimeOffset cancelAt)
        => new()
        {
            Qty = 1m,
            CancelledQty = cancelledQty,
            Amount = amount,
            UnitPrice = amount,
            CancelAt = cancelAt,
            CancelBy = "admin",
            CancelReason = "退菜",
        };

    private static DetailSpec VoidSpec(
        decimal voidQty,
        decimal? amount,
        DateTimeOffset voidAt,
        string? voidBy = "admin",
        int? reasonCode = null,
        string? remark = null,
        decimal qty = 1m,
        string? dishName = "宫保鸡丁")
        => new()
        {
            DishName = dishName ?? "宫保鸡丁",
            Qty = qty,
            VoidQty = voidQty,
            Amount = amount,
            UnitPrice = amount,
            VoidAt = voidAt,
            VoidBy = voidBy,
            VoidReasonCode = reasonCode,
            VoidRemark = remark,
            ProducedSeconds = 120,
        };

    private static async Task<string> StoreIdAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        return (await db.StoreConfigs.AsNoTracking().OrderBy(row => row.Uid).FirstAsync()).StoreId;
    }

    private static async Task UpdateStoreConfigAsync(KdsApiTestHost host, Action<StoreConfig> mutate)
    {
        await using var db = host.CreateDbContext();
        var config = await db.StoreConfigs.OrderBy(row => row.Uid).FirstAsync();
        mutate(config);
        await db.SaveChangesAsync();
    }

    private static async Task<Guid> SeedOrderAsync(
        KdsApiTestHost host,
        DateOnly businessDate,
        string posOrderNo,
        DateTimeOffset orderCreateTime,
        Guid tableId)
    {
        var storeId = await StoreIdAsync(host);
        var orderId = Guid.NewGuid();
        await using var db = host.CreateDbContext();
        db.OrderHeaders.Add(new OrderHeader
        {
            OrderId = orderId,
            StoreId = storeId,
            PosOrderNo = posOrderNo,
            OrderType = OrderType.DineIn,
            GuestCount = 2,
            TableUids = tableId.ToString("D"),
            PosSource = "Tests",
            IsSharedTable = false,
            IsHeld = false,
            OrderCreateTime = orderCreateTime,
            ReceivedAt = orderCreateTime,
            BusinessDate = businessDate,
            OrderStatus = OrderStatus.Normal,
            Version = 1,
            CreatedAt = orderCreateTime,
            CreatedBy = "Tests",
            UpdatedAt = orderCreateTime,
            UpdatedBy = "Tests",
        });
        db.OrderTableRels.Add(new OrderTableRel
        {
            Uid = Guid.NewGuid(),
            OrderId = orderId,
            TableId = tableId,
            TableCodeSnapshot = "T01",
            SortOrderSnapshot = 1,
            AreaNameSnapshot = "一楼大厅",
            Status = "Active",
            OpenedAt = orderCreateTime,
            CreatedAt = orderCreateTime,
            CreatedBy = "Tests",
            UpdatedAt = orderCreateTime,
            UpdatedBy = "Tests",
        });
        await db.SaveChangesAsync();
        return orderId;
    }

    private static async Task<Guid> SeedDetailAsync(
        KdsApiTestHost host,
        Guid orderId,
        Guid tableId,
        DateOnly businessDate,
        int lineNo,
        DetailSpec spec,
        DateTimeOffset? createdAt = null)
    {
        var detailId = Guid.NewGuid();
        var at = createdAt ?? At(businessDate, 11, 0);
        await using var db = host.CreateDbContext();
        db.OrderDetails.Add(BuildDetail(detailId, orderId, tableId, businessDate, lineNo, spec, at));
        await db.SaveChangesAsync();
        return detailId;
    }

    private static async Task SeedDetailsAsync(
        KdsApiTestHost host,
        Guid orderId,
        Guid tableId,
        DateOnly businessDate,
        IReadOnlyList<DetailSpec> specs,
        DateTimeOffset? createdAt = null)
    {
        var at = createdAt ?? At(businessDate, 11, 0);
        await using var db = host.CreateDbContext();
        for (var i = 0; i < specs.Count; i++)
        {
            db.OrderDetails.Add(BuildDetail(
                Guid.NewGuid(), orderId, tableId, businessDate, i + 1, specs[i], at));
        }

        await db.SaveChangesAsync();
    }

    private static OrderDetail BuildDetail(
        Guid detailId,
        Guid orderId,
        Guid tableId,
        DateOnly businessDate,
        int lineNo,
        DetailSpec spec,
        DateTimeOffset at)
        => new()
        {
            DetailId = detailId,
            OrderId = orderId,
            TableId = tableId,
            LineNo = lineNo,
            DishItemId = null,
            DishName = spec.DishName,
            Qty = spec.Qty,
            CompletedQty = spec.Qty - spec.CancelledQty,
            CancelledQty = spec.CancelledQty,
            QtyStepSnapshot = spec.QtyStepSnapshot,
            Unit = "份",
            TableNo = spec.TableNo,
            TableSortOrder = 1,
            IsGift = spec.IsGift,
            GiftQty = spec.IsGift ? spec.Qty : 0m,
            IsCancel = spec.CancelledQty > 0m,
            IsRemind = spec.RemindCount > 0,
            IsTimeout = spec.IsTimeout,
            TimeoutSeconds = spec.TimeoutSeconds,
            RemindCount = spec.RemindCount,
            RemindAt = spec.RemindAt,
            RemindBy = spec.RemindBy,
            CancelAt = spec.CancelAt,
            CancelBy = spec.CancelBy,
            CancelReason = spec.CancelReason,
            VoidQty = spec.VoidQty,
            VoidReasonCode = spec.VoidReasonCode,
            VoidRemark = spec.VoidRemark,
            VoidAt = spec.VoidAt,
            VoidBy = spec.VoidBy,
            WaiterName = spec.WaiterName,
            UnitPrice = spec.UnitPrice,
            Amount = spec.Amount,
            WorkflowStage = spec.WorkflowStage,
            StageStatus = StageStatus.Waiting,
            StagePathSnapshot = "Prep,Cook,Expo",
            StatusUpdatedAt = at,
            TotalWaitBeginTime = at,
            TotalTimeoutSeconds = spec.TotalTimeoutSeconds,
            TotalTimeoutSource = TimeoutSource.Store,
            ProducedAt = spec.ProducedAt
                ?? (spec.ProducedSeconds is { } producedSeconds ? at.AddSeconds(producedSeconds) : null),
            ProducedSeconds = spec.ProducedSeconds,
            BusinessDate = businessDate,
            MealPeriod = spec.Meal,
            Version = 1,
            CreatedAt = at,
            CreatedBy = "Tests",
            UpdatedAt = at,
            UpdatedBy = "Tests",
            IsDeleted = spec.IsDeleted,
        };

    /// <summary>明细造数规格（字段缺省对齐 §7.2 默认场景）。</summary>
    private sealed class DetailSpec
    {
        public string DishName { get; init; } = "宫保鸡丁";

        public string? TableNo { get; init; } = "T01";

        public string? WaiterName { get; init; } = "张服务";

        public decimal Qty { get; init; } = 1m;

        public decimal QtyStepSnapshot { get; init; } = 1m;

        public decimal CancelledQty { get; init; }

        public decimal VoidQty { get; init; }

        public decimal? UnitPrice { get; init; } = 10m;

        public decimal? Amount { get; init; } = 10m;

        public int RemindCount { get; init; }

        public DateTimeOffset? RemindAt { get; init; }

        public string? RemindBy { get; init; }

        public DateTimeOffset? CancelAt { get; init; }

        public string? CancelBy { get; init; }

        public string? CancelReason { get; init; }

        public DateTimeOffset? VoidAt { get; init; }

        public string? VoidBy { get; init; }

        public int? VoidReasonCode { get; init; }

        public string? VoidRemark { get; init; }

        public bool IsTimeout { get; init; }

        public int? TimeoutSeconds { get; init; }

        public int TotalTimeoutSeconds { get; init; } = 900;

        public int? ProducedSeconds { get; init; } = 120;

        public DateTimeOffset? ProducedAt { get; init; }

        public MealPeriod? Meal { get; init; } = MealPeriod.Lunch;

        public WorkflowStage WorkflowStage { get; init; } = WorkflowStage.Done;

        public bool IsGift { get; init; }

        public bool IsDeleted { get; init; }
    }

    /// <summary>固定时钟（测试用）：UTC 与本地时区偏移均固定为给定时刻。</summary>
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.CreateCustomTimeZone(
            "KdsReportDetailTestFixed",
            now.Offset,
            "KdsReportDetailTestFixed",
            "KdsReportDetailTestFixed");
    }
}
