namespace Kds.Core.Routing;

using System.Collections.Concurrent;
using System.Collections.Frozen;
using Kds.Core.Domain.Enums;
using Kds.Core.Engine;
using Kds.Core.Reference;

/// <summary>
/// 路由解析器 —— 路由自检 10 项 / 品项可见性追溯 / 路由矩阵四态 / 与运行时档口反选的**唯一同源**纯函数层
/// （设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §3.2 / §3.3 / §3.6 / §4.3 / §5.1）。
/// </summary>
/// <remarks>
/// <para>
/// 纯函数：<b>0 IO、不读时钟、不查库、不抛异常</b>（与 <see cref="StationMatcher"/> / <see cref="RowVisibility"/> 同风格）；
/// 数据问题一律按空/未命中处理。查询热路径（屏推送 / 划单）不调用本类（红线 1）。
/// </para>
/// <para>
/// 「同源」约束（§3.6）：归属判定只走 <see cref="StationMatcher.BelongsTo"/>，可见工序只走 <see cref="EffectiveStages.Resolve"/>，
/// 工序路径只走 <see cref="StagePathParser"/>，区域归一化只走 <see cref="RowVisibility.NormalizeArea"/>；
/// Api 侧禁止另写副本（禁止自写 <c>IncludeTypeIds.Contains(...)</c> 之类的判定）。
/// </para>
/// <para>
/// 批量场景（自检、矩阵全表 2000 品项 × 50 档口）先 <see cref="Compile"/> 一次拿到 <see cref="RouteContext"/>，
/// 再循环调用各 <c>RouteContext</c> 重载（避免每次重建索引）；单次查询可直接用 <see cref="RouteModel"/> 重载。
/// </para>
/// </remarks>
public static class RouteResolver
{
    /// <summary>入口工序路径兜底（<c>DishType.DefaultStagePath</c> 为空时，§3.2 StagePath(i)）。</summary>
    public const string FallbackStagePath = "Prep,Cook,Expo";

    /// <summary>追溯 <c>ExcludedStations[]</c> 上限（§4.3）。</summary>
    public const int MaxExcludedStations = 20;

    /// <summary>追溯 <c>MatchedStations[]</c> 上限（§4.1）。</summary>
    public const int MaxMatchedStations = 200;

    /// <summary>追溯 <c>ReceivingScreens[]</c> 上限（§4.1；超出截断并追加 <see cref="RouteTraceWarnings.ScreenListTruncated"/>）。</summary>
    public const int MaxReceivingScreens = 200;

    private static readonly IReadOnlySet<Guid> EmptyGuidSet = FrozenSet<Guid>.Empty;

    // ═══════════════════════════ 解析辅助（§3.2 判定前定义） ═══════════════════════════

    /// <summary>解析逗号分隔 GUID 集合（<c>ParseGuidSet</c>，§3.2）：去空白、忽略空串与非法项；空/全非法 → 空集。</summary>
    /// <param name="csv">原文（如 <c>",a,b,"</c> 或 <c>"a,b"</c>）。</param>
    /// <returns>GUID 集合（空集 = 未绑任何档口 / 未指定任何桌台，语义由调用方解释）。</returns>
    public static IReadOnlySet<Guid> ParseGuidSet(string? csv)
    {
        if (string.IsNullOrWhiteSpace(csv))
        {
            return EmptyGuidSet;
        }

        var set = new HashSet<Guid>();
        foreach (var token in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Guid.TryParse(token, out var id))
            {
                set.Add(id);
            }
        }

