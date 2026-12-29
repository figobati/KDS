namespace Kds.Api.Health;

using System.Text.RegularExpressions;
using Kds.Api.Archive;
using Kds.Api.Contracts;
using Kds.Api.CrossDay;
using Kds.Api.I18n;
using Kds.Api.Maintenance;
using Kds.Api.Printing;
using Kds.Api.Routing;
using Kds.Core.Routing;
using Kds.Infrastructure.Voice;

/// <summary>
/// 统一健康检查聚合器（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §8.1–§8.3 / §14 卡4+卡7）：
/// 统一健康检查的**唯一实现**——<c>GET /api/Admin/Health/SelfCheck</c>、<c>health.json</c> 与
/// <c>GET /api/Admin/Health/SelfCheck/Report</c> 同源产出。
/// </summary>
/// <remarks>
/// <para>
/// 固定 8 类（顺序见 <see cref="CategoryOrder"/>，**只增不改顺序**）：
/// <list type="number">
/// <item><description><c>Voice</c> → <see cref="VoiceSelfCheckService"/></description></item>
/// <item><description><c>Archive</c> → <see cref="ArchiveSelfCheckService"/></description></item>
/// <item><description><c>Logs</c> → <see cref="MaintenanceSelfCheckService.CheckLogsAsync"/></description></item>
/// <item><description><c>Database</c> → <see cref="MaintenanceSelfCheckService.CheckDatabaseAsync"/>（含 <c>DbConnectionFileInvalid</c>）</description></item>
/// <item><description><c>CrossDay</c> → <see cref="CrossDayScanService.CheckSelfCheckAsync"/></description></item>
/// <item><description><c>Routing</c> → <see cref="RoutingSelfCheckService.GetSelfCheckAsync"/>（每失败 Code 1 条汇总项）</description></item>
/// <item><description><c>Printing</c> → <see cref="PrintSelfCheckService.CheckAsync"/>（每失败 Code 1 条汇总项 + <c>Action</c>）</description></item>
/// <item><description><c>I18n</c> → <see cref="I18nSelfCheckService.CheckAsync"/>（每 <c>(Code, Lang)</c> 1 条）</description></item>
/// </list>
/// </para>
/// <para>
/// 每类独立 try-catch：某类服务抛异常（非取消）→ 该类只出 1 条
/// <c>{Code: "&lt;X&gt;SelfCheckFailed", Level: "Error", Category: 该类, Detail: 异常消息}</c>，
/// 不拖垮其它类；既有 5 类的 Code / Level / Detail 由各 <c>*SelfCheckService</c> 原样给出。
/// </para>
/// <para>
/// 统一出口的 <c>Routing</c> / <c>Printing</c> / <c>I18n</c> 类**只放汇总项**（每失败 Code 1 条，<c>Detail</c> 为
/// 说人话摘要：数量 + 前 20 个对象名 + 「等 N 项」；<c>Action</c> 按 §8.5 闭集），逐实例明细走各自模块端点
/// （<c>Routing/SelfCheck</c> / <c>Print/SelfCheck</c> / <c>I18n/SelfCheck</c>）。
/// </para>
/// </remarks>
public sealed class HealthSelfCheckAggregator
{
    /// <summary>
    /// 类别输出顺序（§8.1，**只增不改顺序**）：Voice, Archive, Logs, Database, CrossDay, Routing, Printing, I18n。
    /// </summary>
    public static readonly string[] CategoryOrder =
    [
        HealthCategoryNames.Voice,
        HealthCategoryNames.Archive,
        HealthCategoryNames.Logs,
        HealthCategoryNames.Database,
        HealthCategoryNames.CrossDay,
        HealthCategoryNames.Routing,
        HealthCategoryNames.Printing,
        HealthCategoryNames.I18n,
    ];

    /// <summary>汇总摘要里最多列出的对象名个数（§8.1 / §0 第 4 条：前 20 个对象名 + 「等 N 项」）。</summary>
    public const int MaxSummaryNames = 20;

