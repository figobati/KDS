namespace Kds.Api.Archive;

using Kds.Core;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports;
using Kds.Infrastructure.Archive;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>归档封卷/巡检日志码（设计 §6.3；只进日志与 selfcheck，不入 <see cref="Kds.Core.Domain.Enums.ErrorCode"/> 枚举）。</summary>
public static class ArchiveSealLogCodes
{
    /// <summary>巡检 / 重校验失败（Checksum 不等或完整性检查失败）→ 卷置 <c>Corrupted</c>。</summary>
    public const string ChecksumFailed = "ARCHIVE_CHECKSUM_FAILED";
}

/// <summary>封卷单拍结果（<see cref="ArchiveSealService.SealPendingAsync"/>）。</summary>
/// <param name="SealedMonths">本拍成功封卷的月份（升序）。</param>
/// <param name="SkippedMonths">本拍因仍有待迁批次而暂不封卷的月份（留待下一拍 / 下一窗口）。</param>
/// <param name="ErrorCode">失败告警码（<see cref="ArchiveLogCodes"/>）；全部成功为 <see langword="null"/>。</param>
public sealed record ArchiveSealResult(IReadOnlyList<string> SealedMonths, IReadOnlyList<string> SkippedMonths, string? ErrorCode)
{
    /// <summary>空结果（未启用 / 无可封卷 / 跳过）。</summary>
    public static ArchiveSealResult Empty { get; } = new([], [], null);

    /// <summary>本拍封卷数量。</summary>
    public int SealedCount => SealedMonths.Count;

    /// <summary>本拍是否有失败告警。</summary>
    public bool Failed => ErrorCode is not null;
}

/// <summary>封卷后巡检单拍结果（<see cref="ArchiveSealService.PatrolAsync"/>，设计 §6.6）。</summary>
/// <param name="VolumeMonth">本拍抽检的卷月；无卷可检为 <see langword="null"/>。</param>
/// <param name="Result">本次 <c>VerifyAsync</c> 结果；未抽检为 <see langword="null"/>。</param>
public sealed record ArchivePatrolResult(string? VolumeMonth, ArchiveVerifyResult? Result)
{
    /// <summary>空结果（未启用 / 无已封卷）。</summary>
    public static ArchivePatrolResult Empty { get; } = new(null, null);

    /// <summary>本拍是否实际校验了一卷。</summary>
    public bool Verified => VolumeMonth is not null;

    /// <summary>被抽检卷是否校验失败。</summary>
    public bool Failed => Result is { Ok: false };
}

/// <summary>
/// 归档巡检 / 封卷运行态（singleton；设计 §4.6 / §6.6）：只给 selfcheck 与巡检轮转用，<b>事实真源在 DB / 卷文件</b>。
/// <para>重启清空不影响正确性：<c>ArchiveChecksumFailed</c> / <c>ArchiveWriteFailed</c> 缺失时 selfcheck 对
/// <c>Corrupted</c> 卷现算一次 <c>VerifyAsync</c> 兜底；巡检轮转从最旧已封卷重新开始。</para>
/// </summary>
public sealed class ArchiveRuntimeState
{
    private readonly object _sync = new();
    private readonly Dictionary<string, string> _verifyFailures = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _patrolledMonths = new(StringComparer.OrdinalIgnoreCase);
    private string? _lastWriteError;
    private string? _lastWriteErrorDetail;

    /// <summary>最近一次写/封卷失败码（<see cref="ArchiveLogCodes"/> 或 <see cref="ArchiveStoreErrorCodes"/>）；无错误为 null。</summary>
    public string? LastWriteError
    {
        get
        {
            lock (_sync)
            {
                return _lastWriteError;
            }
        }
    }

    /// <summary>最近一次写/封卷失败的人读说明。</summary>
    public string? LastWriteErrorDetail
    {
        get
        {
            lock (_sync)
            {
                return _lastWriteErrorDetail;
            }
        }
    }

