namespace Kds.Api.Archive;

using Kds.Api.Contracts;
using Kds.Core;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports;
using Kds.Infrastructure.Archive;
using Kds.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>归档 selfcheck 条目级别（与 <c>VoiceSelfCheckSeverities</c> / 统一模型 <c>Error|Warn|Info</c> 同口径）。</summary>
public static class ArchiveSelfCheckLevels
{
    /// <summary>错误。</summary>
    public const string Error = "Error";

    /// <summary>警告。</summary>
    public const string Warn = "Warn";

    /// <summary>提示。</summary>
    public const string Info = "Info";
}

/// <summary>
/// 归档自检（<c>GET /api/Admin/Health/SelfCheck</c> 的 <c>Category="Archive"</c>；设计
/// <c>docs/Design/archive-businessday-logs.md</c> §4.6 / §4.5 / §10.6）。
/// <para>
/// 条目（Code / Level 判据）：
/// <c>ArchiveDisabled</c> Info（<c>ArchiveEnabled=false</c>）·
/// <c>ArchiveVolumeMissingFile:{month}</c> Error（行存在 <c>Status ∈ Writing/Sealed/Uploaded</c> 但卷文件不在）·
/// <c>ArchiveVolumeCorrupted:{month}</c> Error（<c>Status=Corrupted</c> 或只读会话抛 <c>Corrupted/SchemaTooNew</c>）·
/// <c>ArchiveVolumeStuckWriting:{month}</c> Warn（<c>Status=Writing</c> 且 <c>VolumeMonth &lt; 当前营业月</c> 且 <c>SealedAt IS NULL</c>）·
/// <c>ArchiveLateRows:{n}</c> Warn（主库存在到期终态订单落在已 <c>Sealed</c> 月未迁出）·
/// <c>ArchiveChecksumFailed:{month}</c> Error（最近一次 <c>VerifyAsync</c> 返回 <c>ChecksumMismatch</c> / <c>IntegrityCheckFailed</c>）·
/// <c>ArchiveWriteFailed:{reason}</c> Warn（最近归档拍写失败，内存运行态）。
/// </para>
/// <para>只读：不写库、不改卷；对 <c>Corrupted</c> 卷且无内存失败记忆时现算一次 <c>VerifyAsync</c> 兜底（重启后仍能报 <c>ArchiveChecksumFailed</c>）。</para>
/// </summary>
public sealed class ArchiveSelfCheckService
{
    /// <summary>统一健康检查的类别名 <c>Archive</c>（设计 §10.6）。</summary>
    public const string CategoryArchive = "Archive";

    /// <summary><c>ArchiveDisabled</c> 条目码（§4.5 / §4.6）。</summary>
    public const string CodeDisabled = "ArchiveDisabled";

    private readonly KdsDbContext _db;
    private readonly IArchiveStore _store;
    private readonly ArchivePaths _paths;
    private readonly TimeProvider _clock;
    private readonly ILogger<ArchiveSelfCheckService> _logger;
    private readonly ArchiveRuntimeState _state;

    /// <summary>以主库上下文 + 卷存储 + 卷路径 + 时钟 + 日志构造（scoped）。</summary>
    /// <param name="db">主库上下文。</param>
    /// <param name="store">归档卷存储（只读探测用）。</param>
    /// <param name="paths">卷路径解析（判卷文件是否存在）。</param>
    /// <param name="clock">Master 时钟（判当前营业月 / cutoff）。</param>
    /// <param name="logger">日志。</param>
    /// <param name="state">运行态（与封卷/巡检服务共享；缺省新建）。</param>
    public ArchiveSelfCheckService(
        KdsDbContext db,
        IArchiveStore store,
        ArchivePaths paths,
        TimeProvider clock,
        ILogger<ArchiveSelfCheckService> logger,
        ArchiveRuntimeState? state = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        _db = db;
        _store = store;
        _paths = paths;
        _clock = clock;
        _logger = logger;
        _state = state ?? new ArchiveRuntimeState();
    }

