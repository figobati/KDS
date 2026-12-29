namespace Kds.Api.Health;

using Kds.Api.Archive;
using Kds.Api.Contracts;
using Kds.Api.CrossDay;
using Kds.Api.Maintenance;
using Kds.Infrastructure.Voice;

/// <summary>
/// 统一健康检查聚合器（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §8.1–§8.3 / §14 卡4）：
/// 统一健康检查的**唯一实现**——<c>GET /api/Admin/Health/SelfCheck</c> 与诊断包 <c>health.json</c> 同源产出。
/// </summary>
/// <remarks>
/// <para>
/// 本期接入既有 5 类（顺序固定，见 <see cref="CategoryOrder"/> 前 5 位）：
/// <list type="number">
/// <item><description><c>Voice</c> → <see cref="VoiceSelfCheckService"/></description></item>
/// <item><description><c>Archive</c> → <see cref="ArchiveSelfCheckService"/></description></item>
/// <item><description><c>Logs</c> → <see cref="MaintenanceSelfCheckService.CheckLogsAsync"/></description></item>
/// <item><description><c>Database</c> → <see cref="MaintenanceSelfCheckService.CheckDatabaseAsync"/></description></item>
/// <item><description><c>CrossDay</c> → <see cref="CrossDayScanService.CheckSelfCheckAsync"/></description></item>
/// </list>
/// Routing / Printing / I18n 三类由后续卡接入，本卡不新增类别。
/// </para>
/// <para>
/// 每类独立 try-catch：某类服务抛异常（非取消）→ 该类只出 1 条
/// <c>{Code: "&lt;X&gt;SelfCheckFailed", Level: "Error", Category: 该类, Detail: 异常消息}</c>，
/// 不拖垮其它类；既有 5 类的 Code / Level / Detail 由各 <c>*SelfCheckService</c> 原样给出。
/// </para>
/// </remarks>
public sealed class HealthSelfCheckAggregator
{
    /// <summary>
    /// 类别输出顺序（§8.1，**只增不改顺序**；本期只含既有 5 类）。
    /// </summary>
    public static readonly string[] CategoryOrder =
    [
        HealthCategoryNames.Voice,
        HealthCategoryNames.Archive,
        HealthCategoryNames.Logs,
        HealthCategoryNames.Database,
        HealthCategoryNames.CrossDay,
    ];

    private readonly VoiceSelfCheckService _voiceSelfCheck;
    private readonly ArchiveSelfCheckService _archiveSelfCheck;
    private readonly MaintenanceSelfCheckService _maintenanceSelfCheck;
    private readonly CrossDayScanService _crossDayScan;
    private readonly TimeProvider _clock;

    /// <summary>构造（scoped，与请求同 <c>KdsDbContext</c> 及各 <c>*SelfCheckService</c>；设计 §8.2）。</summary>
    /// <param name="voiceSelfCheck">Voice 类自检。</param>
    /// <param name="archiveSelfCheck">Archive 类自检。</param>
    /// <param name="maintenanceSelfCheck">Logs / Database 类自检。</param>
    /// <param name="crossDayScan">CrossDay 类自检。</param>
    /// <param name="clock">Master 时钟（<c>CheckedAt</c> = 本地时间带时区）。</param>
    public HealthSelfCheckAggregator(
        VoiceSelfCheckService voiceSelfCheck,
        ArchiveSelfCheckService archiveSelfCheck,
        MaintenanceSelfCheckService maintenanceSelfCheck,
        CrossDayScanService crossDayScan,
        TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(voiceSelfCheck);
        ArgumentNullException.ThrowIfNull(archiveSelfCheck);
        ArgumentNullException.ThrowIfNull(maintenanceSelfCheck);
        ArgumentNullException.ThrowIfNull(crossDayScan);
        ArgumentNullException.ThrowIfNull(clock);
        _voiceSelfCheck = voiceSelfCheck;
        _archiveSelfCheck = archiveSelfCheck;
        _maintenanceSelfCheck = maintenanceSelfCheck;
        _crossDayScan = crossDayScan;
        _clock = clock;
    }

    /// <summary>按 <see cref="CategoryOrder"/> 逐类自检，产出统一健康检查响应（§8.2）。</summary>
    /// <param name="cancellationToken">取消令牌（取消照常向上抛，不当“单类失败”吞掉）。</param>
    /// <returns><c>CheckedAt</c>（取调用开始时刻）+ 各类别结果。</returns>
    public async Task<HealthSelfCheckResponse> BuildAsync(CancellationToken cancellationToken = default)
    {
        var checkedAt = _clock.GetLocalNow();
        var categories = new List<HealthSelfCheckCategoryDto>(CategoryOrder.Length);

        categories.Add(await ProbeAsync(
            HealthCategoryNames.Voice,
            "VoiceSelfCheckFailed",
            VoiceSelfCheckSeverities.Error,
            async token =>
            {
                var voice = await _voiceSelfCheck.CheckAsync(token).ConfigureAwait(false);
                return voice.Items
                    .Select(item => new HealthSelfCheckItemDto(
                        item.Code,
                        item.Severity,
                        HealthCategoryNames.Voice,
                        item.Message))
                    .ToArray();
            },
            cancellationToken).ConfigureAwait(false));

        categories.Add(await ProbeAsync(
            HealthCategoryNames.Archive,
            "ArchiveSelfCheckFailed",
            ArchiveSelfCheckLevels.Error,
            token => _archiveSelfCheck.CheckAsync(token),
            cancellationToken).ConfigureAwait(false));

        categories.Add(await ProbeAsync(
            HealthCategoryNames.Logs,
            "LogsSelfCheckFailed",
            MaintenanceSelfCheckLevels.Error,
            token => _maintenanceSelfCheck.CheckLogsAsync(token),
            cancellationToken).ConfigureAwait(false));

        categories.Add(await ProbeAsync(
            HealthCategoryNames.Database,
            "DatabaseSelfCheckFailed",
            MaintenanceSelfCheckLevels.Error,
            token => _maintenanceSelfCheck.CheckDatabaseAsync(token),
            cancellationToken).ConfigureAwait(false));

        categories.Add(await ProbeAsync(
            HealthCategoryNames.CrossDay,
            "CrossDaySelfCheckFailed",
            MaintenanceSelfCheckLevels.Error,
            token => _crossDayScan.CheckSelfCheckAsync(token),
            cancellationToken).ConfigureAwait(false));

        return new HealthSelfCheckResponse(checkedAt, categories);
    }

    /// <summary>单类自检：异常只落该类 1 条 Error 聚合项，不影响其它类别。</summary>
    private static async Task<HealthSelfCheckCategoryDto> ProbeAsync(
        string category,
        string failureCode,
        string errorLevel,
        Func<CancellationToken, Task<IReadOnlyList<HealthSelfCheckItemDto>>> probe,
        CancellationToken cancellationToken)
    {
        try
        {
            var items = await probe(cancellationToken).ConfigureAwait(false);
            return BuildCategory(category, items);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return BuildCategory(
                category,
                [new HealthSelfCheckItemDto(failureCode, errorLevel, category, exception.Message)]);
        }
    }

    /// <summary>按统一结构组装类别（<c>Errors/Warnings</c> = <c>Items</c> 中 Error / Warn 条数）。</summary>
    private static HealthSelfCheckCategoryDto BuildCategory(
        string category,
        IReadOnlyList<HealthSelfCheckItemDto> items)
        => new(
            category,
            items.Count(item => item.Level == VoiceSelfCheckSeverities.Error),
            items.Count(item => item.Level == VoiceSelfCheckSeverities.Warn),
            items);
}
