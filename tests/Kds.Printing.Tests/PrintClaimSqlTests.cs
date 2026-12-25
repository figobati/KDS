namespace Kds.Printing.Tests;

using Kds.Printing.Queue;
using Xunit;

/// <summary>
/// <see cref="PrintClaimSql"/> 两引擎 SQL 形态单测（设计 §8.1；SQLite 默认 / SQL Server 推荐）：
/// 方言差异只有时间算术与安全分批删除，其余口径一致（状态字面量 / 条件 UPDATE 唯一胜负手 / BusyKey 守卫）。
/// </summary>
public sealed class PrintClaimSqlTests
{
    [Fact]
    public void Select_candidates_uses_dialect_specific_backoff_and_common_filters()
    {
        var sqlite = PrintClaimSql.SelectCandidates(PrintQueueDialect.Sqlite);
        var sqlServer = PrintClaimSql.SelectCandidates(PrintQueueDialect.SqlServer);

        // 共有口径：本店 / Pending / ExecutorTerminalId IS NULL / 排序三键 / 清空队列带来的 QueueClearedAt
        foreach (var sql in new[] { sqlite, sqlServer })
        {
            Assert.Contains("j.StoreId = @store", sql);
            Assert.Contains("j.Status = 'Pending'", sql);
            Assert.Contains("j.ExecutorTerminalId IS NULL", sql);
            Assert.Contains("ORDER BY j.Priority DESC, j.CreatedAt ASC, j.Uid ASC", sql);
            Assert.Contains("p.QueueClearedAt AS QueueClearedAt", sql);
            Assert.Contains("LEFT JOIN PrinterConfig p ON p.Uid = j.PrinterId", sql);
            // 退避表 [5,15,45,120,300]
            Assert.Contains("WHEN 1 THEN 5 WHEN 2 THEN 15 WHEN 3 THEN 45 WHEN 4 THEN 120 WHEN 5 THEN 300", sql);
            Assert.DoesNotContain("LIMIT", sql, StringComparison.OrdinalIgnoreCase);   // LIMIT 在代码里
        }

        // 方言差异
        Assert.Contains("datetime(j.UpdatedAt", sqlite);
        Assert.DoesNotContain("DATEADD", sqlite);
        Assert.Contains("DATEADD(second,", sqlServer);
        Assert.DoesNotContain("datetime(", sqlServer);
    }

    [Fact]
    public void Claim_is_conditional_update_with_optional_busy_key_guard()
    {
        var plain = PrintClaimSql.Claim(PrintQueueDialect.Sqlite, checkBusyKey: false);
        Assert.Contains("UPDATE PrintJob", plain);
        Assert.Contains("SET Status = 'Printing', LeaseUntil = @leaseUntil, UpdatedAt = @now", plain);
        Assert.Contains("WHERE Uid = @uid AND Status = 'Pending'", plain);
        Assert.DoesNotContain("NOT EXISTS", plain);

        foreach (var dialect in new[] { PrintQueueDialect.Sqlite, PrintQueueDialect.SqlServer })
        {
            var guarded = PrintClaimSql.Claim(dialect, checkBusyKey: true);
            Assert.Contains("Status = 'Printing'", guarded);
            Assert.Contains("NOT EXISTS", guarded);
            Assert.Contains("b.Status = 'Printing' AND b.PrinterId IN @busyPrinters", guarded);
        }
    }