    /// <summary>各卷最近一次 <c>VerifyAsync</c> 失败码快照（月 → FailureCode；成功校验后移除）。</summary>
    public IReadOnlyDictionary<string, string> VerifyFailures
    {
        get
        {
            lock (_sync)
            {
                return new Dictionary<string, string>(_verifyFailures, StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    /// <summary>记录写/封卷失败（selfcheck <c>ArchiveWriteFailed:{reason}</c>）。</summary>
    /// <param name="code">失败码（如 <c>ARCHIVE_WRITE_FAILED</c>）。</param>
    /// <param name="detail">人读说明（可为 null）。</param>
    public void RecordWriteError(string code, string? detail = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        lock (_sync)
        {
            _lastWriteError = code;
            _lastWriteErrorDetail = detail;
        }
    }

    /// <summary>写/封卷成功后清除失败记忆。</summary>
    public void ClearWriteError()
    {
        lock (_sync)
        {
            _lastWriteError = null;
            _lastWriteErrorDetail = null;
        }
    }

    /// <summary>记录某卷最近一次校验失败码（selfcheck <c>ArchiveChecksumFailed:{month}</c>）。</summary>
    /// <param name="volumeMonth">卷月份。</param>
    /// <param name="failureCode"><see cref="ArchiveVerifyFailureCodes"/> 之一。</param>
    public void RecordVerifyFailure(string volumeMonth, string failureCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(volumeMonth);
        ArgumentException.ThrowIfNullOrWhiteSpace(failureCode);
        lock (_sync)
        {
            _verifyFailures[volumeMonth] = failureCode;
        }
    }

    /// <summary>某卷校验通过后清除失败记忆。</summary>
    /// <param name="volumeMonth">卷月份。</param>
    public void ClearVerifyFailure(string volumeMonth)
    {
        lock (_sync)
        {
            _verifyFailures.Remove(volumeMonth);
        }
    }

    /// <summary>取某卷最近一次校验失败码（无则 null）。</summary>
    /// <param name="volumeMonth">卷月份。</param>
    /// <returns>失败码或 null。</returns>
    public string? GetVerifyFailure(string volumeMonth)
    {
        lock (_sync)
        {
            return _verifyFailures.TryGetValue(volumeMonth, out var code) ? code : null;
        }
    }

    /// <summary>本巡检周期内该卷是否已校验过（§6.6 轮转游标）。</summary>
    /// <param name="volumeMonth">卷月份。</param>
    /// <returns>已校验返回 <see langword="true"/>。</returns>
    public bool IsPatrolled(string volumeMonth)
    {
        lock (_sync)
        {
            return _patrolledMonths.Contains(volumeMonth);
        }
    }

    /// <summary>标记本周期已校验该卷。</summary>
    /// <param name="volumeMonth">卷月份。</param>
    public void MarkPatrolled(string volumeMonth)
    {
        lock (_sync)
        {
            _patrolledMonths.Add(volumeMonth);
        }
    }

    /// <summary>一轮全部已校验后重置周期游标（从最旧卷重新开始）。</summary>
    public void ResetPatrolCycle()
    {
        lock (_sync)
        {
            _patrolledMonths.Clear();
        }
    }
}

/// <summary>
/// 归档封卷服务（设计 <c>docs/Design/archive-businessday-logs.md</c> §6.1–§6.6 / §4.5）。
/// <para>
/// <see cref="SealPendingAsync"/>：扫 <c>ArchiveVolume WHERE Status='Writing' AND VolumeMonth &lt; 当前营业月</c>，
/// 六步幂等（确认无待迁批次 → 4 个 <c>IX_Archive_*</c> 索引 → <c>ANALYZE</c> → <c>PRAGMA integrity_check</c> →
/// Checksum + <c>ArchiveMeta</c> → 回写 <c>ArchiveVolume{Status=Sealed, SealedAt, RowCount, SizeBytes, Checksum, BusinessDateFrom/To}</c>）。
/// 索引/ANALYZE/完整性/Checksum/VACUUM 由 <c>IArchiveStore.SealAsync</c> 完成；本服务负责选卷、步 1 候选闸、<c>ArchiveVolume</c> 状态机与回填。
/// </para>
/// <para>
/// <see cref="VerifyAsync"/>：单卷校验（完整性 + Checksum 比对）；失败 → <c>Sealed→Corrupted</c> + 记录
/// <c>ArchiveRuntimeState</c>（selfcheck <c>ArchiveChecksumFailed:{m}</c>）。
/// <see cref="PatrolAsync"/>：封卷后巡检（每日抽 1 卷，最旧 <c>Sealed</c> 起轮转；§6.6）。
/// </para>
/// <para>维护宿主调度（窗口门禁 / 在制闸 / 维护记录）属卡 6：本服务只暴露可直调方法。</para>
/// </summary>
public sealed class ArchiveSealService
{
    /// <summary>封卷时是否 <c>VACUUM</c> 的配置键（缺省 <see langword="true"/>，设计 §4.1 / Q12）。</summary>
    public const string VacuumOnSealConfigurationKey = "Kds:Archive:VacuumOnSeal";

    private readonly KdsDbContext _db;
    private readonly IArchiveStore _store;
    private readonly ILogger<ArchiveSealService> _logger;
    private readonly ArchiveRuntimeState _state;

    /// <summary>以主库上下文 + 卷存储 + 日志构造（scoped）。</summary>
    /// <param name="db">主库上下文。</param>
    /// <param name="store">归档卷存储。</param>
    /// <param name="logger">日志。</param>
    /// <param name="state">运行态（singleton；缺省新建，仅单测直调时用）。</param>
    public ArchiveSealService(
        KdsDbContext db,
        IArchiveStore store,
        ILogger<ArchiveSealService> logger,
        ArchiveRuntimeState? state = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(logger);
        _db = db;
        _store = store;
        _logger = logger;
        _state = state ?? new ArchiveRuntimeState();
    }

    /// <summary>当前共享运行态（selfcheck / 巡检用）。</summary>
    public ArchiveRuntimeState State => _state;

    /// <summary>
    /// 封卷单拍：扫描 <c>Writing</c> 且 <c>VolumeMonth &lt; 当前营业月</c> 的卷并逐卷封卷（幂等，崩溃重跑一致）。
    /// </summary>
    /// <param name="now">Master 时钟当前时刻（决定当前营业月与封卷 <c>SealedAt</c>）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本拍封卷 / 跳过 / 失败结果。</returns>
    public async Task<ArchiveSealResult> SealPendingAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var storeConfig = await _db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (storeConfig is null)
        {
            _logger.LogWarning("归档封卷跳过：库内没有门店配置");
            return ArchiveSealResult.Empty;
        }

        if (!storeConfig.ArchiveEnabled)
        {
            // §4.5：ArchiveEnabled=false → 封卷全跳过（不建卷行、不改状态）。
            _logger.LogInformation("归档封卷跳过：ArchiveEnabled=false");
            return ArchiveSealResult.Empty;
        }

        var storeId = storeConfig.StoreId;
        var today = BusinessDay.BusinessDateOf(now, storeConfig.BusinessDayStartHour);
        var currentMonth = ArchiveVolumeLayout.MonthOf(today);
        var retentionDays = storeConfig.OrderRetentionDays <= 0
            ? ArchiveMoveService.DefaultOrderRetentionDays
            : storeConfig.OrderRetentionDays;
        var cutoff = today.AddDays(-retentionDays);

        var writingVolumes = await _db.ArchiveVolumes
            .Where(volume => volume.StoreId == storeId && volume.Status == ArchiveVolumeStatuses.Writing)
            .OrderBy(volume => volume.VolumeMonth)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var sealedMonths = new List<string>();
        var skippedMonths = new List<string>();
        string? errorCode = null;

        foreach (var volume in writingVolumes)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!ArchiveVolumeLayout.IsValidMonth(volume.VolumeMonth))
            {
                continue;
            }

            // §6.1：当月（含未来月）仍在写 → 不封。
            if (string.CompareOrdinal(volume.VolumeMonth, currentMonth) >= 0)
            {
                continue;
            }

            if (!TryMonthRange(volume.VolumeMonth, out var monthStart, out var monthEnd))
            {
                continue;
            }

            // 步 1：确认无待迁移（该月 Phase A 无候选；仍有候选 → 本轮不封，留到下一拍）。
            if (await HasPendingCandidatesAsync(storeId, cutoff, monthStart, monthEnd, cancellationToken).ConfigureAwait(false))
            {
                skippedMonths.Add(volume.VolumeMonth);
                _logger.LogInformation(
                    "归档封卷跳过 month={Month}：该月仍有到期未迁批次（Phase A 未跑完，留待下一拍/下一窗口）",
                    volume.VolumeMonth);
                continue;
            }

            var descriptor = new ArchiveVolumeDescriptor(volume.VolumeMonth, volume.StoreId, volume.FilePath, volume.Engine);
            SealResult sealResult;
            try
            {
                // 步 2–5 + 可选 VACUUM：索引 → ANALYZE → integrity_check → Checksum → ArchiveMeta（卷存储原语，幂等）。
                sealResult = _store is IArchiveVolumeStoreProbe probe
                    ? await probe.SealAsync(descriptor, now, cancellationToken).ConfigureAwait(false)
                    : await _store.SealAsync(descriptor, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ArchiveStoreException exception) when (string.Equals(exception.Code, ArchiveStoreErrorCodes.Corrupted, StringComparison.Ordinal))
            {
                // 步 4 完整性失败：Writing→Corrupted（不封卷，记告警）。
                await MarkCorruptedAsync(volume.Uid, now, cancellationToken).ConfigureAwait(false);
                _state.RecordWriteError(ArchiveSealLogCodes.ChecksumFailed, exception.Message);
                errorCode = ArchiveLogCodes.WriteFailed;
                _logger.LogWarning(
                    exception,
                    "{Code}: 封卷完整性校验失败 month={Month} → Corrupted",
                    ArchiveSealLogCodes.ChecksumFailed,
                    volume.VolumeMonth);
                break;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                errorCode = ArchiveLogCodes.WriteFailed;
                _state.RecordWriteError(ArchiveLogCodes.WriteFailed, exception.Message);
                _logger.LogWarning(
                    exception,
                    "{Code}: 封卷失败 month={Month}（保持 Writing，下拍重试）",
                    ArchiveLogCodes.WriteFailed,
                    volume.VolumeMonth);
                break;
            }

            // 步 6：回填 BusinessDateFrom/To（卷内 MIN/MAX 校准）。
            ArchiveBusinessDateBounds? bounds = null;
            try
            {
                bounds = await ReadBoundsAsync(volume.VolumeMonth, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(
                    exception,
                    "归档封卷：读取卷内营业日边界失败 month={Month}（保留 ArchiveVolume 现有 BusinessDateFrom/To）",
                    volume.VolumeMonth);
            }

            var tracked = await _db.ArchiveVolumes
                .FirstAsync(row => row.Uid == volume.Uid, cancellationToken)
                .ConfigureAwait(false);
            if (!ArchiveVolumeStateMachine.CanTransition(tracked.Status, ArchiveVolumeStatuses.Sealed))
            {
                _logger.LogWarning(
                    "archive volume illegal transition {From}->{To} month={Month}",
                    tracked.Status,
                    ArchiveVolumeStatuses.Sealed,
                    tracked.VolumeMonth);
                continue;
            }

            tracked.Status = ArchiveVolumeStatuses.Sealed;
            tracked.SealedAt = sealResult.SealedAt;
            tracked.RowCount = sealResult.RowCountDetail;
            tracked.SizeBytes = sealResult.SizeBytes;
            tracked.Checksum = sealResult.Checksum;
            if (bounds is not null)
            {
                tracked.BusinessDateFrom = bounds.From;
                tracked.BusinessDateTo = bounds.To;
            }

            tracked.UpdatedAt = sealResult.SealedAt;
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            _state.ClearWriteError();
            _state.ClearVerifyFailure(volume.VolumeMonth);
            sealedMonths.Add(volume.VolumeMonth);
            _logger.LogInformation(
                "Sealed:{Month} rowsOrder={RowCountOrder} rowsDetail={RowCountDetail} sizeBytes={SizeBytes} checksum={Checksum}",
                volume.VolumeMonth,
                sealResult.RowCountOrder,
                sealResult.RowCountDetail,
                sealResult.SizeBytes,
                sealResult.Checksum);
        }

        return new ArchiveSealResult(sealedMonths, skippedMonths, errorCode);
    }

    /// <summary>
    /// 单卷校验（完整性 + Checksum 比对，设计 §6.3 / §6.6）：失败 → 卷 <c>Sealed→Corrupted</c>（状态机允许时）+ 记入运行态。
    /// </summary>
    /// <param name="volumeMonth">卷月份 <c>yyyy-MM</c>。</param>
    /// <param name="now">Master 时钟（写 <c>ArchiveVolume.UpdatedAt</c>）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>校验结果（<see cref="ArchiveVerifyFailureCodes"/>）。</returns>
    public async Task<ArchiveVerifyResult> VerifyAsync(string volumeMonth, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArchiveVolumeLayout.ValidateMonth(volumeMonth);

        var storeConfig = await _db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        var storeId = storeConfig?.StoreId;

        var volume = await _db.ArchiveVolumes
            .OrderBy(row => row.Uid)
            .FirstOrDefaultAsync(row => row.VolumeMonth == volumeMonth && (storeId == null || row.StoreId == storeId), cancellationToken)
            .ConfigureAwait(false)
            ?? await _db.ArchiveVolumes
                .OrderBy(row => row.Uid)
                .FirstOrDefaultAsync(row => row.VolumeMonth == volumeMonth, cancellationToken)
                .ConfigureAwait(false);
        if (volume is null)
        {
            throw new ArchiveStoreException(ArchiveStoreErrorCodes.VolumeMissing, $"ArchiveVolume 行不存在：{volumeMonth}");
        }

        var descriptor = new ArchiveVolumeDescriptor(volume.VolumeMonth, volume.StoreId, volume.FilePath, volume.Engine);
        ArchiveVerifyResult result;
        try
        {
            result = await _store.VerifyAsync(descriptor, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ArchiveStoreException exception) when (string.Equals(exception.Code, ArchiveStoreErrorCodes.VolumeMissing, StringComparison.Ordinal))
        {
            throw;
        }
        catch (ArchiveStoreException exception)
        {
            result = new ArchiveVerifyResult(false, ArchiveVerifyFailureCodes.IntegrityCheckFailed, exception.Message);
        }

        if (result.Ok)
        {
            _state.ClearVerifyFailure(volumeMonth);
            return result;
        }

        var failureCode = result.FailureCode ?? ArchiveVerifyFailureCodes.ChecksumMismatch;
        _state.RecordVerifyFailure(volumeMonth, failureCode);
        _logger.LogWarning(
            "{Code}: 归档卷校验失败 month={Month} failure={Failure} detail={Detail}",
            ArchiveSealLogCodes.ChecksumFailed,
            volumeMonth,
            failureCode,
            result.Detail);

        if (ArchiveVolumeStateMachine.CanTransition(volume.Status, ArchiveVolumeStatuses.Corrupted))
        {
            volume.Status = ArchiveVolumeStatuses.Corrupted;
            volume.UpdatedAt = TruncateToSecond(now);
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>
    /// 封卷后巡检（设计 §6.6）：每次抽 1 卷（最近的 <c>Sealed</c> 卷中 <c>SealedAt</c> 最早、本周期尚未验过的，循环轮转；重启从最旧开始）。
    /// </summary>
    /// <param name="now">Master 时钟。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本拍抽检结果（无卷可检为空结果）。</returns>
    public async Task<ArchivePatrolResult> PatrolAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var storeConfig = await _db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (storeConfig is null || !storeConfig.ArchiveEnabled)
        {
            return ArchivePatrolResult.Empty;
        }

        var sealedVolumes = await _db.ArchiveVolumes
            .AsNoTracking()
            .Where(volume => volume.StoreId == storeConfig.StoreId && volume.Status == ArchiveVolumeStatuses.Sealed)
            .Select(volume => new { volume.VolumeMonth, volume.SealedAt })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (sealedVolumes.Count == 0)
        {
            return ArchivePatrolResult.Empty;
        }

        // SQLite 不支持 ORDER BY DateTimeOffset（EF SQLite 限制）：卷数量极少，内存按 SealedAt 升序、月份升序排（§6.6 最旧未验卷起轮转）。
        var months = sealedVolumes
            .OrderBy(row => row.SealedAt ?? DateTimeOffset.MinValue)
            .ThenBy(row => row.VolumeMonth, StringComparer.Ordinal)
            .Select(row => row.VolumeMonth)
            .ToList();
        if (months.All(_state.IsPatrolled))
        {
            _state.ResetPatrolCycle();
        }

        var target = months.FirstOrDefault(month => !_state.IsPatrolled(month));
        if (target is null)
        {
            return ArchivePatrolResult.Empty;
        }

        ArchiveVerifyResult result;
        try
        {
            result = await VerifyAsync(target, now, cancellationToken).ConfigureAwait(false);
        }
        catch (ArchiveStoreException exception) when (string.Equals(exception.Code, ArchiveStoreErrorCodes.VolumeMissing, StringComparison.Ordinal))
        {
            // 卷文件丢失：记 MetaMissing（selfcheck 另有 ArchiveVolumeMissingFile），不拖垮巡检。
            _state.RecordVerifyFailure(target, ArchiveVerifyFailureCodes.MetaMissing);
            _state.MarkPatrolled(target);
            _logger.LogWarning(exception, "归档巡检：卷文件缺失 month={Month}", target);
            return new ArchivePatrolResult(target, new ArchiveVerifyResult(false, ArchiveVerifyFailureCodes.MetaMissing, exception.Message));
        }

        _state.MarkPatrolled(target);
        return new ArchivePatrolResult(target, result);
    }

    /// <summary>选批候选闸（§5.1 条件）：主库该月是否仍有「到期（<c>BusinessDate &lt; cutoff</c>）且整单终态」的订单待迁。</summary>
    private Task<bool> HasPendingCandidatesAsync(
        string storeId,
        DateOnly cutoff,
        DateOnly monthStart,
        DateOnly monthEnd,
        CancellationToken cancellationToken)
    {
        var details = _db.OrderDetails;
        return _db.OrderHeaders
            .AsNoTracking()
            .AnyAsync(header => !header.IsDeleted
                && header.StoreId == storeId
                && header.BusinessDate >= monthStart
                && header.BusinessDate <= monthEnd
                && header.BusinessDate < cutoff
                && details.Any(detail => detail.OrderId == header.OrderId)
                && !details.Any(detail => detail.OrderId == header.OrderId
                    && detail.WorkflowStage != WorkflowStage.Done
                    && detail.WorkflowStage != WorkflowStage.Cancelled
                    && detail.WorkflowStage != WorkflowStage.Void
                    && detail.WorkflowStage != WorkflowStage.Closed), cancellationToken);
    }

    private async Task MarkCorruptedAsync(Guid volumeUid, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var tracked = await _db.ArchiveVolumes
            .FirstOrDefaultAsync(row => row.Uid == volumeUid, cancellationToken)
            .ConfigureAwait(false);
        if (tracked is null || !ArchiveVolumeStateMachine.CanTransition(tracked.Status, ArchiveVolumeStatuses.Corrupted))
        {
            return;
        }

        tracked.Status = ArchiveVolumeStatuses.Corrupted;
        tracked.UpdatedAt = TruncateToSecond(now);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<ArchiveBusinessDateBounds?> ReadBoundsAsync(string volumeMonth, CancellationToken cancellationToken)
    {
        if (_store is IArchiveVolumeStoreProbe probe)
        {
            return await probe.ReadBusinessDateBoundsAsync(volumeMonth, cancellationToken).ConfigureAwait(false);
        }

        // 非 probe 存储回退：经只读会话按营业日区间取订单头算 MIN/MAX（空卷 → null）。
        if (!TryMonthRange(volumeMonth, out var monthStart, out var monthEnd))
        {
            return null;
        }

        await using var session = await _store.OpenReadSessionAsync([volumeMonth], cancellationToken).ConfigureAwait(false);
        var rows = await session
            .QueryOrdersAsync(new ArchiveQueryRequest(volumeMonth, monthStart, monthEnd, null, null, 0), cancellationToken)
            .ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return null;
        }

        return new ArchiveBusinessDateBounds(rows.Min(row => row.BusinessDate), rows.Max(row => row.BusinessDate));
    }

    private static DateTimeOffset TruncateToSecond(DateTimeOffset value)
        => new(value.Ticks - (value.Ticks % TimeSpan.TicksPerSecond), value.Offset);

    private static bool TryMonthRange(string volumeMonth, out DateOnly start, out DateOnly end)
    {
        start = default;
        end = default;
        if (!ArchiveVolumeLayout.IsValidMonth(volumeMonth))
        {
            return false;
        }

        var year = int.Parse(volumeMonth.AsSpan(0, 4), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture);
        var month = int.Parse(volumeMonth.AsSpan(5, 2), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture);
        start = new DateOnly(year, month, 1);
        end = start.AddMonths(1).AddDays(-1);
        return true;
    }
}
