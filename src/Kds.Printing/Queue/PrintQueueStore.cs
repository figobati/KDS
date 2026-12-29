namespace Kds.Printing.Queue;

using System.Data.Common;
using Dapper;
using Kds.Printing.Snapshot;

/// <summary>
/// 打印队列 Dapper 实现（SQL 文本见 <see cref="PrintClaimSql"/>；两引擎：SQLite 默认 / SQL Server）。
/// <para>
/// <b>口径</b>：连接由 <see cref="IPrintQueueConnectionFactory"/> 每次新开（不在调用方 EF 事务内）；
/// 行映射与 <c>SnapshotReader</c> 同 —— 全部按 <see langword="string"/> 读（SQLite 把 Guid / DateTimeOffset / bool
/// 存 TEXT/INTEGER，SQL Server 由 Dapper 转字符串），解析失败按空值处理。
/// </para>
/// <para>
/// <b>时间</b>：入参时刻一律秒级（<see cref="PrintQueueRules.TruncateToSeconds"/> 由调用方保证）；
/// 需要时间算术的谓词在 SQL 里按方言表达（<c>datetime(...)</c> / <c>DATEADD(...)</c>）。
/// </para>
/// </summary>
public sealed class PrintQueueStore : IPrintQueueStore
{
    private readonly IPrintQueueConnectionFactory _connections;

    /// <summary>方言（来自连接工厂）。</summary>
    public PrintQueueDialect Dialect => _connections.Dialect;

    /// <summary>构造队列存取实现。</summary>
    /// <param name="connections">连接工厂（每次开新连接）。</param>
    public PrintQueueStore(IPrintQueueConnectionFactory connections)
    {
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
    }

