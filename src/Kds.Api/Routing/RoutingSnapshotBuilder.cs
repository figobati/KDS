namespace Kds.Api.Routing;

using Kds.Api.Snapshot;
using Kds.Core.Domain.Enums;
using Kds.Core.Engine;
using Kds.Core.Routing;
using Kds.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// 路由快照组装产物：<see cref="RouteModel"/> + 规模截断标记（设计 §3.5）。
/// </summary>
/// <param name="Model">路由解析输入（纯内存）。</param>
/// <param name="PaneCount">屏内分区行数（<see cref="RouteModel.Panes"/> 计数；V1 恒 0）。</param>
/// <param name="Truncated">是否有任一维度超过规模上限被截断（超限时由缓存追加 <c>ROUTING_SCALE_EXCEEDED</c>）。</param>
/// <param name="DishTypeSortOrder">品类 <c>DishType.Uid</c> → <c>DishType.SortOrder</c>（矩阵默认排序「品类」键用，§5.2）。</param>
public sealed record RoutingModelBuild(
    RouteModel Model,
    int PaneCount,
    bool Truncated,
    IReadOnlyDictionary<Guid, int> DishTypeSortOrder);

/// <summary>
/// 把 <see cref="MasterSnapshot"/> + <c>DishType</c> + <c>TerminalPane</c> 装成 <see cref="RouteModel"/> 的**唯一**组装点
/// （设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §3.5 / §3.6）。
/// </summary>
/// <remarks>
/// <para>
/// 数据来源（§3.5）：Master 内存快照（屏 / 档口 / 品项 / 桌台）+ **2 条批量读**（<c>DishType</c> 与 <c>TerminalPane</c>，
/// 均 <c>!IsDeleted</c>）；**不查** <c>OrderDetail</c> / <c>OrderHeader</c> / <c>PrintJob</c>。
/// 只在 <see cref="RoutingCache"/> 重建时调用（管理端只读路由端点 / 统一健康检查），屏推送 / 划单路径不调用。
/// </para>
/// <para>
/// 不在此处解析「命中 / 可见 / 四态」：那些判定唯一真源是 <see cref="RouteResolver"/>（§3.6 禁止两套口径）。
/// </para>
/// </remarks>
public sealed class RoutingSnapshotBuilder
{
    /// <summary>规模上限（§3.5 防误配炸内存）：品项 5000。</summary>
    public const int MaxItems = 5000;

    /// <summary>规模上限（§3.5）：档口 200。</summary>
    public const int MaxStations = 200;

    /// <summary>规模上限（§3.5）：屏幕 500。</summary>
    public const int MaxScreens = 500;

    /// <summary>规模上限（§3.5）：桌台 5000。</summary>
    public const int MaxTables = 5000;

    private readonly KdsDbContext _db;
    private readonly MasterSnapshot _snapshot;

    /// <summary>构造组装器（scoped：与请求同一个 <see cref="KdsDbContext"/>）。</summary>
    /// <param name="db">门店运行库上下文（只做 2 条批量读）。</param>
    /// <param name="snapshot">Master 内存投影。</param>
    public RoutingSnapshotBuilder(KdsDbContext db, MasterSnapshot snapshot)
    {
        _db = db;
        _snapshot = snapshot;
    }

