namespace Kds.Core.Routing;

using Kds.Core.Domain.Enums;
using Kds.Core.Reference;

/// <summary>
/// 路由自检项级别（设计 §3.1：PRD「致命 / 高」→ <see cref="Error"/>、「中」→ <see cref="Warn"/>、「低」→ <see cref="Info"/>）。
/// 契约闭集（线上值），只增不改。
/// </summary>
public static class RoutingLevels
{
    /// <summary>错误（致命 / 高）。</summary>
    public const string Error = "Error";

    /// <summary>警告（中）。</summary>
    public const string Warn = "Warn";

    /// <summary>提示（低）。</summary>
    public const string Info = "Info";
}

/// <summary>
/// 路由自检 10 项的码 / 级别 / Action（设计 §3.3 逐项口径；码为契约闭集，只增不改）。
/// <para>
/// 固定顺序见 <see cref="All"/>（§3.3 表 1..10 行序）；<see cref="LevelOf"/> / <see cref="ActionOf"/> 返回 §3.3 表定值，
/// 供 Api 层构造「10 项固定清单（含通过行）」与统一健康检查的 <c>Action</c> 字段。
/// </para>
/// </summary>
public static class RoutingSelfCheckCodes
{
    /// <summary>统一健康检查类别名（恒 <c>Routing</c>）。</summary>
    public const string Category = "Routing";

    /// <summary>#1 档口没有绑定任何屏幕（Error）。</summary>
    public const string StationNoScreen = "STATION_NO_SCREEN";

    /// <summary>#2 品项没有匹配任何档口（Error）。</summary>
    public const string StageNoStation = "STAGE_NO_STATION";

    /// <summary>#3 品项某工序没有屏幕承接（Error）。</summary>
    public const string RoleNoScreen = "ROLE_NO_SCREEN";

    /// <summary>#4 同一品项在同一工序被多个档口同时看到（Error，综合屏除外）。</summary>
    public const string MultiStationSameStage = "MULTI_STATION_SAME_STAGE";

    /// <summary>#5 非综合屏没有绑定任何档口（Warn）。</summary>
    public const string ScreenNoStation = "SCREEN_NO_STATION";

    /// <summary>#6 已停用的屏幕还绑着档口且该档口因此无可用屏（Warn）。</summary>
    public const string ScreenDisabledButBound = "SCREEN_DISABLED_BUT_BOUND";

    /// <summary>#7 系统自动创建的桌台（Info）。</summary>
    public const string AutoCreatedTable = "AUTO_CREATED_TABLE";

    /// <summary>#8 启用的桌台未被任何启用屏的桌台范围覆盖（Warn）。</summary>
    public const string TableNoScreen = "TABLE_NO_SCREEN";

    /// <summary>#9 分屏屏幕的多个分区绑定了同一个档口（Error，V1.1）。</summary>
    public const string PaneStationOverlap = "PANE_STATION_OVERLAP";

    /// <summary>#10 分屏屏幕的分区没有覆盖全部档口（Error，V1.1）。</summary>
    public const string PaneCoverageGap = "PANE_COVERAGE_GAP";