        return set;
    }

    /// <summary>
    /// 解析逗号分隔区域名（<c>ScreenAreas(t)</c>，§3.2）：去空白、忽略空串、按序数忽略大小写去重，保留配置顺序（展示用）。
    /// </summary>
    /// <param name="csv">原文（如 <c>"大厅, 包间"</c>）。</param>
    /// <returns>Trim 后的区域名列表（配置序）。</returns>
    public static IReadOnlyList<string> ParseAreaList(string? csv)
    {
        if (string.IsNullOrWhiteSpace(csv))
        {
            return [];
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var areas = new List<string>();
        foreach (var token in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (token.Length > 0 && seen.Add(token))
            {
                areas.Add(token);
            }
        }

        return areas;
    }

    /// <summary>
    /// 品项入口工序路径 <c>StagePath(i)</c>（§3.2 / §3.6 C3）：
    /// <c>StagePathParser.Normalize(DishType.DefaultStagePath ?? "Prep,Cook,Expo")</c>。
    /// </summary>
    /// <remarks>
    /// §3.6 C3：本期**只读 <c>DishType.DefaultStagePath</c>**，不读 <c>Workflow(Item)</c> / <c>Workflow(Type)</c>
    /// （PRD 侧已知缺口，另卡接线）。接线后仍从本方法出口取路径，自检 / 追溯 / 矩阵自动同源跟随。
    /// </remarks>
    /// <param name="item">品项（<see cref="RouteItem.StagePath"/> = <c>DefaultStagePath</c> 原文）。</param>
    /// <returns>规范化后的工序序列（系统序；空/全非法 → 兜底）。</returns>
    public static IReadOnlyList<Stage> StagePath(RouteItem? item) =>
        StagePathParser.Normalize(item?.StagePath ?? FallbackStagePath).Stages;

    /// <summary>
    /// 命中档口 <c>Matched(i)</c>（§3.2）：<c>StationMatcher.Match(EnabledStations, i.Identity)</c>，按 <c>(SortOrder, StationId)</c> 升序。
    /// </summary>
    /// <param name="enabledStations">候选档口（停用 / 软删档口自动排除；<see langword="null"/> 视为空）。</param>
    /// <param name="item">品项身份。</param>
    /// <returns>命中档口列表（无命中 → 空列表）。</returns>
    public static IReadOnlyList<RouteStation> MatchStations(IEnumerable<RouteStation>? enabledStations, in ItemIdentity item)
    {
        if (enabledStations is null)
        {
            return [];
        }

        var byId = new Dictionary<Guid, RouteStation>();
        var rules = new List<StationRule>();
        foreach (var station in enabledStations)
        {
            if (station is null || station.IsDeleted)
            {
                continue;
            }

            if (!byId.TryAdd(station.StationId, station))
            {
                continue;
            }

            rules.Add(station.Rule);
        }

        var matched = StationMatcher.Match(rules, item);
        if (matched.Count == 0)
        {
            return [];
        }

        var result = new RouteStation[matched.Count];
        for (var i = 0; i < matched.Count; i++)
        {
            result[i] = byId[matched[i].StationId];
        }

        return result;
    }

    /// <summary>
    /// 命中规则来源 <c>MatchedBy</c>（§3.2 / §4.4）：
    /// 类型命中且未被品项黑名单排除 → <see cref="RouteMatchSources.TypeInclude"/>；
    /// 否则品项白名单命中 → <see cref="RouteMatchSources.ItemInclude"/>；不命中 → <see langword="null"/>。
    /// </summary>
    /// <remarks>归属判定唯一入口是 <see cref="StationMatcher.BelongsTo"/>（黑名单优先）；本方法只在其结果上拆分「靠哪条规则命中」，不另写归属判定。</remarks>
    /// <param name="rule">档口反选规则。</param>
    /// <param name="item">品项身份。</param>
    /// <returns>来源值或 <see langword="null"/>（不命中）。</returns>
    public static string? MatchedBy(in StationRule rule, in ItemIdentity item)
    {
        if (!StationMatcher.BelongsTo(rule, item))
        {
            return null;
        }

        return IsTypeIncluded(rule, item) ? RouteMatchSources.TypeInclude : RouteMatchSources.ItemInclude;
    }

    /// <summary>
    /// 排除原因 <c>ExcludedBy</c>（§3.2）：类型命中且被 <c>ExcludeItemIds</c> 排除 → <see cref="RouteMatchSources.TypeIncludeExclude"/>；否则 <see langword="null"/>。
    /// </summary>
    /// <param name="rule">档口反选规则。</param>
    /// <param name="item">品项身份。</param>
    /// <returns>排除原因或 <see langword="null"/>。</returns>
    public static string? ExcludedBy(in StationRule rule, in ItemIdentity item) =>
        IsTypeIncluded(rule, item) && IsItemExcluded(rule, item) ? RouteMatchSources.TypeIncludeExclude : null;

    /// <summary>
    /// 某工序的接收屏（§4.3 <c>ReceivingScreens[]</c> 判定式）：
    /// <c>{ t ∈ EnabledScreens | IsComposite(t) 或 (ScreenStations(t) ∩ itemStations ≠ ∅) } ∧ stage ∈ SeesStage(t)</c>，
    /// 按 <c>(TerminalName, TerminalId)</c> 升序。
    /// </summary>
    /// <param name="stage">工序。</param>
    /// <param name="itemStations">品项命中档口（<c>Matched(i)</c>；<see langword="null"/> 视为空）。</param>
    /// <param name="screens">候选屏（停用 / 软删自动排除；<see langword="null"/> 视为空）。</param>
    /// <returns>接收屏列表（不做 200 条截断；截断在 <see cref="ResolveItemTrace(RouteContext, RouteItem)"/> 内做）。</returns>
    public static IReadOnlyList<RouteScreen> BuildReceivingScreens(
        Stage stage,
        IEnumerable<RouteStation>? itemStations,
        IEnumerable<RouteScreen>? screens)
    {
        if (screens is null)
        {
            return [];
        }

        var matchedIds = new HashSet<Guid>();
        if (itemStations is not null)
        {
            foreach (var station in itemStations)
            {
                if (station is not null)
                {
                    matchedIds.Add(station.StationId);
                }
            }
        }

        var receiving = new List<RouteScreen>();
        foreach (var screen in screens)
        {
            if (screen is null || screen.IsDeleted || !screen.IsEnabled)
            {
                continue;
            }

            if (!SeesStage(screen.Type, screen.Role, screen.VisibleStages, stage))
            {
                continue;
            }

            if (screen.Type != TerminalType.Composite && !Intersects(ParseGuidSet(screen.StationIds), matchedIds))
            {
                continue;
            }

            receiving.Add(screen);
        }

        receiving.Sort(CompareScreens);
        return receiving;
    }

    // ═══════════════════════════ 预编译（一次解析，批量复用） ═══════════════════════════

    /// <summary>
    /// 预编译路由上下文：解析屏的有效工序 / 档口集 / 桌台集 / 区域集，并建好 (档口 × 工序) 承接索引与各查找表。
    /// </summary>
    /// <param name="model">路由输入（<see langword="null"/> 视为空模型）。</param>
    /// <returns>不可变上下文；只作为本类各函数的入参。</returns>
    public static RouteContext Compile(RouteModel? model)
    {
        // ① 屏（全部 + 启用）
        var allScreens = new List<CompiledScreen>();
        var enabledScreens = new List<CompiledScreen>();
        if (model?.Screens is { } screens)
        {
            foreach (var screen in screens)
            {
                if (screen is null)
                {
                    continue;
                }

                var compiled = CompileScreen(screen);
                allScreens.Add(compiled);
                if (compiled.IsEnabled && !compiled.IsDeleted)
                {
                    enabledScreens.Add(compiled);
                }
            }
        }

        // ② 档口（启用档口按 (SortOrder, StationId) 稳定排序，与 StationMatcher.Match 同序）
        var stationsById = new Dictionary<Guid, RouteStation>();
        var enabledStations = new List<RouteStation>();
        if (model?.Stations is { } stations)
        {
            foreach (var station in stations)
            {
                if (station is null)
                {
                    continue;
                }

                stationsById.TryAdd(station.StationId, station);
                if (station.IsEnabled)
                {
                    enabledStations.Add(station);
                }
            }
        }

        enabledStations.Sort(CompareStations);
        var enabledStationsById = new Dictionary<Guid, RouteStation>(enabledStations.Count);
        var enabledStationRules = new List<StationRule>(enabledStations.Count);
        foreach (var station in enabledStations)
        {
            enabledStationsById[station.StationId] = station;
            enabledStationRules.Add(station.Rule);
        }

        // ③ ServedPairs（§3.2）：(档口, 工序) 是否有启用屏承接；另记「非综合屏承接」位（C4 专用）
        var servedByStation = new Dictionary<Guid, StationServedMask>();
        foreach (var screen in enabledScreens)
        {
            if (screen.Stages.IsEmpty)
            {
                continue;
            }

            var stageBits = 0;
            foreach (var stage in screen.Stages.Stages)
            {
                stageBits |= StageBit(stage);
            }

            foreach (var stationId in screen.StationIds)
            {
                servedByStation.TryGetValue(stationId, out var current);
                var nonComposite = screen.IsComposite ? current.NonCompositeStages : current.NonCompositeStages | stageBits;
                servedByStation[stationId] = new StationServedMask(current.AllStages | stageBits, nonComposite);
            }
        }

        // ④ 品项（启用品项按 (ItemCode, ItemId) 排序：自检/矩阵输出稳定）
        var activeItems = new List<RouteItem>();
        if (model?.Items is { } items)
        {
            foreach (var item in items)
            {
                if (item is not null && item.IsEnabled && !item.IsDeleted)
                {
                    activeItems.Add(item);
                }
            }

            activeItems = activeItems
                .OrderBy(item => item.ItemCode, StringComparer.Ordinal)
                .ThenBy(item => item.ItemId)
                .ToList();
        }

        // ⑤ 桌台（非删除 / 启用，按 (TableCode, TableId) 排序）
        var nonDeletedTables = new List<RouteTable>();
        var activeTables = new List<RouteTable>();
        var tablesById = new Dictionary<Guid, RouteTable>();
        if (model?.Tables is { } tables)
        {
            foreach (var table in tables)
            {
                if (table is null || table.IsDeleted)
                {
                    continue;
                }

                nonDeletedTables.Add(table);
                tablesById.TryAdd(table.TableId, table);
                if (table.IsEnabled)
                {
                    activeTables.Add(table);
                }
            }

            nonDeletedTables.Sort(CompareTables);
            activeTables.Sort(CompareTables);
        }

        // ⑥ 分区（非删除，按 (PaneIndex, PaneId) 分组排序）
        var paneGroups = new Dictionary<Guid, List<RoutePane>>();
        if (model?.Panes is { } panes)
        {
            foreach (var pane in panes)
            {
                if (pane is null || pane.IsDeleted)
                {
                    continue;
                }

                if (!paneGroups.TryGetValue(pane.TerminalId, out var group))
                {
                    group = [];
                    paneGroups[pane.TerminalId] = group;
                }

                group.Add(pane);
            }
        }

        var panesByTerminal = new Dictionary<Guid, IReadOnlyList<RoutePane>>(paneGroups.Count);
        foreach (var (terminalId, group) in paneGroups)
        {
            group.Sort(ComparePanes);
            panesByTerminal[terminalId] = group;
        }

        return new RouteContext
        {
            AllScreens = allScreens,
            EnabledScreens = enabledScreens,
            EnabledStations = enabledStations,
            EnabledStationsById = enabledStationsById,
            EnabledStationRules = enabledStationRules,
            StationsById = stationsById,
            ServedByStation = servedByStation,
            ActiveItems = activeItems,
            NonDeletedTables = nonDeletedTables,
            ActiveTables = activeTables,
            TablesById = tablesById,
            PanesByTerminal = panesByTerminal,
        };
    }

    // ═══════════════════════════ 品项可见性追溯（§4.2 / §4.3） ═══════════════════════════

    /// <summary>品项可见性追溯（单次查询入口：内部先 <see cref="Compile"/>）。</summary>
    /// <param name="model">路由输入。</param>
    /// <param name="item">品项（停用品项仍可追溯：照算配置并带 <see cref="RouteTraceWarnings.ItemDisabled"/>）。</param>
    /// <returns>追溯结果（§4.2 字段）。</returns>
    public static TraceResult ResolveItemTrace(RouteModel? model, RouteItem item) =>
        ResolveItemTrace(Compile(model), item);

    /// <summary>
    /// 品项可见性追溯（§4.3 逐字段口径；使用预编译上下文）。
    /// </summary>
    /// <param name="context">预编译上下文。</param>
    /// <param name="item">品项；<see langword="null"/> 返回 <see cref="TraceResult.Empty"/>（不抛异常）。</param>
    /// <returns>追溯结果。</returns>
    public static TraceResult ResolveItemTrace(RouteContext? context, RouteItem? item)
    {
        if (context is null || item is null)
        {
            return TraceResult.Empty;
        }

        var identity = item.Identity;
        var matched = MatchStationsInternal(context, identity);

        // 命中档口 Id 集合（ReceivingScreens 判定用 Matched(i) 全集，非单阶段可承接集）
        var matchedIds = new HashSet<Guid>();
        foreach (var station in matched)
        {
            matchedIds.Add(station.StationId);
        }

        // ExcludedStations：仅「类型命中但被品项黑名单排除」的启用档口，按 (SortOrder, StationId)，最多 20 条
        var excluded = new List<ExcludedStation>();
        foreach (var station in context.EnabledStations)
        {
            if (excluded.Count >= MaxExcludedStations)
            {
                break;
            }

            var reason = ExcludedBy(station.Rule, identity);
            if (reason is not null)
            {
                excluded.Add(new ExcludedStation(station.StationId, station.StationName, reason));
            }
        }

        var excludedArray = excluded.ToArray();
        var path = StagePath(item);
        var stages = new List<TraceStage>(path.Count);
        var screensTruncated = false;

        foreach (var stage in path)
        {
            // MatchedStations = Matched(i) ∩ { s | StageScreens(stage, s) ≠ ∅ }（已过滤本阶段无屏档口），(SortOrder, StationId) 升序
            var stageStations = new List<TraceStation>();
            foreach (var station in matched)
            {
                if (stageStations.Count >= MaxMatchedStations)
                {
                    break;
                }

                if (!Serves(context, station.StationId, stage, nonCompositeOnly: false))
                {
                    continue;
                }

                var matchedBy = MatchedBy(station.Rule, identity) ?? RouteMatchSources.TypeInclude;
                stageStations.Add(new TraceStation(station.StationId, station.StationCode, station.StationName, station.Rule.SortOrder, matchedBy));
            }

            // ReceivingScreens：启用屏中「综合屏 或 绑了任一命中档口」且可见该工序者，按 (TerminalName, TerminalId)
            var receiving = new List<TraceScreen>();
            foreach (var screen in context.EnabledScreens)
            {
                if (!screen.Sees(stage))
                {
                    continue;
                }

                if (!screen.IsComposite && !Intersects(screen.StationIds, matchedIds))
                {
                    continue;
                }

                receiving.Add(BuildTraceScreen(screen, context));
            }

            receiving.Sort(CompareTraceScreens);
            if (receiving.Count > MaxReceivingScreens)
            {
                receiving.RemoveRange(MaxReceivingScreens, receiving.Count - MaxReceivingScreens);
                screensTruncated = true;
            }

            var warnings = new List<string>(3);
            if (matched.Count == 0)
            {
                warnings.Add(RouteTraceWarnings.StageNoStation);
            }

            if (receiving.Count == 0)
            {
                warnings.Add(RouteTraceWarnings.RoleNoScreen);
            }

            if (CountNonCompositeStations(context, matched, stage) >= 2)
            {
                warnings.Add(RouteTraceWarnings.MultiStationSameStage);
            }

            stages.Add(new TraceStage(stage, stageStations, excludedArray, receiving, warnings));
        }

        var itemWarnings = new List<string>(3);
        if (!item.IsEnabled)
        {
            itemWarnings.Add(RouteTraceWarnings.ItemDisabled);
        }

        if (item.IsSoldOut)
        {
            itemWarnings.Add(RouteTraceWarnings.ItemSoldOut);
        }

        if (screensTruncated)
        {
            itemWarnings.Add(RouteTraceWarnings.ScreenListTruncated);
        }

        return new TraceResult(
            item.ItemId,
            item.ItemCode,
            item.ItemName,
            item.DishTypeId,
            item.DishTypeName,
            item.IsEnabled,
            item.IsSoldOut,
            path,
            RouteStagePathSources.DishTypeDefault,
            itemWarnings,
            stages);
    }

    // ═══════════════════════════ 路由矩阵四态（§5.1 唯一真源） ═══════════════════════════

    /// <summary>矩阵单元四态（单次调用入口：内部先 <see cref="Compile"/>；批量场景请用 <see cref="RouteContext"/> 重载）。</summary>
    /// <param name="model">路由输入。</param>
    /// <param name="item">品项。</param>
    /// <param name="station">档口（列）。</param>
    /// <returns>该 (品项 × 档口) 的单元。</returns>
    public static MatrixCell BuildMatrixCell(RouteModel? model, RouteItem item, RouteStation station) =>
        BuildMatrixCell(Compile(model), item, station);

    /// <summary>
    /// 矩阵单元四态（§5.1 唯一真源）：
    /// <code>
    /// Hit    = s ∈ Matched(i)                              // 停用/软删档口恒不命中
    /// Path   = StagePath(i)                                // C3
    /// Served = { st ∈ Path | ∃ 启用屏 t: s.Uid ∈ ScreenStations(t) ∧ st ∈ SeesStage(t) }
    /// !Hit                    → None            (○)
    /// Served == Path          → Active          (●)
    /// Served 非空 且 ⊊ Path   → Skipped         (◐) + MissingStages = Path \ Served
    /// 否则                    → ActiveNoScreen  (●!) + MissingStages = Path
    /// </code>
    /// </summary>
    /// <remarks>综合屏参与 <c>Served</c>（引擎现状：<c>SnapshotLoader.BuildServedStages</c> 同样计入综合屏；§5.1 注）。</remarks>
    /// <param name="context">预编译上下文。</param>
    /// <param name="item">品项。</param>
    /// <param name="station">档口（列）。</param>
    /// <returns>该 (品项 × 档口) 的单元（四态互斥，一态 + 命中来源 + 已承接/缺失工序）。</returns>
    public static MatrixCell BuildMatrixCell(RouteContext? context, RouteItem? item, RouteStation? station)
    {
        if (context is null || item is null || station is null)
        {
            return new MatrixCell(station?.StationId ?? Guid.Empty, RouteCellState.None, null, [], []);
        }

        // Hit = s ∈ Matched(i)：档口须在模型内且启用未软删（Matched(i) = StationMatcher.Match(EnabledStations, i)），再走反选命中
        if (!station.IsEnabled
            || !context.EnabledStationsById.ContainsKey(station.StationId)
            || !StationMatcher.BelongsTo(station.Rule, item.Identity))
        {
            return new MatrixCell(station.StationId, RouteCellState.None, null, [], []);
        }

        var path = StagePathOf(context, item);
        var served = new List<Stage>(path.Count);
        var missing = new List<Stage>(path.Count);
        context.ServedByStation.TryGetValue(station.StationId, out var mask);
        foreach (var stage in path)
        {
            if (mask.Serves(stage, nonCompositeOnly: false))
            {
                served.Add(stage);
            }
            else
            {
                missing.Add(stage);
            }
        }

        var state = missing.Count == 0
            ? RouteCellState.Active
            : served.Count > 0 ? RouteCellState.Skipped : RouteCellState.ActiveNoScreen;

        // 命中已由 StationMatcher.BelongsTo 判定 → 来源只剩 TypeInclude / ItemInclude 两值（与 MatchedBy 同式）
        var matchedBy = IsTypeIncluded(station.Rule, item.Identity)
            ? RouteMatchSources.TypeInclude
            : RouteMatchSources.ItemInclude;

        return new MatrixCell(station.StationId, state, matchedBy, served, missing);
    }

    // ═══════════════════════════ 路由自检 10 项（§3.3） ═══════════════════════════

    /// <summary>路由自检 10 项（单次入口：内部先 <see cref="Compile"/>）。</summary>
    /// <param name="model">路由输入。</param>
    /// <returns>问题实例（一条 = 一个实例；按 §3.3 表 1..10 固定顺序；0 个问题 → 空列表）。</returns>
    public static IReadOnlyList<RoutingFinding> EvaluateSelfCheck(RouteModel? model) =>
        EvaluateSelfCheck(Compile(model));

    /// <summary>
    /// 路由自检 10 项（§3.3 判定式逐项照抄；§3.4「明确不做」的项一律不做）。
    /// </summary>
    /// <remarks>
    /// <para>判定前定义（§3.2）：</para>
    /// <code>
    /// EnabledScreens   = { t | !IsDeleted ∧ IsEnabled }
    /// EnabledStations  = { s | !IsDeleted ∧ Rule.IsEnabled }
    /// ActiveItems      = { i | !IsDeleted ∧ IsEnabled }
    /// ActiveTables     = { tb | !IsDeleted ∧ IsEnabled }
    /// AllNonDeletedTables = { tb | !IsDeleted }
    /// SeesStage(t)     = EffectiveStages.Resolve(t.Type, t.Role, t.VisibleStages)
    /// ServedPairs      = { (s.StationId, st) | ∃ t ∈ EnabledScreens: s.StationId ∈ ScreenStations(t) ∧ st ∈ SeesStage(t) }
    /// Matched(i)       = StationMatcher.Match(EnabledStations, i.Identity)
    /// StagePath(i)     = StagePathParser.Normalize(DishType(i).DefaultStagePath ?? "Prep,Cook,Expo")   // C3
    /// </code>
    /// <para>返回的每条 finding 是「一个 Code 的一个实例」；返回列表按 §3.3 表行序（1..10）分组，组内顺序确定（不依赖字典枚举序）。</para>
    /// </remarks>
    /// <param name="context">预编译上下文。</param>
    /// <returns>问题实例列表（0 个问题 → 空列表）。</returns>
    public static IReadOnlyList<RoutingFinding> EvaluateSelfCheck(RouteContext? context)
    {
        if (context is null)
        {
            return [];
        }

        var findings = new List<RoutingFinding>();

        // 预计算：启用品项 × 命中档口（#1 的 ItemCount 与 #2/#3/#4 共用同一份 Matched(i)）
        var matchedByItem = new List<ItemMatch>(context.ActiveItems.Count);
        var stationItemCounts = new Dictionary<Guid, int>();
        foreach (var item in context.ActiveItems)
        {
            var matched = MatchStationsInternal(context, item.Identity);
            matchedByItem.Add(new ItemMatch(item, matched));
            foreach (var station in matched)
            {
                stationItemCounts[station.StationId] = stationItemCounts.GetValueOrDefault(station.StationId) + 1;
            }
        }

        AddStationNoScreen(findings, context, stationItemCounts);      // #1
        AddStageNoStation(findings, matchedByItem);                     // #2
        AddRoleNoScreen(findings, context, matchedByItem);              // #3
        AddMultiStationSameStage(findings, context, matchedByItem);     // #4
        AddScreenNoStation(findings, context);                          // #5
        AddScreenDisabledButBound(findings, context);                   // #6
        AddAutoCreatedTable(findings, context);                         // #7
        AddTableNoScreen(findings, context);                            // #8
        AddPaneStationOverlap(findings, context);                       // #9
        AddPaneCoverageGap(findings, context);                          // #10

        return findings;
    }

    // —— #1 STATION_NO_SCREEN：∃ s ∈ EnabledStations：¬∃ st ∈ {Prep,Cook,Expo} 使 (s, st) ∈ ServedPairs ——
    private static void AddStationNoScreen(List<RoutingFinding> findings, RouteContext context, Dictionary<Guid, int> stationItemCounts)
    {
        foreach (var station in context.EnabledStations)
        {
            if (context.ServedByStation.TryGetValue(station.StationId, out var mask) && mask.HasAny)
            {
                continue;
            }

            findings.Add(new RoutingFinding(
                RoutingSelfCheckCodes.StationNoScreen,
                RoutingLevels.Error,
                new RoutingImpact(
                    ItemCount: stationItemCounts.GetValueOrDefault(station.StationId),
                    StationCount: 1,
                    ScreenCount: 0,
                    TableCount: 0),
                RoutingActions.ConfigStation,
                [new RoutingRef(RoutingRefKinds.Station, station.StationId, station.StationName)]));
        }
    }

    // —— #2 STAGE_NO_STATION：∃ i ∈ ActiveItems：Matched(i) 为空 ——
    private static void AddStageNoStation(List<RoutingFinding> findings, List<ItemMatch> matchedByItem)
    {
        foreach (var (item, matched) in matchedByItem)
        {
            if (matched.Count != 0)
            {
                continue;
            }

            findings.Add(new RoutingFinding(
                RoutingSelfCheckCodes.StageNoStation,
                RoutingLevels.Error,
                new RoutingImpact(ItemCount: 1, StationCount: 0, ScreenCount: 0, TableCount: 0),
                RoutingActions.ConfigStation,
                [ItemRef(item)]));
        }
    }

    // —— #3 ROLE_NO_SCREEN：∃ i ∈ ActiveItems（Matched(i) ≠ ∅）, ∃ st ∈ StagePath(i)：¬∃ s ∈ Matched(i): StageScreens(st, s) ≠ ∅ ——
    private static void AddRoleNoScreen(List<RoutingFinding> findings, RouteContext context, List<ItemMatch> matchedByItem)
    {
        foreach (var (item, matched) in matchedByItem)
        {
            if (matched.Count == 0)
            {
                continue; // C5：空命中只报 #2
            }

            foreach (var stage in StagePathOf(context, item))
            {
                var served = false;
                foreach (var station in matched)
                {
                    if (Serves(context, station.StationId, stage, nonCompositeOnly: false))
                    {
                        served = true;
                        break;
                    }
                }

                if (served)
                {
                    continue;
                }

                findings.Add(new RoutingFinding(
                    RoutingSelfCheckCodes.RoleNoScreen,
                    RoutingLevels.Error,
                    new RoutingImpact(ItemCount: 1, StationCount: 0, ScreenCount: 0, TableCount: 0),
                    RoutingActions.ConfigTerminal,
                    [ItemRef(item), StageRef(stage)]));
            }
        }
    }

    // —— #4 MULTI_STATION_SAME_STAGE：∃ i, ∃ st：S_st = { s ∈ Matched(i) | ∃ t ∈ NonCompositeScreens: s ∈ ScreenStations(t) ∧ st ∈ SeesStage(t) }，|S_st| ≥ 2 ——
    private static void AddMultiStationSameStage(List<RoutingFinding> findings, RouteContext context, List<ItemMatch> matchedByItem)
    {
        foreach (var (item, matched) in matchedByItem)
        {
            if (matched.Count < 2)
            {
                continue;
            }

            foreach (var stage in StagePathOf(context, item))
            {
                var covering = new List<RouteStation>();
                foreach (var station in matched)
                {
                    if (Serves(context, station.StationId, stage, nonCompositeOnly: true))
                    {
                        covering.Add(station);
                    }
                }

                if (covering.Count < 2)
                {
                    continue;
                }

                // ScreenCount = 覆盖这些档口的非综合屏数（可见该工序且绑了 S_st 中任一档口）
                var coveringIds = new HashSet<Guid>(covering.Count);
                foreach (var station in covering)
                {
                    coveringIds.Add(station.StationId);
                }

                var screenCount = 0;
                foreach (var screen in context.EnabledScreens)
                {
                    if (screen.IsComposite || !screen.Sees(stage))
                    {
                        continue;
                    }

                    foreach (var stationId in screen.StationIds)
                    {
                        if (coveringIds.Contains(stationId))
                        {
                            screenCount++;
                            break;
                        }
                    }
                }

                var refs = new List<RoutingRef>(2 + covering.Count) { ItemRef(item), StageRef(stage) };
                foreach (var station in covering)
                {
                    refs.Add(new RoutingRef(RoutingRefKinds.Station, station.StationId, station.StationName));
                }

                findings.Add(new RoutingFinding(
                    RoutingSelfCheckCodes.MultiStationSameStage,
                    RoutingLevels.Error,
                    new RoutingImpact(ItemCount: 1, StationCount: covering.Count, ScreenCount: screenCount, TableCount: 0),
                    RoutingActions.ConfigStation,
                    refs));
            }
        }
    }

    // —— #5 SCREEN_NO_STATION：∃ t ∈ EnabledScreens：IsComposite(t) == false ∧ ScreenStations(t) == ∅ ——
    private static void AddScreenNoStation(List<RoutingFinding> findings, RouteContext context)
    {
        foreach (var screen in SortScreens(context.EnabledScreens))
        {
            if (screen.IsComposite || screen.StationIds.Count != 0)
            {
                continue;
            }

            findings.Add(new RoutingFinding(
                RoutingSelfCheckCodes.ScreenNoStation,
                RoutingLevels.Warn,
                new RoutingImpact(ItemCount: 0, StationCount: 0, ScreenCount: 1, TableCount: 0),
                RoutingActions.ConfigTerminal,
                [ScreenRef(screen.Screen)]));
        }
    }

    // —— #6 SCREEN_DISABLED_BUT_BOUND：∃ t ∉ EnabledScreens ∧ !t.IsDeleted：(ScreenStations(t) ∩ EnabledStations ≠ ∅) ∧ ∃ s ∈ 该交集 使 ¬∃ st:(s,st) ∈ ServedPairs ——
    private static void AddScreenDisabledButBound(List<RoutingFinding> findings, RouteContext context)
    {
        foreach (var screen in SortScreens(context.AllScreens))
        {
            if (screen.IsDeleted || screen.IsEnabled || screen.StationIds.Count == 0)
            {
                continue;
            }

            var affected = new List<RouteStation>();
            foreach (var station in context.EnabledStations)
            {
                if (!screen.StationIds.Contains(station.StationId))
                {
                    continue;
                }

                if (context.ServedByStation.TryGetValue(station.StationId, out var mask) && mask.HasAny)
                {
                    continue; // 该档口另有启用屏承接 → 不受本停用屏影响
                }

                affected.Add(station);
            }

            if (affected.Count == 0)
            {
                continue;
            }

            var refs = new List<RoutingRef>(1 + affected.Count) { ScreenRef(screen.Screen) };
            foreach (var station in affected)
            {
                refs.Add(new RoutingRef(RoutingRefKinds.Station, station.StationId, station.StationName));
            }

            findings.Add(new RoutingFinding(
                RoutingSelfCheckCodes.ScreenDisabledButBound,
                RoutingLevels.Warn,
                new RoutingImpact(ItemCount: 0, StationCount: affected.Count, ScreenCount: 1, TableCount: 0),
                RoutingActions.ConfigTerminal,
                refs));
        }
    }

    // —— #7 AUTO_CREATED_TABLE：∃ tb ∈ AllNonDeletedTables：tb.IsAutoCreated == true ——
    private static void AddAutoCreatedTable(List<RoutingFinding> findings, RouteContext context)
    {
        foreach (var table in context.NonDeletedTables)
        {
            if (!table.IsAutoCreated)
            {
                continue;
            }

            findings.Add(new RoutingFinding(
                RoutingSelfCheckCodes.AutoCreatedTable,
                RoutingLevels.Info,
                new RoutingImpact(ItemCount: 0, StationCount: 0, ScreenCount: 0, TableCount: 1),
                RoutingActions.ConfigTable,
                [TableRef(table)]));
        }
    }

    // —— #8 TABLE_NO_SCREEN：∃ tb ∈ ActiveTables：¬TablesCovered(tb) ——
    private static void AddTableNoScreen(List<RoutingFinding> findings, RouteContext context)
    {
        foreach (var table in context.ActiveTables)
        {
            if (IsTableCovered(context, table))
            {
                continue;
            }

            findings.Add(new RoutingFinding(
                RoutingSelfCheckCodes.TableNoScreen,
                RoutingLevels.Warn,
                new RoutingImpact(ItemCount: 0, StationCount: 0, ScreenCount: 0, TableCount: 1),
                RoutingActions.ConfigTable,
                [TableRef(table)]));
        }
    }

    /// <summary>
    /// <c>TablesCovered(tb)</c>（§3.2）：∃ t ∈ EnabledScreens：
    /// (桌台列空 ∧ 区域列空) ∨ tb.Uid ∈ ScreenTables(t) ∨ (Normalize(tb.AreaName) ∈ Normalize(ScreenAreas(t))，序数忽略大小写)。
    /// </summary>
    private static bool IsTableCovered(RouteContext context, RouteTable table)
    {
        var area = RowVisibility.NormalizeArea(table.AreaName);
        foreach (var screen in context.EnabledScreens)
        {
            if (screen.TableIds.Count == 0 && screen.AreaSet.Count == 0)
            {
                return true; // 不限桌台 = 全店
            }

            if (screen.TableIds.Contains(table.TableId))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(area) && screen.AreaSet.Contains(area))
            {
                return true;
            }
        }

        return false;
    }

    // —— #9 PANE_STATION_OVERLAP：对每个 EnabledScreens ∧ PaneLayout ≠ "Single"：∃ p1 ≠ p2：ParseGuidSet(p1.StationIds) ∩ ParseGuidSet(p2.StationIds) ≠ ∅ ——
    private static void AddPaneStationOverlap(List<RoutingFinding> findings, RouteContext context)
    {
        foreach (var screen in SortScreens(context.EnabledScreens))
        {
            if (!IsSplitLayout(screen.Screen.PaneLayout))
            {
                continue;
            }

            var panes = PanesOf(context, screen.Screen.TerminalId);
            if (panes.Count < 2)
            {
                continue; // 单个分区不存在 p1 ≠ p2
            }

            // 每个档口出现在几个分区里（单分区内 ParseGuidSet 已去重）
            var paneCounts = new Dictionary<Guid, int>();
            foreach (var pane in panes)
            {
                foreach (var stationId in ParseGuidSet(pane.StationIds))
                {
                    paneCounts[stationId] = paneCounts.GetValueOrDefault(stationId) + 1;
                }
            }

            var overlapping = new List<Guid>();
            foreach (var (stationId, count) in paneCounts)
            {
                if (count >= 2)
                {
                    overlapping.Add(stationId);
                }
            }

            if (overlapping.Count == 0)
            {
                continue;
            }

            var ordered = OrderStationIds(context, overlapping);
            var refs = new List<RoutingRef>(1 + ordered.Count) { ScreenRef(screen.Screen) };
            foreach (var stationId in ordered)
            {
                refs.Add(StationIdRef(context, stationId));
            }

            findings.Add(new RoutingFinding(
                RoutingSelfCheckCodes.PaneStationOverlap,
                RoutingLevels.Error,
                new RoutingImpact(ItemCount: 0, StationCount: ordered.Count, ScreenCount: 1, TableCount: 0),
                RoutingActions.ConfigTerminal,
                refs));
        }
    }

    // —— #10 PANE_COVERAGE_GAP：对每个 EnabledScreens ∧ PaneLayout ≠ "Single"：∪ ParseGuidSet(p.StationIds) ⊉ ScreenStations(t) ——
    private static void AddPaneCoverageGap(List<RoutingFinding> findings, RouteContext context)
    {
        foreach (var screen in SortScreens(context.EnabledScreens))
        {
            if (!IsSplitLayout(screen.Screen.PaneLayout))
            {
                continue;
            }

            var covered = new HashSet<Guid>();
            foreach (var pane in PanesOf(context, screen.Screen.TerminalId))
            {
                covered.UnionWith(ParseGuidSet(pane.StationIds));
            }

            var missing = new List<Guid>();
            foreach (var stationId in screen.StationIds)
            {
                if (!covered.Contains(stationId))
                {
                    missing.Add(stationId);
                }
            }

            if (missing.Count == 0)
            {
                continue;
            }

            var ordered = OrderStationIds(context, missing);
            var refs = new List<RoutingRef>(1 + ordered.Count) { ScreenRef(screen.Screen) };
            foreach (var stationId in ordered)
            {
                refs.Add(StationIdRef(context, stationId));
            }

            findings.Add(new RoutingFinding(
                RoutingSelfCheckCodes.PaneCoverageGap,
                RoutingLevels.Error,
                new RoutingImpact(ItemCount: 0, StationCount: ordered.Count, ScreenCount: 1, TableCount: 0),
                RoutingActions.ConfigTerminal,
                refs));
        }
    }

    // ═══════════════════════════ 内部工具 ═══════════════════════════

    private static IReadOnlyList<RouteStation> MatchStationsInternal(RouteContext context, in ItemIdentity identity)
    {
        var matched = StationMatcher.Match(context.EnabledStationRules, identity);
        if (matched.Count == 0)
        {
            return [];
        }

        var result = new RouteStation[matched.Count];
        for (var i = 0; i < matched.Count; i++)
        {
            result[i] = context.EnabledStationsById[matched[i].StationId];
        }

        return result;
    }

    private static bool IsTypeIncluded(in StationRule rule, in ItemIdentity item) =>
        rule.IncludeTypeIds is not null && rule.IncludeTypeIds.Contains(item.DishTypeId);

    private static IReadOnlyList<Stage> StagePathOf(RouteContext context, RouteItem item) =>
        context.StagePathCache.GetOrAdd(item, static i => StagePath(i));

    private static bool IsItemExcluded(in StationRule rule, in ItemIdentity item) =>
        rule.ExcludeItemIds is not null && rule.ExcludeItemIds.Contains(item.ItemId);

    private static bool Serves(RouteContext context, Guid stationId, Stage stage, bool nonCompositeOnly) =>
        context.ServedByStation.TryGetValue(stationId, out var mask) && mask.Serves(stage, nonCompositeOnly);

    private static int CountNonCompositeStations(RouteContext context, IReadOnlyList<RouteStation> matched, Stage stage)
    {
        var count = 0;
        foreach (var station in matched)
        {
            if (Serves(context, station.StationId, stage, nonCompositeOnly: true))
            {
                count++;
            }
        }

        return count;
    }

    private static bool SeesStage(TerminalType type, Stage? role, string? visibleStages, Stage stage) =>
        EffectiveStages.Resolve(type, role, visibleStages).Contains(stage);

    private static bool Intersects(IReadOnlySet<Guid> left, IReadOnlySet<Guid> right)
    {
        if (left.Count == 0 || right.Count == 0)
        {
            return false;
        }

        // 遍历小集合，大集合 O(1) 查找
        var (small, large) = left.Count <= right.Count ? (left, right) : (right, left);
        foreach (var id in small)
        {
            if (large.Contains(id))
            {
                return true;
            }
        }

        return false;
    }

    private static int StageBit(Stage stage) => 1 << (int)stage;

    private static CompiledScreen CompileScreen(RouteScreen screen)
    {
        var areas = ParseAreaList(screen.TableAreaIds);
        return new CompiledScreen(
            screen,
            EffectiveStages.Resolve(screen.Type, screen.Role, screen.VisibleStages),
            ParseGuidSet(screen.StationIds),
            ParseGuidSet(screen.TableIds),
            areas,
            new HashSet<string>(areas, StringComparer.OrdinalIgnoreCase));
    }

    private static TraceScreen BuildTraceScreen(CompiledScreen screen, RouteContext context)
    {
        var raw = screen.Screen;
        var tableCodes = new List<string>();
        if (screen.TableIds.Count > 0)
        {
            var resolved = new List<RouteTable>();
            foreach (var tableId in screen.TableIds)
            {
                if (context.TablesById.TryGetValue(tableId, out var table))
                {
                    resolved.Add(table);
                }
            }

            resolved.Sort(CompareTables);
            foreach (var table in resolved)
            {
                tableCodes.Add(table.TableCode);
            }
        }

        var areas = screen.Areas;
        var tableScope = RouteTableScopes.All;
        if (screen.TableIds.Count > 0 || areas.Count > 0)
        {
            var parts = new List<string>(tableCodes.Count + areas.Count);
            parts.AddRange(tableCodes);
            foreach (var area in areas)
            {
                parts.Add($"区域:{area}");
            }

            tableScope = string.Join(',', parts);
        }

        return new TraceScreen(
            raw.TerminalId,
            raw.TerminalCode,
            raw.TerminalName,
            raw.Role,
            raw.Type,
            raw.IsOnline,
            raw.EnableOperate,
            tableScope,
            tableCodes,
            areas);
    }

    private static IReadOnlyList<RoutePane> PanesOf(RouteContext context, Guid terminalId) =>
        context.PanesByTerminal.TryGetValue(terminalId, out var panes) ? panes : [];

    private static bool IsSplitLayout(string? paneLayout) =>
        !string.IsNullOrWhiteSpace(paneLayout)
        && !string.Equals(paneLayout.Trim(), RoutePaneLayouts.Single, StringComparison.OrdinalIgnoreCase);

    /// <summary>档口 Id 按 (SortOrder, StationId) 排序；未知档口（已删/脏数据）排最后。</summary>
    private static List<Guid> OrderStationIds(RouteContext context, IEnumerable<Guid> stationIds)
    {
        var list = stationIds.ToList();
        list.Sort((x, y) =>
        {
            var sx = context.StationsById.TryGetValue(x, out var left) ? left.Rule.SortOrder : int.MaxValue;
            var sy = context.StationsById.TryGetValue(y, out var right) ? right.Rule.SortOrder : int.MaxValue;
            var c = sx.CompareTo(sy);
            return c != 0 ? c : x.CompareTo(y);
        });
        return list;
    }

    private static List<CompiledScreen> SortScreens(IEnumerable<CompiledScreen> screens)
    {
        var list = screens.ToList();
        list.Sort((x, y) =>
        {
            var c = string.Compare(x.Screen.TerminalName, y.Screen.TerminalName, StringComparison.Ordinal);
            return c != 0 ? c : x.Screen.TerminalId.CompareTo(y.Screen.TerminalId);
        });
        return list;
    }

    private static int CompareScreens(RouteScreen x, RouteScreen y)
    {
        var c = string.Compare(x.TerminalName, y.TerminalName, StringComparison.Ordinal);
        return c != 0 ? c : x.TerminalId.CompareTo(y.TerminalId);
    }

    private static int CompareTraceScreens(TraceScreen x, TraceScreen y)
    {
        var c = string.Compare(x.TerminalName, y.TerminalName, StringComparison.Ordinal);
        return c != 0 ? c : x.TerminalId.CompareTo(y.TerminalId);
    }

    private static int CompareStations(RouteStation x, RouteStation y)
    {
        var c = x.Rule.SortOrder.CompareTo(y.Rule.SortOrder);
        return c != 0 ? c : x.StationId.CompareTo(y.StationId);
    }

    private static int CompareTables(RouteTable x, RouteTable y)
    {
        var c = string.Compare(x.TableCode, y.TableCode, StringComparison.Ordinal);
        return c != 0 ? c : x.TableId.CompareTo(y.TableId);
    }

    private static int ComparePanes(RoutePane x, RoutePane y)
    {
        var c = x.PaneIndex.CompareTo(y.PaneIndex);
        return c != 0 ? c : x.PaneId.CompareTo(y.PaneId);
    }

    private static RoutingRef ItemRef(RouteItem item) => new(RoutingRefKinds.Item, item.ItemId, item.ItemName);

    private static RoutingRef StageRef(Stage stage) => new(RoutingRefKinds.Stage, null, stage.ToString());

    private static RoutingRef ScreenRef(RouteScreen screen) => new(RoutingRefKinds.Screen, screen.TerminalId, screen.TerminalName);

    private static RoutingRef TableRef(RouteTable table) =>
        new(RoutingRefKinds.Table, table.TableId, string.IsNullOrWhiteSpace(table.TableName) ? table.TableCode : table.TableName);

    private static RoutingRef StationIdRef(RouteContext context, Guid stationId) =>
        new(
            RoutingRefKinds.Station,
            stationId,
            context.StationsById.TryGetValue(stationId, out var station) ? station.StationName : stationId.ToString());

    private readonly record struct ItemMatch(RouteItem Item, IReadOnlyList<RouteStation> Matched);
}

