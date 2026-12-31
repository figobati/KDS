namespace Kds.Api.Tests;

using Kds.Api.Contracts;
using Kds.Api.Routing;
using Kds.Api.Services;
using Kds.Api.Snapshot;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// 路由自检自动运行 + 留痕 + 概览第 6 型（方案 <c>docs/Design/stage-no-station-degradation.md</c>
/// §3 D3、§4.6、§4.7、§6 B11/B15/B16、§9.4/§9.5）：
/// <list type="bullet">
/// <item>启动钩子自动跑 1 次并写 <c>OperationLog(Action="RoutingSelfCheck", Remark="startup")</c>；</item>
/// <item>配置投影重载后后台服务 debounce 1.5s 合并跑 1 次（<c>Remark="config"</c>），同 <c>(E,W,I)</c> 不新增行；</item>
/// <item>自检失败只 <c>LogWarning</c> 不抛出（B15）；</item>
/// <item><c>GET /api/Admin/Overview</c> 的 <c>Alerts[]</c> 第 6 型 <c>RoutingSelfCheckErrors</c> 与自检一致，无快照时 0 且不触发重建；</item>
/// <item><c>GET /api/Admin/Logs?kind=Operation&amp;action=RoutingSelfCheck</c> 筛得到。</item>
/// </list>
/// </summary>
public sealed class RoutingSelfCheckAutoRunTests
{
    private const string SelfCheckPath = "/api/Admin/Routing/SelfCheck";
    private const string OverviewPath = "/api/Admin/Overview";

    [Fact]
    public async Task Startup_auto_run_writes_one_RoutingSelfCheck_OperationLog()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var logs = await LoadRoutingLogsAsync(host);
        var row = Assert.Single(logs);

        var envelope = await host.GetAsync<RoutingSelfCheckEnvelope>(SelfCheckPath);
        var summary = envelope.Item.Summary;