    /// <summary>十项码的固定顺序（§3.3 表 1..10 行序）。</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        StationNoScreen,
        StageNoStation,
        RoleNoScreen,
        MultiStationSameStage,
        ScreenNoStation,
        ScreenDisabledButBound,
        AutoCreatedTable,
        TableNoScreen,
        PaneStationOverlap,
        PaneCoverageGap,
    ];

    /// <summary>查 §3.3 定的级别（<c>Error|Warn|Info</c>）；未知码返回空串。</summary>
    /// <param name="code">自检项码。</param>
    /// <returns>级别线上值。</returns>
    public static string LevelOf(string code) => code switch
    {
        StationNoScreen or StageNoStation or RoleNoScreen or MultiStationSameStage or PaneStationOverlap or PaneCoverageGap => RoutingLevels.Error,
        ScreenNoStation or ScreenDisabledButBound or TableNoScreen => RoutingLevels.Warn,
        AutoCreatedTable => RoutingLevels.Info,
        _ => string.Empty,
    };

    /// <summary>查 §3.3 定的修复入口 Action；未知码返回空串。</summary>
    /// <param name="code">自检项码。</param>
    /// <returns>Action 线上值。</returns>
    public static string ActionOf(string code) => code switch
    {
        StationNoScreen or StageNoStation or MultiStationSameStage => RoutingActions.ConfigStation,
        RoleNoScreen or ScreenNoStation or ScreenDisabledButBound or PaneStationOverlap or PaneCoverageGap => RoutingActions.ConfigTerminal,
        AutoCreatedTable or TableNoScreen => RoutingActions.ConfigTable,
        _ => string.Empty,
    };
}

/// <summary>自检项的修复入口 Action（设计 §3.7 / 附录 B 闭集前缀 <c>Config.*</c>）。</summary>
public static class RoutingActions
{
    /// <summary>去配置档口（反选规则）。</summary>
    public const string ConfigStation = "Config.Station";

    /// <summary>去配置屏幕（终端）。</summary>
    public const string ConfigTerminal = "Config.Terminal";

    /// <summary>去配置桌台。</summary>
    public const string ConfigTable = "Config.Table";

    /// <summary>去配置菜品（保留，路由自检 10 项当前不使用）。</summary>
    public const string ConfigDish = "Config.Dish";
}

/// <summary>自检项 <c>Refs[].Kind</c> 闭集（设计 §3.7）。</summary>
public static class RoutingRefKinds
{
    /// <summary>品项。</summary>
    public const string Item = "Item";

    /// <summary>档口。</summary>
    public const string Station = "Station";

    /// <summary>屏幕（终端）。</summary>
    public const string Screen = "Screen";

    /// <summary>桌台。</summary>
    public const string Table = "Table";

    /// <summary>工序（无 Uid，Name 为 <c>Prep|Cook|Expo</c>）。</summary>
    public const string Stage = "Stage";

    /// <summary>屏内分区（预留；当前自检项未使用）。</summary>
    public const string Pane = "Pane";
}

/// <summary>
/// 命中 / 排除规则来源三值（设计 §3.2 / §4.4 / 附录 B）：
/// <see cref="TypeInclude"/>（<c>MatchedBy</c>）、<see cref="ItemInclude"/>（<c>MatchedBy</c>）、
/// <see cref="TypeIncludeExclude"/> 仅作 <c>ExcludedStations[].Reason</c>（类型命中但被品项黑名单剔除 → 未命中）。
/// </summary>
public static class RouteMatchSources
{
    /// <summary>类型命中且未被品项黑名单排除。</summary>
    public const string TypeInclude = "TypeInclude";

    /// <summary>品类未命中、品项白名单命中。</summary>
    public const string ItemInclude = "ItemInclude";

    /// <summary>品类命中但被 <c>ExcludeItemIds</c> 排除（黑名单优先）→ 未命中。</summary>
    public const string TypeIncludeExclude = "TypeIncludeExclude";
}

/// <summary>追溯 <c>StagePathSource</c> 闭集（设计 §4.3）。本期仅 <see cref="DishTypeDefault"/>。</summary>
public static class RouteStagePathSources
{
    /// <summary>入口工序路径来自 <c>DishType.DefaultStagePath</c>（§3.6 C3：本期不读 <c>Workflow</c>）。</summary>
    public const string DishTypeDefault = "DishTypeDefault";
}

/// <summary>追溯 <c>Warnings</c> 闭集（设计 §4.3，item 级与 stage 级）。</summary>
public static class RouteTraceWarnings
{
    /// <summary>（item 级）品项已停用。</summary>
    public const string ItemDisabled = "ITEM_DISABLED";

    /// <summary>（item 级）品项已沽清。</summary>
    public const string ItemSoldOut = "ITEM_SOLD_OUT";