    /// <inheritdoc />
    public async Task<string?> ResolveStoreIdAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        var storeId = await connection
            .ExecuteScalarAsync<string?>(new CommandDefinition(PrintClaimSql.ResolveStoreId, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
        return string.IsNullOrEmpty(storeId) ? null : storeId;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PrintQueuePrinter>> LoadPrintersAsync(string storeId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(storeId);

        await using var connection = await _connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        var rows = (await connection
            .QueryAsync<PrinterRow>(new CommandDefinition(PrintClaimSql.LoadPrinters, new { store = storeId }, cancellationToken: cancellationToken))
            .ConfigureAwait(false))
            .AsList();

        var printers = new List<PrintQueuePrinter>(rows.Count);
        foreach (var row in rows)
        {
            var uid = SnapshotRowValues.GuidOrNull(row.Uid);
            if (uid is null)
                continue;

            printers.Add(new PrintQueuePrinter
            {
                Uid = uid.Value,
                StoreId = row.StoreId ?? storeId,
                PrinterName = row.PrinterName ?? string.Empty,
                ConnectionType = string.IsNullOrWhiteSpace(row.ConnectionType) ? "Network" : row.ConnectionType,
                PrinterHost = row.PrinterHost,
                PrinterPort = string.IsNullOrWhiteSpace(row.PrinterPort) ? null : SnapshotRowValues.IntOr(row.PrinterPort, 9100),
                ExecutorTerminalId = SnapshotRowValues.GuidOrNull(row.ExecutorTerminalId),
                FallbackPrinterId = SnapshotRowValues.GuidOrNull(row.FallbackPrinterId),
                PaperWidth = string.IsNullOrWhiteSpace(row.PaperWidth) ? "Mm58" : row.PaperWidth,
                RenderMode = string.IsNullOrWhiteSpace(row.RenderMode) ? "Image" : row.RenderMode,
                IsEnabled = SnapshotRowValues.BoolOrFalse(row.IsEnabled),
                IsDeleted = SnapshotRowValues.BoolOrFalse(row.IsDeleted),
                QueueClearedAt = ParseTimestamp(row.QueueClearedAt),
            });
        }

        return printers;
    }

    /// <inheritdoc />
    public Task<ClaimedPrintJob?> ClaimNextAsync(
        string storeId,
        IReadOnlyList<PrintQueuePrinter> printers,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
        => ClaimNextCoreAsync(storeId, terminalId: null, printers, now, cancellationToken);

    /// <inheritdoc />
    public Task<ClaimedPrintJob?> ClaimNextForTerminalAsync(
        string storeId,
        Guid terminalId,
        IReadOnlyList<PrintQueuePrinter> printers,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
        => ClaimNextCoreAsync(storeId, terminalId, printers, now, cancellationToken);

    private async Task<ClaimedPrintJob?> ClaimNextCoreAsync(
        string storeId,
        Guid? terminalId,
        IReadOnlyList<PrintQueuePrinter> printers,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(storeId);
        ArgumentNullException.ThrowIfNull(printers);

        now = PrintQueueRules.TruncateToSeconds(now);
        var dialect = _connections.Dialect;
        await using var connection = await _connections.OpenAsync(cancellationToken).ConfigureAwait(false);

        // ① 候选（SQL 内完成退避到期过滤 + 排序；QueueClearedAt 由 LEFT JOIN PrinterConfig 带入）
        var candidates = (await connection
            .QueryAsync<CandidateRow>(new CommandDefinition(
                terminalId is null
                    ? PrintClaimSql.SelectCandidates(dialect)
                    : PrintClaimSql.SelectCandidatesForTerminal(dialect),
                terminalId is null
                    ? new { store = storeId, now }
                    : (object)new { store = storeId, now, terminalId = terminalId.Value },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false))
            .AsList();
        if (candidates.Count == 0)
            return null;

        var printersByUid = printers.ToDictionary(static p => p.Uid);

        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var uid = SnapshotRowValues.GuidOrNull(candidate.Uid);
            if (uid is null)
                continue;

            var printerId = SnapshotRowValues.GuidOrEmpty(candidate.PrinterId);
            var createdAt = ParseTimestamp(candidate.CreatedAt);
            var queueClearedAt = ParseTimestamp(candidate.QueueClearedAt);

            // ② 清空队列：CreatedAt < QueueClearedAt 的 Pending 就地 Cancelled + QUEUE_CLEARED，
            //    不入结果继续下一候选（B14 / B26：CreatedAt == QueueClearedAt 视为不早于清空点，照常出单）
            if (queueClearedAt is not null && createdAt is not null && createdAt < queueClearedAt)
            {
                await connection
                    .ExecuteAsync(new CommandDefinition(
                        PrintClaimSql.CancelByQueueClear,
                        new { uid = uid.Value, now },
                        cancellationToken: cancellationToken))
                    .ConfigureAwait(false);
                continue;
            }

            // ③ BusyKey 串行化：同 BusyKey（同 host:port / 同设备）的打印机集合，领单 UPDATE 里 NOT EXISTS 守卫
            var busyPrinters = ResolveBusyPrinters(printerId, printersByUid);

            // ④ 单条原子领单：affected == 1 即领到（并发最多一条成功）；0 → 被抢先或 BusyKey 忙，继续下一候选
            var affected = await connection
                .ExecuteAsync(new CommandDefinition(
                    PrintClaimSql.Claim(dialect, checkBusyKey: busyPrinters.Count > 0),
                    new
                    {
                        uid = uid.Value,
                        leaseUntil = now + PrintQueueRules.LeaseDuration,
                        now,
                        busyPrinters,
                    },
                    cancellationToken: cancellationToken))
                .ConfigureAwait(false);
            if (affected != 1)
                continue;

            var job = await ReadJobAsync(connection, uid.Value, cancellationToken).ConfigureAwait(false);
            if (job is not null)
                return job;
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<int> RecoverExpiredLeasesAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        now = PrintQueueRules.TruncateToSeconds(now);
        await using var connection = await _connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        return await connection
            .ExecuteAsync(new CommandDefinition(
                PrintClaimSql.RecoverExpiredLeases(_connections.Dialect),
                new { now },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<int> SwitchToFallbackAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        now = PrintQueueRules.TruncateToSeconds(now);
        var cutoff = now - PrintQueueRules.FallbackDelay;
        await using var connection = await _connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        return await connection
            .ExecuteAsync(new CommandDefinition(
                PrintClaimSql.SwitchToFallback(_connections.Dialect),
                new { now, cutoff },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<int> PromoteRetryableFailedAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        now = PrintQueueRules.TruncateToSeconds(now);
        await using var connection = await _connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        return await connection
            .ExecuteAsync(new CommandDefinition(
                PrintClaimSql.PromoteRetryableFailed(_connections.Dialect),
                new { now },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> MarkSuccessAsync(
        Guid jobUid,
        Guid actualPrinterId,
        int elapsedMs,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        now = PrintQueueRules.TruncateToSeconds(now);
        await using var connection = await _connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        var affected = await connection
            .ExecuteAsync(new CommandDefinition(
                PrintClaimSql.MarkSuccess,
                new { uid = jobUid, lastPrinterId = actualPrinterId, elapsedMs, now },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);
        return affected == 1;
    }

    /// <inheritdoc />
    public async Task<PrintFailureUpdate> MarkFailedAsync(
        Guid jobUid,
        string errorCode,
        string? errorMessage,
        int elapsedMs,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(errorCode);
        now = PrintQueueRules.TruncateToSeconds(now);

        await using var connection = await _connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        var affected = await connection
            .ExecuteAsync(new CommandDefinition(
                PrintClaimSql.MarkFailed,
                new { uid = jobUid, errorCode, errorMessage, elapsedMs, now },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);
        if (affected != 1)
            return new PrintFailureUpdate(false, null, 0);

        var state = await connection
            .QuerySingleOrDefaultAsync<JobStateRow>(new CommandDefinition(
                PrintClaimSql.ReadJobState,
                new { uid = jobUid },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);
        return state is null
            ? new PrintFailureUpdate(true, null, 0)
            : new PrintFailureUpdate(true, state.Status, SnapshotRowValues.IntOr(state.RetryCount));
    }

    /// <inheritdoc />
    public async Task<int> DeleteExpiredAsync(DateTimeOffset cutoff, int batchSize, CancellationToken cancellationToken = default)
    {
        cutoff = PrintQueueRules.TruncateToSeconds(cutoff);
        var batch = Math.Clamp(batchSize, 1, PrintQueueRules.RetentionBatchSize);
        await using var connection = await _connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        return await connection
            .ExecuteAsync(new CommandDefinition(
                PrintClaimSql.DeleteExpired(_connections.Dialect),
                new { cutoff, batchSize = batch },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<int> CountRetentionCandidatesAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default)
    {
        cutoff = PrintQueueRules.TruncateToSeconds(cutoff);
        await using var connection = await _connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        return await connection
            .ExecuteScalarAsync<int>(new CommandDefinition(
                PrintClaimSql.CountRetentionCandidates,
                new { cutoff },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);
    }

    private static List<Guid> ResolveBusyPrinters(Guid printerId, IReadOnlyDictionary<Guid, PrintQueuePrinter> printersByUid)
    {
        // 打印机配置缺失：拿不到 BusyKey（按设备主键本身兜底，防止同 Uid 并发）
        if (!printersByUid.TryGetValue(printerId, out var target))
            return [printerId];

        var busyKey = target.BusyKey;
        var busy = new List<Guid> { printerId };
        foreach (var printer in printersByUid.Values)
        {
            if (printer.Uid != printerId && string.Equals(printer.BusyKey, busyKey, StringComparison.Ordinal))
                busy.Add(printer.Uid);
        }

        busy.Sort();
        return busy;
    }

    private async Task<ClaimedPrintJob?> ReadJobAsync(DbConnection connection, Guid uid, CancellationToken cancellationToken)
    {
        var row = await connection
            .QuerySingleOrDefaultAsync<JobRow>(new CommandDefinition(PrintClaimSql.ReadJob, new { uid }, cancellationToken: cancellationToken))
            .ConfigureAwait(false);
        if (row is null)
            return null;

        var jobUid = SnapshotRowValues.GuidOrNull(row.Uid);
        if (jobUid is null)
            return null;

        return new ClaimedPrintJob
        {
            Uid = jobUid.Value,
            StoreId = row.StoreId ?? string.Empty,
            PrinterId = SnapshotRowValues.GuidOrEmpty(row.PrinterId),
            LastPrinterId = SnapshotRowValues.GuidOrNull(row.LastPrinterId),
            RenderMode = string.IsNullOrWhiteSpace(row.RenderMode) ? "Image" : row.RenderMode,
            RenderModeSource = string.IsNullOrWhiteSpace(row.RenderModeSource) ? "Printer" : row.RenderModeSource,
            ContentSnapshot = row.ContentSnapshot ?? string.Empty,
            PrintIndex = SnapshotRowValues.IntOr(row.PrintIndex, 1),
            Trigger = row.Trigger ?? string.Empty,
            RetryCount = SnapshotRowValues.IntOr(row.RetryCount),
            Priority = SnapshotRowValues.IntOr(row.Priority),
            CreatedAt = ParseTimestamp(row.CreatedAt) ?? DateTimeOffset.MinValue,
            UpdatedAt = ParseTimestamp(row.UpdatedAt) ?? DateTimeOffset.MinValue,
        };
    }

    private static DateTimeOffset? ParseTimestamp(string? raw) => PrintQueueRules.ParseTimestamp(raw);

    // ── Dapper 行映射（全按 string 读：与 SnapshotReader 同口径） ────────────────

    private sealed class PrinterRow
    {
        public string? Uid { get; set; }
        public string? StoreId { get; set; }
        public string? PrinterName { get; set; }
        public string? ConnectionType { get; set; }
        public string? PrinterHost { get; set; }
        public string? PrinterPort { get; set; }
        public string? ExecutorTerminalId { get; set; }
        public string? FallbackPrinterId { get; set; }
        public string? PaperWidth { get; set; }
        public string? RenderMode { get; set; }
        public string? IsEnabled { get; set; }
        public string? QueueClearedAt { get; set; }
        public string? IsDeleted { get; set; }
    }

    private sealed class CandidateRow
    {
        public string? Uid { get; set; }
        public string? PrinterId { get; set; }
        public string? RetryCount { get; set; }
        public string? Priority { get; set; }
        public string? CreatedAt { get; set; }
        public string? UpdatedAt { get; set; }
        public string? LastPrinterId { get; set; }
        public string? QueueClearedAt { get; set; }
    }

    private sealed class JobRow
    {
        public string? Uid { get; set; }
        public string? StoreId { get; set; }
        public string? PrinterId { get; set; }
        public string? LastPrinterId { get; set; }
        public string? RenderMode { get; set; }
        public string? RenderModeSource { get; set; }
        public string? ContentSnapshot { get; set; }
        public string? PrintIndex { get; set; }
        public string? Trigger { get; set; }
        public string? RetryCount { get; set; }
        public string? Priority { get; set; }
        public string? CreatedAt { get; set; }
        public string? UpdatedAt { get; set; }
    }

    private sealed class JobStateRow
    {
        public string? Status { get; set; }
        public string? RetryCount { get; set; }
    }
}
