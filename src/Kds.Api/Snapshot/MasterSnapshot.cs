namespace Kds.Api.Snapshot;

using Kds.Core.Domain.Enums;
using Kds.Core.Ports;
using Kds.Core.Reference;

/// <summary>
/// Master 内存投影（红线 1：**屏幕数据来自内存，推送/查询过程 0 次 DB 查询**）。
/// </summary>
/// <remarks>
/// <para>
/// 一份快照整体替换（<see cref="Load"/>），行级变更是「读旧 → 换新记录 → 原子替换」，
/// 读请求只碰 <see cref="Volatile.Read{T}(ref T)"/> 得到的不可变字典，不加锁、不查库。
/// </para>
/// <para>
/// 本类同时是 <see cref="IServedStageProbe"/> 的实现：档口 × 工序的「有屏承接」拓扑在投影时算好，
/// 划单推进（<c>StageProgression</c>）直接查这份集合。
/// </para>
/// </remarks>
public sealed class MasterSnapshot : IServedStageProbe
{
    private readonly object _writeGate = new();
    private readonly HashSet<Guid> _processedClientEventIds = [];

    private MasterSnapshotData _data = MasterSnapshotData.Empty;
    private long _revision;
    private long _configRevision;

    /// <summary>当前投影版本号（每次行变更 +1；终端据此判增量/全量）。</summary>
    public long Revision => Interlocked.Read(ref _revision);

    /// <summary>
    /// 配置版本号：**只在 <see cref="Load"/>（整体替换投影）时 +1**，行级变更（<see cref="UpdateLine"/>）不动。
    /// <para>
    /// 供路由快照缓存判断失效（设计 <c>routing-selfcheck-and-dbsetup.md</c> C14 / §3.5）：路由/矩阵只依赖配置，
    /// 用 <see cref="Revision"/> 判失效会被订单刷爆，故单列一个只随配置加载变化的号。
    /// </para>
    /// </summary>
    public long ConfigRevision => Interlocked.Read(ref _configRevision);

    /// <summary>门店配置。</summary>
    public StoreState Store => Volatile.Read(ref _data).Store;

    /// <summary>整体替换投影（启动加载 / 配置重载）。</summary>
    /// <param name="data">新投影。</param>
    public void Load(MasterSnapshotData data)
    {
        ArgumentNullException.ThrowIfNull(data);

        lock (_writeGate)
        {
            Volatile.Write(ref _data, data);
            Interlocked.Increment(ref _revision);
            Interlocked.Increment(ref _configRevision);
        }
    }

    /// <summary>取一块屏的配置。</summary>
    /// <param name="terminalId">终端 <c>Uid</c>。</param>
    /// <param name="terminal">屏配置。</param>
    public bool TryGetTerminal(Guid terminalId, out TerminalState terminal)
        => Volatile.Read(ref _data).Terminals.TryGetValue(terminalId, out terminal!);

    /// <summary>取该屏可见的候选行（**未做三维过滤**，过滤由 <c>RowVisibility</c> 在组装 pipeline 里做）。</summary>
    public IReadOnlyList<LineState> QueryLines()
    {
        var lines = Volatile.Read(ref _data).Lines;
        var result = new List<LineState>(lines.Count);
        foreach (var line in lines.Values)
        {
            result.Add(line);
        }

        return result;
    }

    /// <summary>取行快照。</summary>
    /// <param name="detailId">明细行主键。</param>
    /// <param name="line">行投影。</param>
    public bool TryGetLine(Guid detailId, out LineState line)
        => Volatile.Read(ref _data).Lines.TryGetValue(detailId, out line!);

    /// <summary>品项快照。</summary>
    /// <param name="dishItemId">品项 <c>Uid</c>。</param>
    /// <param name="dish">品项。</param>
    public bool TryGetDish(Guid dishItemId, out DishState dish)
        => Volatile.Read(ref _data).Dishes.TryGetValue(dishItemId, out dish!);