    private const string StageRefKind = "Stage";

    private static readonly Regex SummaryHeadPattern = new(
        @"^有 1 (?<desc>[^：。]+)[：。]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly VoiceSelfCheckService _voiceSelfCheck;
    private readonly ArchiveSelfCheckService _archiveSelfCheck;
    private readonly MaintenanceSelfCheckService _maintenanceSelfCheck;
    private readonly CrossDayScanService _crossDayScan;
    private readonly RoutingSelfCheckService _routingSelfCheck;
    private readonly PrintSelfCheckService _printSelfCheck;
    private readonly I18nSelfCheckService _i18nSelfCheck;
    private readonly TimeProvider _clock;

    /// <summary>构造（scoped，与请求同 <c>KdsDbContext</c> 及各 <c>*SelfCheckService</c>；设计 §8.2）。</summary>
    /// <param name="voiceSelfCheck">Voice 类自检。</param>
    /// <param name="archiveSelfCheck">Archive 类自检。</param>
    /// <param name="maintenanceSelfCheck">Logs / Database 类自检。</param>
    /// <param name="crossDayScan">CrossDay 类自检。</param>
    /// <param name="routingSelfCheck">Routing 类自检（卡2；健康出口只取汇总）。</param>
    /// <param name="printSelfCheck">Printing 类自检（卡5；健康出口只取汇总）。</param>
    /// <param name="i18nSelfCheck">I18n 类自检（卡6；每 <c>(Code, Lang)</c> 1 条）。</param>
    /// <param name="clock">Master 时钟（<c>CheckedAt</c> = 本地时间带时区）。</param>
    public HealthSelfCheckAggregator(
        VoiceSelfCheckService voiceSelfCheck,
        ArchiveSelfCheckService archiveSelfCheck,
        MaintenanceSelfCheckService maintenanceSelfCheck,
        CrossDayScanService crossDayScan,
        RoutingSelfCheckService routingSelfCheck,
        PrintSelfCheckService printSelfCheck,
        I18nSelfCheckService i18nSelfCheck,
        TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(voiceSelfCheck);
        ArgumentNullException.ThrowIfNull(archiveSelfCheck);
        ArgumentNullException.ThrowIfNull(maintenanceSelfCheck);
        ArgumentNullException.ThrowIfNull(crossDayScan);
        ArgumentNullException.ThrowIfNull(routingSelfCheck);
        ArgumentNullException.ThrowIfNull(printSelfCheck);
        ArgumentNullException.ThrowIfNull(i18nSelfCheck);
        ArgumentNullException.ThrowIfNull(clock);
        _voiceSelfCheck = voiceSelfCheck;
        _archiveSelfCheck = archiveSelfCheck;
        _maintenanceSelfCheck = maintenanceSelfCheck;
        _crossDayScan = crossDayScan;
        _routingSelfCheck = routingSelfCheck;
        _printSelfCheck = printSelfCheck;
        _i18nSelfCheck = i18nSelfCheck;
        _clock = clock;
    }

    /// <summary>按 <see cref="CategoryOrder"/> 逐类自检，产出统一健康检查响应（§8.2）。</summary>
    /// <param name="cancellationToken">取消令牌（取消照常向上抛，不当“单类失败”吞掉）。</param>
    /// <returns><c>CheckedAt</c>（取调用开始时刻）+ 固定 8 类结果。</returns>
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

        categories.Add(await ProbeAsync(
            HealthCategoryNames.Routing,
            "RoutingSelfCheckFailed",
            VoiceSelfCheckSeverities.Error,
            BuildRoutingSummaryAsync,
            cancellationToken).ConfigureAwait(false));

        categories.Add(await ProbeAsync(
            HealthCategoryNames.Printing,
            "PrintingSelfCheckFailed",
            VoiceSelfCheckSeverities.Error,
            BuildPrintingSummaryAsync,
            cancellationToken).ConfigureAwait(false));

        categories.Add(await ProbeAsync(
            HealthCategoryNames.I18n,
            "I18nSelfCheckFailed",
            VoiceSelfCheckSeverities.Error,
            BuildI18nSummaryAsync,
            cancellationToken).ConfigureAwait(false));

        return new HealthSelfCheckResponse(checkedAt, categories);
    }

