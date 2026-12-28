namespace Kds.Api.Archive;

using Kds.Core;
using Kds.Core.Domain;
using Kds.Core.Ports;
using Kds.Infrastructure.Archive;
using Kds.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>归档 MOVE Phase B（订单头 365 天清理）单拍结果。</summary>
/// <param name="HeadersDeleted">本拍已从主库删除的订单头行数。</param>
/// <param name="Batches">本拍成功处理的卷月批次数。</param>
/// <param name="SkippedMissingInVolume">因卷内找不到对应订单头而跳过（不删）的候选行数。</param>
public sealed record ArchiveHeaderSweepResult(int HeadersDeleted, int Batches, int SkippedMissingInVolume)
{
    /// <summary>空结果（未启用 / 无候选 / 跳过）。</summary>
    public static ArchiveHeaderSweepResult Empty { get; } = new(0, 0, 0);
}

/// <summary>
/// 归档 MOVE Phase B：订单头 365 天迁卷清理（设计 <c>docs/Design/archive-businessday-logs.md</c> §5.5 / §4.5 / C2 / Q3）。
/// <para>
/// 候选：<c>OrderHeader（IsDeleted=0）AND BusinessDate &lt; today − OrderHeaderRetentionDays（≤0 兜底 365）AND 主库已无该单明细</c>（≤500/拍）。
/// 步骤：① 目标卷 <c>M = BusinessDate 的 yyyy-MM</c>；<c>ArchiveVolume(M)</c> 必须存在且 <c>Status ∈ {Writing, Sealed, Uploaded}</c>
/// ② 打开卷**只读**校验 <c>OrderHeader</c> 已有该批全部订单头（**不写已封卷**）③ 全部在卷内 → 主库 EF <c>ExecuteDeleteAsync</c>
/// ④ 任一不在卷内 → 不删该批 + Warn <c>ArchiveHeaderMissingInVolume:{n}</c>（防丢）。
/// </para>
/// <para><c>ArchiveEnabled=false</c>：整体跳过（§4.5：关闭归档时禁止清理明细与订单头）。调度宿主属卡 6：本服务只暴露 <see cref="RunOnceAsync"/>（/ <see cref="SweepAsync"/>）。</para>
/// </summary>
public sealed class ArchiveHeaderSweepService
{
    /// <summary><c>OrderHeaderRetentionDays</c> ≤ 0 时的兜底天数（§4.1）。</summary>
    public const int DefaultOrderHeaderRetentionDays = 365;

    /// <summary>每拍候选上限（§5.5：500 / 拍）。</summary>
    public const int MaxCandidatesPerTick = 500;

    private readonly KdsDbContext _db;
    private readonly IArchiveStore _store;
    private readonly ILogger<ArchiveHeaderSweepService> _logger;

