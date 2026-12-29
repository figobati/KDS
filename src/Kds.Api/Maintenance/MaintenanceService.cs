namespace Kds.Api.Maintenance;

using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Kds.Api.Configuration;
using Kds.Api.Contracts;
using Kds.Api.Hosting;
using Kds.Core;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Setup;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>归档侧占位委托（设计 <c>docs/Design/archive-businessday-logs.md</c> §8.2 P2–P5）：卡 2 / 卡 3 的服务以本接口接入；未注册 = 占位空跑。</summary>
public interface IArchiveMaintenanceStep
{
    /// <summary>P2 归档 MOVE（Phase A，§5.1–§5.2）。</summary>
    /// <param name="now">当前时刻。</param>
    /// <param name="effectiveToday">当前有效营业日。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>阶段结果（迁移订单数 / 错误码）。</returns>
    Task<MaintenanceStepOutcome> MoveAsync(DateTimeOffset now, DateOnly effectiveToday, CancellationToken cancellationToken);

    /// <summary>P3 封卷（§6.1）。</summary>
    /// <param name="now">当前时刻。</param>
    /// <param name="effectiveToday">当前有效营业日。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>阶段结果（封卷数 / 错误码）。</returns>
    Task<MaintenanceStepOutcome> SealAsync(DateTimeOffset now, DateOnly effectiveToday, CancellationToken cancellationToken);

    /// <summary>P4 订单头清理（Phase B，§5.5）。</summary>
    /// <param name="now">当前时刻。</param>
    /// <param name="effectiveToday">当前有效营业日。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>阶段结果（清理头数 / 错误码）。</returns>
    Task<MaintenanceStepOutcome> SweepHeadersAsync(DateTimeOffset now, DateOnly effectiveToday, CancellationToken cancellationToken);

    /// <summary>P5 归档巡检（§6.6）。</summary>
    /// <param name="now">当前时刻。</param>
    /// <param name="effectiveToday">当前有效营业日。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>阶段结果（巡检卷数 / 错误码）。</returns>
    Task<MaintenanceStepOutcome> VerifyAsync(DateTimeOffset now, DateOnly effectiveToday, CancellationToken cancellationToken);
}

/// <summary>归档阶段结果（<see cref="IArchiveMaintenanceStep"/>）。</summary>
/// <param name="Count">阶段处理数量（0 表示无动作）。</param>
/// <param name="ErrorCode">失败错误码（null = 成功）。</param>
public sealed record MaintenanceStepOutcome(int Count, string? ErrorCode = null)
{
    /// <summary>成功。</summary>
    /// <param name="count">阶段处理数量。</param>
    /// <returns>成功结果。</returns>
    public static MaintenanceStepOutcome Ok(int count = 0) => new(count);

    /// <summary>失败（只告警、不抛；下一拍 / RetrySeconds 后重试）。</summary>
    /// <param name="errorCode">错误码（进维护记录 <c>Remark</c>）。</param>
    /// <returns>失败结果。</returns>
    public static MaintenanceStepOutcome Failed(string errorCode) => new(0, errorCode);
}