/// <summary>
/// 预编译的路由上下文（<see cref="RouteResolver.Compile"/> 产出）：屏 / 档口 / 品项 / 桌台 / 分区已解析并建好索引，
/// 供追溯 / 矩阵 / 自检批量复用（纯内存、不可变、0 IO）。只作为 <see cref="RouteResolver"/> 各函数的入参。
/// </summary>
public sealed class RouteContext
{
    internal RouteContext()
    {
    }

    /// <summary>全部屏（含停用 / 软删，已解析）。</summary>
    internal IReadOnlyList<CompiledScreen> AllScreens { get; init; } = [];

    /// <summary>启用且未软删的屏（<c>EnabledScreens</c>，输入顺序）。</summary>
    internal IReadOnlyList<CompiledScreen> EnabledScreens { get; init; } = [];

    /// <summary>启用且未软删的档口（<c>EnabledStations</c>，按 <c>(SortOrder, StationId)</c> 升序）。</summary>
    internal IReadOnlyList<RouteStation> EnabledStations { get; init; } = [];

    /// <summary>启用档口按 <c>StationId</c> 查找。</summary>
    internal IReadOnlyDictionary<Guid, RouteStation> EnabledStationsById { get; init; } = new Dictionary<Guid, RouteStation>();

    /// <summary>启用档口的反选规则（直接喂 <c>StationMatcher.Match</c>）。</summary>
    internal IReadOnlyList<StationRule> EnabledStationRules { get; init; } = [];

