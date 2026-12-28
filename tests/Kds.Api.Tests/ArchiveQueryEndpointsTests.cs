namespace Kds.Api.Tests;

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Kds.Api.Archive;
using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Core.Archive;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports;
using Kds.Infrastructure.Archive;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// 归档/营业日/日志-卡4：归档只读查询会话 + 三端点（<c>GET /api/Admin/Archive/List|Query</c>、<c>POST /api/Admin/Archive/Export</c>）
/// 契约与边界测试（设计 <c>docs/Design/archive-businessday-logs.md</c> §7.2–§7.5 / §4.5 / §12）。
/// <para>
/// 覆盖：B14（卷损坏）、B15（卷缺失）、B16（SchemaVersion 过高）、B17（ArchiveEnabled=false 三端点行为）、
/// B21（Query/Export 侧 &gt;3 卷拒绝）、B22（只读安全：写 SQL 必抛 readonly / 句柄释放 / 主库连接无 ATTACH）、
/// B23（禁全卷扫描：缺 posOrderNo → 400；EXPLAIN QUERY PLAN 含 <c>USING INDEX IX_Archive_*</c>）。
/// </para>
/// <para>走真宿主（真 Kestrel + 真 SQLite 迁移 + 真种子），每条用例独立临时库 + 独立卷根；固定时钟 <c>2026-12-29 10:00 +08:00</c>。</para>
/// </summary>
public sealed class ArchiveQueryEndpointsTests
{
    /// <summary>固定时钟：today = 2026-12-29（BusinessDayStartHour=6），cutoff = today − 90 = <c>2026-09-30</c>。</summary>
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 10, 0, 0, TimeSpan.FromHours(8));

    private const string ListPath = "/api/Admin/Archive/List";
    private const string QueryPath = "/api/Admin/Archive/Query";
    private const string ExportPath = "/api/Admin/Archive/Export";
    private const string Password = "Passw0rd!2026";

    // ── B17 ArchiveEnabled=false（三端点行为）──────────────────────────────────────────────

    [Fact]
    public async Task B17_List_WhenArchiveDisabled_ReturnsEmpty200()
    {
        await using var host = await StartHostAsync(archiveEnabled: false);
        await BuildVolumeAsync(host, "2026-09", ("P20260909-0002", 9, 1));

        var body = await host.GetAsync<ArchiveListResponse>(ListPath);
        Assert.Equal("OK", body.ErrorCode);
        Assert.False(body.ArchiveEnabled);
        Assert.Equal(0, body.Total);
        Assert.Empty(body.Items);
        Assert.Equal(1, body.Page);
        Assert.Equal(50, body.PageSize);
    }

    [Fact]
    public async Task B17_Query_WhenArchiveDisabled_MainHitWorks_AndMissReturns404ArchiveDisabled()
    {
        await using var host = await StartHostAsync(archiveEnabled: false);
        await SeedMainOrderAsync(host, "P-TODAY-0001", new DateOnly(2026, 12, 29), 2);

        // 主库命中仍正常（90 天内可查）。
        var body = await host.GetAsync<ArchiveQueryResponse>(QueryPath + "?posOrderNo=P-TODAY-0001");
        Assert.Equal("OK", body.ErrorCode);
        Assert.Equal("Main", body.Source);
        Assert.Null(body.VolumeMonth);
        Assert.Empty(body.SearchedVolumes);
        Assert.Equal(new DateOnly(2026, 12, 29), body.BusinessDate);
        var order = Assert.Single(body.Orders);
        Assert.Equal("P-TODAY-0001", order.PosOrderNo);
        Assert.Equal("DineIn", order.OrderType);
        Assert.Equal("Normal", order.OrderStatus);
        Assert.Equal(2, order.TotalLines);
        Assert.Equal(2, order.Lines.Count);
        Assert.Equal("宫保鸡丁", order.Lines[0].DishName);
        Assert.Equal("Done", order.Lines[0].WorkflowStage);
        Assert.Equal("Completed", order.Lines[0].StageStatus);
        Assert.Equal(2, body.Total);

        // 未命中 → 404 ORDER_NOT_FOUND Reason=ArchiveDisabled（不 200 空）。
        var (status, error) = await GetErrorAsync(host, QueryPath + "?posOrderNo=P-NOPE");
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal("ORDER_NOT_FOUND", error.ErrorCode);
        Assert.Equal("ArchiveDisabled", error.Reason);
    }

    [Fact]
    public async Task B17_Export_WhenArchiveDisabled_Returns400ArchiveDisabled()
    {
        await using var host = await StartHostAsync(archiveEnabled: false);

        await AssertExportErrorAsync(
            host,
            new ArchiveExportRequest("2026-07-01", "2026-09-29", "csv", "Details"),
            HttpStatusCode.BadRequest,
            "VALIDATION_FAILED",
            "ArchiveDisabled");
    }

    // ── List：排序 / FileExists / Queryable / 过滤 / 分页 / 参数校验 ─────────────────────────

    [Fact]
    public async Task List_Enabled_ReturnsVolumesSorted_WithFileExistsAndQueryable_AndSupportsFiltersAndPaging()
    {
        await using var host = await StartHostAsync();
        await BuildVolumeAsync(host, "2026-07", ("P20260718-0031", 18, 2));
        await BuildVolumeAsync(host, "2026-08", ("P20260805-0001", 5, 1));
        await BuildVolumeCoreAsync(host, "2026-09", seal: false, status: ArchiveVolumeStatuses.Writing, ("P20260909-0002", 9, 2));
        File.Delete(ArchiveVolumeLayout.AbsoluteFilePath(VolumeRoot(host), "2026-08"));

        var body = await host.GetAsync<ArchiveListResponse>(ListPath);
        Assert.Equal("OK", body.ErrorCode);
        Assert.True(body.ArchiveEnabled);
        Assert.Equal(3, body.Total);
        Assert.Equal(["2026-09", "2026-08", "2026-07"], body.Items.Select(item => item.VolumeMonth).ToArray());

        var sep = body.Items[0];
        Assert.Equal("Writing", sep.Status);
        Assert.Equal("orders-2026-09.db", sep.FileName);
        Assert.Equal("archive/2026/2026-09/orders-2026-09.db", sep.FilePath);
        Assert.Equal("Sqlite", sep.Engine);
        Assert.Equal(2, sep.RowCount);
        Assert.Null(sep.SealedAt);
        Assert.True(sep.FileExists);
        Assert.True(sep.Queryable);
        Assert.Equal(new DateOnly(2026, 9, 9), sep.BusinessDateFrom);
        Assert.Equal(new DateOnly(2026, 9, 9), sep.BusinessDateTo);
        Assert.Equal(new DateOnly(2026, 9, 9), sep.LastMovedBusinessDate);

        var aug = body.Items[1];
        Assert.False(aug.FileExists);
        Assert.False(aug.Queryable);

        var jul = body.Items[2];
        Assert.True(jul.FileExists);
        Assert.True(jul.Queryable);
        Assert.Equal("Sealed", jul.Status);
        Assert.NotNull(jul.SealedAt);
        Assert.NotNull(jul.Checksum);

        // year / status 过滤 + 分页 + pageSize 夹取。
        var byYear = await host.GetAsync<ArchiveListResponse>(ListPath + "?year=2026");
        Assert.Equal(3, byYear.Total);
        var otherYear = await host.GetAsync<ArchiveListResponse>(ListPath + "?year=2025");
        Assert.Equal(0, otherYear.Total);
        Assert.Empty(otherYear.Items);
        var byStatus = await host.GetAsync<ArchiveListResponse>(ListPath + "?status=Sealed");
        Assert.Equal(2, byStatus.Total);
        Assert.All(byStatus.Items, item => Assert.Equal("Sealed", item.Status));
        var paged = await host.GetAsync<ArchiveListResponse>(ListPath + "?page=2&pageSize=2");
        Assert.Equal(3, paged.Total);
        Assert.Equal(2, paged.Page);
        Assert.Equal(2, paged.PageSize);
        var only = Assert.Single(paged.Items);
        Assert.Equal("2026-07", only.VolumeMonth);
        var clamped = await host.GetAsync<ArchiveListResponse>(ListPath + "?pageSize=500");
        Assert.Equal(200, clamped.PageSize);
        Assert.Equal(3, clamped.Total);
    }

    [Fact]
    public async Task List_InvalidParams_ReturnValidationFailedReasons()
    {
        await using var host = await StartHostAsync();

        await AssertGetErrorAsync(host, ListPath + "?year=20x6", "InvalidYear");
        await AssertGetErrorAsync(host, ListPath + "?status=Foo", "InvalidStatus");
        await AssertGetErrorAsync(host, ListPath + "?page=0", "InvalidPage");
        await AssertGetErrorAsync(host, ListPath + "?pageSize=0", "InvalidPageSize");
    }

    // ── B15 卷缺失 → 409 ARCHIVE_VOLUME_MISSING ───────────────────────────────────────────

    [Fact]
    public async Task B15_Query_VolumeFileMissing_Returns409ArchiveVolumeMissing()
    {
        await using var host = await StartHostAsync();
        await BuildVolumeAsync(host, "2026-09", ("P20260909-0002", 9, 1));
        File.Delete(ArchiveVolumeLayout.AbsoluteFilePath(VolumeRoot(host), "2026-09"));

        // 显式 month
        var (status, error) = await GetErrorAsync(host, QueryPath + "?posOrderNo=NOPE&month=2026-09");
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("ARCHIVE_VOLUME_MISSING", error.ErrorCode);
        Assert.Equal("Volume:2026-09", error.Reason);
        Assert.Equal("归档卷不存在", error.ErrorMessage);

        // 默认最近 3 卷（本次唯一候选卷 2026-09）→ 同样 409，不返 200 空。
        var (defaultStatus, defaultError) = await GetErrorAsync(host, QueryPath + "?posOrderNo=NOPE");
        Assert.Equal(HttpStatusCode.Conflict, defaultStatus);
        Assert.Equal("ARCHIVE_VOLUME_MISSING", defaultError.ErrorCode);
        Assert.Equal("Volume:2026-09", defaultError.Reason);
    }

    [Fact]
    public async Task B15_Query_DeletedVolumeRow_Returns409ArchiveVolumeMissing()
    {
        await using var host = await StartHostAsync();
        await BuildVolumeCoreAsync(host, "2026-09", seal: true, status: ArchiveVolumeStatuses.Deleted, ("P20260909-0002", 9, 1));

        var (status, error) = await GetErrorAsync(host, QueryPath + "?posOrderNo=NOPE&month=2026-09");
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("ARCHIVE_VOLUME_MISSING", error.ErrorCode);
        Assert.Equal("Volume:2026-09", error.Reason);
    }

    [Fact]
    public async Task B15_Query_ExplicitMonthWithoutVolumeRow_Returns409ArchiveVolumeMissing()
    {
        await using var host = await StartHostAsync();
        await BuildVolumeAsync(host, "2026-09", ("P20260909-0002", 9, 1));

        var (status, error) = await GetErrorAsync(host, QueryPath + "?posOrderNo=NOPE&month=2026-05");
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("ARCHIVE_VOLUME_MISSING", error.ErrorCode);
        Assert.Equal("Volume:2026-05", error.Reason);
    }

    // ── B14 卷损坏 → 409 ARCHIVE_VOLUME_CORRUPTED ──────────────────────────────────────────

    [Fact]
    public async Task B14_Query_CorruptedVolumeFile_Returns409ArchiveVolumeCorrupted()
    {
        await using var host = await StartHostAsync();
        await BuildVolumeAsync(host, "2026-09", ("P20260909-0002", 9, 1));
        File.WriteAllBytes(
            ArchiveVolumeLayout.AbsoluteFilePath(VolumeRoot(host), "2026-09"),
            Encoding.UTF8.GetBytes("this is not a sqlite archive volume — corrupted bytes"));

        var (status, error) = await GetErrorAsync(host, QueryPath + "?posOrderNo=NOPE&month=2026-09");
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("ARCHIVE_VOLUME_CORRUPTED", error.ErrorCode);
        Assert.Equal("Volume:2026-09", error.Reason);
        Assert.Equal("归档卷已损坏", error.ErrorMessage);

        // 默认候选路径（最近 3 卷）同样 409，不返 200 空当「无此单」。
        var (defaultStatus, defaultError) = await GetErrorAsync(host, QueryPath + "?posOrderNo=NOPE");
        Assert.Equal(HttpStatusCode.Conflict, defaultStatus);
        Assert.Equal("ARCHIVE_VOLUME_CORRUPTED", defaultError.ErrorCode);
        Assert.Equal("Volume:2026-09", defaultError.Reason);
    }

    [Fact]
    public async Task B14_Query_CorruptedStatusRow_Returns409ArchiveVolumeCorrupted()
    {
        await using var host = await StartHostAsync();
        await BuildVolumeCoreAsync(host, "2026-09", seal: true, status: ArchiveVolumeStatuses.Corrupted, ("P20260909-0002", 9, 1));

        var (status, error) = await GetErrorAsync(host, QueryPath + "?posOrderNo=NOPE&month=2026-09");
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("ARCHIVE_VOLUME_CORRUPTED", error.ErrorCode);
        Assert.Equal("Volume:2026-09", error.Reason);
    }

    // ── B16 SchemaVersion 过高 → 409 ARCHIVE_SCHEMA_UNSUPPORTED ───────────────────────────

    [Fact]
    public async Task B16_Query_SchemaVersionTooNew_Returns409ArchiveSchemaUnsupported()
    {
        await using var host = await StartHostAsync();
        await BuildVolumeAsync(host, "2026-09", ("P20260909-0002", 9, 1));

        var volumePath = ArchiveVolumeLayout.AbsoluteFilePath(VolumeRoot(host), "2026-09");
        await using (var connection = new SqliteConnection(
                         new SqliteConnectionStringBuilder { DataSource = volumePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
        {
            await connection.OpenAsync();
            await using var update = connection.CreateCommand();
            update.CommandText = "UPDATE ArchiveMeta SET SchemaVersion = 99;";
            await update.ExecuteNonQueryAsync();
        }

        var (status, error) = await GetErrorAsync(host, QueryPath + "?posOrderNo=NOPE&month=2026-09");
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("ARCHIVE_SCHEMA_UNSUPPORTED", error.ErrorCode);
        Assert.Equal("Volume:2026-09", error.Reason);
        Assert.Equal("归档卷版本过高，当前程序不支持", error.ErrorMessage);
    }

    // ── B21 跨卷 >3 拒绝（Query / Export 侧）─────────────────────────────────────────────

    [Fact]
    public async Task B21_Query_DateRangeCoveringMoreThan3Months_Returns400ArchiveVolumesExceeded()
    {
        await using var host = await StartHostAsync();
        await BuildVolumeAsync(host, "2026-07", ("P20260718-0031", 18, 1));
        await BuildVolumeAsync(host, "2026-08", ("P20260805-0001", 5, 1));
        await BuildVolumeAsync(host, "2026-09", ("P20260909-0002", 9, 1));

        var (status, error) = await GetErrorAsync(host, QueryPath + "?posOrderNo=NOPE&from=2026-06-01&to=2026-09-30");
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Equal("ArchiveVolumesExceeded", error.Reason);

        // 恰 3 个月允许（不 400；无命中落到 404）。
        var (okStatus, okError) = await GetErrorAsync(host, QueryPath + "?posOrderNo=NOPE&from=2026-07-01&to=2026-09-30");
        Assert.Equal(HttpStatusCode.NotFound, okStatus);
        Assert.Equal("ORDER_NOT_FOUND", okError.ErrorCode);
    }

    [Fact]
    public async Task B21_Export_RangeCoveringMoreThan3Months_Returns400ArchiveVolumesExceeded()
    {
        await using var host = await StartHostAsync();

        await AssertExportErrorAsync(
            host,
            new ArchiveExportRequest("2026-05-01", "2026-09-29", "csv", "Details"),
            HttpStatusCode.BadRequest,
            "VALIDATION_FAILED",
            "ArchiveVolumesExceeded");
    }

    // ── B23 禁全卷扫描：缺 posOrderNo → 400 PosOrderNoRequired ─────────────────────────────

    [Fact]
    public async Task B23_Query_MissingPosOrderNo_Returns400PosOrderNoRequired()
    {
        await using var host = await StartHostAsync();

        await AssertGetErrorAsync(host, QueryPath, "PosOrderNoRequired");
        await AssertGetErrorAsync(host, QueryPath + "?month=2026-09", "PosOrderNoRequired");
        await AssertGetErrorAsync(host, QueryPath + "?posOrderNo=%20%20", "PosOrderNoRequired");
        await AssertGetErrorAsync(host, QueryPath + "?posOrderNo=" + new string('A', 65), "PosOrderNoTooLong");
    }

    // ── Query 命中（归档卷）：默认最近 3 卷 / 显式 month / from-to ─────────────────────────

    [Fact]
    public async Task Query_ArchiveHit_DefaultRecentThreeVolumes_EchoesSearchedVolumesAndLines()
    {
        await using var host = await StartHostAsync();
        var jul = await BuildVolumeAsync(host, "2026-07", ("P20260718-0031", 18, 2));
        await BuildVolumeAsync(host, "2026-08", ("P20260805-0001", 5, 1));
        await BuildVolumeAsync(host, "2026-09", ("P20260909-0002", 9, 1));

        var body = await host.GetAsync<ArchiveQueryResponse>(QueryPath + "?posOrderNo=P20260718-0031");
        Assert.Equal("OK", body.ErrorCode);
        Assert.Equal("Archive", body.Source);
        Assert.Equal("2026-07", body.VolumeMonth);
        Assert.Equal(["2026-09", "2026-08", "2026-07"], body.SearchedVolumes);
        Assert.Equal(new DateOnly(2026, 7, 18), body.BusinessDate);
        Assert.Equal(2, body.Total);
        Assert.Equal(1, body.Page);
        Assert.Equal(50, body.PageSize);

        var order = Assert.Single(body.Orders);
        Assert.Equal(jul.Orders[0].OrderId, order.OrderId);
        Assert.Equal("P20260718-0031", order.PosOrderNo);
        Assert.Equal("DineIn", order.OrderType);
        Assert.Equal(2, order.GuestCount);
        Assert.Equal(new DateOnly(2026, 7, 18), order.BusinessDate);
        Assert.Equal("Dinner", order.MealPeriod);
        Assert.Equal("Normal", order.OrderStatus);
        Assert.Equal(2, order.TotalLines);
        Assert.Equal(5m, order.TotalQty);
        Assert.Equal(2, order.Lines.Count);
        Assert.Equal(1, order.Lines[0].LineNo);
        Assert.Equal(jul.Orders[0].Details[0].DetailId, order.Lines[0].DetailId);
        Assert.Equal("宫保鸡丁", order.Lines[0].DishName);
        Assert.Equal(2m, order.Lines[0].Qty);
        Assert.Equal("份", order.Lines[0].Unit);
        Assert.Equal("Done", order.Lines[0].WorkflowStage);
        Assert.Equal("Completed", order.Lines[0].StageStatus);
        Assert.False(order.Lines[0].IsDeleted);
        Assert.Equal(2, order.Lines[1].LineNo);
        Assert.Equal(3m, order.Lines[1].Qty);
    }

    [Fact]
    public async Task Query_ArchiveHit_WithExplicitMonthOrDateRange_EchoesSingleSearchedVolume()
    {
        await using var host = await StartHostAsync();
        await BuildVolumeAsync(host, "2026-07", ("P20260718-0031", 18, 2));
        await BuildVolumeAsync(host, "2026-08", ("P20260805-0001", 5, 1));

        var byMonth = await host.GetAsync<ArchiveQueryResponse>(QueryPath + "?posOrderNo=P20260718-0031&month=2026-07");
        Assert.Equal("Archive", byMonth.Source);
        Assert.Equal("2026-07", byMonth.VolumeMonth);
        Assert.Equal(["2026-07"], byMonth.SearchedVolumes);

        var byRange = await host.GetAsync<ArchiveQueryResponse>(QueryPath + "?posOrderNo=P20260718-0031&from=2026-07-01&to=2026-07-31");
        Assert.Equal("Archive", byRange.Source);
        Assert.Equal("2026-07", byRange.VolumeMonth);
        Assert.Equal(["2026-07"], byRange.SearchedVolumes);

        // 区间覆盖 2 个月：命中 2026-07 后停止后续查找（searched 含命中卷）。
        var range2 = await host.GetAsync<ArchiveQueryResponse>(QueryPath + "?posOrderNo=P20260718-0031&from=2026-07-01&to=2026-08-31");
        Assert.Equal("Archive", range2.Source);
        Assert.Equal(["2026-07"], range2.SearchedVolumes);
    }

    [Fact]
    public async Task Query_NotFound_Returns404WithPosOrderNoAndVolumesInReason()
    {
        await using var host = await StartHostAsync();
        await BuildVolumeAsync(host, "2026-07", ("P20260718-0031", 18, 1));
        await BuildVolumeAsync(host, "2026-08", ("P20260805-0001", 5, 1));

        var (status, error) = await GetErrorAsync(host, QueryPath + "?posOrderNo=P-NOPE");
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal("ORDER_NOT_FOUND", error.ErrorCode);
        Assert.Equal("PosOrderNo:P-NOPE;Volumes:2026-08,2026-07", error.Reason);

        await using var emptyHost = await StartHostAsync();
        var (emptyStatus, emptyError) = await GetErrorAsync(emptyHost, QueryPath + "?posOrderNo=P-NOPE");
        Assert.Equal(HttpStatusCode.NotFound, emptyStatus);
        Assert.Equal("ORDER_NOT_FOUND", emptyError.ErrorCode);
        Assert.Equal("PosOrderNo:P-NOPE;Volumes:", emptyError.Reason);
    }

    [Fact]
    public async Task Query_MainTakesPriority_AndArchivedMainRowIsSkipped()
    {
        await using var host = await StartHostAsync();
        await BuildVolumeAsync(host, "2026-07", ("P20260718-0031", 18, 2));
        var mainSeed = await SeedMainOrderAsync(host, "P20260718-0031", new DateOnly(2026, 12, 28), 1);

        // 主库命中（OrderStatus=Normal）→ Source=Main，不查卷。
        var hit = await host.GetAsync<ArchiveQueryResponse>(QueryPath + "?posOrderNo=P20260718-0031");
        Assert.Equal("Main", hit.Source);
        Assert.Null(hit.VolumeMonth);
        Assert.Empty(hit.SearchedVolumes);
        var mainOrder = Assert.Single(hit.Orders);
        Assert.Equal(mainSeed.OrderId, mainOrder.OrderId);
        Assert.Equal(new DateOnly(2026, 12, 28), mainOrder.BusinessDate);
        Assert.Single(mainOrder.Lines);

        // 主库同号行 OrderStatus=Archived → 跳过主库，落到归档卷。
        await using (var db = host.CreateDbContext())
        {
            var header = await db.OrderHeaders.SingleAsync(row => row.OrderId == mainSeed.OrderId);
            header.OrderStatus = OrderStatus.Archived;
            await db.SaveChangesAsync();
        }

        var archiveHit = await host.GetAsync<ArchiveQueryResponse>(QueryPath + "?posOrderNo=P20260718-0031");
        Assert.Equal("Archive", archiveHit.Source);
        Assert.Equal("2026-07", archiveHit.VolumeMonth);
        Assert.Equal(["2026-07"], archiveHit.SearchedVolumes);
        Assert.Equal(2, Assert.Single(archiveHit.Orders).Lines.Count);
    }

    [Fact]
    public async Task Query_LineNoFilterAndLinePaging_ApplyToLines()
    {
        await using var host = await StartHostAsync();
        await BuildVolumeAsync(host, "2026-07", ("P20260718-0031", 18, 3));

        var onlyLine = await host.GetAsync<ArchiveQueryResponse>(QueryPath + "?posOrderNo=P20260718-0031&lineNo=2");
        Assert.Equal(1, onlyLine.Total);
        var filtered = Assert.Single(onlyLine.Orders);
        Assert.Equal(3, filtered.TotalLines);
        var onlyLineDto = Assert.Single(filtered.Lines);
        Assert.Equal(2, onlyLineDto.LineNo);

        var page2 = await host.GetAsync<ArchiveQueryResponse>(QueryPath + "?posOrderNo=P20260718-0031&page=2&pageSize=2");
        Assert.Equal(3, page2.Total);
        Assert.Equal(2, page2.Page);
        Assert.Equal(2, page2.PageSize);
        var pagedOrder = Assert.Single(page2.Orders);
        Assert.Equal(3, pagedOrder.TotalLines);
        var lastLine = Assert.Single(pagedOrder.Lines);
        Assert.Equal(3, lastLine.LineNo);
    }

    [Fact]
    public async Task Query_InvalidParams_ReturnExpectedReasons()
    {
        await using var host = await StartHostAsync();

        await AssertGetErrorAsync(host, QueryPath + "?posOrderNo=P1&month=2026-13", "InvalidMonth");
        await AssertGetErrorAsync(host, QueryPath + "?posOrderNo=P1&from=abc", "InvalidFrom");
        await AssertGetErrorAsync(host, QueryPath + "?posOrderNo=P1&from=2026-07-01&to=abc", "InvalidTo");
        await AssertGetErrorAsync(host, QueryPath + "?posOrderNo=P1&from=2026-07-20&to=2026-07-10", "InvalidDateRange");
        await AssertGetErrorAsync(host, QueryPath + "?posOrderNo=P1&from=2026-07-01", "InvalidDateRange");
        await AssertGetErrorAsync(host, QueryPath + "?posOrderNo=P1&page=0", "InvalidPage");
        await AssertGetErrorAsync(host, QueryPath + "?posOrderNo=P1&pageSize=0", "InvalidPageSize");
    }

    // ── Export：CSV / NDJSON 同步流式 ────────────────────────────────────────────────────

    [Fact]
    public async Task Export_DetailsCsv_StreamsColumnsRowsAndRowCount()
    {
        await using var host = await StartHostAsync();
        var jul = await BuildVolumeAsync(host, "2026-07", ("P20260718-0031", 18, 2));
        await BuildVolumeAsync(host, "2026-08", ("P20260805-0001", 5, 1));
        await BuildVolumeAsync(host, "2026-09", ("P20260909-0002", 9, 1));

        using var response = await PostExportAsync(host, new ArchiveExportRequest("2026-07-01", "2026-09-29", "csv", "Details"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("utf-8", response.Content.Headers.ContentType!.CharSet);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("archive-2026-07-01_2026-09-29.csv", response.Content.Headers.ContentDisposition!.FileName!.Trim('"'));
        Assert.Equal("4", response.Headers.GetValues("X-Kds-RowCount").Single());
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString(), StringComparison.Ordinal);

        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]);
        var lines = ParseCsvLines(bytes);
        Assert.Equal(
            "OrderId,PosOrderNo,LineNo,DetailId,DishName,Spec,Taste,Method,Qty,CompletedQty,CancelledQty,VoidQty,Unit,WorkflowStage,StageStatus,BusinessDate,MealPeriod,OrderCreateTime,ProducedAt,CancelAt,VoidAt,TableNo",
            lines[0]);
        Assert.Equal(5, lines.Length);

        var first = CsvSplit(lines[1]);
        Assert.Equal(jul.Orders[0].OrderId.ToString("D"), first[0]);
        Assert.Equal("P20260718-0031", first[1]);
        Assert.Equal("1", first[2]);
        Assert.Equal(jul.Orders[0].Details[0].DetailId.ToString("D"), first[3]);
        Assert.Equal("宫保鸡丁", first[4]);
        Assert.Equal("2", first[8]);
        Assert.Equal("2", first[9]);
        Assert.Equal("0", first[10]);
        Assert.Equal("0", first[11]);
        Assert.Equal("份", first[12]);
        Assert.Equal("Done", first[13]);
        Assert.Equal("Completed", first[14]);
        Assert.Equal("2026-07-18", first[15]);
        Assert.Equal("Dinner", first[16]);
        Assert.Equal("2026-07-18T12:00:00+08:00", first[17]);
        Assert.Equal("A01", first[21]);

        // BusinessDate ASC：07-18 × 2 → 08-05 → 09-09。
        Assert.Equal("P20260718-0031", CsvSplit(lines[2])[1]);
        Assert.Equal("P20260805-0001", CsvSplit(lines[3])[1]);
        Assert.Equal("P20260909-0002", CsvSplit(lines[4])[1]);
    }

    [Fact]
    public async Task Export_OrdersCsv_StreamsOrderColumns()
    {
        await using var host = await StartHostAsync();
        await BuildVolumeAsync(host, "2026-07", ("P20260718-0031", 18, 2));
        await BuildVolumeAsync(host, "2026-08", ("P20260805-0001", 5, 1));

        using var response = await PostExportAsync(host, new ArchiveExportRequest("2026-07-01", "2026-08-31", "csv", "Orders"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("2", response.Headers.GetValues("X-Kds-RowCount").Single());
        var lines = ParseCsvLines(await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(
            "OrderId,PosOrderNo,OrderType,GuestCount,OrderCreateTime,CompletedAt,BusinessDate,MealPeriod,OrderStatus,Remark,LineCount,TotalQty",
            lines[0]);
        Assert.Equal(3, lines.Length);
        var first = CsvSplit(lines[1]);
        Assert.Equal("P20260718-0031", first[1]);
        Assert.Equal("DineIn", first[2]);
        Assert.Equal("2", first[3]);
        Assert.Equal("2026-07-18T12:00:00+08:00", first[4]);
        Assert.Equal("2026-07-18T12:00:00+08:00", first[5]);
        Assert.Equal("2026-07-18", first[6]);
        Assert.Equal("Dinner", first[7]);
        Assert.Equal("Normal", first[8]);
        Assert.Equal(string.Empty, first[9]);
        Assert.Equal("2", first[10]);
        Assert.Equal("5", first[11]);
        Assert.Equal("P20260805-0001", CsvSplit(lines[2])[1]);
    }

    [Fact]
    public async Task Export_Ndjson_EmitsOneJsonLinePerOrder()
    {
        await using var host = await StartHostAsync();
        await BuildVolumeAsync(host, "2026-07", ("P20260718-0031", 18, 2));
        await BuildVolumeAsync(host, "2026-08", ("P20260805-0001", 5, 1));

        using var response = await PostExportAsync(host, new ArchiveExportRequest("2026-07-01", "2026-08-31", "ndjson", "Details"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/x-ndjson", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("utf-8", response.Content.Headers.ContentType!.CharSet);
        Assert.Equal("archive-2026-07-01_2026-08-31.ndjson", response.Content.Headers.ContentDisposition!.FileName!.Trim('"'));
        // X-Kds-RowCount = 总明细行（设计 §7.4：先 Count 一次后写头）：2 单共 3 条明细；正文 1 单 1 行 JSON。
        Assert.Equal("3", response.Headers.GetValues("X-Kds-RowCount").Single());
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString(), StringComparison.Ordinal);

        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal((byte)'{', bytes[0]); // 无 BOM
        var text = Encoding.UTF8.GetString(bytes);
        Assert.EndsWith("\n", text, StringComparison.Ordinal);
        var rows = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, rows.Length);

        using var first = JsonDocument.Parse(rows[0]);
        var header = first.RootElement.GetProperty("OrderHeader");
        Assert.Equal("P20260718-0031", header.GetProperty("PosOrderNo").GetString());
        Assert.Equal("2026-07-18", header.GetProperty("BusinessDate").GetString());
        Assert.Equal("DineIn", header.GetProperty("OrderType").GetString());
        Assert.Equal(25, header.EnumerateObject().Count());
        var lines = first.RootElement.GetProperty("Lines");
        Assert.Equal(2, lines.GetArrayLength());
        Assert.Equal("宫保鸡丁", lines[0].GetProperty("DishName").GetString());
        Assert.Equal("Done", lines[0].GetProperty("WorkflowStage").GetString());

        using var second = JsonDocument.Parse(rows[1]);
        Assert.Equal("P20260805-0001", second.RootElement.GetProperty("OrderHeader").GetProperty("PosOrderNo").GetString());
        Assert.Equal(1, second.RootElement.GetProperty("Lines").GetArrayLength());
    }

    [Fact]
    public async Task Export_InvalidFormatDatesType_ReturnExpectedReasons()
    {
        await using var host = await StartHostAsync();

        await AssertExportErrorAsync(host, new ArchiveExportRequest("2026-07-01", "2026-09-29", "xlsx", "Details"), HttpStatusCode.BadRequest, "VALIDATION_FAILED", "InvalidFormat");
        await AssertExportErrorAsync(host, new ArchiveExportRequest("2026-07-01", "2026-09-29", null, "Details"), HttpStatusCode.BadRequest, "VALIDATION_FAILED", "InvalidFormat");
        await AssertExportErrorAsync(host, new ArchiveExportRequest("bad", "2026-09-29", "csv", "Details"), HttpStatusCode.BadRequest, "VALIDATION_FAILED", "InvalidFrom");
        await AssertExportErrorAsync(host, new ArchiveExportRequest("2026-07-01", "bad", "csv", "Details"), HttpStatusCode.BadRequest, "VALIDATION_FAILED", "InvalidTo");
        await AssertExportErrorAsync(host, new ArchiveExportRequest("2026-09-29", "2026-07-01", "csv", "Details"), HttpStatusCode.BadRequest, "VALIDATION_FAILED", "InvalidDateRange");
        await AssertExportErrorAsync(host, new ArchiveExportRequest("2027-01-05", "2027-01-06", "csv", "Details"), HttpStatusCode.BadRequest, "VALIDATION_FAILED", "InvalidFrom");
        await AssertExportErrorAsync(host, new ArchiveExportRequest("2026-07-01", "2026-09-29", "csv", "Foo"), HttpStatusCode.BadRequest, "VALIDATION_FAILED", "InvalidType");
    }

    [Fact]
    public async Task Export_RangeNotArchived_WhenToInsideRetentionWindow()
    {
        await using var host = await StartHostAsync();

        // cutoff = 2026-09-30：To == cutoff 不算「全部归档段」→ RangeNotArchived。
        await AssertExportErrorAsync(host, new ArchiveExportRequest("2026-08-01", "2026-09-30", "csv", "Details"), HttpStatusCode.BadRequest, "VALIDATION_FAILED", "RangeNotArchived");
        await AssertExportErrorAsync(host, new ArchiveExportRequest("2026-10-01", "2026-11-30", "csv", "Details"), HttpStatusCode.BadRequest, "VALIDATION_FAILED", "RangeNotArchived");
    }

    [Fact]
    public async Task Export_MissingOrCorruptedVolume_Returns409()
    {
        await using var host = await StartHostAsync();
        await BuildVolumeAsync(host, "2026-07", ("P20260718-0031", 18, 2));
        await BuildVolumeAsync(host, "2026-08", ("P20260805-0001", 5, 1));

        // 区间内 2026-09 无卷 → MISSING。
        await AssertExportErrorAsync(
            host,
            new ArchiveExportRequest("2026-07-01", "2026-09-29", "csv", "Details"),
            HttpStatusCode.Conflict,
            "ARCHIVE_VOLUME_MISSING",
            "Volume:2026-09");

        // 卷文件被删 → MISSING（Volume:2026-08）。
        File.Delete(ArchiveVolumeLayout.AbsoluteFilePath(VolumeRoot(host), "2026-08"));
        await AssertExportErrorAsync(
            host,
            new ArchiveExportRequest("2026-08-01", "2026-08-31", "csv", "Details"),
            HttpStatusCode.Conflict,
            "ARCHIVE_VOLUME_MISSING",
            "Volume:2026-08");

        // 卷文件被改坏 → CORRUPTED（Volume:2026-07）。
        File.WriteAllBytes(
            ArchiveVolumeLayout.AbsoluteFilePath(VolumeRoot(host), "2026-07"),
            Encoding.UTF8.GetBytes("not a sqlite volume"));
        await AssertExportErrorAsync(
            host,
            new ArchiveExportRequest("2026-07-01", "2026-07-31", "csv", "Details"),
            HttpStatusCode.Conflict,
            "ARCHIVE_VOLUME_CORRUPTED",
            "Volume:2026-07");
    }

    // ── 权限 / CSRF（ViewReports；POST 走既有 CSRF 中间件）──────────────────────────────────

    [Fact]
    public async Task Endpoints_RequireAdminSession_CsrfOnPost_AndAllowViewerWithViewReports()
    {
        await using var host = await StartHostAsync();
        await host.SeedAccountAsync("viewer1", Password, accountType: "Admin", role: "Viewer");
        await host.SeedAccountAsync("operator1", Password, accountType: "Admin", role: "Operator");

        // 未登录 → 401 AUTH_REQUIRED。
        using (var anonymous = host.CreateAnonymousClient())
        {
            foreach (var path in new[] { ListPath, QueryPath + "?posOrderNo=P1" })
            {
                using var response = await anonymous.GetAsync(path);
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
                Assert.Equal("AUTH_REQUIRED", KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync()).ErrorCode);
            }
        }

        // 运营账号（无 ViewReports）→ 403 FORBIDDEN。
        using (var operatorClient = host.CreateAnonymousClient())
        {
            Assert.Equal(HttpStatusCode.OK, await LoginAsync(operatorClient, "operator1"));
            using var response = await operatorClient.GetAsync(ListPath);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("FORBIDDEN", error.ErrorCode);
            Assert.Contains(error.Reason, new[] { "NotAdmin", "MissingPermission:VIEW_REPORTS" });
        }

        // Viewer（仅 ViewReports）→ 三端点均允许；POST 缺 CSRF 头 → 403 MissingCsrfHeader。
        using var viewerClient = host.CreateAnonymousClient();
        Assert.Equal(HttpStatusCode.OK, await LoginAsync(viewerClient, "viewer1"));

        using (var list = await viewerClient.GetAsync(ListPath))
        {
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            Assert.Equal("OK", KdsApiTestHost.Parse<ArchiveListResponse>(await list.Content.ReadAsStringAsync()).ErrorCode);
        }

        using (var query = await viewerClient.GetAsync(QueryPath + "?posOrderNo=P-NOPE"))
        {
            Assert.Equal(HttpStatusCode.NotFound, query.StatusCode);
        }

        using (var noCsrf = await viewerClient.PostAsync(
                   ExportPath,
                   JsonContent.Create(new ArchiveExportRequest("2026-07-01", "2026-09-29", "csv", "Details"), options: ApiJson.Options)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, noCsrf.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await noCsrf.Content.ReadAsStringAsync());
            Assert.Equal("FORBIDDEN", error.ErrorCode);
            Assert.Equal("MissingCsrfHeader", error.Reason);
        }

        using (var withCsrf = new HttpRequestMessage(HttpMethod.Post, ExportPath)
               {
                   Content = JsonContent.Create(new ArchiveExportRequest("2026-07-01", "2026-09-29", "csv", "Details"), options: ApiJson.Options),
               })
        {
            withCsrf.Headers.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
            using var response = await viewerClient.SendAsync(withCsrf);
            // 通过权限/CSRF 校验后进入业务校验：无卷 → 409 而非 401/403。
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("ARCHIVE_VOLUME_MISSING", KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync()).ErrorCode);
        }
    }

    // ── 新 ErrorCode 文案 / HTTP 映射（API 侧）────────────────────────────────────────────

    [Fact]
    public void ArchiveErrorCodes_MapTo409WithChineseText()
    {
        var missing = ApiError.From(ErrorCode.ArchiveVolumeMissing, "Volume:2026-09");
        Assert.Equal("ARCHIVE_VOLUME_MISSING", missing.ErrorCode);
        Assert.Equal("归档卷不存在", missing.ErrorMessage);
        Assert.Equal(409, missing.HttpStatus);

        var corrupted = ApiError.From(ErrorCode.ArchiveVolumeCorrupted, "Volume:2026-09");
        Assert.Equal("ARCHIVE_VOLUME_CORRUPTED", corrupted.ErrorCode);
        Assert.Equal("归档卷已损坏", corrupted.ErrorMessage);
        Assert.Equal(409, corrupted.HttpStatus);

        var unsupported = ApiError.From(ErrorCode.ArchiveSchemaUnsupported, "Volume:2026-09");
        Assert.Equal("ARCHIVE_SCHEMA_UNSUPPORTED", unsupported.ErrorCode);
        Assert.Equal("归档卷版本过高，当前程序不支持", unsupported.ErrorMessage);
        Assert.Equal(409, unsupported.HttpStatus);
    }

    // ── B22 只读安全 ─────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task B22_ReadOnlySession_RejectsWrites_ReleasesHandles_AndMainConnectionHasNoAttach()
    {
        await using var host = await StartHostAsync();
        await BuildVolumeAsync(host, "2026-07", ("P20260718-0031", 18, 2));
        var store = host.Services.GetRequiredService<IArchiveStore>();
        var volumePath = ArchiveVolumeLayout.AbsoluteFilePath(VolumeRoot(host), "2026-07");

        // 只读会话上执行 INSERT/UPDATE → SQLITE_READONLY（错误码 8），不写成功。
        await using (var session = await store.OpenReadSessionAsync(["2026-07"], CancellationToken.None))
        {
            var extras = Assert.IsAssignableFrom<IArchiveReadExtras>(session);
            var update = await Assert.ThrowsAsync<SqliteException>(
                () => extras.ExecuteNonQueryAsync("UPDATE \"OrderHeader\" SET \"Remark\" = 'x';", CancellationToken.None));
            Assert.Equal(8, update.SqliteErrorCode);
            var insert = await Assert.ThrowsAsync<SqliteException>(
                () => extras.ExecuteNonQueryAsync("INSERT INTO \"OperationLog\" (\"Uid\") VALUES ('x');", CancellationToken.None));
            Assert.Equal(8, insert.SqliteErrorCode);
        }

        // 会话 Dispose 后句柄立即释放：卷文件可被重命名（Windows 上未释放句柄会 IOException）。
        var movedPath = volumePath + ".moved";
        File.Move(volumePath, movedPath);
        File.Move(movedPath, volumePath);

        // HTTP 查询后同样释放句柄（用完即关，不缓存连接）。
        using (var response = await host.Client.GetAsync(QueryPath + "?posOrderNo=P20260718-0031"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        File.Move(volumePath, movedPath);
        File.Move(movedPath, volumePath);

        // 主库 EF 连接上无任何 ATTACH：归档查询后 PRAGMA database_list 仅 main。
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<KdsDbContext>();
        var service = new ArchiveQueryService(
            db,
            store,
            host.Services.GetRequiredService<ArchivePaths>(),
            NullLogger<ArchiveQueryService>.Instance);
        var outcome = await service.QueryAsync("P20260718-0031", null, null, null, null, null, null, CancellationToken.None);
        Assert.True(outcome.IsSuccess);
        Assert.Equal("Archive", outcome.Value!.Source);

        var connection = db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync();
        }

        var attached = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA database_list;";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                attached.Add(reader.GetString(1));
            }
        }

        Assert.Equal(["main"], attached);
    }

    // ── B23 走索引（EXPLAIN QUERY PLAN 含 USING INDEX IX_Archive_*）────────────────────────

    [Fact]
    public async Task B23_ExplainQueryPlan_UsesArchiveIndexes_ForOrderNoAndDetailRange()
    {
        await using var host = await StartHostAsync();
        var jul = await BuildVolumeAsync(host, "2026-07", ("P20260718-0031", 18, 2));
        var volumePath = ArchiveVolumeLayout.AbsoluteFilePath(VolumeRoot(host), "2026-07");
        var orderId = jul.Orders[0].OrderId.ToString("D").ToUpperInvariant();

        // 小样本卷的 ANALYZE 统计会让 SQLite 偏好全表扫描；清掉 sqlite_stat1 恢复默认选择性估计（生产卷数万行，走索引）。
        await using (var rw = new SqliteConnection(
                         new SqliteConnectionStringBuilder { DataSource = volumePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
        {
            await rw.OpenAsync();
            await using var clear = rw.CreateCommand();
            clear.CommandText = "DELETE FROM sqlite_stat1;";
            await clear.ExecuteNonQueryAsync();
        }

        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = volumePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        await connection.OpenAsync();

        // Archive/Query 按单号：命中 IX_Archive_Order_No（禁全卷扫描）。
        var orderPlan = await ExplainAsync(
            connection,
            SqliteArchiveStore.BuildOrdersQuerySql(hasDateRange: false, hasPosOrderNo: true, hasLimit: false),
            ("$posOrderNo", "P20260718-0031"));
        Assert.True(
            orderPlan.Any(line => line.Contains("USING INDEX IX_Archive_Order_No", StringComparison.Ordinal)),
            "期望命中 IX_Archive_Order_No，实际计划：" + string.Join(" | ", orderPlan));

        // 该单明细按 OrderId：命中 IX_Archive_Detail_Order。
        var byOrderPlan = await ExplainAsync(connection, SqliteArchiveStore.DetailsByOrderIdSql, ("$orderId", orderId));
        Assert.True(
            byOrderPlan.Any(line => line.Contains("USING INDEX IX_Archive_Detail_Order", StringComparison.Ordinal)),
            "期望命中 IX_Archive_Detail_Order，实际计划：" + string.Join(" | ", byOrderPlan));

        // 导出按营业日区间：命中 IX_Archive_Detail_Time。
        var detailPlan = await ExplainAsync(connection, SqliteArchiveStore.DetailsAscSql, ("$from", "2026-07-01"), ("$to", "2026-07-31"));
        Assert.True(
            detailPlan.Any(line => line.Contains("USING INDEX IX_Archive_Detail_Time", StringComparison.Ordinal)),
            "期望命中 IX_Archive_Detail_Time，实际计划：" + string.Join(" | ", detailPlan));
    }

    // ── 公共辅助 ─────────────────────────────────────────────────────────────────────────

    private static async Task<KdsApiTestHost> StartHostAsync(bool archiveEnabled = true)
    {
        var host = await KdsApiTestHost.StartAsync(clock: new ArchiveFixedClock(Now));
        await using var db = host.CreateDbContext();
        var config = await db.StoreConfigs.OrderBy(row => row.Uid).FirstAsync();
        config.ArchiveEnabled = archiveEnabled;
        config.BusinessDayStartHour = 6;
        config.OrderRetentionDays = 90;
        config.OrderHeaderRetentionDays = 365;
        await db.SaveChangesAsync();
        return host;
    }

    private static string VolumeRoot(KdsApiTestHost host)
        => host.Services.GetRequiredService<ArchivePaths>().RootPath;

    private static async Task<string> GetStoreIdAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        return await db.StoreConfigs.AsNoTracking().Select(config => config.StoreId).FirstAsync();
    }

    /// <summary>
    /// 造一个月卷：主库插订单 → <c>MoveBatchAsync</c> 搬进卷 → 主库删明细/头（模拟 MOVE 完成）→
    /// 可选 <c>SealAsync</c>（建 4 个 <c>IX_Archive_*</c> 索引）→ 登记 <c>ArchiveVolume</c> 行。
    /// </summary>
    private static async Task<SeededVolume> BuildVolumeAsync(
        KdsApiTestHost host,
        string month,
        params (string PosOrderNo, int Day, int Lines)[] orders)
        => await BuildVolumeCoreAsync(host, month, seal: true, status: ArchiveVolumeStatuses.Sealed, orders: orders);

    private static async Task<SeededVolume> BuildVolumeCoreAsync(
        KdsApiTestHost host,
        string month,
        bool seal,
        string status,
        params (string PosOrderNo, int Day, int Lines)[] orders)
    {
        var store = host.Services.GetRequiredService<IArchiveStore>();
        var storeId = await GetStoreIdAsync(host);
        var year = int.Parse(month[..4], CultureInfo.InvariantCulture);
        var monthNumber = int.Parse(month[5..], CultureInfo.InvariantCulture);
        var seededOrders = new List<SeededOrder>();
        DateOnly? minDate = null;
        DateOnly? maxDate = null;
        var detailTotal = 0;
        string? sealedChecksum = null;
        long? sealedSizeBytes = null;

        await store.OpenOrCreateAsync(month, CancellationToken.None);

        foreach (var (posOrderNo, day, lineCount) in orders)
        {
            var businessDate = new DateOnly(year, monthNumber, day);
            var at = new DateTimeOffset(year, monthNumber, day, 12, 0, 0, TimeSpan.FromHours(8));
            var orderId = Guid.NewGuid();
            var details = new List<SeededDetail>();
            await using (var db = host.CreateDbContext())
            {
                db.OrderHeaders.Add(NewHeader(storeId, orderId, posOrderNo, businessDate, at));
                for (var index = 1; index <= lineCount; index++)
                {
                    var detailId = Guid.NewGuid();
                    var dishName = index == 1 ? "宫保鸡丁" : $"菜品{index}";
                    var qty = index == 1 ? 2m : 3m;
                    details.Add(new SeededDetail(detailId, index, dishName, qty));
                    db.OrderDetails.Add(NewDetail(orderId, detailId, index, businessDate, at, dishName, qty));
                }

                await db.SaveChangesAsync();
            }

            await store.MoveBatchAsync(
                new MoveBatchRequest(month, storeId, [orderId], businessDate, businessDate, Now),
                CancellationToken.None);

            await using (var db = host.CreateDbContext())
            {
                await db.OrderDetails.Where(detail => detail.OrderId == orderId).ExecuteDeleteAsync();
                await db.OrderHeaders.Where(header => header.OrderId == orderId).ExecuteDeleteAsync();
            }

            seededOrders.Add(new SeededOrder(posOrderNo, orderId, businessDate, details));
            minDate = minDate is null || businessDate < minDate ? businessDate : minDate;
            maxDate = maxDate is null || businessDate > maxDate ? businessDate : maxDate;
            detailTotal += lineCount;
        }

        if (seal)
        {
            var sealResult = await store.SealAsync(
                new ArchiveVolumeDescriptor(month, storeId, ArchiveVolumeLayout.RelativeFilePath(month), "Sqlite"),
                CancellationToken.None);
            sealedChecksum = sealResult.Checksum;
            sealedSizeBytes = sealResult.SizeBytes;
        }

        await using (var db = host.CreateDbContext())
        {
            db.ArchiveVolumes.Add(new ArchiveVolume
            {
                Uid = Guid.NewGuid(),
                StoreId = storeId,
                VolumeMonth = month,
                BusinessDateFrom = minDate,
                BusinessDateTo = maxDate,
                FileName = ArchiveVolumeLayout.FileName(month),
                FilePath = ArchiveVolumeLayout.RelativeFilePath(month),
                Engine = "Sqlite",
                RowCount = orders.Length == 0 ? null : detailTotal,
                SizeBytes = sealedSizeBytes,
                Checksum = sealedChecksum,
                Status = status,
                LastMovedBusinessDate = maxDate,
                SealedAt = seal ? Now : null,
                CreatedAt = new DateTimeOffset(year, monthNumber, 1, 7, 0, 0, TimeSpan.FromHours(8)),
                UpdatedAt = Now,
            });
            await db.SaveChangesAsync();
        }

        return new SeededVolume(month, seededOrders);
    }

    private static async Task<SeededOrder> SeedMainOrderAsync(
        KdsApiTestHost host,
        string posOrderNo,
        DateOnly businessDate,
        int lines,
        OrderStatus status = OrderStatus.Normal)
    {
        var storeId = await GetStoreIdAsync(host);
        var at = new DateTimeOffset(businessDate.Year, businessDate.Month, businessDate.Day, 12, 0, 0, TimeSpan.FromHours(8));
        var orderId = Guid.NewGuid();
        var details = new List<SeededDetail>();
        await using var db = host.CreateDbContext();
        db.OrderHeaders.Add(NewHeader(storeId, orderId, posOrderNo, businessDate, at, status));
        for (var index = 1; index <= lines; index++)
        {
            var detailId = Guid.NewGuid();
            var dishName = index == 1 ? "宫保鸡丁" : $"菜品{index}";
            var qty = index == 1 ? 2m : 3m;
            details.Add(new SeededDetail(detailId, index, dishName, qty));
            db.OrderDetails.Add(NewDetail(orderId, detailId, index, businessDate, at, dishName, qty));
        }

        await db.SaveChangesAsync();
        return new SeededOrder(posOrderNo, orderId, businessDate, details);
    }

    private static OrderHeader NewHeader(
        string storeId,
        Guid orderId,
        string posOrderNo,
        DateOnly businessDate,
        DateTimeOffset at,
        OrderStatus status = OrderStatus.Normal) => new()
    {
        OrderId = orderId,
        StoreId = storeId,
        PosOrderNo = posOrderNo,
        OrderType = OrderType.DineIn,
        GuestCount = 2,
        TableUids = Guid.NewGuid().ToString("D"),
        PosSource = "Tests",
        IsSharedTable = false,
        IsHeld = false,
        OrderCreateTime = at,
        ReceivedAt = at,
        CompletedAt = at,
        BusinessDate = businessDate,
        MealPeriod = MealPeriod.Dinner,
        OrderStatus = status,
        Version = 1,
        CreatedAt = at,
        CreatedBy = "Tests",
        UpdatedAt = at,
        UpdatedBy = "Tests",
        IsDeleted = false,
    };

    private static OrderDetail NewDetail(
        Guid orderId,
        Guid detailId,
        int lineNo,
        DateOnly businessDate,
        DateTimeOffset at,
        string dishName,
        decimal qty) => new()
    {
        DetailId = detailId,
        OrderId = orderId,
        TableId = Guid.NewGuid(),
        LineNo = lineNo,
        DishName = dishName,
        Qty = qty,
        CompletedQty = qty,
        CancelledQty = 0m,
        QtyStepSnapshot = 1m,
        Unit = "份",
        TableNo = "A01",
        StagePathSnapshot = "Prep,Cook,Expo",
        StageStatus = StageStatus.Completed,
        WorkflowStage = WorkflowStage.Done,
        StatusUpdatedAt = at,
        TotalWaitBeginTime = at,
        TotalTimeoutSeconds = 900,
        TotalTimeoutSource = TimeoutSource.Store,
        BusinessDate = businessDate,
        MealPeriod = MealPeriod.Dinner,
        Version = 1,
        CreatedAt = at,
        CreatedBy = "Tests",
        UpdatedAt = at,
        UpdatedBy = "Tests",
        IsDeleted = false,
    };

    private static Task<HttpResponseMessage> PostExportAsync(KdsApiTestHost host, ArchiveExportRequest body)
        => host.Client.PostAsync(ExportPath, JsonContent.Create(body, options: ApiJson.Options));

    private static async Task<(HttpStatusCode Status, ApiError Error)> GetErrorAsync(KdsApiTestHost host, string path)
    {
        using var response = await host.Client.GetAsync(path);
        var raw = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, KdsApiTestHost.Parse<ApiError>(raw));
    }

    private static async Task AssertGetErrorAsync(KdsApiTestHost host, string path, string expectedReason)
    {
        var (status, error) = await GetErrorAsync(host, path);
        Assert.True(status == HttpStatusCode.BadRequest, $"path={path} 期望 400，实际 {(int)status}（{error.ErrorCode}/{error.Reason}）");
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Equal(expectedReason, error.Reason);
    }

    private static async Task AssertExportErrorAsync(
        KdsApiTestHost host,
        ArchiveExportRequest body,
        HttpStatusCode expectedStatus,
        string expectedCode,
        string expectedReason)
    {
        using var response = await PostExportAsync(host, body);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expectedStatus, $"Export 期望 {(int)expectedStatus}，实际 {(int)response.StatusCode}：{raw}");
        var error = KdsApiTestHost.Parse<ApiError>(raw);
        Assert.Equal(expectedCode, error.ErrorCode);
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

    private static string[] ParseCsvLines(byte[] bytes)
    {
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]);
        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        var lines = text.Split("\r\n");
        Assert.Equal(string.Empty, lines[^1]);
        return lines[..^1];
    }

    /// <summary>按 CSV 规则拆一行（支持双引号包裹与内部 <c>""</c> 双写）。</summary>
    private static string[] CsvSplit(string line)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        for (var index = 0; index < line.Length; index++)
        {
            var ch = line[index];
            if (inQuotes)
            {
                if (ch == '"' && index + 1 < line.Length && line[index + 1] == '"')
                {
                    current.Append('"');
                    index++;
                }
                else if (ch == '"')
                {
                    inQuotes = false;
                }
                else
                {
                    current.Append(ch);
                }
            }
            else if (ch == '"')
            {
                inQuotes = true;
            }
            else if (ch == ',')
            {
                fields.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }

        fields.Add(current.ToString());
        return [.. fields];
    }

    private static async Task<List<string>> ExplainAsync(
        SqliteConnection connection,
        string sql,
        params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var plan = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            plan.Add(Convert.ToString(reader.GetValue(reader.FieldCount - 1), CultureInfo.InvariantCulture) ?? string.Empty);
        }

        return plan;
    }

    private sealed record SeededVolume(string Month, IReadOnlyList<SeededOrder> Orders);

    private sealed record SeededOrder(string PosOrderNo, Guid OrderId, DateOnly BusinessDate, IReadOnlyList<SeededDetail> Details);

    private sealed record SeededDetail(Guid DetailId, int LineNo, string DishName, decimal Qty);
}
