namespace Kds.Api.Archive;

using System.Globalization;
using Kds.Core;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports;
using Kds.Infrastructure.Archive;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>
/// 归档告警日志码（设计 <c>docs/Design/archive-businessday-logs.md</c> §5.2 / §5.6 / §5.7 / 附录 B）：
/// 只进日志与 selfcheck，不入 <c>ErrorCode</c> 枚举。
/// </summary>
public static class ArchiveLogCodes
{
    /// <summary>卷内行数与主库行数不符（不删主库、不推进水位、停本拍）。</summary>
    public const string RowMismatch = "ARCHIVE_ROW_MISMATCH";

    /// <summary>写卷失败（IO / 磁盘满 / 建卷失败；主库不动、停本拍、下拍重试）。</summary>
    public const string WriteFailed = "ARCHIVE_WRITE_FAILED";

    /// <summary>迟到行（业务日落在已封月）：跳过留主库，不迁不删。</summary>
    public const string LateRows = "ARCHIVE_LATE_ROWS";
}

/// <summary>归档 MOVE Phase A 单拍结果。</summary>
/// <param name="OrdersMoved">本拍已从主库迁出（删除明细）的订单数。</param>
/// <param name="DetailsMoved">本拍已从主库删除的明细行数。</param>
/// <param name="Batches">本拍成功批次数。</param>
/// <param name="LateRowsSkipped">本拍被跳过的迟到行订单数（业务日落在已封月；留主库）。</param>
/// <param name="ErrorCode">失败告警码（<see cref="ArchiveLogCodes"/>）；全部成功为 <see langword="null"/>。</param>
public sealed record ArchiveMoveResult(int OrdersMoved, int DetailsMoved, int Batches, int LateRowsSkipped, string? ErrorCode)
{
    /// <summary>空结果（未启用 / 无候选 / 跳过）。</summary>
    public static ArchiveMoveResult Empty { get; } = new(0, 0, 0, 0, null);

    /// <summary>本拍是否有失败告警。</summary>
    public bool Failed => ErrorCode is not null;
}

/// <summary>
/// 归档 MOVE Phase A（明细 90 天迁卷，设计 §5.1 / §5.2 / §5.7 / §4.5）。
/// <para>
/// 选批：<c>BusinessDate &lt; cutoff AND 整单终态（全部明细 WorkflowStage ∈ {Done,Cancelled,Void,Closed}）</c>、
/// 至少 1 条明细、<c>BusinessDate &gt;= 水位</c>、单批不跨月、<c>BusinessDate ASC, OrderId ASC</c>、200 单/批（<c>Kds:Archive:BatchSize</c>）；
/// 已封月（<c>Sealed/Uploaded/Deleted/Corrupted</c>）的迟到行跳过留主库（§5.6）。
/// </para>
/// <para>
/// 单批流程（§5.2）：① 复核终态 → ② 登记卷行（首建 <c>Writing</c>）+ 建卷 → ③ <c>IArchiveStore.MoveBatchAsync</c>（卷单事务 <c>INSERT OR IGNORE</c>）
/// → ④ <c>CountBatchAsync</c> 行数校验 → ⑤ 主库 EF <c>ExecuteDeleteAsync</c>（影响行数必须等于预期）→ ⑥ 推进 <c>ArchiveVolume</c>
/// （<c>LastMovedBusinessDate</c> / <c>BusinessDateFrom/To</c> / <c>RowCount</c> / <c>UpdatedAt</c>）→ ⑦ 下一批。
/// 任一步失败：不删主库（或已删则不推进水位）、记 <c>ARCHIVE_WRITE_FAILED</c> / <c>ARCHIVE_ROW_MISMATCH</c>、停本拍（下拍幂等续跑）。
/// </para>
/// <para>
/// 崩溃恢复 S1–S4（§5.7）靠卷侧主键幂等 + 主库删除幂等 + 水位单调：写卷后崩溃 → 下拍 <c>INSERT OR IGNORE</c> 0 新增 → 校验 → 删主库 → 推进水位；
/// 删主库后崩溃 → 下拍无候选（水位滞后仅审计值，不影响正确性，D4）。
/// </para>
/// <para>调度宿主（维护窗口门禁 / 在制明细闸）属卡 6：本服务只暴露 <see cref="RunOnceAsync"/>（/ <see cref="MoveAllAsync"/>）可直调。</para>
/// </summary>
public sealed class ArchiveMoveService
{
    /// <summary>每批订单数配置键（缺省 200）。</summary>
    public const string BatchSizeConfigurationKey = "Kds:Archive:BatchSize";