    /// <summary>（item 级）<c>ReceivingScreens</c> 超过 200 块被截断。</summary>
    public const string ScreenListTruncated = "SCREEN_LIST_TRUNCATED";

    /// <summary>（stage 级）品项未命中任何档口（每个阶段都带）。</summary>
    public const string StageNoStation = "STAGE_NO_STATION";

    /// <summary>（stage 级）该阶段没有接收屏（<c>ReceivingScreens == ∅</c>）。</summary>
    public const string RoleNoScreen = "ROLE_NO_SCREEN";

    /// <summary>（stage 级）该阶段非综合屏覆盖 ≥ 2 个命中档口（重复出品）。</summary>
    public const string MultiStationSameStage = "MULTI_STATION_SAME_STAGE";
}

/// <summary>追溯 <c>TableScope</c> 固定文本（设计 §4.3）。</summary>
public static class RouteTableScopes
{
    /// <summary>桌台范围两列都空 = 不限桌台（全店）。</summary>
    public const string All = "All";
}

/// <summary>屏幕分区布局闭集值（设计 §3.3 #9/#10；V1 恒 <see cref="Single"/>）。</summary>
public static class RoutePaneLayouts
{
    /// <summary>单屏（V1 默认；分屏两项不参与判定）。</summary>
    public const string Single = "Single";
}

/// <summary>路由矩阵单元格四态（设计 §5.1 / 附录 B 闭集）。序列化用枚举名（<c>Active|Skipped|None|ActiveNoScreen</c>）。</summary>
public enum RouteCellState
{
    /// <summary>● 命中且 <c>StagePath</c> 全部工序都有屏承接。</summary>
    Active = 0,

    /// <summary>◐ 命中但部分工序被跳过（<c>MissingStages = Path \ Served</c>）。</summary>
    Skipped = 1,

    /// <summary>○ 未命中（反选规则不命中 / 档口未启用）。</summary>
    None = 2,

    /// <summary>●! 命中但该档口没有任何可用屏（<c>MissingStages = Path</c>）。</summary>
    ActiveNoScreen = 3,
}

// ═══════════════════════════ 输入模型（RouteModel） ═══════════════════════════

/// <summary>
/// 屏配置的原始输入（对应 <c>TerminalConfig</c> 参与路由判定的字段，原样传入，由 <see cref="RouteResolver"/> 解析）。
/// </summary>
/// <remarks>
/// <c>StationIds</c> / <c>TableIds</c> / <c>TableAreaIds</c> / <c>VisibleStages</c> 保持库里的逗号分隔原文，
/// 解析与推导（<c>EffectiveStages.Resolve</c>、<c>ParseGuidSet</c>）统一在 <see cref="RouteResolver"/> 内做，
/// 保证「屏能看到哪些工序 / 哪些档口」只有一处实现。
/// 空值语义**不对称**：<c>StationIds</c> 空 = 不绑任何档口；<c>TableIds</c> 与 <c>TableAreaIds</c> 都空 = 不限桌台（全店）。
/// </remarks>
/// <param name="TerminalId">终端 <c>TerminalConfig.Uid</c>。</param>
/// <param name="TerminalCode">终端编码。</param>
/// <param name="TerminalName">终端名（已解析的展示名）。</param>
/// <param name="Type">终端类型（<c>Station</c> / <c>Composite</c>）。</param>
/// <param name="Role">屏角色（只看这一道工序）；<see langword="null"/> = 未配角色。</param>
/// <param name="VisibleStages">可见工序配置原文（逗号分隔，如 <c>"Prep,Cook"</c>）；空 → 按 <see cref="Role"/> 推导。</param>
/// <param name="StationIds">绑定档口集合原文（逗号分隔 GUID）。</param>
/// <param name="TableIds">指定桌台集合原文（逗号分隔 GUID）。</param>
/// <param name="TableAreaIds">指定区域集合原文（逗号分隔区域名，与桌台是并集）。</param>
/// <param name="IsEnabled">是否启用。</param>
/// <param name="IsDeleted">是否软删。</param>
/// <param name="PaneLayout">分区布局原文（<c>Single</c> / <c>Split2</c> / <c>Split3</c> …）。</param>
/// <param name="EnableOperate">本屏是否有划单权限（追溯输出原样回显）。</param>
/// <param name="IsOnline">最近心跳是否在线（追溯输出原样回显；由 Api 层从在线态注入）。</param>
public sealed record RouteScreen(
    Guid TerminalId,
    string TerminalCode,
    string TerminalName,
    TerminalType Type,
    Stage? Role = null,
    string? VisibleStages = null,
    string? StationIds = null,
    string? TableIds = null,
    string? TableAreaIds = null,
    bool IsEnabled = true,
    bool IsDeleted = false,
    string PaneLayout = RoutePaneLayouts.Single,
    bool EnableOperate = true,
    bool IsOnline = false);