    /// <summary>执行一次归档自检，返回 <c>Category="Archive"</c> 的条目清单（无异常时为 0..N 条）。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>自检条目清单。</returns>
    public async Task<IReadOnlyList<HealthSelfCheckItemDto>> CheckAsync(CancellationToken cancellationToken = default)
    {
        var items = new List<HealthSelfCheckItemDto>();
        var storeConfig = await _db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (storeConfig is null || !storeConfig.ArchiveEnabled)
        {
            items.Add(Item(CodeDisabled, ArchiveSelfCheckLevels.Info, "归档未启用（ArchiveEnabled=false）"));
            return items;
        }

        var now = _clock.GetLocalNow();
        var today = BusinessDay.BusinessDateOf(now, storeConfig.BusinessDayStartHour);
        var currentMonth = ArchiveVolumeLayout.MonthOf(today);
        var retentionDays = storeConfig.OrderRetentionDays <= 0
            ? ArchiveMoveService.DefaultOrderRetentionDays
            : storeConfig.OrderRetentionDays;
        var cutoff = today.AddDays(-retentionDays);

        var volumes = await _db.ArchiveVolumes
            .AsNoTracking()
            .Where(volume => volume.StoreId == storeConfig.StoreId)
            .OrderBy(volume => volume.VolumeMonth)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var sealedMonths = new List<(DateOnly Start, DateOnly End)>();
        foreach (var volume in volumes)
        {
            if (!ArchiveVolumeLayout.IsValidMonth(volume.VolumeMonth))
            {
                continue;
            }

            var status = volume.Status;
            var participatesInRead = string.Equals(status, ArchiveVolumeStatuses.Writing, StringComparison.Ordinal)
                || string.Equals(status, ArchiveVolumeStatuses.Sealed, StringComparison.Ordinal)
                || string.Equals(status, ArchiveVolumeStatuses.Uploaded, StringComparison.Ordinal);
            var fileExists = File.Exists(_paths.GetAbsoluteFilePath(volume.VolumeMonth));

            if (participatesInRead && !fileExists)
            {
                items.Add(Item(
                    $"ArchiveVolumeMissingFile:{volume.VolumeMonth}",
                    ArchiveSelfCheckLevels.Error,
                    $"卷文件不存在：{volume.FilePath ?? _paths.GetRelativeFilePath(volume.VolumeMonth)}"));
            }

            if (string.Equals(status, ArchiveVolumeStatuses.Corrupted, StringComparison.Ordinal))
            {
                items.Add(Item(
                    $"ArchiveVolumeCorrupted:{volume.VolumeMonth}",
                    ArchiveSelfCheckLevels.Error,
                    "ArchiveVolume.Status=Corrupted"));
                await ProbeCorruptedVolumeAsync(volume.VolumeMonth, volume.StoreId, volume.FilePath, volume.Engine, cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (participatesInRead && fileExists)
            {
                // 只读会话打开即验卷可读（SchemaVersion > Current → Corrupted；文件坏 → Corrupted；缺失 → MissingFile）。
                try
                {
                    await using var session = await _store.OpenReadSessionAsync([volume.VolumeMonth], cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (ArchiveStoreException exception) when (string.Equals(exception.Code, ArchiveStoreErrorCodes.VolumeMissing, StringComparison.Ordinal))
                {
                    items.Add(Item(
                        $"ArchiveVolumeMissingFile:{volume.VolumeMonth}",
                        ArchiveSelfCheckLevels.Error,
                        exception.Message));
                }
                catch (ArchiveStoreException exception) when (
                    string.Equals(exception.Code, ArchiveStoreErrorCodes.Corrupted, StringComparison.Ordinal)
                    || string.Equals(exception.Code, ArchiveStoreErrorCodes.SchemaTooNew, StringComparison.Ordinal))
                {
                    items.Add(Item(
                        $"ArchiveVolumeCorrupted:{volume.VolumeMonth}",
                        ArchiveSelfCheckLevels.Error,
                        exception.Message));
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _logger.LogWarning(exception, "归档自检：只读打开卷失败 month={Month}", volume.VolumeMonth);
                    items.Add(Item(
                        $"ArchiveVolumeCorrupted:{volume.VolumeMonth}",
                        ArchiveSelfCheckLevels.Error,
                        exception.Message));
                }
            }

            if (string.Equals(status, ArchiveVolumeStatuses.Writing, StringComparison.Ordinal)
                && string.CompareOrdinal(volume.VolumeMonth, currentMonth) < 0
                && volume.SealedAt is null)
            {
                items.Add(Item(
                    $"ArchiveVolumeStuckWriting:{volume.VolumeMonth}",
                    ArchiveSelfCheckLevels.Warn,
                    $"卷 {volume.VolumeMonth} 仍为 Writing（封卷未完成；下一维护拍将重封）"));
            }

            if (string.Equals(status, ArchiveVolumeStatuses.Sealed, StringComparison.Ordinal)
                && TryMonthRange(volume.VolumeMonth, out var monthStart, out var monthEnd))
            {
                sealedMonths.Add((monthStart, monthEnd));
            }
        }

        // 最近一次 VerifyAsync 失败记忆（重启后丢失，对 Corrupted 卷已在上方 ProbeCorruptedVolumeAsync 兜底）。
        foreach (var pair in _state.VerifyFailures.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            if (IsChecksumFailure(pair.Value))
            {
                items.Add(Item(
                    $"ArchiveChecksumFailed:{pair.Key}",
                    ArchiveSelfCheckLevels.Error,
                    $"最近一次 VerifyAsync 失败：{pair.Value}"));
            }
        }

        // 迟到行（C14）：到期（BusinessDate < cutoff）且整单终态、落在已封月的订单仍留主库。
        if (sealedMonths.Count > 0)
        {
            var lateOrders = await CountLateOrdersAsync(storeConfig.StoreId, cutoff, sealedMonths, cancellationToken).ConfigureAwait(false);
            if (lateOrders > 0)
            {
                items.Add(Item(
                    $"ArchiveLateRows:{lateOrders}",
                    ArchiveSelfCheckLevels.Warn,
                    $"{lateOrders} 单业务日落在已封月且仍在主库（迟到行留主库，不迁不删）"));
            }
        }

        // 最近维护拍写失败（内存运行态；重启清）。
        var writeError = _state.LastWriteError;
        if (!string.IsNullOrWhiteSpace(writeError))
        {
            items.Add(Item(
                $"ArchiveWriteFailed:{writeError}",
                ArchiveSelfCheckLevels.Warn,
                _state.LastWriteErrorDetail ?? "最近归档拍写失败（ARCHIVE_WRITE_FAILED / ARCHIVE_ROW_MISMATCH）"));
        }

        return items;
    }

    private async Task ProbeCorruptedVolumeAsync(
        string volumeMonth,
        string storeId,
        string? filePath,
        string engine,
        CancellationToken cancellationToken)
    {
        if (_state.GetVerifyFailure(volumeMonth) is not null)
        {
            return; // 已有最近一次 VerifyAsync 记忆（同一运行时内的巡检/重校验）。
        }

        if (!File.Exists(_paths.GetAbsoluteFilePath(volumeMonth)))
        {
            return; // 缺文件由 ArchiveVolumeMissingFile 表达（Corrupted 不重复探测）。
        }

        try
        {
            var result = await _store
                .VerifyAsync(new ArchiveVolumeDescriptor(volumeMonth, storeId, filePath, engine), cancellationToken)
                .ConfigureAwait(false);
            if (!result.Ok && result.FailureCode is not null)
            {
                _state.RecordVerifyFailure(volumeMonth, result.FailureCode);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogDebug(exception, "归档自检：Corrupted 卷兜底 VerifyAsync 失败 month={Month}", volumeMonth);
        }
    }

    private async Task<int> CountLateOrdersAsync(
        string storeId,
        DateOnly cutoff,
        IReadOnlyList<(DateOnly Start, DateOnly End)> sealedMonths,
        CancellationToken cancellationToken)
    {
        var total = 0;
        foreach (var (start, end) in sealedMonths)
        {
            var monthStart = start;
            var monthEnd = end;
            var details = _db.OrderDetails;
            total += await _db.OrderHeaders
                .AsNoTracking()
                .Where(header => !header.IsDeleted
                    && header.StoreId == storeId
                    && header.BusinessDate >= monthStart
                    && header.BusinessDate <= monthEnd
                    && header.BusinessDate < cutoff
                    && details.Any(detail => detail.OrderId == header.OrderId)
                    && !details.Any(detail => detail.OrderId == header.OrderId
                        && detail.WorkflowStage != WorkflowStage.Done
                        && detail.WorkflowStage != WorkflowStage.Cancelled
                        && detail.WorkflowStage != WorkflowStage.Void
                        && detail.WorkflowStage != WorkflowStage.Closed))
                .CountAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        return total;
    }

    private static bool IsChecksumFailure(string failureCode)
        => string.Equals(failureCode, ArchiveVerifyFailureCodes.ChecksumMismatch, StringComparison.Ordinal)
            || string.Equals(failureCode, ArchiveVerifyFailureCodes.IntegrityCheckFailed, StringComparison.Ordinal);

    private static HealthSelfCheckItemDto Item(string code, string level, string? detail)
        => new(code, level, CategoryArchive, detail);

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