    /// <summary>以主库上下文 + 卷存储 + 日志构造（scoped）。</summary>
    /// <param name="db">主库上下文。</param>
    /// <param name="store">归档卷存储（Phase B 只读用）。</param>
    /// <param name="logger">日志。</param>
    public ArchiveHeaderSweepService(KdsDbContext db, IArchiveStore store, ILogger<ArchiveHeaderSweepService> logger)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(logger);
        _db = db;
        _store = store;
        _logger = logger;
    }

    /// <summary>设计 §5.5 命名：等价于 <see cref="RunOnceAsync"/>。</summary>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本拍结果。</returns>
    public Task<ArchiveHeaderSweepResult> SweepAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
        => RunOnceAsync(now, cancellationToken);

    /// <summary>执行一拍 Phase B（订单头 365 天门禁 → 只读校验卷内已有头 → 删主库头）。</summary>
    /// <param name="now">Master 时钟当前时刻（决定 <c>today</c> 与 <c>cutoff</c>）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本拍结果。</returns>
    public async Task<ArchiveHeaderSweepResult> RunOnceAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var storeConfig = await _db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (storeConfig is null)
        {
            _logger.LogWarning("归档 Phase B 跳过：库内没有门店配置");
            return ArchiveHeaderSweepResult.Empty;
        }

        if (!storeConfig.ArchiveEnabled)
        {
            // §4.5：ArchiveEnabled=false → Phase B 头清理跳过（不删 OrderHeader）。
            _logger.LogInformation("归档 Phase B 跳过：ArchiveEnabled=false");
            return ArchiveHeaderSweepResult.Empty;
        }

        var storeId = storeConfig.StoreId;
        var today = BusinessDay.BusinessDateOf(now, storeConfig.BusinessDayStartHour);
        var retentionDays = storeConfig.OrderHeaderRetentionDays <= 0
            ? DefaultOrderHeaderRetentionDays
            : storeConfig.OrderHeaderRetentionDays;
        var cutoff = today.AddDays(-retentionDays);

        // 候选：期满且明细已全部迁走（主库无该单明细）。
        var candidates = await _db.OrderHeaders
            .AsNoTracking()
            .Where(header => !header.IsDeleted
                && header.StoreId == storeId
                && header.BusinessDate < cutoff
                && !_db.OrderDetails.Any(detail => detail.OrderId == header.OrderId))
            .OrderBy(header => header.BusinessDate)
            .ThenBy(header => header.OrderId)
            .Take(MaxCandidatesPerTick)
            .Select(header => new HeaderCandidate(header.OrderId, header.BusinessDate))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (candidates.Count == 0)
        {
            return ArchiveHeaderSweepResult.Empty;
        }

        var volumes = await _db.ArchiveVolumes
            .AsNoTracking()
            .Where(volume => volume.StoreId == storeId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var volumeByMonth = volumes
            .Where(volume => ArchiveVolumeLayout.IsValidMonth(volume.VolumeMonth))
            .GroupBy(volume => volume.VolumeMonth, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        var headersDeleted = 0;
        var batches = 0;
        var skipped = 0;

        foreach (var group in candidates.GroupBy(candidate => ArchiveVolumeLayout.MonthOf(candidate.BusinessDate), StringComparer.Ordinal))
        {
            var volumeMonth = group.Key;
            var ids = group.Select(candidate => candidate.OrderId).ToList();

            // ① 目标卷必须存在且状态可用（Writing / Sealed / Uploaded）；否则跳过不删。
            if (!volumeByMonth.TryGetValue(volumeMonth, out var volume) || !IsSweepableStatus(volume.Status))
            {
                skipped += ids.Count;
                _logger.LogWarning(
                    "ArchiveHeaderMissingInVolume:{Count}: 卷 {Month} 不存在或状态不可用（{Status}），跳过 Phase B 头清理",
                    ids.Count,
                    volumeMonth,
                    volume?.Status ?? "Missing");
                continue;
            }

            // ② 打开卷只读（不写已封卷）校验卷内已有该批全部订单头。
            ArchiveCounts counts;
            try
            {
                counts = await _store.CountBatchAsync(volumeMonth, ids, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                skipped += ids.Count;
                _logger.LogWarning(
                    exception,
                    "ArchiveHeaderMissingInVolume:{Count}: 只读校验卷 {Month} 失败，跳过 Phase B 头清理（不删主库）",
                    ids.Count,
                    volumeMonth);
                continue;
            }

            if (counts.HeaderCount != ids.Count)
            {
                skipped += ids.Count - counts.HeaderCount;
                _logger.LogWarning(
                    "ArchiveHeaderMissingInVolume:{Missing}: 卷 {Month} 内只找到 {Found}/{Expected} 个订单头，本批不删主库",
                    ids.Count - counts.HeaderCount,
                    volumeMonth,
                    counts.HeaderCount,
                    ids.Count);
                continue;
            }

            // ③ 全部在卷内 → 主库 EF 单语句删头（影响行数须等于候选数）。
            var deleted = await _db.OrderHeaders
                .Where(header => ids.Contains(header.OrderId))
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);
            if (deleted != ids.Count)
            {
                _logger.LogWarning(
                    "{Code}: Phase B 删主库订单头影响行数 {Deleted} != 预期 {Expected} month={Month}",
                    ArchiveLogCodes.RowMismatch,
                    deleted,
                    ids.Count,
                    volumeMonth);
            }

            headersDeleted += deleted;
            batches++;
        }

        return new ArchiveHeaderSweepResult(headersDeleted, batches, skipped);
    }

    private static bool IsSweepableStatus(string? status)
        => string.Equals(status, ArchiveVolumeStatuses.Writing, StringComparison.Ordinal)
            || string.Equals(status, ArchiveVolumeStatuses.Sealed, StringComparison.Ordinal)
            || string.Equals(status, ArchiveVolumeStatuses.Uploaded, StringComparison.Ordinal);

    private sealed record HeaderCandidate(Guid OrderId, DateOnly BusinessDate);
}