    /// <summary>每批订单数缺省值（§5.2）。</summary>
    public const int DefaultBatchSize = 200;

    /// <summary>每拍最多批数配置键（缺省 50）。</summary>
    public const string MaxBatchesConfigurationKey = "Kds:Archive:MaxBatchesPerTick";

    /// <summary>每拍最多批数缺省值（§5.2）。</summary>
    public const int DefaultMaxBatchesPerTick = 50;

    /// <summary><c>OrderRetentionDays</c> ≤ 0 时的兜底天数（§4.1）。</summary>
    public const int DefaultOrderRetentionDays = 90;

    private readonly KdsDbContext _db;
    private readonly IArchiveStore _store;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ArchiveMoveService> _logger;

    /// <summary>以主库上下文 + 卷存储 + 配置构造（scoped；与请求/维护拍同生命周期）。</summary>
    /// <param name="db">主库上下文。</param>
    /// <param name="store">归档卷存储。</param>
    /// <param name="configuration">配置（<c>Kds:Archive:BatchSize</c> / <c>Kds:Archive:MaxBatchesPerTick</c>）。</param>
    /// <param name="logger">日志。</param>
    public ArchiveMoveService(
        KdsDbContext db,
        IArchiveStore store,
        IConfiguration configuration,
        ILogger<ArchiveMoveService> logger)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(logger);
        _db = db;
        _store = store;
        _configuration = configuration;
        _logger = logger;
    }

    /// <summary>设计 §5.3 命名：等价于 <see cref="RunOnceAsync"/>（供维护宿主 / 直调）。</summary>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本拍结果。</returns>
    public Task<ArchiveMoveResult> MoveAllAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
        => RunOnceAsync(now, cancellationToken);

    /// <summary>
    /// 执行一拍 Phase A（循环选批直到无候选 / 达 <c>MaxBatchesPerTick</c> / 遇失败停止）。
    /// </summary>
    /// <param name="now">Master 时钟当前时刻（决定 <c>today</c> 与 <c>cutoff</c>）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本拍结果（迁出单数/明细数/批数/迟到行数/告警码）。</returns>
    public async Task<ArchiveMoveResult> RunOnceAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var storeConfig = await _db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (storeConfig is null)
        {
            _logger.LogWarning("归档 MOVE 跳过：库内没有门店配置");
            return ArchiveMoveResult.Empty;
        }

        if (!storeConfig.ArchiveEnabled)
        {
            // §4.5：ArchiveEnabled=false 全关——不建卷、不建 ArchiveVolume 行、不删主库。
            _logger.LogInformation("归档 MOVE 跳过：ArchiveEnabled=false");
            return ArchiveMoveResult.Empty;
        }

        var storeId = storeConfig.StoreId;
        var today = BusinessDay.BusinessDateOf(now, storeConfig.BusinessDayStartHour);
        var retentionDays = storeConfig.OrderRetentionDays <= 0 ? DefaultOrderRetentionDays : storeConfig.OrderRetentionDays;
        var cutoff = today.AddDays(-retentionDays);
        var batchSize = ResolvePositiveInt(BatchSizeConfigurationKey, DefaultBatchSize);
        var maxBatches = ResolvePositiveInt(MaxBatchesConfigurationKey, DefaultMaxBatchesPerTick);
        var writtenAt = TruncateToSeconds(now);

        // 已封月集合（Sealed / Uploaded / Deleted / Corrupted）：迟到行跳过留主库（§5.6 / C14）。
        var volumes = await _db.ArchiveVolumes
            .AsNoTracking()
            .Where(volume => volume.StoreId == storeId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var volumeByMonth = new Dictionary<string, VolumeWatermark>(StringComparer.Ordinal);
        var closedMonths = new List<(DateOnly Start, DateOnly End)>();
        foreach (var volume in volumes)
        {
            if (!TryMonthRange(volume.VolumeMonth, out var monthStart, out var monthEnd))
            {
                continue;
            }

            volumeByMonth[volume.VolumeMonth] = new VolumeWatermark(volume.Uid, volume.VolumeMonth, volume.Status, volume.LastMovedBusinessDate);
            if (!string.Equals(volume.Status, ArchiveVolumeStatuses.Writing, StringComparison.Ordinal))
            {
                closedMonths.Add((monthStart, monthEnd));
            }
        }

        var lateRows = await CountLateRowsAsync(storeId, cutoff, closedMonths, cancellationToken).ConfigureAwait(false);
        if (lateRows > 0)
        {
            _logger.LogWarning(
                "{Code}: {Count} 单业务日落在已封月（迟到行跳过留主库，不迁不删）",
                ArchiveLogCodes.LateRows,
                lateRows);
        }

        var ordersMoved = 0;
        var detailsMoved = 0;
        var batches = 0;
        string? errorCode = null;

        while (batches < maxBatches)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var first = await BuildCandidateQuery(storeId, cutoff, closedMonths)
                .OrderBy(h => h.BusinessDate)
                .ThenBy(h => h.OrderId)
                .Select(h => new CandidateOrder(h.OrderId, h.BusinessDate))
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (first is null)
            {
                break;
            }

            var volumeMonth = ArchiveVolumeLayout.MonthOf(first.BusinessDate);
            if (!TryMonthRange(volumeMonth, out var batchMonthStart, out var batchMonthEnd))
            {
                break;
            }

            // 水位（D4）：该月已完整迁出主库的最大 BusinessDate；卷不存在 → 不设下界。
            DateOnly? watermark = volumeByMonth.TryGetValue(volumeMonth, out var watermarkInfo) ? watermarkInfo.LastMovedBusinessDate : null;

            var batchQuery = BuildCandidateQuery(storeId, cutoff, closedMonths)
                .Where(h => h.BusinessDate >= batchMonthStart && h.BusinessDate <= batchMonthEnd);
            if (watermark is { } lowerBound)
            {
                batchQuery = batchQuery.Where(h => h.BusinessDate >= lowerBound);
            }

            var seeded = await batchQuery
                .OrderBy(h => h.BusinessDate)
                .ThenBy(h => h.OrderId)
                .Take(batchSize)
                .Select(h => new CandidateOrder(h.OrderId, h.BusinessDate))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            if (seeded.Count == 0)
            {
                break;
            }

            var candidateIds = seeded.Select(item => item.OrderId).ToList();

            // ① 复核终态（§5.1）：删除前再读一次明细，批次期间变为非终态的订单剔出本批（不写卷不删，下轮再试）。
            var details = await _db.OrderDetails
                .AsNoTracking()
                .Where(detail => candidateIds.Contains(detail.OrderId))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            var detailsByOrder = details.GroupBy(detail => detail.OrderId).ToDictionary(group => group.Key, group => group.ToList());
            var eligible = new List<CandidateOrder>(seeded.Count);
            foreach (var item in seeded)
            {
                if (!detailsByOrder.TryGetValue(item.OrderId, out var orderDetails) || orderDetails.Count == 0)
                {
                    continue;
                }

                if (orderDetails.Any(detail => !IsTerminalStage(detail.WorkflowStage)))
                {
                    continue;
                }

                eligible.Add(item);
            }

            if (eligible.Count == 0)
            {
                break;
            }

            var batchIds = eligible.Select(item => item.OrderId).ToList();
            var batchMin = eligible.Min(item => item.BusinessDate);
            var batchMax = eligible.Max(item => item.BusinessDate);
            var batchDetailCount = eligible.Sum(item => detailsByOrder[item.OrderId].Count);

            // ② 登记 ArchiveVolume 行（§3.3：首个批次进入该月时建行，Status=Writing；先建行再建卷文件）。
            var volumeRow = await EnsureVolumeRowAsync(storeId, volumeMonth, writtenAt, cancellationToken).ConfigureAwait(false);
            if (volumeRow is null)
            {
                errorCode = ArchiveLogCodes.WriteFailed;
                _logger.LogWarning("{Code}: 无法登记 ArchiveVolume 行 month={Month}", ArchiveLogCodes.WriteFailed, volumeMonth);
                break;
            }

            if (!string.Equals(volumeRow.Status, ArchiveVolumeStatuses.Writing, StringComparison.Ordinal))
            {
                // 防御：该月已被封卷（选批已排除，这里防并发/状态漂移）→ 本批放弃（迟到行留主库）。
                _logger.LogWarning(
                    "{Code}: 卷 {Month} 状态为 {Status}，放弃本批（迟到行留主库）",
                    ArchiveLogCodes.LateRows,
                    volumeMonth,
                    volumeRow.Status);
                break;
            }

            try
            {
                await _store.OpenOrCreateAsync(volumeMonth, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                errorCode = ArchiveLogCodes.WriteFailed;
                _logger.LogWarning(
                    exception,
                    "{Code}: 建卷/开卷失败 month={Month}（主库不动，下拍重试）",
                    ArchiveLogCodes.WriteFailed,
                    volumeMonth);
                break;
            }

            // ③ 写卷（卷独立连接、单事务、INSERT OR IGNORE 幂等；不 ATTACH）。
            try
            {
                await _store.MoveBatchAsync(
                        new MoveBatchRequest(volumeMonth, storeId, batchIds, batchMin, batchMax, writtenAt),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                errorCode = ArchiveLogCodes.WriteFailed;
                _logger.LogWarning(
                    exception,
                    "{Code}: 写卷失败 month={Month} orders={Orders}（主库不动，下拍重试）",
                    ArchiveLogCodes.WriteFailed,
                    volumeMonth,
                    batchIds.Count);
                break;
            }

            // ④ 行数校验（§5.2 ④）：卷内 OrderDetail 计数 == 主库该批明细数，卷内 OrderHeader >= 本批头数。
            ArchiveCounts counts;
            try
            {
                counts = await _store.CountBatchAsync(volumeMonth, batchIds, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                errorCode = ArchiveLogCodes.RowMismatch;
                _logger.LogWarning(
                    exception,
                    "{Code}: 校验卷内行数失败 month={Month}（不删主库，停本拍）",
                    ArchiveLogCodes.RowMismatch,
                    volumeMonth);
                break;
            }

            if (counts.HeaderCount < batchIds.Count || counts.DetailCount != batchDetailCount)
            {
                errorCode = ArchiveLogCodes.RowMismatch;
                _logger.LogWarning(
                    "{Code}: 行数不符 month={Month} headers={HeaderCount}/{ExpectedHeaders} details={DetailCount}/{ExpectedDetails}（不删主库、不推进水位，停本拍）",
                    ArchiveLogCodes.RowMismatch,
                    volumeMonth,
                    counts.HeaderCount,
                    batchIds.Count,
                    counts.DetailCount,
                    batchDetailCount);
                break;
            }

            // ⑤ 主库删除（provider 分支，设计 §5.4）：
            //    - SQLite：主库 EF 单语句删除（ExecuteDeleteAsync；原子执行，重复执行幂等）；
            //    - SQL Server：MoveBatchAsync 已在同一连接同一事务内「写卷 + 校验 + 删主库明细」原子提交（同实例跨库），此处不再发 EF DELETE。
            int deleted;
            if (_store is IArchiveCrossDatabaseMoveStore { DeletesMainRowsOnMove: true })
            {
                deleted = batchDetailCount;
            }
            else
            {
                try
                {
                    deleted = await _db.OrderDetails
                        .Where(detail => batchIds.Contains(detail.OrderId))
                        .ExecuteDeleteAsync(cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    errorCode = ArchiveLogCodes.WriteFailed;
                    _logger.LogWarning(
                        exception,
                        "{Code}: 删主库明细失败 month={Month}（卷已写，幂等重试）",
                        ArchiveLogCodes.WriteFailed,
                        volumeMonth);
                    break;
                }
            }

            if (deleted != batchDetailCount)
            {
                // 不等（并发改动/漏行）：不推进水位，记告警，下拍重试（ExecuteDelete 单语句已原子执行，重复执行幂等）。
                errorCode = ArchiveLogCodes.RowMismatch;
                _logger.LogWarning(
                    "{Code}: 删主库影响行数 {Deleted} != 预期 {Expected} month={Month}（不推进水位）",
                    ArchiveLogCodes.RowMismatch,
                    deleted,
                    batchDetailCount,
                    volumeMonth);
                break;
            }

            // ⑥ 推进 ArchiveVolume 登记（水位 / From / To / RowCount / UpdatedAt；§3.3 / D4）。
            var tracked = await _db.ArchiveVolumes
                .FirstAsync(volume => volume.Uid == volumeRow.Uid, cancellationToken)
                .ConfigureAwait(false);
            tracked.LastMovedBusinessDate = MaxDate(tracked.LastMovedBusinessDate, batchMax);
            tracked.BusinessDateFrom = MinDate(tracked.BusinessDateFrom, batchMin);
            tracked.BusinessDateTo = MaxDate(tracked.BusinessDateTo, batchMax);
            tracked.RowCount = (tracked.RowCount ?? 0) + deleted;
            tracked.UpdatedAt = writtenAt;
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            volumeByMonth[volumeMonth] = new VolumeWatermark(
                tracked.Uid,
                volumeMonth,
                tracked.Status,
                tracked.LastMovedBusinessDate);

            ordersMoved += batchIds.Count;
            detailsMoved += deleted;
            batches++;
        }

        return new ArchiveMoveResult(ordersMoved, detailsMoved, batches, lateRows, errorCode);
    }

    private static bool IsTerminalStage(WorkflowStage stage)
        => stage is WorkflowStage.Done or WorkflowStage.Cancelled or WorkflowStage.Void or WorkflowStage.Closed;

    private int ResolvePositiveInt(string key, int defaultValue)
        => int.TryParse(_configuration[key], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : defaultValue;

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
        => new(value.Ticks - (value.Ticks % TimeSpan.TicksPerSecond), value.Offset);

    private static DateOnly? MaxDate(DateOnly? current, DateOnly candidate)
        => current is { } existing && existing >= candidate ? existing : candidate;

    private static DateOnly? MinDate(DateOnly? current, DateOnly candidate)
        => current is { } existing && existing <= candidate ? existing : candidate;

    private static bool TryMonthRange(string volumeMonth, out DateOnly start, out DateOnly end)
    {
        start = default;
        end = default;
        if (!ArchiveVolumeLayout.IsValidMonth(volumeMonth))
        {
            return false;
        }

        var year = int.Parse(volumeMonth.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture);
        var month = int.Parse(volumeMonth.AsSpan(5, 2), NumberStyles.None, CultureInfo.InvariantCulture);
        start = new DateOnly(year, month, 1);
        end = start.AddMonths(1).AddDays(-1);
        return true;
    }

    /// <summary>
    /// 选批基础条件（§5.1）：<c>IsDeleted=0</c>、<c>BusinessDate &lt; cutoff</c>、至少 1 条明细、
    /// 无任何非终态明细（整单终态）、排除已封月（迟到行）。
    /// </summary>
    private IQueryable<OrderHeader> BuildCandidateQuery(
        string storeId,
        DateOnly cutoff,
        IReadOnlyList<(DateOnly Start, DateOnly End)> closedMonths)
    {
        var details = _db.OrderDetails;
        IQueryable<OrderHeader> query = _db.OrderHeaders
            .AsNoTracking()
            .Where(header => !header.IsDeleted
                && header.StoreId == storeId
                && header.BusinessDate < cutoff
                && details.Any(detail => detail.OrderId == header.OrderId)
                && !details.Any(detail => detail.OrderId == header.OrderId
                    && detail.WorkflowStage != WorkflowStage.Done
                    && detail.WorkflowStage != WorkflowStage.Cancelled
                    && detail.WorkflowStage != WorkflowStage.Void
                    && detail.WorkflowStage != WorkflowStage.Closed));

        foreach (var (start, end) in closedMonths)
        {
            var monthStart = start;
            var monthEnd = end;
            query = query.Where(header => !(header.BusinessDate >= monthStart && header.BusinessDate <= monthEnd));
        }

        return query;
    }

    /// <summary>迟到行计数（§5.6 告警 <c>ARCHIVE_LATE_ROWS</c>）：期满且整单终态的订单落在已封月。</summary>
    private async Task<int> CountLateRowsAsync(
        string storeId,
        DateOnly cutoff,
        IReadOnlyList<(DateOnly Start, DateOnly End)> closedMonths,
        CancellationToken cancellationToken)
    {
        if (closedMonths.Count == 0)
        {
            return 0;
        }

        var total = 0;
        foreach (var (start, end) in closedMonths)
        {
            var monthStart = start;
            var monthEnd = end;
            total += await BuildCandidateQuery(storeId, cutoff, [])
                .Where(header => header.BusinessDate >= monthStart && header.BusinessDate <= monthEnd)
                .CountAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        return total;
    }

    /// <summary>登记 <c>ArchiveVolume</c> 行（§3.3 / §4.5）：首个批次进入该月时建行（<c>Status=Writing</c>，引擎/文件名/相对路径），已存在则返回现有行。</summary>
    private async Task<ArchiveVolume?> EnsureVolumeRowAsync(
        string storeId,
        string volumeMonth,
        DateTimeOffset writtenAt,
        CancellationToken cancellationToken)
    {
        var existing = await _db.ArchiveVolumes
            .FirstOrDefaultAsync(volume => volume.StoreId == storeId && volume.VolumeMonth == volumeMonth, cancellationToken)
            .ConfigureAwait(false);
        if (existing is not null)
        {
            return existing;
        }

        // C17：SQLite 卷登记文件名/相对路径；SQL Server 卷登记归档库名（FileName = FilePath = KdsArchive_yyyy_MM）。
        var isSqlServer = string.Equals(_store.Engine, SqlServerArchiveStore.EngineSqlServer, StringComparison.Ordinal);
        var fileName = isSqlServer ? SqlServerArchiveStore.DatabaseName(volumeMonth) : ArchiveVolumeLayout.FileName(volumeMonth);
        var filePath = isSqlServer ? fileName : ArchiveVolumeLayout.RelativeFilePath(volumeMonth);
        var row = new ArchiveVolume
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            VolumeMonth = volumeMonth,
            Engine = _store.Engine,
            FileName = fileName,
            FilePath = filePath,
            Status = ArchiveVolumeStatuses.Writing,
            CreatedAt = writtenAt,
            UpdatedAt = writtenAt,
        };
        _db.ArchiveVolumes.Add(row);
        try
        {
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return row;
        }
        catch (DbUpdateException)
        {
            // 并发建行（UX_ArchiveVolume_Month 唯一）：退回读现有行。
            _db.Entry(row).State = EntityState.Detached;
            return await _db.ArchiveVolumes
                .FirstOrDefaultAsync(volume => volume.StoreId == storeId && volume.VolumeMonth == volumeMonth, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private sealed record CandidateOrder(Guid OrderId, DateOnly BusinessDate);

    private sealed record VolumeWatermark(Guid Uid, string VolumeMonth, string Status, DateOnly? LastMovedBusinessDate);
}
