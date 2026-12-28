namespace Kds.Api.Tests;

using System.Globalization;
using System.Net;
using System.Text;
using Kds.Api.Archive;
using Kds.Api.Contracts;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports;
using Kds.Infrastructure.Archive;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 归档/营业日/日志-卡5：报表明细归档段接入（<c>ArchiveReportDetailSource</c> + <c>AdminReportService</c> 跨段合并 / Coverage）
/// 契约与边界测试（设计 <c>docs/Design/archive-businessday-logs.md</c> §7.1 / §7.5 / §3 C14·C19 / §12）。
/// <para>
/// 覆盖：B20（3 卷跨卷合并：统一排序键 / Seq 连续 / Total·Summary = 各段之和 / 卷行 <c>Archive</c> + 主库残留 <c>Main</c>）、
/// B14（Coverage=Corrupted 侧 + Notice 优先级）、B15（Coverage=Missing + UncoveredFrom/To：文件丢 / Deleted / 无卷行）、
/// B21（归档段 &gt;3 卷 400 <c>ArchiveVolumesExceeded</c>；ArchiveEnabled=false 维持既有夹取）、
/// CSV 逐段流式（Seq 全局连续）、ArchiveEnabled 每次读配置（不缓存）。
/// </para>
/// <para>走真宿主（真 Kestrel + 真 SQLite 迁移 + 真种子），每条用例独立临时库 + 独立卷根；固定时钟 <c>2026-12-29 10:00 +08:00</c>。</para>
/// </summary>
public sealed class ReportDetailArchiveTests
{
    private const string DetailsPath = "/api/Admin/Reports/Details";