    // ── Routing：每失败 Code 1 条汇总项（§3.7 / §8.1） ────────────────────────────────

    private async Task<IReadOnlyList<HealthSelfCheckItemDto>> BuildRoutingSummaryAsync(CancellationToken cancellationToken)
    {
        var report = await _routingSelfCheck.GetSelfCheckAsync(cancellationToken).ConfigureAwait(false);

        var instancesByCode = new Dictionary<string, List<RoutingSelfCheckItemDto>>(StringComparer.Ordinal);
        foreach (var instance in report.Items)
        {
            if (!instancesByCode.TryGetValue(instance.Code, out var list))
            {
                list = [];
                instancesByCode[instance.Code] = list;
            }

            list.Add(instance);
        }

        var items = new List<HealthSelfCheckItemDto>(report.Summary.ByCode.Count);
        foreach (var summary in report.Summary.ByCode)
        {
            instancesByCode.TryGetValue(summary.Code, out var instances);
            var first = instances is null || instances.Count == 0 ? null : instances[0];
            var names = CollectRoutingNames(instances, summary.Code);
            items.Add(new HealthSelfCheckItemDto(
                summary.Code,
                summary.Level,
                HealthCategoryNames.Routing,
                first is null ? null : BuildSummaryDetail(first.Message, summary.Count, names),
                first?.Action));
        }

        return items;
    }

    /// <summary>每 Code 的「主对象」类别（取 Ref.Name 做摘要；工序名是技术码不作为摘要对象）。</summary>
    private static string? PrimaryRoutingRefKind(string code) => code switch
    {
        RoutingSelfCheckCodes.StationNoScreen => "Station",
        RoutingSelfCheckCodes.StageNoStation => "Item",
        RoutingSelfCheckCodes.RoleNoScreen => "Item",
        RoutingSelfCheckCodes.MultiStationSameStage => "Item",
        RoutingSelfCheckCodes.ScreenNoStation => "Screen",
        RoutingSelfCheckCodes.ScreenDisabledButBound => "Screen",
        RoutingSelfCheckCodes.AutoCreatedTable => "Table",
        RoutingSelfCheckCodes.TableNoScreen => "Table",
        RoutingSelfCheckCodes.PaneStationOverlap => "Screen",
        RoutingSelfCheckCodes.PaneCoverageGap => "Screen",
        _ => null,
    };

    private static List<string> CollectRoutingNames(
        IReadOnlyList<RoutingSelfCheckItemDto>? instances,
        string code)
    {
        var names = new List<string>();
        if (instances is null)
        {
            return names;
        }

        var primaryKind = PrimaryRoutingRefKind(code);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var instance in instances)
        {
            foreach (var reference in instance.Refs)
            {
                if (string.Equals(reference.Kind, StageRefKind, StringComparison.Ordinal))
                {
                    continue;
                }

                if (primaryKind is not null && !string.Equals(reference.Kind, primaryKind, StringComparison.Ordinal))
                {
                    continue;
                }

                AddName(names, seen, reference.Name);
            }
        }