    [Fact]
    public void Recovery_fallback_promotion_and_delete_differ_only_where_arithmetic_or_limit_needs_it()
    {
        // 租约回收：条件 Printing + LeaseUntil 过期；状态 DeadLetter 阈值 5；错误码 LEASE_EXPIRED
        var recoverSqlite = PrintClaimSql.RecoverExpiredLeases(PrintQueueDialect.Sqlite);
        var recoverSqlServer = PrintClaimSql.RecoverExpiredLeases(PrintQueueDialect.SqlServer);
        foreach (var sql in new[] { recoverSqlite, recoverSqlServer })
        {
            Assert.Contains("Status = CASE WHEN RetryCount + 1 >= 5 THEN 'DeadLetter' ELSE 'Failed' END", sql);
            Assert.Contains("ErrorCode = 'LEASE_EXPIRED'", sql);
            Assert.Contains("LeaseUntil = NULL", sql);
            Assert.Contains("WHERE Status = 'Printing' AND LeaseUntil IS NOT NULL", sql);
        }

        Assert.Contains("datetime(LeaseUntil) < datetime(@now)", recoverSqlite);
        Assert.Contains("LeaseUntil < @now", recoverSqlServer);

        // 备打切换：LastPrinterId=FallbackPrinterId（PrinterId 不动）+ Pending + UpdatedAt=now + 备打可用 + 不重复切
        var fallbackSqlite = PrintClaimSql.SwitchToFallback(PrintQueueDialect.Sqlite);
        var fallbackSqlServer = PrintClaimSql.SwitchToFallback(PrintQueueDialect.SqlServer);
        foreach (var sql in new[] { fallbackSqlite, fallbackSqlServer })
        {
            Assert.Contains("LastPrinterId = (SELECT p.FallbackPrinterId FROM PrinterConfig p WHERE p.Uid = PrintJob.PrinterId)", sql);
            Assert.Contains("Status = 'Pending'", sql);
            Assert.Contains("(LastPrinterId IS NULL OR LastPrinterId = PrinterId)", sql);
            Assert.Contains("f.IsEnabled = 1 AND f.IsDeleted = 0", sql);
            Assert.Contains("RetryCount >= 1", sql);
        }

        Assert.Contains("datetime(UpdatedAt) <= datetime(@cutoff)", fallbackSqlite);
        Assert.Contains("UpdatedAt <= @cutoff", fallbackSqlServer);

        // 退避提升：只改 Status，不改 UpdatedAt（保留失败时刻，避免二次等待）
        var promoteSqlite = PrintClaimSql.PromoteRetryableFailed(PrintQueueDialect.Sqlite);
        var promoteSqlServer = PrintClaimSql.PromoteRetryableFailed(PrintQueueDialect.SqlServer);
        foreach (var sql in new[] { promoteSqlite, promoteSqlServer })
        {
            Assert.Contains("SET Status = 'Pending'", sql);
            Assert.Contains("WHERE Status = 'Failed' AND RetryCount < 5", sql);
            Assert.DoesNotContain("UpdatedAt =", sql);
        }

        Assert.Contains("datetime(UpdatedAt", promoteSqlite);
        Assert.Contains("DATEADD(second,", promoteSqlServer);

        // 60 天清理：仅 Success/Cancelled；分批 500
        var deleteSqlite = PrintClaimSql.DeleteExpired(PrintQueueDialect.Sqlite);
        var deleteSqlServer = PrintClaimSql.DeleteExpired(PrintQueueDialect.SqlServer);
        Assert.Contains("Status IN ('Success', 'Cancelled')", deleteSqlite);
        Assert.Contains("LIMIT @batchSize", deleteSqlite);
        Assert.Contains("Status IN ('Success', 'Cancelled')", deleteSqlServer);
        Assert.Contains("DELETE TOP (@batchSize)", deleteSqlServer);
        Assert.DoesNotContain("Failed", deleteSqlite);
        Assert.DoesNotContain("DeadLetter", deleteSqlServer);
    }

    [Fact]
    public void Queue_clear_and_success_failed_receipts_share_one_text_across_dialects()
    {
        Assert.Contains("SET Status = 'Cancelled', ErrorCode = 'QUEUE_CLEARED', UpdatedAt = @now", PrintClaimSql.CancelByQueueClear);
        Assert.Contains("WHERE Uid = @uid AND Status = 'Pending'", PrintClaimSql.CancelByQueueClear);

        Assert.Contains("SET Status = 'Success', CompletedAt = @now, ErrorCode = NULL, ErrorMessage = NULL", PrintClaimSql.MarkSuccess);
        Assert.Contains("ElapsedMs = @elapsedMs, LastPrinterId = @lastPrinterId, LeaseUntil = NULL, UpdatedAt = @now", PrintClaimSql.MarkSuccess);
        Assert.Contains("WHERE Uid = @uid AND Status = 'Printing'", PrintClaimSql.MarkSuccess);

        Assert.Contains("Status = CASE WHEN RetryCount + 1 >= 5 THEN 'DeadLetter' ELSE 'Failed' END", PrintClaimSql.MarkFailed);
        Assert.Contains("RetryCount = RetryCount + 1", PrintClaimSql.MarkFailed);
        Assert.Contains("LeaseUntil = NULL", PrintClaimSql.MarkFailed);
        Assert.Contains("WHERE Uid = @uid AND Status = 'Printing'", PrintClaimSql.MarkFailed);
    }

    [Fact]
    public void Busy_key_rules_match_design()
    {
        var uid = Guid.Parse("11111111-1111-1111-1111-111111111111");
        Assert.Equal("NET:192.168.1.50:9100", PrintQueuePrinter.BuildBusyKey("Network", "192.168.1.50", 9100, uid));
        Assert.Equal($"DEV:{uid}", PrintQueuePrinter.BuildBusyKey("Usb", null, 9100, uid));
        Assert.Equal($"DEV:{uid}", PrintQueuePrinter.BuildBusyKey("Bluetooth", null, 9100, uid));

        var printer = new PrintQueuePrinter { Uid = uid, ConnectionType = "Network", PrinterHost = "10.0.0.5", PrinterPort = null };
        Assert.Equal("NET:10.0.0.5:9100", printer.BusyKey);      // 端口空按 9100
        Assert.Equal(9100, printer.EffectivePort);
        Assert.True(printer.IsAvailable);
        Assert.False((printer with { IsEnabled = false }).IsAvailable);
        Assert.False((printer with { IsDeleted = true }).IsAvailable);
    }
}