/// <summary>
/// 档口输入（反选规则 + 展示字段）。
/// </summary>
/// <remarks><see cref="IsEnabled"/> 是派生量 = <c>Rule.IsEnabled &amp;&amp; !IsDeleted</c>（停用 / 软删档口不参与命中与自检）。</remarks>
/// <param name="Rule">档口反选规则（判定唯一口径，走 <c>StationMatcher</c>）。</param>
/// <param name="StationCode">档口编码。</param>
/// <param name="StationName">档口名（已解析的展示名）。</param>
/// <param name="IsDeleted">是否软删（软删档口不参与任何判定）。</param>
public sealed record RouteStation(
    StationRule Rule,
    string StationCode = "",
    string StationName = "",
    bool IsDeleted = false)
{
    /// <summary>档口 <c>Station.Uid</c>。</summary>
    public Guid StationId => Rule.StationId;

    /// <summary>排序序号（越小越先承接）。</summary>
    public int SortOrder => Rule.SortOrder;

    /// <summary>是否参与路由（启用且未软删）。</summary>
    public bool IsEnabled => Rule.IsEnabled && !IsDeleted;
}

/// <summary>
/// 品项输入（路由判定的最小字段集）。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="StagePath"/> 存 <c>DishType.DefaultStagePath</c> 原文（可为空 → 回落 <c>Prep,Cook,Expo</c>）。
/// <b>§3.6 C3 口径</b>：本期「入口工序路径」只读 <c>DishType.DefaultStagePath</c>，**不读**
/// <c>Workflow(Item)</c> / <c>Workflow(Type)</c>（PRD 侧已知缺口，另卡接线；接线后由组装点把解析后的路径填入本字段，
/// <see cref="RouteResolver.StagePath"/> 仍是唯一出口，自检 / 追溯 / 矩阵自动跟随）。
/// </para>
/// </remarks>
/// <param name="ItemId">品项 <c>DishItem.Uid</c>。</param>
/// <param name="ItemCode">品项编码。</param>
/// <param name="ItemName">品项名（已解析的展示名）。</param>
/// <param name="DishTypeId">品类 <c>DishType.Uid</c>；无类型为 <see langword="null"/>（按 <see cref="Guid.Empty"/> 参与反选）。</param>
/// <param name="DishTypeName">品类名（已解析的展示名）。</param>
/// <param name="StagePath">入口工序路径原文（<c>DishType.DefaultStagePath</c>，C3）。</param>
/// <param name="IsEnabled">是否启用（停用品项不进自检，追溯仍可查）。</param>
/// <param name="IsSoldOut">是否沽清（追溯 <c>ITEM_SOLD_OUT</c>）。</param>
/// <param name="IsDeleted">是否软删。</param>
public sealed record RouteItem(
    Guid ItemId,
    string ItemCode,
    string ItemName,
    Guid? DishTypeId,
    string DishTypeName = "",
    string? StagePath = null,
    bool IsEnabled = true,
    bool IsSoldOut = false,
    bool IsDeleted = false)
{
    /// <summary>档口反选用的品项身份（无品类 → <see cref="Guid.Empty"/>）。</summary>
    public ItemIdentity Identity => new(ItemId, DishTypeId ?? Guid.Empty);
}