        return names;
    }

    // ── Printing：每失败 Code 1 条汇总项 + Action（§6.5 / §8.1 / §8.5） ────────────────

    private async Task<IReadOnlyList<HealthSelfCheckItemDto>> BuildPrintingSummaryAsync(CancellationToken cancellationToken)
    {
        var report = await _printSelfCheck.CheckAsync(probe: true, cancellationToken).ConfigureAwait(false);

        var instancesByCode = new Dictionary<string, List<PrintSelfCheckItemDto>>(StringComparer.Ordinal);
        foreach (var instance in report.Items)
        {
            if (!instancesByCode.TryGetValue(instance.Code, out var list))
            {
                list = [];
                instancesByCode[instance.Code] = list;
            }

            list.Add(instance);
        }

        var items = new List<HealthSelfCheckItemDto>(report.Summary.ByCode.Count);
        foreach (var summary in report.Summary.ByCode)
        {
            instancesByCode.TryGetValue(summary.Code, out var instances);
            var first = instances is null || instances.Count == 0 ? null : instances[0];
            var names = CollectPrintingNames(instances);
            var total = summary.Count > 0 ? summary.Count : instances?.Count ?? 0;
            items.Add(new HealthSelfCheckItemDto(
                summary.Code,
                summary.Level,
                HealthCategoryNames.Printing,
                first is null ? null : BuildSummaryDetail(first.Message, total, names),
                PrintSelfCheckService.ActionForCode(summary.Code)));
        }

        return items;
    }

    private static List<string> CollectPrintingNames(IReadOnlyList<PrintSelfCheckItemDto>? instances)
    {
        var names = new List<string>();
        if (instances is null)
        {
            return names;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var instance in instances)
        {
            foreach (var reference in instance.Refs)
            {
                AddName(names, seen, reference.Name);
            }
        }

        return names;
    }

    // ── I18n：每 (Code, Lang) 1 条（§8.1） ────────────────────────────────────────────

    private async Task<IReadOnlyList<HealthSelfCheckItemDto>> BuildI18nSummaryAsync(CancellationToken cancellationToken)
    {
        var report = await _i18nSelfCheck.CheckAsync(cancellationToken).ConfigureAwait(false);

        var items = new List<HealthSelfCheckItemDto>(report.Items.Count);
        foreach (var entry in report.Items)
        {
            var langName = I18nLangDisplayName(entry.Lang);
            var detail = entry.Message.Contains(langName, StringComparison.Ordinal)
                ? entry.Message
                : $"{langName}：{entry.Message}";
            items.Add(new HealthSelfCheckItemDto(
                entry.Code,
                entry.Level,
                HealthCategoryNames.I18n,
                detail));
        }

        return items;
    }

    private static string I18nLangDisplayName(string lang) => lang switch
    {
        "zh-CN" => "简体中文",
        "zh-TW" => "繁體中文",
        "en-US" => "English",
        _ => lang,
    };

    // ── 汇总文案拼装 ────────────────────────────────────────────────────────────────

    /// <summary>
    /// 把首条实例文案（<c>有 1 个…：{name}。{建议句}</c>）扩成 Code 级摘要：
    /// <c>有 {total} 个…：{前 20 个对象名}[ 等 {total} 项]。{建议句}</c>；单实例原样返回。
    /// </summary>
    private static string BuildSummaryDetail(string firstMessage, int total, IReadOnlyList<string> names)
    {
        if (total <= 1 || firstMessage.StartsWith($"有 {total} ", StringComparison.Ordinal))
        {
            return firstMessage;
        }

        var shown = names.Take(MaxSummaryNames).ToList();
        var namesText = string.Join(", ", shown);
        if (total > shown.Count)
        {
            namesText = namesText.Length == 0 ? $"等 {total} 项" : $"{namesText} 等 {total} 项";
        }

        var match = SummaryHeadPattern.Match(firstMessage);
        if (!match.Success)
        {
            return namesText.Length == 0
                ? $"{firstMessage}（共 {total} 项）"
                : $"{firstMessage}（共 {total} 项：{namesText}）";
        }

        var description = match.Groups["desc"].Value;
        var sentenceEnd = firstMessage.IndexOf('。', match.Index + match.Length);
        var advice = sentenceEnd >= 0 ? firstMessage[(sentenceEnd + 1)..] : string.Empty;
        var head = namesText.Length == 0
            ? $"有 {total} {description}。"
            : $"有 {total} {description}：{namesText}。";
        return head + advice;
    }

    private static void AddName(List<string> names, HashSet<string> seen, string? name)
    {
        var trimmed = name?.Trim();
        if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
        {
            names.Add(trimmed);
        }
    }

    // ── 单类探针 / 组装 ─────────────────────────────────────────────────────────────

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
