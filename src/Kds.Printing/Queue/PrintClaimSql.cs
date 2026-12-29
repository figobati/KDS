namespace Kds.Printing.Queue;

using System.Globalization;

/// <summary>打印队列 SQL 方言（双引擎：SQLite 门店默认 / SQL Server 推荐）。</summary>
public enum PrintQueueDialect
{
    /// <summary>SQLite（时间列以 TEXT 存储，秒级精度 + 时区文本）。</summary>
    Sqlite = 0,

    /// <summary>SQL Server（<c>datetimeoffset</c>）。</summary>
    SqlServer = 1,
}

/// <summary>
/// 队列与执行的规格常量（设计 §8.1，写死值集中一处）。
/// <para>
/// <b>重试退避</b>：<see cref="RetryBackoffSeconds"/> 按 <c>RetryCount</c> 索引（0 = 从未失败，不退避，新单立即可领；
/// 1..5 = <c>[5s, 15s, 45s, 120s, 300s]</c>；<c>RetryCount</c> 达到 <see cref="MaxRetryCount"/> 即 <c>DeadLetter</c>）。
/// </para>
/// </summary>
public static class PrintQueueRules
{
    /// <summary>租约时长：claim 时 <c>LeaseUntil = now + 120s</c>。</summary>
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(120);

    /// <summary>后台 sweep 周期（过期租约回收 + Failed 退避到期/备打切换 → Pending）。</summary>
    public static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(15);

    /// <summary>备打切换最早时机：失败持续满 60s（<c>UpdatedAt &lt;= now - 60s</c>）。</summary>
    public static readonly TimeSpan FallbackDelay = TimeSpan.FromSeconds(60);

    /// <summary>历史任务保留期：<c>Success</c> / <c>Cancelled</c> 创建满 60 天清理。</summary>
    public static readonly TimeSpan RetentionAge = TimeSpan.FromDays(60);

    /// <summary>每日清理时刻（本地时间 03:30）。</summary>
    public static readonly TimeSpan RetentionLocalTime = new(3, 30, 0);

    /// <summary><c>RetryCount</c> 上限：达到 5 即 <c>DeadLetter</c>。</summary>
    public const int MaxRetryCount = 5;

    /// <summary>60 天清理单批上限（避免长事务）。</summary>
    public const int RetentionBatchSize = 500;

    /// <summary>重试退避秒数表（索引 = <c>RetryCount</c>，0 表示不退避）。</summary>
    public static IReadOnlyList<int> RetryBackoffSeconds { get; } = [0, 5, 15, 45, 120, 300];

    /// <summary>按 <c>RetryCount</c> 取退避时长（越界按表尾 300s）。</summary>
    /// <param name="retryCount">累计失败次数。</param>
    public static TimeSpan BackoffFor(int retryCount)
    {
        var index = retryCount < 0 ? 0 : Math.Min(retryCount, RetryBackoffSeconds.Count - 1);
        return TimeSpan.FromSeconds(RetryBackoffSeconds[index]);
    }

    /// <summary>写库时间统一秒级精度（设计 §8.1 / AGENTS.md：同一时间列禁止混用毫秒变体）。</summary>
    /// <param name="value">原始时刻。</param>
    public static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
        => new(value.Ticks - (value.Ticks % TimeSpan.TicksPerSecond), value.Offset);

    /// <summary>把库内文本按 roundtrip 解析为时刻（失败返回 null）。</summary>
    /// <param name="raw">库行文本。</param>
    public static DateTimeOffset? ParseTimestamp(string? raw)
        => DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value)
            ? value
            : null;
}

/// <summary>
/// 队列与执行的 SQL 文本（设计 §8.1：领单 / 租约回收 / 退避重试 / 备打切换 / 清空队列 / 回执 / 60 天清理）。
/// <para>
/// <b>两引擎</b>：需要时间算术的谓词按方言各写一份（SQLite 走 <c>datetime(col, '+N seconds')</c>，
/// SQL Server 走 <c>DATEADD(second, N, col)</c>）；其余语句两引擎同文。
/// </para>
/// <para>
/// <b>领单</b>：候选 <c>SELECT</c> 只是「快照式扫描」，真正的唯一胜负手是
/// <c>UPDATE PrintJob SET Status='Printing', LeaseUntil=@leaseUntil, UpdatedAt=@now WHERE Uid=@uid AND Status='Pending'</c>
/// （<c>affected == 1</c> 即领到）；并发下最多一条成功。
/// </para>
/// </summary>
public static class PrintClaimSql
{
    /// <summary>门店标识（<c>StoreConfig</c> 单行表；两引擎同文）。</summary>
    public const string ResolveStoreId = """
        SELECT MIN(StoreId) AS StoreId
        FROM StoreConfig
        WHERE IsDeleted = 0
        """;

