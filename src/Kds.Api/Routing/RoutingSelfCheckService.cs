namespace Kds.Api.Routing;

using System.Diagnostics;
using System.Globalization;
using Kds.Api.Contracts;
using Kds.Core.Routing;
using Microsoft.Extensions.Configuration;

/// <summary>
/// 路由自检服务（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §3.3 / §3.7）：
/// 读 <see cref="RoutingCache"/> 的路由快照 → 调 <see cref="RouteResolver.EvaluateSelfCheck(RouteContext?)"/> 的 10 项问题实例
/// → 按 Code 分组做逐实例明细 + 汇总（每 Code 最多 N 条截断 + <c>DetailTotal</c> / <c>Truncated</c>）。
/// </summary>
/// <remarks>
/// <para>
/// 判定（命中 / 工序 / 屏覆盖 / 桌台范围 / 分屏）**全部**由 <see cref="RouteResolver"/> 完成，本类只做展示层聚合与文案拼装
/// （§3.6 禁止两套口径）。
/// </para>
/// <para>
/// 每 Code 条数上限读配置 <c>Kds:Routing:SelfCheckMaxItemsPerCode</c>（默认 50，夹取 1..200）。
/// 查询路径只读内存快照（<see cref="RoutingCache.GetAsync"/> 命中时 0 查库），不写 <c>OperationLog</c>。
/// </para>
/// </remarks>
public sealed class RoutingSelfCheckService
{
    /// <summary>每 Code 明细条数上限配置键（§3.7；默认 50，夹取 1..200）。</summary>
    public const string MaxItemsPerCodeConfigurationKey = "Kds:Routing:SelfCheckMaxItemsPerCode";

    /// <summary>每 Code 明细条数上限默认值。</summary>
    public const int DefaultMaxItemsPerCode = 50;

    /// <summary>每 Code 明细条数上限最小值。</summary>
    public const int MinMaxItemsPerCode = 1;

    /// <summary>每 Code 明细条数上限最大值。</summary>
    public const int MaxMaxItemsPerCode = 200;

    private readonly RoutingCache _cache;
    private readonly TimeProvider _clock;
    private readonly IConfiguration _configuration;

    /// <summary>构造自检服务（scoped）。</summary>
    /// <param name="cache">路由快照缓存（单例）。</param>
    /// <param name="clock">Master 时钟（<c>CheckedAt</c> 用）。</param>
    /// <param name="configuration">配置（每 Code 上限）。</param>
    public RoutingSelfCheckService(RoutingCache cache, TimeProvider clock, IConfiguration configuration)
    {
        _cache = cache;
        _clock = clock;
        _configuration = configuration;
    }

    /// <summary>执行路由自检（读缓存；必要时触发单飞重建）。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns><c>Routing/SelfCheck</c> 响应体（不含 <c>ErrorCode</c> 信封；由端点包 <c>Success(Item)</c>）。</returns>
    public async Task<RoutingSelfCheckResponse> GetSelfCheckAsync(CancellationToken cancellationToken = default)
    {
        var watch = Stopwatch.StartNew();
        var snapshot = await _cache.GetAsync(cancellationToken).ConfigureAwait(false);
        var maxPerCode = ResolveMaxItemsPerCode();

        // 按发现顺序分组（RouteResolver 已按 §3.3 表 1..10 排好；规模告警在末尾）
        var groups = new Dictionary<string, List<RoutingFinding>>(StringComparer.Ordinal);
        var discoveredOrder = new List<string>();
        foreach (var finding in snapshot.Findings)
        {
            if (!groups.TryGetValue(finding.Code, out var list))
            {
                list = [];
                groups[finding.Code] = list;
                discoveredOrder.Add(finding.Code);
            }

            list.Add(finding);
        }

        var items = new List<RoutingSelfCheckItemDto>();
        var byCode = new List<RoutingSelfCheckCodeSummaryDto>();
        var errors = 0;
        var warnings = 0;
        var infos = 0;

        foreach (var code in OrderedCodes(groups, discoveredOrder))
        {
            var group = groups[code];
            var total = group.Count;
            var shown = Math.Min(total, maxPerCode);
            var truncated = total > shown;
            var level = group[0].Level;

            byCode.Add(new RoutingSelfCheckCodeSummaryDto(code, level, total));
            switch (level)
            {
                case RoutingLevels.Error:
                    errors += total;
                    break;
                case RoutingLevels.Warn:
                    warnings += total;
                    break;
                case RoutingLevels.Info:
                    infos += total;
                    break;
            }

            for (var index = 0; index < shown; index++)
            {
                var finding = group[index];
                items.Add(new RoutingSelfCheckItemDto(
                    finding.Code,
                    finding.Level,
                    RoutingSelfCheckCodes.Category,
                    BuildMessage(finding, total, shown, truncated),
                    new RoutingImpactDto(
                        finding.Impact.ItemCount,
                        finding.Impact.StationCount,
                        finding.Impact.ScreenCount,
                        finding.Impact.TableCount),
                    finding.Action,
                    finding.Refs.Select(r => new RoutingRefDto(r.Kind, r.Uid, r.Name)).ToList(),
                    total,
                    truncated));
            }
        }

        watch.Stop();
        var scale = snapshot.Scale;
        return new RoutingSelfCheckResponse(
            TruncateToSeconds(_clock.GetLocalNow()),
            watch.ElapsedMilliseconds,
            snapshot.ConfigRevision,
            new RoutingSelfCheckScaleDto(scale.Items, scale.Stations, scale.Screens, scale.Tables, scale.Panes, scale.Truncated),
            new RoutingSelfCheckSummaryDto(errors, warnings, infos, byCode),
            items);
    }