/// <summary>
/// 营业日切换后的轻量钩子（设计 §8.2 P0 ②③ / §8.3；<b>卡 7 实现跨日扫描 + 三策略</b>，本卡只留空接口，不实现）。
/// </summary>
public interface IBusinessDaySwitchHook
{
    /// <summary>营业日切换标记写入之后回调（异常只告警，不影响本拍后续阶段）。</summary>
    /// <param name="effectiveToday">切换到的有效营业日。</param>
    /// <param name="now">当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>任务。</returns>
    Task OnBusinessDaySwitchedAsync(DateOnly effectiveToday, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>
/// 统一维护任务（设计 §8.2 阶段表 P0–P7）：营业日切换 → 日志文件保留 → 归档占位（P2–P5）→
/// DB 维护（P6）→ 维护记录（P7）。
/// </summary>
/// <remarks>
/// <para>
/// <b>只做本卡职责</b>：不重复做报表 T+1 聚合（<c>ReportAggregationHostedService</c> 负责）；
/// 不写归档 MOVE / 封卷实现（<see cref="IArchiveMaintenanceStep"/> 可空注入）；不写跨日扫描 / 三策略
/// （<see cref="IBusinessDaySwitchHook"/> 可空注入）。
/// </para>
/// <para>
/// 每次调用按 <c>StoreConfig</c>（AsNoTracking）现算窗口：<c>boundary = StartOf(effectiveToday, startHour, now.Offset)</c>、
/// <c>windowOpen = boundary + max(1, MaintenanceWindowStartMinute)</c>、<c>archiveGate = boundary + 60min</c>、
/// <c>deadline = boundary + 24h − 60min</c>。任一阶段异常只 <c>LogWarning</c> 不抛；跨拍幂等。
/// </para>
/// </remarks>
public sealed class MaintenanceService(
    KdsDbContext db,
    KdsApiOptions apiOptions,
    IConfiguration configuration,
    TimeProvider clock,
    MaintenanceState state,
    ILogger<MaintenanceService> logger,
    IArchiveMaintenanceStep? archiveSteps = null,
    IBusinessDaySwitchHook? switchHook = null)
{
    /// <summary>营业日切换标记的动作名（<c>OperationLog.Action</c>，走 <c>IX_OperationLog_Biz_Action</c>）。</summary>
    public const string BusinessDaySwitchAction = "BusinessDaySwitch";

    /// <summary>维护记录的动作名（<c>OperationLog.Action</c>）。</summary>
    public const string MaintenanceAction = "Maintenance";

    /// <summary>系统操作人（维护任务写日志固定值）。</summary>
    public const string SystemOperator = "System";

    /// <summary>P2+ 归档门禁：营业日边界 + 60 分钟（PRD §2.13.4）。</summary>
    public static readonly TimeSpan ArchiveGateDelay = TimeSpan.FromMinutes(60);

    /// <summary>P2+ 截止：下一营业日边界前 60 分钟（<c>deadline = boundary + 24h − 60min</c>）。</summary>
    public static readonly TimeSpan DeadlineMargin = TimeSpan.FromMinutes(60);

    /// <summary>在制 / 失败重试间隔配置键（秒）。</summary>
    public const string RetrySecondsConfigurationKey = "Kds:Maintenance:RetrySeconds";

    /// <summary>单阶段超时配置键（秒）。</summary>
    public const string MaxStepSecondsConfigurationKey = "Kds:Maintenance:MaxStepSeconds";

    /// <summary>缺省重试间隔（秒）。</summary>
    public const int DefaultRetrySeconds = 300;

    /// <summary>缺省单阶段超时（秒）。</summary>
    public const int DefaultMaxStepSeconds = 600;

    private const string SuccessResult = "Success";
    private const string RejectedResult = "Rejected";
    private const string ArchiveFailedCode = "ARCHIVE_WRITE_FAILED";
    private const string StepTimeoutCode = "MAINTENANCE_STEP_TIMEOUT";

    private const string PhaseP0 = "P0";
    private const string PhaseP1 = "P1";
    private const string PhaseP2 = "P2";
    private const string PhaseP3 = "P3";
    private const string PhaseP4 = "P4";
    private const string PhaseP5 = "P5";
    private const string PhaseP6 = "P6";
    private const string PhaseP7 = "P7";

    private readonly int _retrySeconds = ResolvePositiveInt(configuration, RetrySecondsConfigurationKey, DefaultRetrySeconds);
    private readonly int _maxStepSeconds = ResolvePositiveInt(configuration, MaxStepSecondsConfigurationKey, DefaultMaxStepSeconds);

    /// <summary>执行一拍（宿主定时循环与测试直调共用）。</summary>
    /// <param name="now">当前本地时刻（<c>TimeProvider.GetLocalNow()</c> 或测试指定；窗口计算用它的 Offset）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本拍结果（执行了哪些阶段、是否命中在制闸 / 重试闸）。</returns>
    public async Task<MaintenanceTickResult> RunOnceAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await RunCoreAsync(now, cancellationToken).ConfigureAwait(false);
            state.RecordRun(now, string.Join(",", result.PhasesRun));
            return result;
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private async Task<MaintenanceTickResult> RunCoreAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();

        var storeConfig = await db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (storeConfig is null)
        {
            logger.LogWarning("维护任务跳过：库内没有门店配置");
            return MaintenanceTickResult.Empty;
        }

        var startHour = Math.Clamp(storeConfig.BusinessDayStartHour, 0, 23);
        var lastSwitch = await FindLastSwitchAsync(storeConfig.StoreId, cancellationToken).ConfigureAwait(false);
        var effectiveToday = BusinessDay.EffectiveToday(now, startHour, lastSwitch);

        var boundary = BusinessDay.StartOf(effectiveToday, startHour, now.Offset);
        var windowOpen = boundary.AddMinutes(Math.Max(1, storeConfig.MaintenanceWindowStartMinute));
        var archiveGate = boundary + ArchiveGateDelay;
        var deadline = boundary.AddHours(24) - DeadlineMargin;

        // now < windowOpen → 本拍无动作（不跨营业时段提前跑）
        if (now < windowOpen)
        {
            return new MaintenanceTickResult { EffectiveToday = effectiveToday, WindowOpen = false };
        }

        var pastDeadline = now >= deadline;
        var phases = new List<string>();
        var switchWritten = false;
        var logMaintenanceRan = false;
        var compressed = 0;
        var deleted = 0;
        var archiveGateOpen = false;
        var skippedForActiveDetails = false;
        var skippedForRetry = false;
        var dbMaintenanceRan = false;
        var dbSummary = "skip";
        var archiveMoved = 0;
        var archiveSealed = 0;
        string? failureCode = null;

        // ── P0 营业日切换（标记存在即已处理；deadline 之后仍可补做，跨日标记不因窗口溢出而丢）──
        if (lastSwitch is null || lastSwitch < effectiveToday)
        {
            if (storeConfig.FirstBusinessDate is { } firstBusinessDate && effectiveToday < firstBusinessDate)
            {
                logger.LogWarning(
                    "FirstBusinessDate 为未来日期（FirstBusinessDate={First}, 营业日={Today}），仍按当前营业日推进（该字段仅报表新店判定）",
                    firstBusinessDate,
                    effectiveToday);
            }

            var afterState = lastSwitch is null
                ? $"init:{FormatDate(effectiveToday)}"
                : $"prev:{FormatDate(lastSwitch.Value)};mode:{storeConfig.CrossDayHandleMode}";
            var writtenAt = TruncateToSeconds(now);
            db.OperationLogs.Add(new OperationLog
            {
                Uid = Guid.NewGuid(),
                StoreId = storeConfig.StoreId,
                OperatorName = SystemOperator,
                Action = BusinessDaySwitchAction,
                AfterState = TruncateForLog(afterState),
                Result = SuccessResult,
                BusinessDate = effectiveToday,
                OccurredAt = writtenAt,
                CreatedAt = writtenAt,
            });
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            switchWritten = true;
            phases.Add(PhaseP0);
            state.MarkSwitch(effectiveToday);
            logger.LogInformation(
                "营业日切换：businessDate={BusinessDate} prev={Previous} mode={Mode}",
                effectiveToday,
                lastSwitch?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "-",
                storeConfig.CrossDayHandleMode);

            if (switchHook is not null)
            {
                try
                {
                    await switchHook
                        .OnBusinessDaySwitchedAsync(effectiveToday, now, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning(exception, "营业日切换钩子失败（忽略，跨日补偿由下一拍重放）");
                }
            }
        }

        // ── P1 日志文件保留（窗口内每营业日 1 次；RunOnce 本身幂等）──────────────────
        if (!pastDeadline && state.LastLogMaintenanceBusinessDate != effectiveToday)
        {
            var logOptions = KdsFileLoggerOptions.FromStoreConfig(storeConfig, apiOptions, clock);
            if (logOptions.RetentionDaysClampedFrom is { } clampedFrom)
            {
                logger.LogWarning(
                    "LOG_RETENTION_DAYS_CLAMPED:{From}->7 日志保留天数 {From} 低于下限 7，运行期夹取为 7",
                    clampedFrom,
                    clampedFrom);
            }

            KdsLogDirectories.Ensure(logOptions.LogsRoot);
            var before = MeasureLogDirectory(logOptions.LogsRoot);
            KdsLogMaintenance.RunOnce(logOptions, now);
            var after = MeasureLogDirectory(logOptions.LogsRoot);
            compressed = Math.Max(0, after.ArchiveZipCount - before.ArchiveZipCount);
            deleted = Math.Max(
                0,
                (before.LogFileCount + before.ArchiveZipCount) - (after.LogFileCount + after.ArchiveZipCount));

            state.MarkLogMaintenance(effectiveToday);
            logMaintenanceRan = true;
            phases.Add(PhaseP1);
            logger.LogInformation(
                "日志保留清理完成：businessDate={BusinessDate} compressed={Compressed} deleted={Deleted}",
                effectiveToday,
                compressed,
                deleted);
        }

        // ── P2–P6（archiveGate 之后；pastDeadline 不跑重阶段）────────────────────────
        if (!pastDeadline && now >= archiveGate)
        {
            if (state.RetryAfter is { } retryAfter && retryAfter > now)
            {
                skippedForRetry = true;
            }
            else if (storeConfig.ArchiveEnabled)
            {
                if (await HasActiveDetailsAsync(effectiveToday, cancellationToken).ConfigureAwait(false))
                {
                    skippedForActiveDetails = true;
                    state.SetRetryAfter(now.AddSeconds(_retrySeconds));
                    logger.LogInformation(
                        "维护 P2+ 跳过：营业日 {BusinessDate} 仍有在制明细，{RetrySeconds}s 后重试",
                        effectiveToday,
                        _retrySeconds);
                }
                else
                {
                    archiveGateOpen = true;
                    state.SetRetryAfter(null);
                    (archiveMoved, archiveSealed, failureCode) = await RunArchivePhasesAsync(
                        effectiveToday,
                        now,
                        phases,
                        cancellationToken).ConfigureAwait(false);

                    // P6 数据库维护（与 P2 同门禁；只读检查 / checkpoint，绝不 SHRINK / VACUUM 主库）
                    dbSummary = await RunDatabaseMaintenanceAsync(storeConfig, cancellationToken).ConfigureAwait(false);
                    dbMaintenanceRan = true;
                    phases.Add(PhaseP6);
                }
            }
        }

        // ── P7 维护记录（本拍执行了任一阶段才写；每拍 ≤1 行）────────────────────────
        var recorded = false;
        if (phases.Count > 0)
        {
            stopwatch.Stop();
            var afterState = $"Switch:{(switchWritten ? 1 : 0)};CrossDay:0/0;Archive:{archiveMoved}/{archiveSealed};"
                + $"Log:{compressed}/{deleted};Db:{dbSummary};ElapsedMs:{stopwatch.ElapsedMilliseconds}";
            var writtenAt = TruncateToSeconds(now);
            db.OperationLogs.Add(new OperationLog
            {
                Uid = Guid.NewGuid(),
                StoreId = storeConfig.StoreId,
                OperatorName = SystemOperator,
                Action = MaintenanceAction,
                Result = failureCode is null ? SuccessResult : RejectedResult,
                AfterState = TruncateForLog(afterState),
                Remark = failureCode is null ? null : TruncateForLog(failureCode),
                BusinessDate = effectiveToday,
                OccurredAt = writtenAt,
                CreatedAt = writtenAt,
            });
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            recorded = true;
            phases.Add(PhaseP7);
        }

        return new MaintenanceTickResult
        {
            EffectiveToday = effectiveToday,
            WindowOpen = true,
            PastDeadline = pastDeadline,
            PhasesRun = phases,
            SwitchWritten = switchWritten,
            LogMaintenanceRan = logMaintenanceRan,
            ArchiveGateOpen = archiveGateOpen,
            ArchiveSkippedForActiveDetails = skippedForActiveDetails,
            ArchiveSkippedForRetry = skippedForRetry,
            DbMaintenanceRan = dbMaintenanceRan,
            MaintenanceRecorded = recorded,
            FailureCode = failureCode,
            MaintenanceDate = effectiveToday,
        };
    }

    private async Task<(int Moved, int Sealed, string? FailureCode)> RunArchivePhasesAsync(
        DateOnly effectiveToday,
        DateTimeOffset now,
        List<string> phases,
        CancellationToken cancellationToken)
    {
        var moved = 0;
        var sealedCount = 0;
        string? failureCode = null;

        if (archiveSteps is null)
        {
            // 占位：卡 2 / 卡 3 的服务尚未接入（可空注入）→ 阶段空跑、只记录
            phases.Add(PhaseP2);
            phases.Add(PhaseP3);
            phases.Add(PhaseP4);
            phases.Add(PhaseP5);
            return (moved, sealedCount, failureCode);
        }

        var steps = new (string Phase, Func<CancellationToken, Task<MaintenanceStepOutcome>> Invoke)[]
        {
            (PhaseP2, token => archiveSteps.MoveAsync(now, effectiveToday, token)),
            (PhaseP3, token => archiveSteps.SealAsync(now, effectiveToday, token)),
            (PhaseP4, token => archiveSteps.SweepHeadersAsync(now, effectiveToday, token)),
            (PhaseP5, token => archiveSteps.VerifyAsync(now, effectiveToday, token)),
        };

        foreach (var (phase, invoke) in steps)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(_maxStepSeconds));
                var outcome = await invoke(timeout.Token).ConfigureAwait(false);
                phases.Add(phase);
                if (phase == PhaseP2)
                {
                    moved = outcome.Count;
                }
                else if (phase == PhaseP3)
                {
                    sealedCount = outcome.Count;
                }

                if (outcome.ErrorCode is not null)
                {
                    failureCode ??= outcome.ErrorCode;
                    state.SetArchiveError(outcome.ErrorCode);
                    logger.LogWarning(
                        "维护 {Phase} 返回错误：{ErrorCode}（{RetrySeconds}s 后重试）",
                        phase,
                        outcome.ErrorCode,
                        _retrySeconds);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                failureCode ??= StepTimeoutCode;
                state.SetArchiveError(StepTimeoutCode);
                logger.LogWarning("维护 {Phase} 超时（>{MaxStepSeconds}s），继续下一阶段", phase, _maxStepSeconds);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                failureCode ??= ArchiveFailedCode;
                state.SetArchiveError(exception.Message);
                logger.LogWarning(exception, "维护 {Phase} 失败（{RetrySeconds}s 后重试）", phase, _retrySeconds);
            }
        }

        if (failureCode is not null)
        {
            state.SetRetryAfter(now.AddSeconds(_retrySeconds));
        }

        return (moved, sealedCount, failureCode);
    }