    /// <summary>全部档口按 <c>StationId</c> 查找（<c>Refs</c> 取名用）。</summary>
    internal IReadOnlyDictionary<Guid, RouteStation> StationsById { get; init; } = new Dictionary<Guid, RouteStation>();

    /// <summary><c>ServedPairs</c> 按档口聚合：位图 = 有启用屏承接的工序（另带「非综合屏」位，C4 专用）。</summary>
    internal IReadOnlyDictionary<Guid, StationServedMask> ServedByStation { get; init; } = new Dictionary<Guid, StationServedMask>();

    /// <summary>启用品项（<c>ActiveItems</c>，按 <c>(ItemCode, ItemId)</c> 升序）。</summary>
    internal IReadOnlyList<RouteItem> ActiveItems { get; init; } = [];

    /// <summary>未软删桌台（<c>AllNonDeletedTables</c>，按 <c>(TableCode, TableId)</c> 升序）。</summary>
    internal IReadOnlyList<RouteTable> NonDeletedTables { get; init; } = [];

    /// <summary>启用且未软删桌台（<c>ActiveTables</c>，按 <c>(TableCode, TableId)</c> 升序）。</summary>
    internal IReadOnlyList<RouteTable> ActiveTables { get; init; } = [];

    /// <summary>未软删桌台按 <c>TableId</c> 查找（<c>TableScope</c> 拼桌号用）。</summary>
    internal IReadOnlyDictionary<Guid, RouteTable> TablesById { get; init; } = new Dictionary<Guid, RouteTable>();