    /// <summary>本店打印机配置（两引擎同文）。</summary>
    public const string LoadPrinters = """
        SELECT Uid AS Uid, StoreId AS StoreId, PrinterName AS PrinterName, ConnectionType AS ConnectionType,
               PrinterHost AS PrinterHost, PrinterPort AS PrinterPort, ExecutorTerminalId AS ExecutorTerminalId,
               FallbackPrinterId AS FallbackPrinterId, PaperWidth AS PaperWidth, RenderMode AS RenderMode,
               IsEnabled AS IsEnabled, QueueClearedAt AS QueueClearedAt, IsDeleted AS IsDeleted
        FROM PrinterConfig
        WHERE StoreId = @store
        """;

    /// <summary>读取单条任务渲染/执行所需字段（两引擎同文；<c>"Trigger"</c> 是两引擎保留字，加双引号）。</summary>
    public const string ReadJob = """
        SELECT Uid AS Uid, StoreId AS StoreId, PrinterId AS PrinterId, LastPrinterId AS LastPrinterId,
               RenderMode AS RenderMode, RenderModeSource AS RenderModeSource,
               ContentSnapshot AS ContentSnapshot, PrintIndex AS PrintIndex,
               "Trigger" AS Trigger, RetryCount AS RetryCount, Priority AS Priority,
               CreatedAt AS CreatedAt, UpdatedAt AS UpdatedAt
        FROM PrintJob
        WHERE Uid = @uid
        """;

    /// <summary>读取回执后的状态/重试次数（两引擎同文）。</summary>
    public const string ReadJobState = """
        SELECT Status AS Status, RetryCount AS RetryCount
        FROM PrintJob
        WHERE Uid = @uid
        """;

    /// <summary>应清理的历史任务条数（两引擎同文；测试/诊断用）。</summary>
    public const string CountRetentionCandidates = """
        SELECT COUNT(*) AS Value
        FROM PrintJob
        WHERE Status IN ('Success', 'Cancelled') AND CreatedAt < @cutoff
        """;

    /// <summary>清空队列就地作废（<c>CreatedAt &lt; QueueClearedAt</c> 的 <c>Pending</c>，两引擎同文）。</summary>
    public const string CancelByQueueClear = """
        UPDATE PrintJob
        SET Status = 'Cancelled', ErrorCode = 'QUEUE_CLEARED', UpdatedAt = @now
        WHERE Uid = @uid AND Status = 'Pending'
        """;

    /// <summary>成功回执（两引擎同文）：<c>Success</c> 写 <c>LastPrinterId = 实际执行者</c>。</summary>
    public const string MarkSuccess = """
        UPDATE PrintJob
        SET Status = 'Success', CompletedAt = @now, ErrorCode = NULL, ErrorMessage = NULL,
            ElapsedMs = @elapsedMs, LastPrinterId = @lastPrinterId, LeaseUntil = NULL, UpdatedAt = @now
        WHERE Uid = @uid AND Status = 'Printing'
        """;

    /// <summary>失败回执（两引擎同文）：<c>RetryCount+1</c>；达到上限 5 直接 <c>DeadLetter</c>。</summary>
    public const string MarkFailed = """
        UPDATE PrintJob
        SET Status = CASE WHEN RetryCount + 1 >= 5 THEN 'DeadLetter' ELSE 'Failed' END,
            RetryCount = RetryCount + 1,
            ErrorCode = @errorCode,
            ErrorMessage = @errorMessage,
            LeaseUntil = NULL,
            ElapsedMs = @elapsedMs,
            UpdatedAt = @now
        WHERE Uid = @uid AND Status = 'Printing'
        """;

    /// <summary>
    /// 领单候选（设计 §8.1）：本店 <c>Pending</c> 且 <c>ExecutorTerminalId IS NULL</c>（MasterDirect），
    /// 退避到期（<c>@now &gt;= UpdatedAt + Backoff(RetryCount)</c>），按 <c>Priority DESC, CreatedAt ASC, Uid ASC</c> 排序。
    /// <para>不清空队列过滤：<c>CreatedAt &lt; QueueClearedAt</c> 的候选留给 claim 循环就地 <c>Cancelled</c> 再取下一候选（B14）。</para>
    /// </summary>
    /// <param name="dialect">目标方言。</param>
    public static string SelectCandidates(PrintQueueDialect dialect)
        => SelectCandidatesCore(dialect, "j.ExecutorTerminalId IS NULL");