/// <summary>桌台输入（桌台范围覆盖判定 + <c>TableScope</c> 拼串）。</summary>
/// <param name="TableId">桌台 <c>DiningTable.Uid</c>。</param>
/// <param name="TableCode">桌台编码（<c>TableScopeTables[]</c> 用）。</param>
/// <param name="TableName">桌台名（展示 / <c>Refs</c> 用；空则用 <paramref name="TableCode"/>）。</param>
/// <param name="AreaName">区域名（厅面）；<see langword="null"/> = 未分区（只能逐桌勾选覆盖）。</param>
/// <param name="SortOrder">排序序号（<c>TableScope</c> 桌号按它排序）。</param>
/// <param name="IsEnabled">是否启用（停用桌台不报 <c>TABLE_NO_SCREEN</c>）。</param>
/// <param name="IsAutoCreated">是否系统自动创建（<c>AUTO_CREATED_TABLE</c>）。</param>
/// <param name="IsDeleted">是否软删。</param>
public sealed record RouteTable(
    Guid TableId,
    string TableCode,
    string TableName = "",
    string? AreaName = null,
    int SortOrder = 0,
    bool IsEnabled = true,
    bool IsAutoCreated = false,
    bool IsDeleted = false);

/// <summary>屏内分区输入（<c>TerminalPane</c>；V1.1 预留，V1 业务行数恒 0）。</summary>
/// <param name="PaneId">分区 <c>TerminalPane.Uid</c>。</param>
/// <param name="TerminalId">所属终端 <c>TerminalConfig.Uid</c>。</param>
/// <param name="PaneIndex">分区序号（0 起，按它排序）。</param>
/// <param name="StationIds">分区块绑定的档口集合原文（逗号分隔 GUID）。</param>
/// <param name="IsDeleted">是否软删（软删分区不参与判定）。</param>
/// <param name="PaneTitle">分区标题（预留）。</param>
public sealed record RoutePane(
    Guid PaneId,
    Guid TerminalId,
    int PaneIndex,
    string? StationIds,
    bool IsDeleted = false,
    string? PaneTitle = null);

/// <summary>
/// 路由解析的完整输入（纯内存快照：<c>RoutingSnapshotBuilder</c> 由 <c>MasterSnapshot</c> + <c>DishType</c> + <c>TerminalPane</c> 组装）。
/// 传空列表 / 传 <see langword="null"/> 一律按空处理（不抛异常）。
/// </summary>
/// <param name="Screens">屏（含停用 / 软删行：判定自行过滤，追溯 / 自检按口径区分）。</param>
/// <param name="Stations">档口（含停用 / 软删行）。</param>
/// <param name="Items">品项（含停用 / 软删行）。</param>
/// <param name="Tables">桌台（含停用 / 软删行）。</param>
/// <param name="Panes">屏内分区（含软删行）。</param>
public sealed record RouteModel(
    IReadOnlyList<RouteScreen> Screens,
    IReadOnlyList<RouteStation> Stations,
    IReadOnlyList<RouteItem> Items,
    IReadOnlyList<RouteTable> Tables,
    IReadOnlyList<RoutePane> Panes)
{
    /// <summary>空模型（全店无屏无档口无品项无桌台）。</summary>
    public static RouteModel Empty { get; } = new([], [], [], [], []);
}

// ═══════════════════════════ 追溯输出模型（§4.2 / §4.3） ═══════════════════════════

