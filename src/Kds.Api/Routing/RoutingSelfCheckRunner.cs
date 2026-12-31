namespace Kds.Api.Routing;

using Kds.Api.Configuration;
using Kds.Api.Contracts;
using Kds.Core;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>
/// 路由自检自动运行 + 留痕（方案 <c>docs/Design/stage-no-station-degradation.md</c> §3 D3 / §4.6 / §6 B15、B16）：
/// 跑一次 <see cref="RoutingSelfCheckService"/> → 写 1 行 <c>OperationLog(Action="RoutingSelfCheck")</c>，形状照抄 I18nSelfCheck。
/// </summary>
/// <remarks>
/// <para>
/// <b>留痕</b>：<c>Action="RoutingSelfCheck"</c> / <c>OperatorName="System"</c> / <c>TerminalId·OrderId·DetailId=null</c> /
/// <c>Result = Errors &gt; 0 ? "Rejected" : "Success"</c>（只用既有 2 值）/ <c>Remark = "startup"|"config"</c> /
/// <c>AfterState = "E:{e};W:{w};I:{i}"</c>（≤ 200 字符）/ <c>IsUndoable=false</c>。
/// </para>
/// <para>
/// <b>去重</b>：与上一次已记录运行的 <c>(E,W,I)</c>（即 <c>AfterState</c>）相同 → 不写新行（首次必写）；
/// <c>ILogger</c> 仍每次留一条（有 Error 打 Error，否则 Information）。
/// </para>
/// <para>
/// <b>失败隔离</b>（B15）：读快照 / 写库任何异常只 <c>LogWarning</c>，绝不抛出——调用方（启动钩子 / 后台服务）都不会被带崩。
/// 单例：<c>_lastRecordedAfterState</c> 跨运行保持，并发触发由信号量串行。
/// </para>
/// </remarks>
public sealed class RoutingSelfCheckRunner
{
    /// <summary><c>OperationLog.Action</c> 值（新 Action，AdminLogsService 白名单只增这一项）。</summary>
    public const string ActionName = "RoutingSelfCheck";

    /// <summary><c>OperationLog.OperatorName</c> 值。</summary>
    public const string OperatorName = "System";

    /// <summary><c>OperationLog.Remark</c>：启动完成后首次运行。</summary>
    public const string RemarkStartup = "startup";

    /// <summary><c>OperationLog.Remark</c>：配置投影重载后（debounce 合并）运行。</summary>
    public const string RemarkConfig = "config";

    /// <summary><c>OperationLog.Result</c>：自检有 Error。</summary>
    public const string ResultRejected = "Rejected";

    /// <summary><c>OperationLog.Result</c>：自检无 Error。</summary>
    public const string ResultSuccess = "Success";

    /// <summary><c>AfterState</c> 上限（列契约 ≤ 200 字符）。</summary>
    public const int MaxAfterStateLength = 200;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _clock;
    private readonly ILogger<RoutingSelfCheckRunner> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string? _lastRecordedAfterState;