    /// <summary>
    /// 终端领取候选（设计 §9.5 E1）：本店 <c>Pending</c> 且 <c>ExecutorTerminalId = @terminalId</c>（TerminalDirect），
    /// 退避到期 + 排序口径同 <see cref="SelectCandidates"/>。
    /// </summary>
    /// <param name="dialect">目标方言。</param>
    public static string SelectCandidatesForTerminal(PrintQueueDialect dialect)
        => SelectCandidatesCore(dialect, "j.ExecutorTerminalId = @terminalId");

    private static string SelectCandidatesCore(PrintQueueDialect dialect, string executorPredicate) => dialect == PrintQueueDialect.Sqlite
        ? $"""
          SELECT j.Uid AS Uid, j.PrinterId AS PrinterId, j.RetryCount AS RetryCount, j.Priority AS Priority,
                 j.CreatedAt AS CreatedAt, j.UpdatedAt AS UpdatedAt, j.LastPrinterId AS LastPrinterId,
                 p.QueueClearedAt AS QueueClearedAt
          FROM PrintJob j
          LEFT JOIN PrinterConfig p ON p.Uid = j.PrinterId
          WHERE j.StoreId = @store
            AND j.Status = 'Pending'
            AND {executorPredicate}
            AND datetime(j.UpdatedAt, '+' || CASE j.RetryCount WHEN 1 THEN 5 WHEN 2 THEN 15 WHEN 3 THEN 45 WHEN 4 THEN 120 WHEN 5 THEN 300 ELSE 0 END || ' seconds') <= datetime(@now)
          ORDER BY j.Priority DESC, j.CreatedAt ASC, j.Uid ASC
          """
        : $"""
          SELECT j.Uid AS Uid, j.PrinterId AS PrinterId, j.RetryCount AS RetryCount, j.Priority AS Priority,
                 j.CreatedAt AS CreatedAt, j.UpdatedAt AS UpdatedAt, j.LastPrinterId AS LastPrinterId,
                 p.QueueClearedAt AS QueueClearedAt
          FROM PrintJob j
          LEFT JOIN PrinterConfig p ON p.Uid = j.PrinterId
          WHERE j.StoreId = @store
            AND j.Status = 'Pending'
            AND {executorPredicate}
            AND DATEADD(second, CASE j.RetryCount WHEN 1 THEN 5 WHEN 2 THEN 15 WHEN 3 THEN 45 WHEN 4 THEN 120 WHEN 5 THEN 300 ELSE 0 END, j.UpdatedAt) <= @now
          ORDER BY j.Priority DESC, j.CreatedAt ASC, j.Uid ASC
          """;

    /// <summary>
    /// 单条原子领单（两引擎同文）：<c>affected == 1</c> 即领到。
    /// <para>
    /// <paramref name="checkBusyKey"/> 为 true 时追加 <c>BusyKey</c> 串行化守卫：
    /// 同 <c>BusyKey</c>（同 IP:Port 或同设备）已有 <c>Printing</c> 任务 → 该 UPDATE 命中 0 行（最多 1 条 Printing）。
    /// </para>
    /// </summary>
    /// <param name="dialect">目标方言（本语句两引擎同文，保留参数以便统一签名）。</param>
    /// <param name="checkBusyKey">是否附加 BusyKey 串行化守卫。</param>
    public static string Claim(PrintQueueDialect dialect, bool checkBusyKey)
    {
        _ = dialect;
        const string head = """
            UPDATE PrintJob
            SET Status = 'Printing', LeaseUntil = @leaseUntil, UpdatedAt = @now
            WHERE Uid = @uid AND Status = 'Pending'
            """;
        const string busy = """
              AND NOT EXISTS (
                  SELECT 1 FROM PrintJob b
                  WHERE b.Status = 'Printing' AND b.PrinterId IN @busyPrinters)
            """;
        return checkBusyKey ? head + "\n" + busy : head;
    }

    /// <summary>租约过期回收（§8.1 sweep）：<c>Printing AND LeaseUntil &lt; now</c> → <c>RetryCount+1</c>、<c>LEASE_EXPIRED</c>、<c>LeaseUntil=NULL</c>。</summary>
    /// <param name="dialect">目标方言。</param>
    public static string RecoverExpiredLeases(PrintQueueDialect dialect) => dialect == PrintQueueDialect.Sqlite
        ? """
          UPDATE PrintJob
          SET RetryCount = RetryCount + 1,
              Status = CASE WHEN RetryCount + 1 >= 5 THEN 'DeadLetter' ELSE 'Failed' END,
              ErrorCode = 'LEASE_EXPIRED',
              LeaseUntil = NULL,
              UpdatedAt = @now
          WHERE Status = 'Printing' AND LeaseUntil IS NOT NULL AND datetime(LeaseUntil) < datetime(@now)
          """
        : """
          UPDATE PrintJob
          SET RetryCount = RetryCount + 1,
              Status = CASE WHEN RetryCount + 1 >= 5 THEN 'DeadLetter' ELSE 'Failed' END,
              ErrorCode = 'LEASE_EXPIRED',
              LeaseUntil = NULL,
              UpdatedAt = @now
          WHERE Status = 'Printing' AND LeaseUntil IS NOT NULL AND LeaseUntil < @now
          """;