/// <summary>追溯某阶段下可承接的命中档口（§4.2 <c>MatchedStations[]</c>）。</summary>
/// <param name="StationId">档口 Uid。</param>
/// <param name="StationCode">档口编码。</param>
/// <param name="StationName">档口名。</param>
/// <param name="SortOrder">排序序号。</param>
/// <param name="MatchedBy">命中规则来源：<see cref="RouteMatchSources.TypeInclude"/> / <see cref="RouteMatchSources.ItemInclude"/>。</param>
public sealed record TraceStation(
    Guid StationId,
    string StationCode,
    string StationName,
    int SortOrder,
    string MatchedBy);

/// <summary>追溯的被排除档口（仅「类型命中但被品项黑名单剔除」，§4.2 <c>ExcludedStations[]</c>）。</summary>
/// <param name="StationId">档口 Uid。</param>
/// <param name="StationName">档口名。</param>
/// <param name="Reason">恒 <see cref="RouteMatchSources.TypeIncludeExclude"/>。</param>
public sealed record ExcludedStation(Guid StationId, string StationName, string Reason);

/// <summary>追溯的接收屏（§4.2 <c>ReceivingScreens[]</c>；三维范围中的桌台范围以 <see cref="TableScope"/> 给出）。</summary>
/// <param name="TerminalId">终端 Uid。</param>
/// <param name="TerminalCode">终端编码。</param>
/// <param name="TerminalName">终端名。</param>
/// <param name="Role">屏角色；<see langword="null"/> = 未配角色。</param>
/// <param name="Type">终端类型。</param>
/// <param name="Online">是否在线。</param>
/// <param name="EnableOperate">是否有划单权限。</param>
/// <param name="TableScope">
/// 桌台范围文本（§4.3）：两列都空 → <c>All</c>；否则桌号按 <c>SortOrder</c> 逗号拼接，
/// 区域非空时追加 <c>区域:{AreaName}</c> 片段（区域按配置序）。
/// </param>
/// <param name="TableScopeTables">桌号数组（结构化；未知/已删桌台忽略）。</param>
/// <param name="TableScopeAreas">区域名数组（结构化；已 Trim、去重、配置序）。</param>
public sealed record TraceScreen(
    Guid TerminalId,
    string TerminalCode,
    string TerminalName,
    Stage? Role,
    TerminalType Type,
    bool Online,
    bool EnableOperate,
    string TableScope,
    IReadOnlyList<string> TableScopeTables,
    IReadOnlyList<string> TableScopeAreas);