    /// <summary>构造单例运行器。</summary>
    /// <param name="scopeFactory">DI scope 工厂（每次运行自建 scope：RoutingSelfCheckService / KdsDbContext 都是 scoped）。</param>
    /// <param name="clock">Master 时钟（<c>BusinessDate</c> / <c>OccurredAt</c> / <c>CreatedAt</c> 基准）。</param>
    /// <param name="logger">日志（每次运行留一条；失败只 Warning）。</param>
    public RoutingSelfCheckRunner(
        IServiceScopeFactory scopeFactory,
        TimeProvider clock,
        ILogger<RoutingSelfCheckRunner> logger)
    {
        _scopeFactory = scopeFactory;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>上一次已写入 <c>OperationLog</c> 的 <c>AfterState</c>（去重判据；测试可读）。</summary>
    public string? LastRecordedAfterState => Volatile.Read(ref _lastRecordedAfterState);

    /// <summary>构造 <c>AfterState</c>（<c>E:{e};W:{w};I:{i}</c>，≤ 200 字符）。</summary>
    /// <param name="summary">自检汇总。</param>
    /// <returns>状态摘要。</returns>
    public static string FormatAfterState(RoutingSelfCheckSummaryDto summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        var value = $"E:{summary.Errors};W:{summary.Warnings};I:{summary.Infos}";
        return value.Length <= MaxAfterStateLength ? value : value[..MaxAfterStateLength];
    }

    /// <summary>按汇总解析 <c>OperationLog.Result</c>（只用既有 2 值）。</summary>
    /// <param name="summary">自检汇总。</param>
    /// <returns><c>Rejected</c>（Errors &gt; 0）或 <c>Success</c>。</returns>
    public static string ResolveResult(RoutingSelfCheckSummaryDto summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        return summary.Errors > 0 ? ResultRejected : ResultSuccess;
    }

    /// <summary>
    /// 自动跑一次路由自检并留痕：异常只 <c>LogWarning</c>、绝不抛出；<c>(E,W,I)</c> 与上次已记录相同则不写新行。
    /// </summary>
    /// <param name="remark">来源：<c>startup</c>（启动）| <c>config</c>（配置重载后）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>自检响应；运行失败（异常）返回 <see langword="null"/>。</returns>
    public async Task<RoutingSelfCheckResponse?> RunAsync(string remark, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<RoutingSelfCheckService>();
                var response = await service.GetSelfCheckAsync(cancellationToken).ConfigureAwait(false);
                var summary = response.Summary;
                var result = ResolveResult(summary);
                var afterState = FormatAfterState(summary);

                // 每次运行都在 ILogger 留一条（去重只针对 OperationLog，B16）
                if (summary.Errors > 0)
                {
                    _logger.LogError(
                        "路由自检（{Remark}）：Errors={Errors} Warnings={Warnings} Infos={Infos}",
                        remark,
                        summary.Errors,
                        summary.Warnings,
                        summary.Infos);
                }
                else
                {
                    _logger.LogInformation(
                        "路由自检（{Remark}）：Errors={Errors} Warnings={Warnings} Infos={Infos}",
                        remark,
                        summary.Errors,
                        summary.Warnings,
                        summary.Infos);
                }

                if (!string.Equals(Volatile.Read(ref _lastRecordedAfterState), afterState, StringComparison.Ordinal))
                {
                    var runAt = TruncateToSeconds(_clock.GetLocalNow());
                    if (await TryWriteOperationLogAsync(
                            scope.ServiceProvider,
                            remark,
                            result,
                            afterState,
                            runAt,
                            cancellationToken).ConfigureAwait(false))
                    {
                        Volatile.Write(ref _lastRecordedAfterState, afterState);
                    }
                }

                return response;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogWarning(exception, "路由自检自动运行失败（{Remark}，不影响主流程）", remark);
                return null;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> TryWriteOperationLogAsync(
        IServiceProvider services,
        string remark,
        string result,
        string afterState,
        DateTimeOffset runAt,
        CancellationToken cancellationToken)
    {
        try
        {
            var db = services.GetRequiredService<KdsDbContext>();
            var options = services.GetRequiredService<KdsApiOptions>();
            var store = await db.StoreConfigs
                .AsNoTracking()
                .OrderBy(config => config.Uid)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            var storeId = store?.StoreId ?? options.StoreId;
            DateOnly? businessDate = store is null
                ? null
                : BusinessDay.BusinessDateOf(runAt, store.BusinessDayStartHour);

            db.OperationLogs.Add(new OperationLog
            {
                Uid = Guid.NewGuid(),
                StoreId = storeId,
                TerminalId = null,
                OrderId = null,
                DetailId = null,
                OperatorName = OperatorName,
                Action = ActionName,
                IsUndoable = false,
                Result = result,
                Remark = remark,
                AfterState = afterState,
                BusinessDate = businessDate,
                OccurredAt = runAt,
                CreatedAt = runAt,
            });
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "路由自检 OperationLog 写入失败（不影响主流程）");
            return false;
        }
    }

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(value.Offset);
    }
}