    /// <summary>组装 <see cref="RouteModel"/>（2 条批量读 → 内存投影；超限截断并置 <c>Truncated</c>）。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>路由输入模型与规模信息。</returns>
    public async Task<RoutingModelBuild> BuildAsync(CancellationToken cancellationToken = default)
    {
        var store = _snapshot.Store;
        var mainLang = string.IsNullOrWhiteSpace(store.MainLang) ? "zh-CN" : store.MainLang;

        // ① 批量读 1/2：DishType（!IsDeleted；Uid / TypeName / DefaultStagePath / SortOrder）
        var dishTypes = await _db.DishTypes
            .AsNoTracking()
            .Where(x => !x.IsDeleted)
            .Select(x => new { x.Uid, x.TypeName, x.DefaultStagePath, x.SortOrder })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var dishTypeById = new Dictionary<Guid, (string Name, string? StagePath)>(dishTypes.Count);
        var dishTypeSortOrder = new Dictionary<Guid, int>(dishTypes.Count);
        foreach (var dishType in dishTypes)
        {
            dishTypeById[dishType.Uid] = (ResolveName(dishType.TypeName, mainLang), dishType.DefaultStagePath);
            dishTypeSortOrder[dishType.Uid] = dishType.SortOrder;
        }

        // ② 批量读 2/2：TerminalPane（!IsDeleted；V1 业务行数恒 0）
        var panes = await _db.TerminalPanes
            .AsNoTracking()
            .Where(x => !x.IsDeleted)
            .Select(x => new { x.Uid, x.TerminalId, x.PaneIndex, x.StationIds })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        // ③ 品项（Master 内存投影；含停用行，ActiveItems 过滤由 RouteResolver 统一做）
        var items = new List<RouteItem>(_snapshot.Dishes.Count);
        foreach (var dish in _snapshot.Dishes)
        {
            var typeName = string.Empty;
            string? stagePath = null;
            if (dish.DishTypeId is { } dishTypeId && dishTypeById.TryGetValue(dishTypeId, out var type))
            {
                typeName = type.Name;
                stagePath = type.StagePath;
            }

            items.Add(new RouteItem(
                dish.Uid,
                dish.ItemCode,
                dish.Name,
                dish.DishTypeId,
                typeName,
                stagePath,
                dish.IsEnabled,
                dish.IsSoldOut,
                IsDeleted: false));
        }

        items.Sort(static (left, right) =>
        {
            var byCode = string.CompareOrdinal(left.ItemCode, right.ItemCode);
            return byCode != 0 ? byCode : left.ItemId.CompareTo(right.ItemId);
        });

        // ④ 档口（Master 投影顺序 = 已按 (SortOrder, Uid) 排好；软删行不进投影）
        var stations = new List<RouteStation>(_snapshot.Stations.Count);
        foreach (var station in _snapshot.Stations)
        {
            stations.Add(new RouteStation(station.Rule, station.StationCode, station.Name, IsDeleted: false));
        }

        // ⑤ 屏（Master 投影；含停用行——#6 / #8 需要看停用屏，判定由 RouteResolver 统一做）
        var screens = new List<RouteScreen>(_snapshot.Terminals.Count);
        foreach (var terminal in _snapshot.Terminals)
        {
            screens.Add(new RouteScreen(
                terminal.Uid,
                terminal.TerminalCode,
                terminal.TerminalName,
                terminal.Type,
                terminal.Role,
                VisibleStages: JoinStages(terminal.VisibleStages),
                StationIds: JoinGuids(terminal.StationIds),
                TableIds: JoinGuids(terminal.TableIds),
                TableAreaIds: JoinStrings(terminal.TableAreaIds),
                terminal.IsEnabled,
                IsDeleted: false,
                PaneLayout: string.IsNullOrWhiteSpace(terminal.PaneLayout) ? RoutePaneLayouts.Single : terminal.PaneLayout,
                terminal.EnableOperate,
                IsOnline: false));
        }

        screens.Sort(static (left, right) =>
        {
            var byName = string.CompareOrdinal(left.TerminalName, right.TerminalName);
            return byName != 0 ? byName : left.TerminalId.CompareTo(right.TerminalId);
        });

        // ⑥ 桌台（Master 投影；含停用行——AllNonDeletedTables / ActiveTables 由 RouteResolver 区分）
        var tables = new List<RouteTable>(_snapshot.Tables.Count);
        foreach (var table in _snapshot.Tables)
        {
            tables.Add(new RouteTable(
                table.Uid,
                table.TableCode,
                table.TableName,
                table.AreaName,
                table.SortOrder,
                table.IsEnabled,
                table.IsAutoCreated,
                IsDeleted: false));
        }

        tables.Sort(static (left, right) =>
        {
            var byCode = string.CompareOrdinal(left.TableCode, right.TableCode);
            return byCode != 0 ? byCode : left.TableId.CompareTo(right.TableId);
        });

        // ⑦ 屏内分区
        var routePanes = new List<RoutePane>(panes.Count);
        foreach (var pane in panes)
        {
            routePanes.Add(new RoutePane(pane.Uid, pane.TerminalId, pane.PaneIndex, pane.StationIds, IsDeleted: false));
        }

        // ⑧ 规模上限（§3.5）：超限截断扫描 + 置 Truncated（不抛）
        var truncated = false;
        if (items.Count > MaxItems)
        {
            items = items.GetRange(0, MaxItems);
            truncated = true;
        }

        if (stations.Count > MaxStations)
        {
            stations = stations.GetRange(0, MaxStations);
            truncated = true;
        }

        if (screens.Count > MaxScreens)
        {
            screens = screens.GetRange(0, MaxScreens);
            truncated = true;
        }

        if (tables.Count > MaxTables)
        {
            tables = tables.GetRange(0, MaxTables);
            truncated = true;
        }

        return new RoutingModelBuild(
            new RouteModel(screens, stations, items, tables, routePanes),
            routePanes.Count,
            truncated,
            dishTypeSortOrder);
    }

    private static string? JoinStages(Kds.Core.Reference.EffectiveStageSet stages)
    {
        if (stages.IsEmpty)
        {
            return null;
        }

        var ordered = stages.Stages.OrderBy(stage => (int)stage).Select(stage => stage.ToString());
        return string.Join(",", ordered);
    }

    private static string? JoinGuids(IReadOnlySet<Guid> ids)
    {
        if (ids.Count == 0)
        {
            return null;
        }

        return "," + string.Join(",", ids.Select(id => id.ToString("D"))) + ",";
    }

    private static string? JoinStrings(IReadOnlySet<string> values)
    {
        if (values.Count == 0)
        {
            return null;
        }

        var ordered = values.OrderBy(value => value, StringComparer.Ordinal);
        return string.Join(",", ordered);
    }

    /// <summary>LocalizedText JSON → 展示名（与 <c>SnapshotLoader.ResolveName</c> 同口径；解析不出时回落原串）。</summary>
    private static string ResolveName(string? localizedJson, string mainLang)
    {
        if (string.IsNullOrWhiteSpace(localizedJson))
        {
            return string.Empty;
        }

        if (localizedJson.TrimStart().StartsWith('{'))
        {
            var name = MergeBaseNameResolver.Resolve(localizedJson, mainLang);
            return string.IsNullOrEmpty(name) ? localizedJson : name;
        }

        return localizedJson;
    }
}