/// <summary>追溯的单个阶段（§4.2 <c>Stages[]</c>）。</summary>
/// <param name="Stage">工序。</param>
/// <param name="MatchedStations">
/// 该阶段可承接的命中档口 = <c>Matched(i) ∩ { s | StageScreens(stage, s) ≠ ∅ }</c>（已过滤「本阶段无屏」的档口），
/// 按 <c>(SortOrder, StationId)</c> 升序，最多 200 条。
/// </param>
/// <param name="ExcludedStations">类型命中但被黑名单排除的启用档口，最多 20 条（各阶段相同）。</param>
/// <param name="ReceivingScreens">该阶段会收到本品项的所有启用屏，按 <c>(TerminalName, TerminalId)</c> 升序，最多 200 条。</param>
/// <param name="Warnings">阶段级告警（<see cref="RouteTraceWarnings"/> 的 stage 级三值，按 STAGE_NO_STATION → ROLE_NO_SCREEN → MULTI_STATION_SAME_STAGE 顺序）。</param>
public sealed record TraceStage(
    Stage Stage,
    IReadOnlyList<TraceStation> MatchedStations,
    IReadOnlyList<ExcludedStation> ExcludedStations,
    IReadOnlyList<TraceScreen> ReceivingScreens,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 品项可见性追溯结果（§4.2 字段名与顺序；<see cref="RouteResolver.ResolveItemTrace"/> 产出）。
/// </summary>
/// <param name="ItemUid">品项 <c>DishItem.Uid</c>。</param>
/// <param name="ItemCode">品项编码。</param>
/// <param name="DishName">品项名。</param>
/// <param name="DishTypeId">品类 Uid。</param>
/// <param name="DishTypeName">品类名。</param>
/// <param name="IsEnabled">品项是否启用。</param>
/// <param name="IsSoldOut">品项是否沽清。</param>
/// <param name="StagePath">入口工序路径（C3：<c>DishType.DefaultStagePath</c> 经 <c>StagePathParser</c> 规范化）。</param>
/// <param name="StagePathSource">路径来源（本期恒 <see cref="RouteStagePathSources.DishTypeDefault"/>）。</param>
/// <param name="Warnings">item 级告警（ITEM_DISABLED → ITEM_SOLD_OUT → SCREEN_LIST_TRUNCATED）。</param>
/// <param name="Stages">按 <paramref name="StagePath"/> 顺序展开的阶段明细。</param>
public sealed record TraceResult(
    Guid ItemUid,
    string ItemCode,
    string DishName,
    Guid? DishTypeId,
    string DishTypeName,
    bool IsEnabled,
    bool IsSoldOut,
    IReadOnlyList<Stage> StagePath,
    string StagePathSource,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<TraceStage> Stages)
{
    /// <summary>检查时刻（§4.2）。纯函数不读时钟：Core 留空，由 Api 层用 <c>with</c> 填充。</summary>
    public DateTimeOffset? CheckedAt { get; init; }

    /// <summary>路由缓存修订号（§4.2）。Core 不持快照：留空，由 Api 层用 <c>with</c> 填充。</summary>
    public int? CacheRevision { get; init; }

    /// <summary>空结果（入参为 <see langword="null"/> 时的兜底，不抛异常）。</summary>
    public static TraceResult Empty { get; } = new(
        Guid.Empty,
        string.Empty,
        string.Empty,
        null,
        string.Empty,
        false,
        false,
        [],
        RouteStagePathSources.DishTypeDefault,
        [],
        []);
}

// ═══════════════════════════ 矩阵输出模型（§5.1 / §5.3） ═══════════════════════════

/// <summary>路由矩阵单元（§5.1 四态唯一真源 <see cref="RouteResolver.BuildMatrixCell"/> 的产出）。</summary>
/// <param name="StationId">档口 Uid（列）。</param>
/// <param name="State">四态：<see cref="RouteCellState.Active"/> / <c>Skipped</c> / <c>None</c> / <c>ActiveNoScreen</c>。</param>
/// <param name="MatchedBy">命中规则来源；<see cref="RouteCellState.None"/> 时为 <see langword="null"/>。</param>
/// <param name="ServedStages"><c>StagePath</c> 中该档口有屏承接的工序（按系统序）；<c>None</c>/<c>ActiveNoScreen</c> 为空。</param>
/// <param name="MissingStages"><c>StagePath \ Served</c>；<c>Active</c>/<c>None</c> 为空。</param>
public sealed record MatrixCell(
    Guid StationId,
    RouteCellState State,
    string? MatchedBy,
    IReadOnlyList<Stage> ServedStages,
    IReadOnlyList<Stage> MissingStages);

// ═══════════════════════════ 自检输出模型（§3.3 / §3.7） ═══════════════════════════

/// <summary>自检项 <c>Refs[]</c> 的一项（§3.7：<c>Kind ∈ {Item, Station, Screen, Table, Stage, Pane}</c>，<c>Stage</c> 无 Uid）。</summary>
/// <param name="Kind"><see cref="RoutingRefKinds"/> 之一。</param>
/// <param name="Uid">对象 Uid（<c>Stage</c> 为 <see langword="null"/>）。</param>
/// <param name="Name">展示名（工序为 <c>Prep|Cook|Expo</c>）。</param>
public sealed record RoutingRef(string Kind, Guid? Uid, string Name);

/// <summary>自检项影响面计数（§3.3 各行的 <c>Impact</c> 列；未涉及维度为 0）。</summary>
/// <param name="ItemCount">涉及品项数。</param>
/// <param name="StationCount">涉及档口数。</param>
/// <param name="ScreenCount">涉及屏幕数。</param>
/// <param name="TableCount">涉及桌台数。</param>
public sealed record RoutingImpact(
    int ItemCount = 0,
    int StationCount = 0,
    int ScreenCount = 0,
    int TableCount = 0);

/// <summary>
/// 路由自检的一条问题实例（<see cref="RouteResolver.EvaluateSelfCheck"/> 产出；**一条 = 一个实例**，按十项固定顺序排列）。
/// </summary>
/// <remarks>
/// <para>一条 finding 对应 §3.3 一个 Code 的一个实例；同一 Code 可能有多条（Api 层按 Code 聚合：实例数 = <c>DetailTotal</c>、截断到每 Code 上限）。</para>
/// <para>
/// 各 Code 的实例粒度 / <see cref="Impact"/> / <see cref="Refs"/>（供 Api 层拼 §3.3 文案模板的 <c>{n}</c> / <c>{names}</c> / <c>{stages}</c> / <c>{stations}</c>）：
/// </para>
/// <list type="bullet">
/// <item><c>STATION_NO_SCREEN</c>：每档口 1 条；Impact{StationCount=1, ItemCount=命中该档口的启用品项数}；Refs=[Station]。</item>
/// <item><c>STAGE_NO_STATION</c>：每品项 1 条；Impact{ItemCount=1}；Refs=[Item]。</item>
/// <item><c>ROLE_NO_SCREEN</c>：每（品项 × 缺失工序）1 条；Impact{ItemCount=1}；Refs=[Item, Stage]。</item>
/// <item><c>MULTI_STATION_SAME_STAGE</c>：每（品项 × 工序）1 条；Impact{ItemCount=1, StationCount=|S_st|, ScreenCount=覆盖档口的非综合屏数}；Refs=[Item, Stage, Station…]。</item>
/// <item><c>SCREEN_NO_STATION</c>：每屏 1 条；Impact{ScreenCount=1}；Refs=[Screen]。</item>
/// <item><c>SCREEN_DISABLED_BUT_BOUND</c>：每停用屏 1 条；Impact{ScreenCount=1, StationCount=受影响档口数}；Refs=[Screen, Station…]。</item>
/// <item><c>AUTO_CREATED_TABLE</c>：每桌台 1 条；Impact{TableCount=1}；Refs=[Table]。</item>
/// <item><c>TABLE_NO_SCREEN</c>：每桌台 1 条；Impact{TableCount=1}；Refs=[Table]。</item>
/// <item><c>PANE_STATION_OVERLAP</c>：每分屏 1 条；Impact{ScreenCount=1, StationCount=重叠档口数}；Refs=[Screen, Station…]。</item>
/// <item><c>PANE_COVERAGE_GAP</c>：每分屏 1 条；Impact{ScreenCount=1, StationCount=缺覆盖档口数}；Refs=[Screen, Station…]。</item>
/// </list>
/// </remarks>
/// <param name="Code"><see cref="RoutingSelfCheckCodes"/> 之一。</param>
/// <param name="Level"><see cref="RoutingLevels"/> 之一（§3.3 定值；与 <see cref="RoutingSelfCheckCodes.LevelOf"/> 一致）。</param>
/// <param name="Impact">影响面计数（本实例口径）。</param>
/// <param name="Action">修复入口（<see cref="RoutingActions"/> 之一）。</param>
/// <param name="Refs">涉及对象（Kind/Uid/Name；按主对象在前、其余按 (SortOrder, Id) 升序）。</param>
public sealed record RoutingFinding(
    string Code,
    string Level,
    RoutingImpact Impact,
    string Action,
    IReadOnlyList<RoutingRef> Refs)
{
    /// <summary>统一健康检查类别名（恒 <see cref="RoutingSelfCheckCodes.Category"/>）。</summary>
    public string Category { get; init; } = RoutingSelfCheckCodes.Category;
}