    /// <summary>取品类展示名（已按门店主语言解析；管理端品项列表用，热路径 0 查库）。</summary>
    /// <param name="dishTypeId">品类 <c>Uid</c>。</param>
    /// <param name="name">品类展示名。</param>
    public bool TryGetDishTypeName(Guid dishTypeId, out string name)
        => Volatile.Read(ref _data).DishTypeNames.TryGetValue(dishTypeId, out name!);

    /// <summary>取品项的沽清快照（仅含存在未结束 <c>SoldOutLog</c> 的品项；热路径 0 查库）。</summary>
    /// <param name="dishItemId">品项 <c>Uid</c>。</param>
    /// <param name="state">品项沽清快照。</param>
    public bool TryGetSoldOut(Guid dishItemId, out SoldOutState state)
        => Volatile.Read(ref _data).SoldOutByDish.TryGetValue(dishItemId, out state!);

    /// <summary>桌台快照。</summary>
    /// <param name="tableId">桌台 <c>Uid</c>。</param>
    /// <param name="table">桌台。</param>
    public bool TryGetTable(Guid tableId, out TableState table)
        => Volatile.Read(ref _data).Tables.TryGetValue(tableId, out table!);

    /// <summary>全部屏配置（管理端查询用，0 查库）。</summary>
    public IReadOnlyCollection<TerminalState> Terminals => [.. Volatile.Read(ref _data).Terminals.Values];

    /// <summary>全部品项（管理端查询用）。</summary>
    public IReadOnlyCollection<DishState> Dishes => [.. Volatile.Read(ref _data).Dishes.Values];

    /// <summary>全部档口（管理端查询用）。</summary>
    public IReadOnlyList<StationState> Stations => Volatile.Read(ref _data).Stations;

    /// <summary>全部桌台（管理端查询用）。</summary>
    public IReadOnlyCollection<TableState> Tables => [.. Volatile.Read(ref _data).Tables.Values];

    /// <summary>行级变更：替换一行并推进 <see cref="Revision"/>。</summary>
    /// <param name="line">变更后的行投影。</param>
    /// <returns>本次变更后的门店 <c>Revision</c>（增量环缓冲要用同一个号，不能让调用方再读一次猜）。</returns>
    public long UpdateLine(LineState line)
    {
        ArgumentNullException.ThrowIfNull(line);

        lock (_writeGate)
        {
            var current = Volatile.Read(ref _data);
            var lines = new Dictionary<Guid, LineState>(current.Lines) { [line.DetailId] = line };
            Volatile.Write(ref _data, current with { Lines = lines });
            return Interlocked.Increment(ref _revision);
        }
    }

    /// <summary>是否已处理过该幂等键（<c>OperationLog.ClientEventId</c> 的内存镜像）。</summary>
    /// <param name="clientEventId">客户端幂等 ID。</param>
    public bool HasProcessed(Guid clientEventId)
    {
        lock (_writeGate)
        {
            return _processedClientEventIds.Contains(clientEventId);
        }
    }

    /// <summary>登记已处理的幂等键。</summary>
    /// <param name="clientEventId">客户端幂等 ID。</param>
    public void MarkProcessed(Guid clientEventId)
    {
        lock (_writeGate)
        {
            _processedClientEventIds.Add(clientEventId);
        }
    }

    /// <inheritdoc />
    public bool IsServed(Guid stationId, Stage stage) => Volatile.Read(ref _data).ServedStages.Contains((stationId, stage));

    /// <summary>按命中集合取出档口规则（保持投影顺序，供 <c>StationMatcher.ResolveCurrentStation</c> 选主档口）。</summary>
    /// <param name="stationIds">命中档口集合。</param>
    public IReadOnlyList<StationRule> ResolveStationRules(IReadOnlySet<Guid> stationIds)
    {
        ArgumentNullException.ThrowIfNull(stationIds);

        var rules = new List<StationRule>(stationIds.Count);
        foreach (var station in Volatile.Read(ref _data).Stations)
        {
            if (stationIds.Contains(station.Rule.StationId))
            {
                rules.Add(station.Rule);
            }
        }

        return rules;
    }
}