        Assert.Equal("RoutingSelfCheck", row.Action);
        Assert.Equal("System", row.OperatorName);
        Assert.Null(row.TerminalId);
        Assert.Null(row.OrderId);
        Assert.Null(row.DetailId);
        Assert.False(row.IsUndoable);
        Assert.Equal("startup", row.Remark);
        Assert.Contains(row.Result, new[] { "Success", "Rejected" });
        Assert.Equal(summary.Errors > 0 ? "Rejected" : "Success", row.Result);
        Assert.Equal($"E:{summary.Errors};W:{summary.Warnings};I:{summary.Infos}", row.AfterState);
        Assert.True(row.AfterState!.Length <= 200);
        Assert.NotNull(row.BusinessDate);
        Assert.Equal(row.OccurredAt, row.CreatedAt);
        Assert.Equal(0, row.OccurredAt.Ticks % TimeSpan.TicksPerSecond);
    }

    [Fact]
    public async Task Config_reload_debounce_writes_config_row_once_and_dedupes_same_triple()
    {
        await using var host = await KdsApiTestHost.StartAsync(runRoutingSelfCheckWatch: true);
        var startup = Assert.Single(await LoadRoutingLogsAsync(host));
        Assert.Equal("startup", startup.Remark);
        var startupAfterState = startup.AfterState!;

        // 没有配置变化：后台服务不产生新行（启动加载本身不触发 config 运行）
        await Task.Delay(2200);
        Assert.Single(await LoadRoutingLogsAsync(host));

        // 改坏档口（软删全部档口）+ 连续多次重载 → debounce 合并成 1 次 config 运行
        await using (var db = host.CreateDbContext())
        {
            await db.Stations.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsDeleted, true));
        }

        await RoutingTestSupport.ReloadSnapshotAsync(host);
        await RoutingTestSupport.ReloadSnapshotAsync(host);
        await RoutingTestSupport.ReloadSnapshotAsync(host);

        var configRow = await WaitForRoutingLogAsync(host, row => row.Remark == "config", TimeSpan.FromSeconds(25));
        Assert.NotNull(configRow);

        var afterBreak = await LoadRoutingLogsAsync(host);
        Assert.Equal(2, afterBreak.Count);
        Assert.Single(afterBreak, row => row.Remark == "config");
        Assert.NotEqual(startupAfterState, configRow!.AfterState);
        Assert.True(ParseErrors(configRow.AfterState!) > 0, $"改坏档口后仍应有 Error：config={configRow.AfterState}");

        // 与实时自检汇总一致（CacheRevision 未再变 → 读同一份快照）
        var envelope = await host.GetAsync<RoutingSelfCheckEnvelope>(SelfCheckPath);
        var summary = envelope.Item.Summary;
        Assert.Equal($"E:{summary.Errors};W:{summary.Warnings};I:{summary.Infos}", configRow.AfterState);
        Assert.Equal(summary.Errors > 0 ? "Rejected" : "Success", configRow.Result);
        Assert.Contains(summary.ByCode, code => code.Code == "STAGE_NO_STATION" && code.Level == "Error" && code.Count > 0);
        Assert.Equal(summary.Errors, ParseErrors(configRow.AfterState!));

        // 同配置再重载：三元组 (E,W,I) 相同 → 不新增行（B16）
        await RoutingTestSupport.ReloadSnapshotAsync(host);
        await Task.Delay(2600);
        Assert.Equal(2, (await LoadRoutingLogsAsync(host)).Count);
    }

    [Fact]
    public async Task Self_check_run_failure_only_warns_and_does_not_throw()
    {
        var runner = new RoutingSelfCheckRunner(
            new ThrowingScopeFactory(),
            TimeProvider.System,
            NullLogger<RoutingSelfCheckRunner>.Instance);

        var response = await runner.RunAsync(RoutingSelfCheckRunner.RemarkStartup);

        Assert.Null(response);
        Assert.Null(runner.LastRecordedAfterState);
    }

    [Fact]
    public async Task Overview_last_alert_is_RoutingSelfCheckErrors_matching_selfcheck_summary()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var dto = await host.GetAsync<OverviewDto>(OverviewPath);

        Assert.Equal(6, dto.Alerts.Count);
        Assert.Equal(
            ["CrossDayOpen", "SoldOutPending", "PrintBacklog", "ArchiveFailed", "OutboxDeadLetter", "RoutingSelfCheckErrors"],
            dto.Alerts.Select(alert => alert.Type).ToArray());

        var envelope = await host.GetAsync<RoutingSelfCheckEnvelope>(SelfCheckPath);
        Assert.Equal(envelope.Item.Summary.Errors, dto.Alerts[^1].Count);
    }

    [Fact]
    public async Task Overview_without_routing_snapshot_reports_zero_and_does_not_rebuild()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await using var db = host.CreateDbContext();
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        var scopeFactory = host.Services.GetRequiredService<IServiceScopeFactory>();

        // 未建过快照的 RoutingCache 实例（Current == null）
        var coldCache = new RoutingCache(scopeFactory, snapshot, TimeProvider.System);
        Assert.Null(coldCache.Current);
        Assert.Equal(0, coldCache.BuildCount);

        var service = new AdminOverviewService(db, snapshot, coldCache);
        var outcome = await service.GetOverviewAsync("today", null, DateTimeOffset.Now);

        Assert.True(outcome.IsSuccess, outcome.Error?.ErrorCode);
        var last = outcome.Value!.Alerts[^1];
        Assert.Equal("RoutingSelfCheckErrors", last.Type);
        Assert.Equal(0, last.Count);
        // 概览请求不得现场触发路由快照全量重建
        Assert.Null(coldCache.Current);
        Assert.Equal(0, coldCache.BuildCount);
    }

    [Fact]
    public async Task AdminLogs_filter_by_action_RoutingSelfCheck_returns_startup_row()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var logs = await host.GetAsync<AdminLogsResponse<AdminOperationLogDto>>(
            "/api/Admin/Logs?kind=Operation&action=RoutingSelfCheck");

        Assert.Equal("OK", logs.ErrorCode);
        Assert.True(logs.Total >= 1);
        Assert.Contains(
            logs.Items,
            item => item.Action == "RoutingSelfCheck" && item.Remark == "startup" && item.OperatorName == "System");
    }

    private static async Task<List<OperationLog>> LoadRoutingLogsAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        // SQLite 不支持 ORDER BY DateTimeOffset（EF Core 翻译限制）→ 取回后在内存排序
        var rows = await db.OperationLogs
            .AsNoTracking()
            .Where(log => log.Action == "RoutingSelfCheck")
            .ToListAsync();
        return rows
            .OrderBy(log => log.CreatedAt)
            .ThenBy(log => log.Uid)
            .ToList();
    }

    private static async Task<OperationLog?> WaitForRoutingLogAsync(
        KdsApiTestHost host,
        Func<OperationLog, bool> predicate,
        TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var logs = await LoadRoutingLogsAsync(host);
            var match = logs.FirstOrDefault(predicate);
            if (match is not null)
            {
                return match;
            }

            await Task.Delay(150);
        }

        return null;
    }

    /// <summary>解析 <c>AfterState = "E:{e};W:{w};I:{i}"</c> 的 E 值。</summary>
    private static int ParseErrors(string afterState)
    {
        var first = afterState.Split(';')[0];
        Assert.StartsWith("E:", first);
        return int.Parse(first[2..], System.Globalization.CultureInfo.InvariantCulture);
    }

    private sealed class ThrowingScopeFactory : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => throw new InvalidOperationException("DB down (B15 simulated)");
    }
}