    /// <summary>
    /// P6 数据库维护：SQLite <c>PRAGMA wal_checkpoint(TRUNCATE)</c> + <c>PRAGMA optimize</c>；
    /// SQL Server 只读检查 LDF 与恢复模式（只告警）。<b>绝不</b> <c>SHRINK</c> / <c>VACUUM</c> 主库。
    /// </summary>
    private async Task<string> RunDatabaseMaintenanceAsync(StoreConfig storeConfig, CancellationToken cancellationToken)
    {
        if (string.Equals(apiOptions.DatabaseProvider, KdsApiOptions.ProviderSqlServer, StringComparison.OrdinalIgnoreCase))
        {
            return await RunSqlServerChecksAsync(storeConfig, cancellationToken).ConfigureAwait(false);
        }

        var connection = db.Database.GetDbConnection();
        var openedHere = connection.State != ConnectionState.Open;
        if (openedHere)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var busy = 0;
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false) && !reader.IsDBNull(0))
                {
                    busy = Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
                }
            }

            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA optimize;";
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            return busy == 0 ? "checkpoint" : "checkpoint:busy";
        }
        finally
        {
            if (openedHere)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>SQL Server P6：只读检查 LDF 大小与恢复模式（<c>DB_LOG_GROWING</c> / <c>DB_RECOVERY_MODE_CHANGED</c>，只告警不改）。</summary>
    private async Task<string> RunSqlServerChecksAsync(StoreConfig storeConfig, CancellationToken cancellationToken)
    {
        try
        {
            var connection = db.Database.GetDbConnection();
            var openedHere = connection.State != ConnectionState.Open;
            if (openedHere)
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            }

            try
            {
                var ldfMb = await ScalarLongAsync(
                    connection,
                    "SELECT ISNULL(SUM(CAST(size AS bigint)), 0) * 8 / 1024 FROM sys.database_files WHERE type = 2",
                    cancellationToken).ConfigureAwait(false);
                if (storeConfig.DbLogWarnMb > 0 && ldfMb > storeConfig.DbLogWarnMb)
                {
                    logger.LogWarning(
                        "DB_LOG_GROWING 事务日志 {LdfMb}MB 超过阈值 {WarnMb}MB（只告警，不 SHRINK）",
                        ldfMb,
                        storeConfig.DbLogWarnMb);
                }

                var recoveryMode = await ScalarStringAsync(
                    connection,
                    "SELECT recovery_model_desc FROM sys.databases WHERE name = DB_NAME()",
                    cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(recoveryMode)
                    && !string.IsNullOrWhiteSpace(storeConfig.SqlServerRecoveryMode)
                    && !string.Equals(recoveryMode, storeConfig.SqlServerRecoveryMode, StringComparison.OrdinalIgnoreCase))
                {
                    logger.LogWarning(
                        "DB_RECOVERY_MODE_CHANGED 实际={Actual} 期望={Expected}（只告警，不改库）",
                        recoveryMode,
                        storeConfig.SqlServerRecoveryMode);
                }

                return "sqlserver";
            }
            finally
            {
                if (openedHere)
                {
                    await connection.CloseAsync().ConfigureAwait(false);
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "SQL Server 维护检查失败（忽略）");
            return "sqlserver:error";
        }
    }

    private static async Task<long> ScalarLongAsync(DbConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is null or DBNull ? 0L : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private static async Task<string?> ScalarStringAsync(DbConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is null or DBNull ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    private async Task<DateOnly?> FindLastSwitchAsync(string storeId, CancellationToken cancellationToken)
    {
        var row = await db.OperationLogs
            .AsNoTracking()
            .Where(log => log.StoreId == storeId
                && log.Action == BusinessDaySwitchAction
                && log.Result == SuccessResult
                && log.BusinessDate != null)
            .OrderByDescending(log => log.BusinessDate)
            .ThenBy(log => log.Uid)
            .Select(log => log.BusinessDate)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        return row;
    }

    /// <summary>「本营业日在制明细闸」（C6，§8.2）：<c>IsDeleted=0 AND BusinessDate=today AND 非终态</c> 命中即停 P2+。</summary>
    private Task<bool> HasActiveDetailsAsync(DateOnly businessDate, CancellationToken cancellationToken)
        => db.OrderDetails
            .AsNoTracking()
            .AnyAsync(
                detail => !detail.IsDeleted
                    && detail.BusinessDate == businessDate
                    && (detail.WorkflowStage == WorkflowStage.Pending
                        || detail.WorkflowStage == WorkflowStage.Prep
                        || detail.WorkflowStage == WorkflowStage.Cook
                        || detail.WorkflowStage == WorkflowStage.Expo),
                cancellationToken);

    private static (int LogFileCount, int ArchiveZipCount) MeasureLogDirectory(string logsRoot)
    {
        var logFiles = 0;
        var archives = 0;
        try
        {
            if (!Directory.Exists(logsRoot))
            {
                return (0, 0);
            }

            foreach (var file in Directory.EnumerateFiles(logsRoot, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
                {
                    logFiles++;
                }
                else if (file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    archives++;
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return (logFiles, archives);
    }

    private static int ResolvePositiveInt(IConfiguration configuration, string key, int defaultValue)
    {
        var configured = configuration[key];
        return int.TryParse(configured, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : defaultValue;
    }

    private static string FormatDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
        => new(value.Ticks - (value.Ticks % TimeSpan.TicksPerSecond), value.Offset);

    private static string TruncateForLog(string value) => value.Length <= 200 ? value : value[..200];
}

/// <summary>维护单拍结果（测试 / 日志 / selfcheck 用）。</summary>
public sealed record MaintenanceTickResult
{
    /// <summary>本拍判定的有效营业日。</summary>
    public DateOnly? EffectiveToday { get; init; }

    /// <summary>是否已到窗口开启时刻（<c>windowOpen &lt;= now</c>；false = 本拍无动作）。</summary>
    public bool WindowOpen { get; init; }

    /// <summary>是否已过 <c>deadline</c>（本营业日跳过重阶段）。</summary>
    public bool PastDeadline { get; init; }

    /// <summary>本拍执行的阶段清单（<c>P0</c>..<c>P7</c>）。</summary>
    public IReadOnlyList<string> PhasesRun { get; init; } = [];

    /// <summary>P0 是否写了 <c>BusinessDaySwitch</c> 标记。</summary>
    public bool SwitchWritten { get; init; }

    /// <summary>P1 日志保留是否本拍执行。</summary>
    public bool LogMaintenanceRan { get; init; }

    /// <summary>P2+ 归档门禁是否打开并执行（含占位空跑）。</summary>
    public bool ArchiveGateOpen { get; init; }

    /// <summary>P2+ 是否因「本营业日在制明细闸」跳过。</summary>
    public bool ArchiveSkippedForActiveDetails { get; init; }

    /// <summary>P2+ 是否因未到 <c>RetryAfter</c> 跳过。</summary>
    public bool ArchiveSkippedForRetry { get; init; }

    /// <summary>P6 数据库维护是否执行。</summary>
    public bool DbMaintenanceRan { get; init; }

    /// <summary>P7 维护记录是否写入。</summary>
    public bool MaintenanceRecorded { get; init; }

    /// <summary>本拍失败错误码（进维护记录 <c>Remark</c>；null = 无失败）。</summary>
    public string? FailureCode { get; init; }

    /// <summary>本拍结果归属的营业日（同 <see cref="EffectiveToday"/>）。</summary>
    public DateOnly? MaintenanceDate { get; init; }

    /// <summary>本拍无任何阶段执行。</summary>
    public bool IsEmpty => PhasesRun.Count == 0;

    /// <summary>空结果（无动作 / 异常 / 取消）。</summary>
    public static MaintenanceTickResult Empty { get; } = new();
}

/// <summary>selfcheck 条目级别（与 <c>VoiceSelfCheckSeverities</c> 同口径）。</summary>
public static class MaintenanceSelfCheckLevels
{
    /// <summary>错误。</summary>
    public const string Error = "Error";

    /// <summary>警告。</summary>
    public const string Warn = "Warn";

    /// <summary>提示。</summary>
    public const string Info = "Info";
}

/// <summary>
/// 统一健康检查的 <c>Logs</c> / <c>Database</c> 类别计算（设计 §10.6；追加到 <c>GET /api/Admin/Health/SelfCheck</c>）。
/// </summary>
public sealed class MaintenanceSelfCheckService(
    KdsDbContext db,
    KdsApiOptions apiOptions,
    ILogger<MaintenanceSelfCheckService> logger)
{
    private const long WalWarnBytes = 200L * 1024L * 1024L;

    /// <summary>Logs 类：保留天数夹取 / 目录超限 / 目录不可写。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>自检条目（无异常时可为空集合）。</returns>
    public async Task<IReadOnlyList<HealthSelfCheckItemDto>> CheckLogsAsync(CancellationToken cancellationToken = default)
    {
        var items = new List<HealthSelfCheckItemDto>();
        var storeConfig = await LoadStoreConfigAsync(cancellationToken).ConfigureAwait(false);
        if (storeConfig is null)
        {
            return items;
        }

        const string category = "Logs";
        if (storeConfig.LogRetentionDays is > 0 and < 7)
        {
            items.Add(new HealthSelfCheckItemDto(
                $"LogRetentionDaysClamped:{storeConfig.LogRetentionDays}->7",
                MaintenanceSelfCheckLevels.Warn,
                category,
                "StoreConfig.LogRetentionDays 低于下限 7，运行期夹取为 7"));
        }

        var logOptions = KdsFileLoggerOptions.FromStoreConfig(storeConfig, apiOptions);
        if (!string.IsNullOrWhiteSpace(logOptions.LogsRoot))
        {
            if (!ProbeWritable(logOptions.LogsRoot))
            {
                items.Add(new HealthSelfCheckItemDto(
                    "LogDirUnwritable",
                    MaintenanceSelfCheckLevels.Error,
                    category,
                    $"日志目录不可写：{logOptions.LogsRoot}"));
            }

            var totalBytes = MeasureDirectoryBytes(logOptions.LogsRoot);
            var limitBytes = Math.Max(1, logOptions.MaxTotalMb) * 1024L * 1024L;
            if (totalBytes > limitBytes)
            {
                items.Add(new HealthSelfCheckItemDto(
                    $"LogDirSizeOverLimit:{FormatMb(totalBytes)}/{logOptions.MaxTotalMb}",
                    MaintenanceSelfCheckLevels.Warn,
                    category,
                    "logs 目录总大小超过 LogMaxTotalMb 且清理未生效"));
            }
        }

        return items;
    }

    /// <summary>Database 类：库大小 / WAL 大小 / SQL Server LDF 与恢复模式 / 最近维护失败。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>自检条目（无异常时可为空集合）。</returns>
    public async Task<IReadOnlyList<HealthSelfCheckItemDto>> CheckDatabaseAsync(CancellationToken cancellationToken = default)
    {
        var items = new List<HealthSelfCheckItemDto>();
        const string category = "Database";

        // 设计 §8.1 / 附录 C / Q12：connection.json 坏 / 解密失败 / 不可读（仅 Console 降级时能跑到这里；
        // Service profile 已拒绝启动）→ Database 类追加 1 条 DbConnectionFileInvalid（Error，Action=Setup.DbSetup）。
        if (!string.Equals(apiOptions.ConnectionSource, ConnectionSources.Environment, StringComparison.Ordinal)
            && apiOptions.ConnectionFileStatus is ConnectionFileStatuses.Invalid
                or ConnectionFileStatuses.DecryptFailed
                or ConnectionFileStatuses.Unreadable)
        {
            items.Add(new HealthSelfCheckItemDto(
                "DbConnectionFileInvalid",
                MaintenanceSelfCheckLevels.Error,
                category,
                "数据库连接配置已损坏，当前使用的是临时本地数据库，请联系实施人员重新配置。",
                "Setup.DbSetup"));
        }

        var storeConfig = await LoadStoreConfigAsync(cancellationToken).ConfigureAwait(false);
        if (storeConfig is null)
        {
            return items;
        }

        var isSqlServer = string.Equals(apiOptions.DatabaseProvider, KdsApiOptions.ProviderSqlServer, StringComparison.OrdinalIgnoreCase);
        if (isSqlServer)
        {
            await AppendSqlServerChecksAsync(items, storeConfig, category, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            AppendSqliteChecks(items, storeConfig, category);
        }

        var failureCode = await FindLatestMaintenanceFailureAsync(cancellationToken).ConfigureAwait(false);
        if (failureCode is not null)
        {
            items.Add(new HealthSelfCheckItemDto(
                $"MaintenanceLastFailed:{failureCode}",
                MaintenanceSelfCheckLevels.Warn,
                category,
                "最近一条维护记录 Result=Rejected"));
        }

        return items;
    }

    private void AppendSqliteChecks(List<HealthSelfCheckItemDto> items, StoreConfig storeConfig, string category)
    {
        var databasePath = ResolveSqliteDatabasePath();
        if (databasePath is null)
        {
            return;
        }

        try
        {
            var file = new FileInfo(databasePath);
            var dbBytes = file.Exists ? file.Length : 0L;
            if (storeConfig.DbSizeWarnMb > 0 && dbBytes > storeConfig.DbSizeWarnMb * 1024L * 1024L)
            {
                items.Add(new HealthSelfCheckItemDto(
                    $"DbSizeOverWarn:{FormatMb(dbBytes)}/{storeConfig.DbSizeWarnMb}",
                    MaintenanceSelfCheckLevels.Warn,
                    category,
                    "数据库文件超过 DbSizeWarnMb"));
            }

            var wal = new FileInfo(databasePath + "-wal");
            var walBytes = wal.Exists ? wal.Length : 0L;
            if (walBytes > WalWarnBytes)
            {
                items.Add(new HealthSelfCheckItemDto(
                    $"WalSizeOverWarn:{FormatMb(walBytes)}",
                    MaintenanceSelfCheckLevels.Warn,
                    category,
                    "WAL 文件超过 200MB"));
            }
        }
        catch (IOException exception)
        {
            logger.LogDebug(exception, "SQLite 数据库自检读取文件信息失败（忽略）");
        }
    }

    private async Task AppendSqlServerChecksAsync(
        List<HealthSelfCheckItemDto> items,
        StoreConfig storeConfig,
        string category,
        CancellationToken cancellationToken)
    {
        try
        {
            var connection = db.Database.GetDbConnection();
            var openedHere = connection.State != ConnectionState.Open;
            if (openedHere)
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            }

            try
            {
                await using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT ISNULL(SUM(CAST(size AS bigint)), 0) * 8 / 1024 FROM sys.database_files WHERE type = 2";
                    var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                    var ldfMb = value is null or DBNull ? 0L : Convert.ToInt64(value, CultureInfo.InvariantCulture);
                    if (storeConfig.DbLogWarnMb > 0 && ldfMb > storeConfig.DbLogWarnMb)
                    {
                        items.Add(new HealthSelfCheckItemDto(
                            $"DbLogOverWarn:{ldfMb}/{storeConfig.DbLogWarnMb}",
                            MaintenanceSelfCheckLevels.Warn,
                            category,
                            "事务日志（LDF）超过 DbLogWarnMb"));
                    }
                }

                await using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT recovery_model_desc FROM sys.databases WHERE name = DB_NAME()";
                    var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                    var actual = value is null or DBNull ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
                    if (!string.IsNullOrWhiteSpace(actual)
                        && !string.IsNullOrWhiteSpace(storeConfig.SqlServerRecoveryMode)
                        && !string.Equals(actual, storeConfig.SqlServerRecoveryMode, StringComparison.OrdinalIgnoreCase))
                    {
                        items.Add(new HealthSelfCheckItemDto(
                            $"DbRecoveryModeChanged:{actual}",
                            MaintenanceSelfCheckLevels.Warn,
                            category,
                            $"实际恢复模式 {actual} != StoreConfig.SqlServerRecoveryMode={storeConfig.SqlServerRecoveryMode}"));
                    }
                }
            }
            finally
            {
                if (openedHere)
                {
                    await connection.CloseAsync().ConfigureAwait(false);
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogDebug(exception, "SQL Server 数据库自检失败（忽略）");
        }
    }

    private async Task<string?> FindLatestMaintenanceFailureAsync(CancellationToken cancellationToken)
    {
        var latestDate = await db.OperationLogs
            .AsNoTracking()
            .Where(log => log.Action == MaintenanceService.MaintenanceAction && log.BusinessDate != null)
            .MaxAsync(log => log.BusinessDate, cancellationToken)
            .ConfigureAwait(false);
        if (latestDate is null)
        {
            return null;
        }

        var rows = await db.OperationLogs
            .AsNoTracking()
            .Where(log => log.Action == MaintenanceService.MaintenanceAction && log.BusinessDate == latestDate)
            .Select(log => new { log.CreatedAt, log.Result, log.Remark })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var latest = rows.OrderByDescending(row => row.CreatedAt).FirstOrDefault();
        if (latest is null || string.Equals(latest.Result, "Success", StringComparison.Ordinal))
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(latest.Remark) ? "Unknown" : latest.Remark!;
    }

    private Task<StoreConfig?> LoadStoreConfigAsync(CancellationToken cancellationToken)
        => db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken);

    private string? ResolveSqliteDatabasePath()
    {
        if (string.IsNullOrWhiteSpace(apiOptions.ConnectionString))
        {
            return null;
        }

        try
        {
            var dataSource = new SqliteConnectionStringBuilder(apiOptions.ConnectionString).DataSource;
            if (string.IsNullOrWhiteSpace(dataSource) || string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return dataSource;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static bool ProbeWritable(string logsRoot)
    {
        try
        {
            Directory.CreateDirectory(logsRoot);
            var probe = Path.Combine(logsRoot, $".selfcheck-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "probe");
            File.Delete(probe);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    private static long MeasureDirectoryBytes(string logsRoot)
    {
        try
        {
            if (!Directory.Exists(logsRoot))
            {
                return 0L;
            }

            long total = 0;
            foreach (var file in Directory.EnumerateFiles(logsRoot, "*", SearchOption.AllDirectories))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch (IOException)
                {
                }
            }

            return total;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return 0L;
        }
    }

    private static string FormatMb(long bytes)
        => Math.Round(bytes / 1048576.0, 2).ToString("0.##", CultureInfo.InvariantCulture);
}