    /// <summary>固定时钟：本地 2026-12-29 10:00 +08:00（营业日开始 06:00 → 当前营业日 <see cref="Today"/>）。</summary>
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 10, 0, 0, TimeSpan.FromHours(8));

    private static readonly DateOnly Today = new(2026, 12, 29);

    /// <summary><c>Today − OrderRetentionDays(90)</c>；主库明细最早保留日（之前 → 归档段）。</summary>
    private static readonly DateOnly RetentionStart = new(2026, 9, 30);

    // ── B20 ★ 3 卷跨卷合并（排序 / Seq / Total / Summary / Source / Coverage）────────────────

    [Fact]
    public async Task B20_Three_volumes_merge_ordering_seq_total_summary_and_sources()
    {
        await using var host = await StartHostAsync();
        await BuildVolumeAsync(host, "2026-07",
            Order("P20260710-001", 10,
                Cancel("宫保鸡丁", 2m, 1m, 10m, Time(2026, 7, 10, 12, 5)),
                Cancel("鱼香肉丝", 3m, 2m, 15m, Time(2026, 7, 10, 12, 10))));
        await BuildVolumeAsync(host, "2026-08",
            Order("P20260805-001", 5,
                Cancel("水煮鱼", 2m, 1m, 20m, Time(2026, 8, 5, 12, 1)),
                Cancel("回锅肉", 1m, 1m, 25m, Time(2026, 8, 5, 12, 20))));
        await BuildVolumeAsync(host, "2026-09",
            Order("P20260901-001", 1,
                Cancel("麻婆豆腐", 1m, 1m, 30m, Time(2026, 9, 1, 12, 3))));

        // 迟到行留主库（业务日落在已封的 2026-08）→ 归档段 UNION 主库残留（Source=Main，C14）
        await SeedMainOrderAsync(host, "P20260815-001", new DateOnly(2026, 8, 15),
        [
            Cancel("宫保虾球", 1m, 1m, 40m, Time(2026, 8, 15, 12, 7)),
        ]);

        // 主库段（2026-09-30..2026-12-29）行
        await SeedMainOrderAsync(host, "P20261220-001", new DateOnly(2026, 12, 20),
        [
            Cancel("糖醋里脊", 1m, 1m, 50m, Time(2026, 12, 20, 12, 0)),
        ]);

        var page1 = await GetDetailsAsync(host, "?type=Cancel&from=2026-07-01&to=2026-12-29&page=1&pageSize=3");
        var page2 = await GetDetailsAsync(host, "?type=Cancel&from=2026-07-01&to=2026-12-29&page=2&pageSize=3");
        var page3 = await GetDetailsAsync(host, "?type=Cancel&from=2026-07-01&to=2026-12-29&page=3&pageSize=3");

        Assert.Equal("OK", page1.ErrorCode);

        // Coverage：3 卷全 Ok + 主库段 → Partial=false / Notice=null / ArchiveFrom..ArchiveTo
        Assert.False(page1.Coverage.Partial);
        Assert.Null(page1.Coverage.Notice);
        Assert.Equal(RetentionStart, page1.Coverage.MainFrom);
        Assert.Equal(Today, page1.Coverage.MainTo);
        Assert.Equal(new DateOnly(2026, 7, 1), page1.Coverage.ArchiveFrom);
        Assert.Equal(new DateOnly(2026, 9, 29), page1.Coverage.ArchiveTo);
        Assert.Null(page1.Coverage.UncoveredFrom);
        Assert.Null(page1.Coverage.UncoveredTo);

        // Total / Summary = 各段之和（不随页变）
        Assert.Equal(7, page1.Total);
        Assert.Equal(7, page2.Total);
        Assert.Equal(7, page3.Total);
        Assert.Equal(7, page1.Summary.Count);
        Assert.Equal(8m, page1.Summary.Qty);
        Assert.Equal(190m, page1.Summary.Amount);
        Assert.Equal(7, page1.Summary.AmountCount);
        Assert.Equal(page1.Summary, page2.Summary);
        Assert.Equal(page1.Summary, page3.Summary);

        // 统一排序键（Cancel：BusinessDate DESC, CancelAt DESC, DetailId ASC）跨卷正确归并
        Assert.Equal(3, page1.Rows.Count);
        Assert.Equal(
            ["P20261220-001", "P20260901-001", "P20260815-001"],
            page1.Rows.Select(row => row.PosOrderNo).ToArray());
        Assert.Equal([1, 2, 3], page1.Rows.Select(row => row.Seq).ToArray());
        Assert.Equal(["Main", "Archive", "Main"], page1.Rows.Select(row => row.Source).ToArray());

        // 卷行字段完整（来自卷投影）
        var archived = page1.Rows[1];
        Assert.Equal("麻婆豆腐", archived.DishName);
        Assert.Equal(new DateOnly(2026, 9, 1), archived.BusinessDate);
        Assert.Equal(Time(2026, 9, 1, 12, 0), archived.OrderCreateTime);
        Assert.Equal(Time(2026, 9, 1, 12, 3), archived.CancelAt);
        Assert.Equal(180, archived.ElapsedSeconds);
        Assert.Equal("Done", archived.Stage);
        Assert.Equal("A01", archived.TableNo);
        Assert.Equal("张服务", archived.WaiterName);
        Assert.Equal("Dinner", archived.MealPeriod);
        Assert.Equal("PosEvent:Item.Remove", archived.CancelBy);
        Assert.Equal(1m, archived.CancelledQty);
        Assert.Equal(30m, archived.Amount);

        Assert.Equal(3, page2.Rows.Count);
        Assert.Equal(
            ["P20260805-001", "P20260805-001", "P20260710-001"],
            page2.Rows.Select(row => row.PosOrderNo).ToArray());
        Assert.Equal([4, 5, 6], page2.Rows.Select(row => row.Seq).ToArray());
        Assert.Equal(["Archive", "Archive", "Archive"], page2.Rows.Select(row => row.Source).ToArray());
        Assert.Equal([25m, 20m, 15m], page2.Rows.Select(row => row.Amount).ToArray());
        Assert.Equal([1m, 1m, 2m], page2.Rows.Select(row => row.CancelledQty).ToArray());

        Assert.Single(page3.Rows);
        Assert.Equal(7, page3.Rows[0].Seq);
        Assert.Equal("P20260710-001", page3.Rows[0].PosOrderNo);
        Assert.Equal(10m, page3.Rows[0].Amount);
    }

    // ── B14 ★ Coverage=Corrupted 侧（文件改坏 / Notice 优先级 Corrupted > Missing）─────────────

    [Fact]
    public async Task B14_Corrupted_volume_reports_Notice_and_only_queryable_rows()
    {
        await using var host = await StartHostAsync();
        await BuildVolumeAsync(host, "2026-07",
            Order("P20260710-001", 10,
                Cancel("宫保鸡丁", 2m, 1m, 10m, Time(2026, 7, 10, 12, 5)),
                Cancel("鱼香肉丝", 3m, 2m, 15m, Time(2026, 7, 10, 12, 10))));
        await BuildVolumeAsync(host, "2026-08",
            Order("P20260805-001", 5,
                Cancel("水煮鱼", 2m, 1m, 20m, Time(2026, 8, 5, 12, 1))));
        await BuildVolumeAsync(host, "2026-09",
            Order("P20260901-001", 1,
                Cancel("麻婆豆腐", 1m, 1m, 30m, Time(2026, 9, 1, 12, 3))));

        // 08 卷文件改坏（B14）；同时 08 在保留期外还留一条迟到行（不得拿来给损坏段充数）
        var volumeRoot = host.Services.GetRequiredService<ArchivePaths>().RootPath;
        var path08 = ArchiveVolumeLayout.AbsoluteFilePath(volumeRoot, "2026-08");
        await File.WriteAllBytesAsync(path08, Encoding.UTF8.GetBytes("this is not a sqlite volume file...................."));
        await SeedMainOrderAsync(host, "P20260820-001", new DateOnly(2026, 8, 20),
        [
            Cancel("迟到行", 1m, 1m, 99m, Time(2026, 8, 20, 12, 0)),
        ]);

        // 09 卷行置 Deleted（Missing）；Corrupted 与 Missing 并存 → Notice 取更重的 Corrupted
        await UpdateVolumeStatusAsync(host, "2026-09", ArchiveVolumeStatuses.Deleted);

        var dto = await GetDetailsAsync(host, "?type=Cancel&from=2026-07-01&to=2026-09-29");

        Assert.Equal("OK", dto.ErrorCode);
        Assert.True(dto.Coverage.Partial);
        Assert.Equal("ArchiveVolumeCorrupted", dto.Coverage.Notice);
        Assert.Null(dto.Coverage.MainFrom);
        Assert.Null(dto.Coverage.MainTo);
        Assert.Equal(new DateOnly(2026, 7, 1), dto.Coverage.ArchiveFrom);
        Assert.Equal(new DateOnly(2026, 7, 31), dto.Coverage.ArchiveTo);
        Assert.Equal(new DateOnly(2026, 8, 1), dto.Coverage.UncoveredFrom);
        Assert.Equal(new DateOnly(2026, 9, 29), dto.Coverage.UncoveredTo);

        // Rows / Total / Summary 只含可查段（07）；损坏段残留行不计
        Assert.Equal(2, dto.Total);
        Assert.Equal(2, dto.Summary.Count);
        Assert.Equal(3m, dto.Summary.Qty);
        Assert.Equal(25m, dto.Summary.Amount);
        Assert.Equal(2, dto.Rows.Count);
        Assert.All(dto.Rows, row => Assert.Equal("Archive", row.Source));
        Assert.Equal([1, 2], dto.Rows.Select(row => row.Seq).ToArray());
        Assert.Equal(
            ["P20260710-001", "P20260710-001"],
            dto.Rows.Select(row => row.PosOrderNo).ToArray());
    }

    // ── B15 ★ Coverage=Missing + UncoveredFrom/To（卷文件丢）────────────────────────────────

    [Fact]
    public async Task B15_Missing_volume_file_reports_Notice_and_Uncovered_range()
    {
        await using var host = await StartHostAsync();
        await BuildVolumeAsync(host, "2026-07",
            Order("P20260710-001", 10,
                Cancel("宫保鸡丁", 2m, 1m, 10m, Time(2026, 7, 10, 12, 5)),
                Cancel("鱼香肉丝", 3m, 2m, 15m, Time(2026, 7, 10, 12, 10))));
        await BuildVolumeAsync(host, "2026-08",
            Order("P20260805-001", 5,
                Cancel("水煮鱼", 2m, 1m, 20m, Time(2026, 8, 5, 12, 1))));
        await BuildVolumeAsync(host, "2026-09",
            Order("P20260901-001", 1,
                Cancel("麻婆豆腐", 1m, 1m, 30m, Time(2026, 9, 1, 12, 3))));

        // 08 卷文件被误删（Status 仍为 Sealed）→ 段状态 Missing
        var volumeRoot = host.Services.GetRequiredService<ArchivePaths>().RootPath;
        File.Delete(ArchiveVolumeLayout.AbsoluteFilePath(volumeRoot, "2026-08"));

        var dto = await GetDetailsAsync(host, "?type=Cancel&from=2026-07-01&to=2026-09-29");

        Assert.Equal("OK", dto.ErrorCode);
        Assert.True(dto.Coverage.Partial);
        Assert.Equal("ArchiveVolumeMissing", dto.Coverage.Notice);
        Assert.Null(dto.Coverage.MainFrom);
        Assert.Null(dto.Coverage.MainTo);
        Assert.Equal(new DateOnly(2026, 7, 1), dto.Coverage.ArchiveFrom);
        Assert.Equal(new DateOnly(2026, 9, 29), dto.Coverage.ArchiveTo);
        Assert.Equal(new DateOnly(2026, 8, 1), dto.Coverage.UncoveredFrom);
        Assert.Equal(new DateOnly(2026, 8, 31), dto.Coverage.UncoveredTo);

        // 只含可查段（07 + 09），Seq 仍连续
        Assert.Equal(3, dto.Total);
        Assert.Equal(3, dto.Summary.Count);
        Assert.Equal(4m, dto.Summary.Qty);
        Assert.Equal(55m, dto.Summary.Amount);
        Assert.Equal(
            ["P20260901-001", "P20260710-001", "P20260710-001"],
            dto.Rows.Select(row => row.PosOrderNo).ToArray());
        Assert.Equal([1, 2, 3], dto.Rows.Select(row => row.Seq).ToArray());
    }

    // ── B15 卷行 Deleted / 完全无卷行 ───────────────────────────────────────────────────────

    [Fact]
    public async Task B15_Deleted_or_absent_volume_row_reports_Notice_and_Uncovered_range()
    {
        await using var host = await StartHostAsync();
        await BuildVolumeAsync(host, "2026-06",
            Order("P20260605-001", 5,
                Cancel("六月菜", 1m, 1m, 10m, Time(2026, 6, 5, 12, 5))));
        await BuildVolumeAsync(host, "2026-07",
            Order("P20260710-001", 10,
                Cancel("七月菜", 1m, 1m, 20m, Time(2026, 7, 10, 12, 5))));

        // 06 卷行 Status=Deleted（Missing）；08 月完全无卷行（Missing）
        await UpdateVolumeStatusAsync(host, "2026-06", ArchiveVolumeStatuses.Deleted);

        var dto = await GetDetailsAsync(host, "?type=Cancel&from=2026-06-01&to=2026-08-31");

        Assert.Equal("OK", dto.ErrorCode);
        Assert.True(dto.Coverage.Partial);
        Assert.Equal("ArchiveVolumeMissing", dto.Coverage.Notice);
        Assert.Null(dto.Coverage.MainFrom);
        Assert.Null(dto.Coverage.MainTo);
        Assert.Equal(new DateOnly(2026, 7, 1), dto.Coverage.ArchiveFrom);
        Assert.Equal(new DateOnly(2026, 7, 31), dto.Coverage.ArchiveTo);
        Assert.Equal(new DateOnly(2026, 6, 1), dto.Coverage.UncoveredFrom);
        Assert.Equal(new DateOnly(2026, 8, 31), dto.Coverage.UncoveredTo);

        Assert.Equal(1, dto.Total);
        Assert.Single(dto.Rows);
        Assert.Equal("P20260710-001", dto.Rows[0].PosOrderNo);
        Assert.Equal("Archive", dto.Rows[0].Source);
        Assert.Equal(1, dto.Rows[0].Seq);
        Assert.Equal(20m, dto.Summary.Amount);
    }

    // ── B21 ★ 归档段 >3 卷 → 400 VALIDATION_FAILED Reason=ArchiveVolumesExceeded ─────────────

    [Fact]
    public async Task B21_More_than_three_archive_volumes_returns_400_ArchiveVolumesExceeded()
    {
        await using var host = await StartHostAsync();

        // 06/07/08/09 四个归档自然月 → 拒绝（不夹取、不静默）
        await AssertDetailErrorAsync(host, "?type=Cancel&from=2026-06-01&to=2026-09-29", "ArchiveVolumesExceeded");
        await AssertDetailErrorAsync(host, "?type=Cancel&from=2026-06-01&to=2026-09-29&export=csv", "ArchiveVolumesExceeded");

        // 恰好 3 卷放行（无卷行 → 200 + Missing，不 400）
        var three = await GetDetailsAsync(host, "?type=Cancel&from=2026-07-01&to=2026-09-29");
        Assert.Equal("OK", three.ErrorCode);
        Assert.Equal("ArchiveVolumeMissing", three.Coverage.Notice);

        // 纯主库请求不受影响
        var mainOnly = await GetDetailsAsync(host, "?type=Cancel&from=2026-12-01&to=2026-12-29");
        Assert.Equal("OK", mainOnly.ErrorCode);
        Assert.False(mainOnly.Coverage.Partial);
        Assert.Null(mainOnly.Coverage.Notice);
    }

    [Fact]
    public async Task B21_ArchiveDisabled_keeps_ArchiveUnavailable_clamp_for_more_than_three_segments()
    {
        await using var host = await StartHostAsync(archiveEnabled: false);

        var dto = await GetDetailsAsync(host, "?type=Cancel&from=2026-06-01&to=2026-09-29");

        Assert.Equal("OK", dto.ErrorCode);
        Assert.True(dto.Coverage.Partial);
        Assert.Equal("ArchiveUnavailable", dto.Coverage.Notice);
        Assert.Null(dto.Coverage.MainFrom);
        Assert.Null(dto.Coverage.MainTo);
        Assert.Null(dto.Coverage.ArchiveFrom);
        Assert.Null(dto.Coverage.ArchiveTo);
        Assert.Equal(new DateOnly(2026, 6, 1), dto.Coverage.UncoveredFrom);
        Assert.Equal(new DateOnly(2026, 9, 29), dto.Coverage.UncoveredTo);
    }

    // ── ArchiveEnabled 每次调用读 StoreConfig（不缓存）─────────────────────────────────────

    [Fact]
    public async Task ArchiveSource_IsAvailable_reads_StoreConfig_per_request()
    {
        await using var host = await StartHostAsync(archiveEnabled: false);
        await BuildVolumeAsync(host, "2026-08",
            Order("P20260805-001", 5,
                Cancel("水煮鱼", 2m, 1m, 20m, Time(2026, 8, 5, 12, 1))));

        var disabled = await GetDetailsAsync(host, "?type=Cancel&from=2026-08-01&to=2026-08-31");
        Assert.Equal("OK", disabled.ErrorCode);
        Assert.Equal("ArchiveUnavailable", disabled.Coverage.Notice);
        Assert.Equal(0, disabled.Total);

        await SetArchiveEnabledAsync(host, value: true);

        // 换 type 避开快照子键缓存（slot 仅按 store/from/to/meal），验证 IsAvailable 每次读配置生效。
        var enabled = await GetDetailsAsync(host, "?type=All&from=2026-08-01&to=2026-08-31");
        Assert.Equal("OK", enabled.ErrorCode);
        Assert.False(enabled.Coverage.Partial);
        Assert.Null(enabled.Coverage.Notice);
        Assert.Null(enabled.Coverage.MainFrom);
        Assert.Null(enabled.Coverage.MainTo);
        Assert.Equal(new DateOnly(2026, 8, 1), enabled.Coverage.ArchiveFrom);
        Assert.Equal(new DateOnly(2026, 8, 31), enabled.Coverage.ArchiveTo);
        Assert.Equal(1, enabled.Total);
        Assert.Equal("P20260805-001", enabled.Rows[0].PosOrderNo);
        Assert.Equal("Archive", enabled.Rows[0].Source);
    }

    // ── All 类型跨段统一排序（BusinessDate DESC, PosOrderNo ASC, LineNo ASC, DetailId ASC）────

    [Fact]
    public async Task All_type_merges_across_segments_with_unified_ordering_and_sources()
    {
        await using var host = await StartHostAsync();
        await BuildVolumeAsync(host, "2026-07",
            Order("P20260710-001", 10,
                Plain("宫保鸡丁", 2m, 20m),
                Plain("鱼香肉丝", 1m, 18m)));
        await BuildVolumeAsync(host, "2026-08",
            Order("P20260805-002", 5,
                Plain("水煮鱼", 1m, 30m)));
        await BuildVolumeAsync(host, "2026-09",
            Order("P20260901-001", 1,
                Plain("麻婆豆腐", 1m, 35m)));
        // 迟到残留行与卷内 2026-08 同一天、单号更小 → 按 PosOrderNo ASC 排在卷行之前
        await SeedMainOrderAsync(host, "P20260805-001", new DateOnly(2026, 8, 5),
        [
            Plain("回锅肉", 1m, 28m),
        ]);
        await SeedMainOrderAsync(host, "P20261220-001", new DateOnly(2026, 12, 20),
        [
            Plain("糖醋里脊", 1m, 38m),
        ]);

        // 截至 2026-12-28 以避开启动种子演示订单（业务日 = 当前营业日 2026-12-29）
        var dto = await GetDetailsAsync(host, "?type=All&from=2026-07-01&to=2026-12-28&pageSize=10");

        Assert.Equal("OK", dto.ErrorCode);
        Assert.False(dto.Coverage.Partial);
        Assert.Null(dto.Coverage.Notice);
        Assert.Equal(6, dto.Total);
        Assert.Equal(6, dto.Summary.Count);
        Assert.Equal(7m, dto.Summary.Qty);
        Assert.Equal(169m, dto.Summary.Amount);
        Assert.Equal(
            [
                "P20261220-001",
                "P20260901-001",
                "P20260805-001",
                "P20260805-002",
                "P20260710-001",
                "P20260710-001",
            ],
            dto.Rows.Select(row => row.PosOrderNo).ToArray());
        Assert.Equal([1, 1, 1, 1, 1, 2], dto.Rows.Select(row => row.LineNo).ToArray());
        Assert.Equal(
            ["Main", "Archive", "Main", "Archive", "Archive", "Archive"],
            dto.Rows.Select(row => row.Source).ToArray());
        Assert.Equal([1, 2, 3, 4, 5, 6], dto.Rows.Select(row => row.Seq).ToArray());
    }

    // ── PageTooDeep（含归档段时 skip > 10000；纯主库不受影响）──────────────────────────────

    [Fact]
    public async Task PageTooDeep_rejects_deep_skip_only_when_archive_segments_are_involved()
    {
        await using var host = await StartHostAsync();

        await AssertDetailErrorAsync(
            host,
            "?type=Cancel&from=2026-07-01&to=2026-09-29&page=52&pageSize=200",
            "PageTooDeep");

        // 边界：skip == 10000 仍放行（page 51 × 200）
        var edge = await GetDetailsAsync(host, "?type=Cancel&from=2026-07-01&to=2026-09-29&page=51&pageSize=200");
        Assert.Equal("OK", edge.ErrorCode);

        // 纯主库请求不受影响（skip > 10000 也照常 200）
        var mainOnly = await GetDetailsAsync(host, "?type=Cancel&from=2026-12-01&to=2026-12-29&page=52&pageSize=200");
        Assert.Equal("OK", mainOnly.ErrorCode);
        Assert.Empty(mainOnly.Rows);
    }

    // ── CSV 逐段流式（Seq 全局连续；段内排序；残留行参与）─────────────────────────────────

    [Fact]
    public async Task Csv_export_streams_archive_segments_with_global_seq_and_residual_rows()
    {
        await using var host = await StartHostAsync();
        await BuildVolumeAsync(host, "2026-07",
            Order("P20260710-001", 10,
                Cancel("宫保鸡丁", 2m, 1m, 10m, Time(2026, 7, 10, 12, 5)),
                Cancel("鱼香肉丝", 3m, 2m, 15m, Time(2026, 7, 10, 12, 10))));
        await BuildVolumeAsync(host, "2026-08",
            Order("P20260805-001", 5,
                Cancel("水煮鱼", 2m, 1m, 20m, Time(2026, 8, 5, 12, 1)),
                Cancel("回锅肉", 1m, 1m, 25m, Time(2026, 8, 5, 12, 20))));
        await BuildVolumeAsync(host, "2026-09",
            Order("P20260901-001", 1,
                Cancel("麻婆豆腐", 1m, 1m, 30m, Time(2026, 9, 1, 12, 3))));
        await SeedMainOrderAsync(host, "P20260815-001", new DateOnly(2026, 8, 15),
        [
            Cancel("宫保虾球", 1m, 1m, 40m, Time(2026, 8, 15, 12, 7)),
        ]);

        var lines = await GetCsvAsync(host, "?type=Cancel&export=csv&from=2026-07-01&to=2026-09-29");

        Assert.Equal(7, lines.Length); // 表头 + 6 行
        var rows = lines.Skip(1).Select(CsvSplit).ToList();
        Assert.Equal(["1", "2", "3", "4", "5", "6"], rows.Select(row => row[0]).ToArray());
        Assert.Equal(
            ["P20260710-001", "P20260710-001", "P20260815-001", "P20260805-001", "P20260805-001", "P20260901-001"],
            rows.Select(row => row[2]).ToArray());
        Assert.Equal(
            ["鱼香肉丝", "宫保鸡丁", "宫保虾球", "回锅肉", "水煮鱼", "麻婆豆腐"],
            rows.Select(row => row[5]).ToArray());
    }

    // ── 公共辅助 ───────────────────────────────────────────────────────────────────────────

    private static async Task<KdsApiTestHost> StartHostAsync(bool archiveEnabled = true)
    {
        var host = await KdsApiTestHost.StartAsync(clock: new FixedClock(Now));
        await using var db = host.CreateDbContext();
        var config = await db.StoreConfigs.OrderBy(row => row.Uid).FirstAsync();
        config.ArchiveEnabled = archiveEnabled;
        config.BusinessDayStartHour = 6;
        config.OrderRetentionDays = 90;
        config.OrderHeaderRetentionDays = 365;
        await db.SaveChangesAsync();
        return host;
    }

    private static DateTimeOffset Time(int year, int month, int day, int hour, int minute)
        => new(year, month, day, hour, minute, 0, TimeSpan.FromHours(8));

    private static DetailSeed Cancel(string dishName, decimal qty, decimal cancelledQty, decimal? amount, DateTimeOffset cancelAt)
        => new(dishName, qty, cancelledQty, amount, cancelAt);

    private static DetailSeed Plain(string dishName, decimal qty, decimal? amount)
        => new(dishName, qty, 0m, amount, CancelAt: null);

    private static OrderSeed Order(string posOrderNo, int day, params DetailSeed[] details)
        => new(posOrderNo, day, details);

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

    private static async Task<string> GetStoreIdAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        return await db.StoreConfigs.AsNoTracking().Select(config => config.StoreId).FirstAsync();
    }

    private static async Task SetArchiveEnabledAsync(KdsApiTestHost host, bool value)
    {
        await using var db = host.CreateDbContext();
        var config = await db.StoreConfigs.OrderBy(row => row.Uid).FirstAsync();
        config.ArchiveEnabled = value;
        await db.SaveChangesAsync();
    }

    private static async Task UpdateVolumeStatusAsync(KdsApiTestHost host, string month, string status)
    {
        await using var db = host.CreateDbContext();
        var volume = await db.ArchiveVolumes.FirstAsync(row => row.VolumeMonth == month);
        volume.Status = status;
        await db.SaveChangesAsync();
    }

    /// <summary>造一个月卷：主库插订单 → <c>MoveBatchAsync</c> → 删主库行 → <c>SealAsync</c> → 登记 <c>ArchiveVolume</c>（Sealed）。</summary>
    private static async Task BuildVolumeAsync(KdsApiTestHost host, string month, params OrderSeed[] orders)
    {
        var store = host.Services.GetRequiredService<IArchiveStore>();
        var storeId = await GetStoreIdAsync(host);
        var year = int.Parse(month[..4], CultureInfo.InvariantCulture);
        var monthNumber = int.Parse(month[5..], CultureInfo.InvariantCulture);
        await store.OpenOrCreateAsync(month, CancellationToken.None);

        DateOnly? minDate = null;
        DateOnly? maxDate = null;
        var detailTotal = 0;
        foreach (var order in orders)
        {
            var businessDate = new DateOnly(year, monthNumber, order.Day);
            var at = Time(year, monthNumber, order.Day, 12, 0);
            var orderId = Guid.NewGuid();
            await using (var db = host.CreateDbContext())
            {
                db.OrderHeaders.Add(NewHeader(storeId, orderId, order.PosOrderNo, businessDate, at));
                for (var index = 0; index < order.Details.Count; index++)
                {
                    db.OrderDetails.Add(NewDetail(orderId, Guid.NewGuid(), index + 1, businessDate, at, order.Details[index]));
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

            minDate = minDate is null || businessDate < minDate ? businessDate : minDate;
            maxDate = maxDate is null || businessDate > maxDate ? businessDate : maxDate;
            detailTotal += order.Details.Count;
        }

        var seal = await store.SealAsync(
            new ArchiveVolumeDescriptor(month, storeId, ArchiveVolumeLayout.RelativeFilePath(month), "Sqlite"),
            CancellationToken.None);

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
                RowCount = detailTotal,
                SizeBytes = seal.SizeBytes,
                Checksum = seal.Checksum,
                Status = ArchiveVolumeStatuses.Sealed,
                LastMovedBusinessDate = maxDate,
                SealedAt = Now,
                CreatedAt = new DateTimeOffset(year, monthNumber, 1, 7, 0, 0, TimeSpan.FromHours(8)),
                UpdatedAt = Now,
            });
            await db.SaveChangesAsync();
        }
    }

    /// <summary>主库直插一单（主库段行 / 迟到残留行）。</summary>
    private static async Task SeedMainOrderAsync(
        KdsApiTestHost host,
        string posOrderNo,
        DateOnly businessDate,
        IReadOnlyList<DetailSeed> details)
    {
        var storeId = await GetStoreIdAsync(host);
        var at = Time(businessDate.Year, businessDate.Month, businessDate.Day, 12, 0);
        var orderId = Guid.NewGuid();
        await using var db = host.CreateDbContext();
        db.OrderHeaders.Add(NewHeader(storeId, orderId, posOrderNo, businessDate, at));
        for (var index = 0; index < details.Count; index++)
        {
            db.OrderDetails.Add(NewDetail(orderId, Guid.NewGuid(), index + 1, businessDate, at, details[index]));
        }

        await db.SaveChangesAsync();
    }

    private static OrderHeader NewHeader(
        string storeId,
        Guid orderId,
        string posOrderNo,
        DateOnly businessDate,
        DateTimeOffset at) => new()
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
        OrderStatus = OrderStatus.Normal,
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
        DetailSeed seed) => new()
    {
        DetailId = detailId,
        OrderId = orderId,
        TableId = Guid.NewGuid(),
        LineNo = lineNo,
        DishName = seed.DishName,
        Qty = seed.Qty,
        CompletedQty = seed.Qty - seed.CancelledQty,
        CancelledQty = seed.CancelledQty,
        QtyStepSnapshot = 1m,
        Unit = "份",
        TableNo = "A01",
        WaiterName = "张服务",
        IsGift = false,
        GiftQty = 0m,
        IsCancel = seed.CancelledQty > 0m,
        CancelAt = seed.CancelAt,
        CancelBy = "PosEvent:Item.Remove",
        CancelReason = "客人不要了",
        UnitPrice = seed.Amount,
        Amount = seed.Amount,
        StagePathSnapshot = "Prep,Cook,Expo",
        StageStatus = StageStatus.Completed,
        WorkflowStage = WorkflowStage.Done,
        StatusUpdatedAt = at,
        TotalWaitBeginTime = at,
        TotalTimeoutSeconds = 900,
        TotalTimeoutSource = TimeoutSource.Store,
        ProducedAt = at.AddSeconds(120),
        ProducedSeconds = 120,
        BusinessDate = businessDate,
        MealPeriod = MealPeriod.Dinner,
        Version = 1,
        CreatedAt = at,
        CreatedBy = "Tests",
        UpdatedAt = at,
        UpdatedBy = "Tests",
        IsDeleted = false,
    };

    private sealed record DetailSeed(
        string DishName,
        decimal Qty,
        decimal CancelledQty,
        decimal? Amount,
        DateTimeOffset? CancelAt);

    private sealed record OrderSeed(string PosOrderNo, int Day, IReadOnlyList<DetailSeed> Details);

    /// <summary>固定时钟（测试用）：UTC 与本地时区偏移均固定为给定时刻。</summary>
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.CreateCustomTimeZone(
            "KdsReportDetailArchiveFixed",
            now.Offset,
            "KdsReportDetailArchiveFixed",
            "KdsReportDetailArchiveFixed");
    }
}
