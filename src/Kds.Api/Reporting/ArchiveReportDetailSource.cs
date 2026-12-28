namespace Kds.Api.Reporting;

using System.Globalization;
using System.Runtime.CompilerServices;
using Kds.Api.Archive;
using Kds.Core.Domain;
using Kds.Core.Ports;
using Kds.Infrastructure.Archive;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// 报表明细归档段数据源（设计 <c>docs/Design/archive-businessday-logs.md</c> §7.1 / §7.5 / §3 C14·C19；<c>Kind="Archive"</c>）。
/// <para>
/// <b>查询形状（每段）</b>：卷行（<see cref="IArchiveStore.OpenReadSessionAsync"/> 只读会话，每段 1 卷、用完即关、不缓存连接）
/// + 主库残留（D11：迟到行留主库，同一段日期区间走 <see cref="MainReportDetailSource"/>）。
/// 合并口径：<c>Count/Sum = 卷 + 主库残留</c>；<c>Page</c> 两路各取 <c>Take=skip+size</c> 后按统一排序键归并；
/// <c>Stream</c> 两路合并后按统一排序键逐行产出。卷行 <c>Source="Archive"</c>，主库残留 <c>Source="Main"</c>。
/// </para>
/// <para>
/// <b>可用性</b>：<see cref="IsAvailable"/> 每次调用读 <c>StoreConfig.ArchiveEnabled</c>（不缓存；<c>false</c> → 既有
/// <c>ArchiveUnavailable</c> 分支不变）。
/// </para>
/// <para>
/// <b>卷状态判定</b>（<see cref="InspectSegmentsAsync"/>，§7.1 步骤③）：一次 EF 查询取全请求涉及月份的 <c>ArchiveVolume</c> 行（禁 N+1）
/// → 行缺失 / <c>Deleted</c> / 文件丢失 → <c>Missing</c>；<c>Corrupted</c> / 打不开 / <c>SchemaTooNew</c> / <c>ArchiveMeta</c> 缺失 → <c>Corrupted</c>；
/// <c>Writing|Sealed|Uploaded</c> 且文件存在可打开 → <c>Ok</c>。
/// </para>
/// </summary>
/// <param name="db">主库上下文（读 <c>StoreConfig</c> / <c>ArchiveVolume</c>）。</param>
/// <param name="store">归档卷存储（只读会话）。</param>
/// <param name="paths">卷路径解析（判卷文件存在）。</param>
/// <param name="mainSource">主库明细数据源（主库残留 UNION / 卷损坏时不参与）。</param>
/// <param name="logger">日志。</param>
public sealed class ArchiveReportDetailSource(
    KdsDbContext db,
    IArchiveStore store,
    ArchivePaths paths,
    MainReportDetailSource mainSource,
    ILogger<ArchiveReportDetailSource> logger) : IArchiveReportDetailSource
{
    /// <summary>卷行 <c>ReportDetailRow.Source</c> 标记。</summary>
    public const string SourceArchive = "Archive";

    /// <summary>主库残留行（迟到行）<c>ReportDetailRow.Source</c> 标记。</summary>
    public const string SourceMain = "Main";

    /// <inheritdoc />
    public string Kind => ReportDetailPlanner.KindArchive;

    /// <inheritdoc />
    public bool IsAvailable
    {
        get
        {
            // 每次调用读 StoreConfig（不缓存；§7.1：改配置立即生效）。
            return db.StoreConfigs
                .AsNoTracking()
                .OrderBy(config => config.Uid)
                .Select(config => config.ArchiveEnabled)
                .FirstOrDefault();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReportArchiveSegmentInspection>> InspectSegmentsAsync(
        IReadOnlyList<string> volumeMonths,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(volumeMonths);
        if (volumeMonths.Count == 0)
        {
            return [];
        }

        var months = volumeMonths.Distinct(StringComparer.Ordinal).ToList();
        var storeId = await db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .Select(config => config.StoreId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false) ?? string.Empty;

        // 一次查询取全请求涉及的月份行（禁 N+1）。
        var rows = await db.ArchiveVolumes
            .AsNoTracking()
            .Where(volume => volume.StoreId == storeId && months.Contains(volume.VolumeMonth))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var byMonth = rows
            .GroupBy(volume => volume.VolumeMonth, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.OrderBy(volume => volume.CreatedAt).First(),
                StringComparer.Ordinal);

        var results = new List<ReportArchiveSegmentInspection>(months.Count);
        foreach (var month in months)
        {
            results.Add(new ReportArchiveSegmentInspection(month, await InspectVolumeAsync(month, byMonth, ct).ConfigureAwait(false)));
        }

        return results;
    }

    /// <inheritdoc />
    public async Task<int> CountAsync(ReportDetailQuery q, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(q);
        if (q.From > q.To)
        {
            return 0;
        }

        var month = VolumeMonthOf(q.From);
        await using var session = await store.OpenReadSessionAsync([month], ct).ConfigureAwait(false);
        var counts = await session.CountByBusinessDateAsync(q.From, q.To, BuildFilter(q), ct).ConfigureAwait(false);
        var residual = await mainSource.CountAsync(q, ct).ConfigureAwait(false);
        return counts.DetailCount + residual;
    }

    /// <inheritdoc />
    public async Task<ReportDetailSummaryRow> SumAsync(ReportDetailQuery q, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(q);
        if (q.From > q.To)
        {
            return new ReportDetailSummaryRow(0, 0m, null, 0);
        }

        var month = VolumeMonthOf(q.From);
        ArchiveDetailSummary volumeSummary;
        await using (var session = await store.OpenReadSessionAsync([month], ct).ConfigureAwait(false))
        {
            volumeSummary = await session.SumByBusinessDateAsync(q.From, q.To, BuildFilter(q), ct).ConfigureAwait(false);
        }

        // 主库残留（D11：迟到行）同口径相加。
        var residual = await mainSource.SumAsync(q, ct).ConfigureAwait(false);
        var count = volumeSummary.Count + residual.Count;
        var qty = Round6(volumeSummary.Qty + residual.Qty);
        var amountCount = volumeSummary.AmountCount + residual.AmountCount;
        decimal? amount = amountCount == 0
            ? null
            : Round6((volumeSummary.Amount ?? 0m) + (residual.Amount ?? 0m));
        return new ReportDetailSummaryRow(count, qty, amount, amountCount);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReportDetailRow>> PageAsync(ReportDetailQuery q, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(q);
        if (q.From > q.To || q.PageSize <= 0)
        {
            return [];
        }

        var take = q.Skip + q.PageSize;
        if (take <= 0)
        {
            return [];
        }

        var month = VolumeMonthOf(q.From);

        // 卷行：取前 skip+size 行（不偏移；合并后统一切片）。
        var volumeRows = new List<ReportDetailRow>();
        await using (var session = await store.OpenReadSessionAsync([month], ct).ConfigureAwait(false))
        {
            var rows = await session.QueryDetailsAsync(
                    new ArchiveDetailQuery(q.From, q.To, BuildFilter(q), Skip: 0, Take: take),
                    ct)
                .ConfigureAwait(false);
            foreach (var row in rows)
            {
                volumeRows.Add(Map(row, q.Type, SourceArchive));
            }
        }

        // 主库残留：同一窗口（前 skip+size 行，不偏移）。
        var residualQuery = q with { Page = 1, PageSize = take, Skip = 0 };
        var residualRows = await mainSource.PageAsync(residualQuery, ct).ConfigureAwait(false);

        var merged = new List<ReportDetailRow>(volumeRows.Count + residualRows.Count);
        merged.AddRange(volumeRows);
        foreach (var row in residualRows)
        {
            merged.Add(row with { Source = SourceMain });
        }

        merged.Sort(RowComparison(q.Type));
        if (q.Skip >= merged.Count)
        {
            return [];
        }

        var count = Math.Min(q.PageSize, merged.Count - q.Skip);
        return merged.GetRange(q.Skip, count);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ReportDetailRow> StreamAsync(
        ReportDetailQuery q,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(q);
        if (q.From > q.To)
        {
            yield break;
        }

        var month = VolumeMonthOf(q.From);
        var merged = new List<ReportDetailRow>();

        // 卷行：营业日区间必带（走 IX_Archive_Detail_Time），按统一排序键重排后与残留合并。
        await using (var session = await store.OpenReadSessionAsync([month], ct).ConfigureAwait(false))
        {
            var rows = await session.QueryDetailsAsync(
                    new ArchiveDetailQuery(q.From, q.To, BuildFilter(q), Skip: 0, Take: int.MaxValue),
                    ct)
                .ConfigureAwait(false);
            foreach (var row in rows)
            {
                merged.Add(Map(row, q.Type, SourceArchive));
            }
        }

        await foreach (var row in mainSource.StreamAsync(q, ct).ConfigureAwait(false))
        {
            merged.Add(row with { Source = SourceMain });
        }

        merged.Sort(RowComparison(q.Type));
        foreach (var row in merged)
        {
            yield return row;
        }
    }

    /// <summary>
    /// 跨段 / 段内统一排序键（与 <see cref="MainReportDetailSource"/> 的 SQL <c>ORDER BY</c> 完全一致，§7.1 ⑨）：
    /// <c>Cancel: BusinessDate DESC, CancelAt DESC, DetailId ASC</c>；<c>Remind: … RemindAt DESC …</c>；
    /// <c>Timeout: … TimeoutSeconds DESC …</c>；<c>Void: … VoidAt DESC …</c>；
    /// <c>All: BusinessDate DESC, PosOrderNo ASC, LineNo ASC, DetailId ASC</c>。
    /// </summary>
    /// <param name="type">归一化后的类型：<c>Cancel|Remind|Timeout|Void|All</c>。</param>
    /// <returns>行比较器（与段内 SQL 排序同序，内存归并用）。</returns>
    public static Comparison<ReportDetailRow> RowComparison(string type) => type switch
    {
        "Cancel" => (left, right) =>
        {
            var byDate = right.BusinessDate.CompareTo(left.BusinessDate);
            if (byDate != 0)
            {
                return byDate;
            }

            var byTime = CompareDescending(left.CancelAt, right.CancelAt);
            return byTime != 0 ? byTime : CompareDetailId(left, right);
        },
        "Remind" => (left, right) =>
        {
            var byDate = right.BusinessDate.CompareTo(left.BusinessDate);
            if (byDate != 0)
            {
                return byDate;
            }

            var byTime = CompareDescending(left.RemindAt, right.RemindAt);
            return byTime != 0 ? byTime : CompareDetailId(left, right);
        },
        "Timeout" => (left, right) =>
        {
            var byDate = right.BusinessDate.CompareTo(left.BusinessDate);
            if (byDate != 0)
            {
                return byDate;
            }

            var byTimeout = CompareDescending(left.TimeoutSeconds, right.TimeoutSeconds);
            return byTimeout != 0 ? byTimeout : CompareDetailId(left, right);
        },
        "Void" => (left, right) =>
        {
            var byDate = right.BusinessDate.CompareTo(left.BusinessDate);
            if (byDate != 0)
            {
                return byDate;
            }

            var byTime = CompareDescending(left.VoidAt, right.VoidAt);
            return byTime != 0 ? byTime : CompareDetailId(left, right);
        },
        _ => (left, right) =>
        {
            var byDate = right.BusinessDate.CompareTo(left.BusinessDate);
            if (byDate != 0)
            {
                return byDate;
            }

            var byOrderNo = StringComparer.Ordinal.Compare(left.PosOrderNo, right.PosOrderNo);
            if (byOrderNo != 0)
            {
                return byOrderNo;
            }

            var byLine = left.LineNo.CompareTo(right.LineNo);
            return byLine != 0 ? byLine : CompareDetailId(left, right);
        },
    };

    // ── 内部实现 ────────────────────────────────────────────────────────────────────────

    private async Task<ReportArchiveSegmentState> InspectVolumeAsync(
        string month,
        IReadOnlyDictionary<string, ArchiveVolume> byMonth,
        CancellationToken ct)
    {
        if (!byMonth.TryGetValue(month, out var volume)
            || string.Equals(volume.Status, ArchiveVolumeStatuses.Deleted, StringComparison.Ordinal))
        {
            return ReportArchiveSegmentState.Missing;
        }

        if (string.Equals(volume.Status, ArchiveVolumeStatuses.Corrupted, StringComparison.Ordinal))
        {
            return ReportArchiveSegmentState.Corrupted;
        }

        if (!ArchiveQueryService.ReadableVolumeStatuses.Contains(volume.Status, StringComparer.Ordinal))
        {
            return ReportArchiveSegmentState.Missing;
        }

        // 状态可读 → 校验文件存在 + 能打开（ArchiveMeta 可读 / SchemaVersion 兼容）。
        if (!File.Exists(paths.GetAbsoluteFilePath(month)))
        {
            return ReportArchiveSegmentState.Missing;
        }

        try
        {
            await using var session = await store.OpenReadSessionAsync([month], ct).ConfigureAwait(false);
            return ReportArchiveSegmentState.Ok;
        }
        catch (ArchiveStoreException exception)
            when (string.Equals(exception.Code, ArchiveStoreErrorCodes.VolumeMissing, StringComparison.Ordinal))
        {
            return ReportArchiveSegmentState.Missing;
        }
        catch (ArchiveStoreException exception)
        {
            logger.LogWarning(exception, "报表归档段卷损坏 {Month}：{Code}", month, exception.Code);
            return ReportArchiveSegmentState.Corrupted;
        }
        catch (SqliteException exception)
        {
            logger.LogWarning(exception, "报表归档段卷打不开 {Month}", month);
            return ReportArchiveSegmentState.Corrupted;
        }
    }

    private static ArchiveDetailFilter BuildFilter(ReportDetailQuery q)
        => new(q.Type, q.MealPeriod, q.Keyword);

    private static string VolumeMonthOf(DateOnly date) => date.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    private static ReportDetailRow Map(ArchiveDetailRow r, string type, string source)
    {
        var elapsedSeconds = type switch
        {
            "Cancel" => DiffSeconds(r.CancelAt, r.OrderCreateTime),
            "Remind" => DiffSeconds(r.RemindAt, r.OrderCreateTime),
            "Timeout" => r.TimeoutSeconds,
            "Void" => r.ProducedSeconds,
            _ => r.ProducedSeconds,
        };

        return new ReportDetailRow(
            r.DetailId,
            r.OrderId,
            r.PosOrderNo ?? string.Empty,
            r.LineNo,
            r.BusinessDate,
            NullIfWhiteSpace(r.TableNo),
            NullIfWhiteSpace(r.WaiterName),
            r.DishName ?? string.Empty,
            r.IsGift,
            Round6(r.Qty),
            r.UnitPrice,
            r.Amount,
            r.OrderCreateTime,
            NullIfWhiteSpace(r.MealPeriod),
            NullIfWhiteSpace(r.WorkflowStage),
            r.ProducedAt,
            r.ProducedSeconds,
            r.TotalTimeoutSeconds,
            r.IsTimeout,
            r.TimeoutSeconds,
            Round6(r.CancelledQty),
            r.CancelAt,
            NullIfWhiteSpace(r.CancelBy),
            NullIfWhiteSpace(r.CancelReason),
            r.RemindCount,
            r.RemindAt,
            NullIfWhiteSpace(r.RemindBy),
            Round6(r.VoidQty),
            r.VoidReasonCode,
            NullIfWhiteSpace(r.VoidRemark),
            r.VoidAt,
            NullIfWhiteSpace(r.VoidBy),
            elapsedSeconds,
            source);
    }

    private static int CompareDescending<T>(T? left, T? right)
        where T : struct, IComparable<T>
    {
        if (left is null && right is null)
        {
            return 0;
        }

        if (left is null)
        {
            return 1;   // NULL 排最后（与 SQLite DESC 同序）
        }

        if (right is null)
        {
            return -1;
        }

        return right.Value.CompareTo(left.Value);
    }

    private static int CompareDetailId(ReportDetailRow left, ReportDetailRow right)
        => string.CompareOrdinal(left.DetailId.ToString("D"), right.DetailId.ToString("D"));

    private static int? DiffSeconds(DateTimeOffset? at, DateTimeOffset? from)
    {
        if (at is null || from is null)
        {
            return null;
        }

        var seconds = (at.Value - from.Value).TotalSeconds;
        var rounded = (int)Math.Round(seconds, 0, MidpointRounding.AwayFromZero);
        return rounded < 0 ? 0 : rounded;
    }

    private static string? NullIfWhiteSpace(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value;

    private static decimal Round6(decimal value) => Math.Round(value, 6, MidpointRounding.AwayFromZero);
}