    /// <summary>未软删分区按终端分组（组内按 <c>(PaneIndex, PaneId)</c> 升序）。</summary>
    internal IReadOnlyDictionary<Guid, IReadOnlyList<RoutePane>> PanesByTerminal { get; init; } = new Dictionary<Guid, IReadOnlyList<RoutePane>>();

    /// <summary>
    /// 品项 → 规范化工序路径的记忆表（矩阵逐格调用 <c>StagePath</c> 时避免重复解析字符串；
    /// 并发安全，纯缓存不影响结果）。
    /// </summary>
    internal ConcurrentDictionary<RouteItem, IReadOnlyList<Stage>> StagePathCache { get; } = new();
}

/// <summary>已解析的屏（<see cref="RouteResolver.Compile"/> 内部产物）。</summary>
/// <param name="Screen">原始屏。</param>
/// <param name="Stages">有效可见工序（<c>EffectiveStages.Resolve</c>）。</param>
/// <param name="StationIds">绑定档口集合（<c>ParseGuidSet(StationIds)</c>）。</param>
/// <param name="TableIds">指定桌台集合（<c>ParseGuidSet(TableIds)</c>）。</param>
/// <param name="Areas">区域名列表（已 Trim、去重、配置序）。</param>
/// <param name="AreaSet">区域名查找集（序数忽略大小写）。</param>
internal sealed record CompiledScreen(
    RouteScreen Screen,
    EffectiveStageSet Stages,
    IReadOnlySet<Guid> StationIds,
    IReadOnlySet<Guid> TableIds,
    IReadOnlyList<string> Areas,
    IReadOnlySet<string> AreaSet)
{
    /// <summary>是否综合屏。</summary>
    public bool IsComposite => Screen.Type == TerminalType.Composite;

    /// <summary>是否启用。</summary>
    public bool IsEnabled => Screen.IsEnabled;

    /// <summary>是否软删。</summary>
    public bool IsDeleted => Screen.IsDeleted;

    /// <summary>该屏是否可见该工序。</summary>
    /// <param name="stage">工序。</param>
    /// <returns>可见返回 <see langword="true"/>。</returns>
    public bool Sees(Stage stage) => Stages.Contains(stage);
}

/// <summary>
/// 档口 × 工序承接位图（<c>ServedPairs</c> 的按档口聚合）：<see cref="AllStages"/> 含综合屏，<see cref="NonCompositeStages"/> 仅非综合屏。
/// </summary>
/// <param name="AllStages">任一启用屏（含综合屏）承接的工学位。</param>
/// <param name="NonCompositeStages">仅非综合屏承接的工学位（<c>MULTI_STATION_SAME_STAGE</c> 专用）。</param>
internal readonly record struct StationServedMask(int AllStages, int NonCompositeStages)
{
    /// <summary>是否有任何工序被承接。</summary>
    public bool HasAny => AllStages != 0;

    /// <summary>该工序是否被承接。</summary>
    /// <param name="stage">工序。</param>
    /// <param name="nonCompositeOnly">是否只看非综合屏。</param>
    /// <returns>被承接返回 <see langword="true"/>。</returns>
    public bool Serves(Stage stage, bool nonCompositeOnly)
    {
        var bits = nonCompositeOnly ? NonCompositeStages : AllStages;
        return (bits & (1 << (int)stage)) != 0;
    }
}