    /// <summary>固定顺序：§3.3 十项（1..10）在前，其后是 Api 层追加的码（如 <see cref="RoutingCache.ScaleExceededCode"/>）。</summary>
    private static IEnumerable<string> OrderedCodes(
        IReadOnlyDictionary<string, List<RoutingFinding>> groups,
        IReadOnlyList<string> discoveredOrder)
    {
        foreach (var code in RoutingSelfCheckCodes.All)
        {
            if (groups.ContainsKey(code))
            {
                yield return code;
            }
        }

        foreach (var code in discoveredOrder)
        {
            if (!RoutingSelfCheckCodes.All.Contains(code))
            {
                yield return code;
            }
        }
    }

    private int ResolveMaxItemsPerCode()
    {
        var raw = _configuration[MaxItemsPerCodeConfigurationKey];
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var configured))
        {
            return DefaultMaxItemsPerCode;
        }

        return Math.Clamp(configured, MinMaxItemsPerCode, MaxMaxItemsPerCode);
    }

    /// <summary>逐实例文案（§3.3 zh-CN 模板；一条 = 一个实例所以 {n} 恒 1；多名称用半角逗号 + 空格分隔，不用顿号）。</summary>
    private static string BuildMessage(RoutingFinding finding, int total, int shown, bool truncated)
    {
        var refs = finding.Refs;
        var message = finding.Code switch
        {
            RoutingSelfCheckCodes.StationNoScreen =>
                $"有 1 个档口没有配置任何屏幕：{FirstName(refs, RoutingRefKinds.Station)}。这些档口的菜不会出现在任何屏幕上，请给档口绑定屏幕。",
            RoutingSelfCheckCodes.StageNoStation =>
                $"有 1 个品项没有匹配任何档口：{FirstName(refs, RoutingRefKinds.Item)}。这些菜不会出现在任何屏幕上，请检查档口可接的菜品类型或指定品项。",
            RoutingSelfCheckCodes.RoleNoScreen =>
                $"有 1 个品项的部分工序没有屏幕承接，这些工序会被直接跳过：{FirstName(refs, RoutingRefKinds.Item)}（涉及工序：{FirstName(refs, RoutingRefKinds.Stage)}）。请给对应档口增加能看到该工序的屏幕。",
            RoutingSelfCheckCodes.MultiStationSameStage =>
                $"有 1 个品项在同一道工序会被多个档口同时看到，会出现重复制作：{FirstName(refs, RoutingRefKinds.Item)}（工序：{FirstName(refs, RoutingRefKinds.Stage)}，档口：{Names(refs, RoutingRefKinds.Station)}）。请调整档口规则或屏幕绑定，只让一个档口承接。",
            RoutingSelfCheckCodes.ScreenNoStation =>
                $"有 1 块屏幕没有绑定任何档口：{FirstName(refs, RoutingRefKinds.Screen)}。这些屏幕不会显示菜单，请绑定档口或停用。",
            RoutingSelfCheckCodes.ScreenDisabledButBound =>
                $"有 1 块已停用的屏幕还绑着档口：{FirstName(refs, RoutingRefKinds.Screen)}。其中 {Names(refs, RoutingRefKinds.Station)} 因此没有可用屏幕，请重新绑定或启用屏幕。",
            RoutingSelfCheckCodes.AutoCreatedTable =>
                $"有 1 张桌台是系统自动创建的，信息不完整：{FirstName(refs, RoutingRefKinds.Table)}。请补全桌台名称和区域，便于屏幕显示。",
            RoutingSelfCheckCodes.TableNoScreen =>
                $"有 1 张桌台的订单不会出现在任何屏幕上：{FirstName(refs, RoutingRefKinds.Table)}。请把桌台加入至少一块屏幕的桌台范围，或清空屏幕的桌台范围表示全店可见。",
            RoutingSelfCheckCodes.PaneStationOverlap =>
                $"有 1 块分屏屏幕的多个分区绑定了同一个档口：{FirstName(refs, RoutingRefKinds.Screen)}。同一道菜会在多个分区重复显示，请调整分区档口。",
            RoutingSelfCheckCodes.PaneCoverageGap =>
                $"有 1 块分屏屏幕的分区没有覆盖全部档口：{FirstName(refs, RoutingRefKinds.Screen)}。没有被分区覆盖的档口的菜不会显示，请补全分区。",
            RoutingCache.ScaleExceededCode =>
                $"品项/档口/屏幕/桌台数量超过自检上限，结果只覆盖前 N 项（品项≤{RoutingSnapshotBuilder.MaxItems}，档口≤{RoutingSnapshotBuilder.MaxStations}，屏幕≤{RoutingSnapshotBuilder.MaxScreens}，桌台≤{RoutingSnapshotBuilder.MaxTables}）。",
            _ => string.Join(", ", refs.Select(r => r.Name)),
        };

        return truncated ? $"{message}（共 {total} 条，已显示前 {shown} 条）" : message;
    }

    private static string FirstName(IReadOnlyList<RoutingRef> refs, string kind)
    {
        foreach (var item in refs)
        {
            if (string.Equals(item.Kind, kind, StringComparison.Ordinal))
            {
                return item.Name;
            }
        }

        return string.Empty;
    }

    private static string Names(IReadOnlyList<RoutingRef> refs, string kind)
    {
        var names = new List<string>();
        foreach (var item in refs)
        {
            if (string.Equals(item.Kind, kind, StringComparison.Ordinal))
            {
                names.Add(item.Name);
            }
        }

        return string.Join(", ", names);
    }

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(value.Offset);
    }
}