    /// <summary>
    /// 备打切换（§8.1）：<c>Failed</c> 且 <c>RetryCount&gt;=1</c> 且 <c>UpdatedAt &lt;= now-60s</c> 且
    /// 备打配置非空且启用未删 → <c>LastPrinterId = FallbackPrinterId</c>（<c>PrinterId</c> 不动）、<c>Status='Pending'</c>、
    /// <c>UpdatedAt=now</c>；已在备打上（<c>LastPrinterId</c> 已有值）不再切换（备打也失败走正常重试至 <c>DeadLetter</c>）。
    /// </summary>
    /// <param name="dialect">目标方言。</param>
    public static string SwitchToFallback(PrintQueueDialect dialect)
    {
        const string head = """
            UPDATE PrintJob
            SET LastPrinterId = (SELECT p.FallbackPrinterId FROM PrinterConfig p WHERE p.Uid = PrintJob.PrinterId),
                Status = 'Pending',
                UpdatedAt = @now
            WHERE Status = 'Failed' AND RetryCount >= 1
              AND (LastPrinterId IS NULL OR LastPrinterId = PrinterId)
            """;
        const string fallbackExists = """
              AND EXISTS (
                  SELECT 1 FROM PrinterConfig p
                  WHERE p.Uid = PrintJob.PrinterId
                    AND p.FallbackPrinterId IS NOT NULL
                    AND EXISTS (
                        SELECT 1 FROM PrinterConfig f
                        WHERE f.Uid = p.FallbackPrinterId AND f.IsEnabled = 1 AND f.IsDeleted = 0))
            """;
        return dialect == PrintQueueDialect.Sqlite
            ? head + "\n  AND datetime(UpdatedAt) <= datetime(@cutoff)\n" + fallbackExists
            : head + "\n  AND UpdatedAt <= @cutoff\n" + fallbackExists;
    }

    /// <summary>
    /// 重试退避到期：<c>Failed</c> 且 <c>RetryCount &lt; 5</c> 且 <c>UpdatedAt + Backoff(RetryCount) &lt;= now</c> → <c>Pending</c>。
    /// <para><c>UpdatedAt</c> <b>不改</b>：保留失败时刻作为退避基准，领单 SQL 的同一条退避谓词在 promote 后立即放行（不会二次等待）。</para>
    /// </summary>
    /// <param name="dialect">目标方言。</param>
    public static string PromoteRetryableFailed(PrintQueueDialect dialect) => dialect == PrintQueueDialect.Sqlite
        ? """
          UPDATE PrintJob
          SET Status = 'Pending'
          WHERE Status = 'Failed' AND RetryCount < 5
            AND datetime(UpdatedAt, '+' || CASE RetryCount WHEN 1 THEN 5 WHEN 2 THEN 15 WHEN 3 THEN 45 WHEN 4 THEN 120 ELSE 0 END || ' seconds') <= datetime(@now)
          """
        : """
          UPDATE PrintJob
          SET Status = 'Pending'
          WHERE Status = 'Failed' AND RetryCount < 5
            AND DATEADD(second, CASE RetryCount WHEN 1 THEN 5 WHEN 2 THEN 15 WHEN 3 THEN 45 WHEN 4 THEN 120 ELSE 0 END, UpdatedAt) <= @now
          """;

    /// <summary>
    /// 60 天清理（§8.1）：仅 <c>Success</c> / <c>Cancelled</c> 且 <c>CreatedAt &lt; cutoff</c>，单批 ≤500 行
    /// （<c>Failed</c> / <c>DeadLetter</c> 不自动删）。SQLite 走 <c>IN (SELECT … LIMIT 500)</c>，SQL Server 走 <c>DELETE TOP (500)</c>。
    /// </summary>
    /// <param name="dialect">目标方言。</param>
    public static string DeleteExpired(PrintQueueDialect dialect) => dialect == PrintQueueDialect.Sqlite
        ? """
          DELETE FROM PrintJob
          WHERE Uid IN (
              SELECT Uid FROM PrintJob
              WHERE Status IN ('Success', 'Cancelled') AND datetime(CreatedAt) < datetime(@cutoff)
              ORDER BY CreatedAt ASC
              LIMIT @batchSize)
          """
        : """
          DELETE TOP (@batchSize) FROM PrintJob
          WHERE Status IN ('Success', 'Cancelled') AND CreatedAt < @cutoff
          """;
}
