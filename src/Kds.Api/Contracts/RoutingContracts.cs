namespace Kds.Api.Contracts;

/// <summary>
/// <c>GET /api/Admin/Routing/SelfCheck</c> 响应信封（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §3.7 / Q2）：
/// <c>{ ErrorCode:"OK", Item:{…} }</c>（与 <c>SoldOuts/Approvals</c> 等管理端 GET 一致）。
/// </summary>
/// <param name="ErrorCode">线上错误码（成功恒 <c>OK</c>）。</param>
/// <param name="Item">路由自检结果。</param>
public sealed record RoutingSelfCheckEnvelope(string ErrorCode, RoutingSelfCheckResponse Item);

/// <summary>
/// 路由自检结果（§3.7；10 项逐实例明细 + 汇总 + 规模计数）。
/// </summary>
/// <param name="CheckedAt">检查时刻（本地时间带时区，秒级 ISO 8601）。</param>
/// <param name="DurationMs">本次请求耗时（毫秒；含缓存重建）。</param>
/// <param name="CacheRevision">路由快照 <c>ConfigRevision</c>（配置加载版本号；客户端据此判是否最新）。</param>
/// <param name="Scale">本次扫描的规模计数（超限截断时 <see cref="RoutingSelfCheckScaleDto.Truncated"/> = <see langword="true"/>）。</param>
/// <param name="Summary">按 Check 码汇总（每个失败检查项 1 条；无问题项不出现）。</param>
/// <param name="Items">逐实例明细（每个 Code 最多 <c>Kds:Routing:SelfCheckMaxItemsPerCode</c> 条，默认 50，1..200）。</param>
public sealed record RoutingSelfCheckResponse(
    DateTimeOffset CheckedAt,
    long DurationMs,
    long CacheRevision,
    RoutingSelfCheckScaleDto Scale,
    RoutingSelfCheckSummaryDto Summary,
    IReadOnlyList<RoutingSelfCheckItemDto> Items);

/// <summary>路由自检规模计数（§3.5 规模上限：品项 5000 / 档口 200 / 屏幕 500 / 桌台 5000）。</summary>
/// <param name="Items">参与扫描的品项数（截断后）。</param>
/// <param name="Stations">参与扫描的档口数（截断后）。</param>
/// <param name="Screens">参与扫描的屏幕数（截断后）。</param>
/// <param name="Tables">参与扫描的桌台数（截断后）。</param>
/// <param name="Panes">参与扫描的屏内分区数（V1 恒 0）。</param>
/// <param name="Truncated">是否有任一维度超过上限被截断（同时结果追加 <c>ROUTING_SCALE_EXCEEDED</c>）。</param>
public sealed record RoutingSelfCheckScaleDto(
    int Items,
    int Stations,
    int Screens,
    int Tables,
    int Panes,
    bool Truncated);

/// <summary>路由自检汇总（§3.7）：Errors / Warnings / Infos 为对应级别实例总数；ByCode 每个失败检查项 1 条。</summary>
/// <param name="Errors"><see cref="Kds.Core.Routing.RoutingLevels.Error"/> 级别实例总数。</param>
/// <param name="Warnings"><see cref="Kds.Core.Routing.RoutingLevels.Warn"/> 级别实例总数。</param>
/// <param name="Infos"><see cref="Kds.Core.Routing.RoutingLevels.Info"/> 级别实例总数。</param>
/// <param name="ByCode">每个失败检查项 1 条（Count = 未截断的实例总数）；无问题项不出现。</param>
public sealed record RoutingSelfCheckSummaryDto(
    int Errors,
    int Warnings,
    int Infos,
    IReadOnlyList<RoutingSelfCheckCodeSummaryDto> ByCode);

/// <summary>路由自检汇总里的单条 Check 码计数。</summary>
/// <param name="Code">稳定 Check 码（<see cref="Kds.Core.Routing.RoutingSelfCheckCodes"/> 之一，或规模告警 <c>ROUTING_SCALE_EXCEEDED</c>）。</param>
/// <param name="Level">级别：<c>Error</c> | <c>Warn</c> | <c>Info</c>。</param>
/// <param name="Count">该码的实例总数（未截断）。</param>
public sealed record RoutingSelfCheckCodeSummaryDto(string Code, string Level, int Count);

/// <summary>路由自检的逐实例明细条目（§3.7 <c>Items[]</c>）。</summary>
/// <param name="Code">Check 码。</param>
/// <param name="Level">级别：<c>Error</c> | <c>Warn</c> | <c>Info</c>。</param>
/// <param name="Category">类别名（恒 <c>Routing</c>）。</param>
/// <param name="Message">面向门店的简体中文说明（不含技术字段名 / 错误码 / PRD 引用）。</param>
/// <param name="Impact">影响面计数（本实例口径）。</param>
/// <param name="Action">修复入口（<c>Config.Station</c> | <c>Config.Terminal</c> | <c>Config.Table</c>）。</param>
/// <param name="Refs">涉及对象（Kind ∈ {Item, Station, Screen, Table, Stage, Pane}；Stage 无 Uid）。</param>
/// <param name="DetailTotal">该 Code 的实例总数（未截断）。</param>
/// <param name="Truncated">该 Code 是否因超过每 Code 上限被截断。</param>
public sealed record RoutingSelfCheckItemDto(
    string Code,
    string Level,
    string Category,
    string Message,
    RoutingImpactDto Impact,
    string Action,
    IReadOnlyList<RoutingRefDto> Refs,
    int DetailTotal,
    bool Truncated);

/// <summary>路由自检影响面计数（§3.3 各行的 Impact 列）。</summary>
/// <param name="ItemCount">涉及品项数。</param>
/// <param name="StationCount">涉及档口数。</param>
/// <param name="ScreenCount">涉及屏幕数。</param>
/// <param name="TableCount">涉及桌台数。</param>
public sealed record RoutingImpactDto(
    int ItemCount,
    int StationCount,
    int ScreenCount,
    int TableCount);

/// <summary>路由自检 <c>Refs[]</c> 的一项（§3.7）。</summary>
/// <param name="Kind"><c>Item</c> | <c>Station</c> | <c>Screen</c> | <c>Table</c> | <c>Stage</c> | <c>Pane</c>。</param>
/// <param name="Uid">对象 Uid（<c>Stage</c> 为 <see langword="null"/>）。</param>
/// <param name="Name">展示名（工序为 <c>Prep</c> | <c>Cook</c> | <c>Expo</c>）。</param>
public sealed record RoutingRefDto(string Kind, Guid? Uid, string Name);

// ═══════════════════════════ 品项可见性追溯（§4.2） ═══════════════════════════

/// <summary>
/// <c>GET /api/Admin/Routing/Trace</c> 响应信封（§4.2 / Q2）：<c>{ ErrorCode:"OK", Item:{…} }</c>。
/// </summary>
/// <param name="ErrorCode">线上错误码（成功恒 <c>OK</c>）。</param>
/// <param name="Item">品项可见性追溯结果。</param>
public sealed record RoutingTraceEnvelope(string ErrorCode, RoutingTraceDto Item);

/// <summary>品项可见性追溯结果（§4.2 字段名与顺序）。</summary>
/// <param name="ItemUid">品项 <c>DishItem.Uid</c>。</param>
/// <param name="ItemCode">品项编码。</param>
/// <param name="DishName">品项名（<c>MasterSnapshot.DishState.Name</c>）。</param>
/// <param name="DishTypeId">品类 Uid。</param>
/// <param name="DishTypeName">品类名。</param>
/// <param name="IsEnabled">是否启用。</param>
/// <param name="IsSoldOut">是否沽清。</param>
/// <param name="StagePath">入口工序路径（C3：<c>DishType.DefaultStagePath</c>，<c>Prep|Cook|Expo</c>）。</param>
/// <param name="StagePathSource">路径来源（本期恒 <c>DishTypeDefault</c>）。</param>
/// <param name="Warnings">item 级告警（<c>ITEM_DISABLED</c> / <c>ITEM_SOLD_OUT</c> / <c>SCREEN_LIST_TRUNCATED</c>）。</param>
/// <param name="Stages">按 <see cref="StagePath"/> 顺序展开的阶段明细。</param>
/// <param name="CheckedAt">检查时刻（本地时间带时区，秒级 ISO 8601）。</param>
/// <param name="CacheRevision">路由快照 <c>ConfigRevision</c>。</param>
public sealed record RoutingTraceDto(
    Guid ItemUid,
    string ItemCode,
    string DishName,
    Guid? DishTypeId,
    string DishTypeName,
    bool IsEnabled,
    bool IsSoldOut,
    IReadOnlyList<string> StagePath,
    string StagePathSource,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<RoutingTraceStageDto> Stages,
    DateTimeOffset CheckedAt,
    long CacheRevision);

/// <summary>追溯的单个阶段（§4.2 <c>Stages[]</c>）。</summary>
/// <param name="Stage">工序（<c>Prep|Cook|Expo</c>）。</param>
/// <param name="MatchedStations">该阶段可承接的命中档口（已过滤「本阶段无屏」档口），按 <c>(SortOrder, StationId)</c> 升序。</param>
/// <param name="ExcludedStations">类型命中但被品项黑名单排除的启用档口（最多 20 条）。</param>
/// <param name="ReceivingScreens">该阶段会收到本品项的所有启用屏，按 <c>(TerminalName, TerminalId)</c> 升序（最多 200 条）。</param>
/// <param name="Warnings">阶段级告警（<c>STAGE_NO_STATION</c> / <c>ROLE_NO_SCREEN</c> / <c>MULTI_STATION_SAME_STAGE</c>）。</param>
public sealed record RoutingTraceStageDto(
    string Stage,
    IReadOnlyList<RoutingTraceStationDto> MatchedStations,
    IReadOnlyList<RoutingTraceExcludedStationDto> ExcludedStations,
    IReadOnlyList<RoutingTraceScreenDto> ReceivingScreens,
    IReadOnlyList<string> Warnings);

/// <summary>追溯命中档口（§4.2 <c>MatchedStations[]</c>）。</summary>
/// <param name="StationId">档口 Uid。</param>
/// <param name="StationCode">档口编码。</param>
/// <param name="StationName">档口名。</param>
/// <param name="SortOrder">排序序号。</param>
/// <param name="MatchedBy">命中规则来源：<c>TypeInclude</c> | <c>ItemInclude</c>。</param>
public sealed record RoutingTraceStationDto(
    Guid StationId,
    string StationCode,
    string StationName,
    int SortOrder,
    string MatchedBy);

/// <summary>追溯被排除档口（§4.2 <c>ExcludedStations[]</c>）。</summary>
/// <param name="StationId">档口 Uid。</param>
/// <param name="StationName">档口名。</param>
/// <param name="Reason">恒 <c>TypeIncludeExclude</c>（黑名单优先）。</param>
public sealed record RoutingTraceExcludedStationDto(Guid StationId, string StationName, string Reason);

/// <summary>追溯接收屏（§4.2 <c>ReceivingScreens[]</c>）。</summary>
/// <param name="TerminalId">终端 Uid。</param>
/// <param name="TerminalCode">终端编码。</param>
/// <param name="TerminalName">终端名。</param>
/// <param name="Role">屏角色（<c>Prep|Cook|Expo</c>；未配角色为 <see langword="null"/>）。</param>
/// <param name="Type">终端类型（<c>Station|Composite</c>）。</param>
/// <param name="Online">是否在线（<see cref="Kds.Api.Realtime.TerminalPresenceService"/>，SignalR 连接存在即在线）。</param>
/// <param name="EnableOperate">该屏是否有划单权限。</param>
/// <param name="TableScope">桌台范围文本（两列都空 → <c>All</c>；否则桌号 + <c>区域:{Area}</c> 逗号拼接）。</param>
/// <param name="TableScopeTables">桌号数组（结构化）。</param>
/// <param name="TableScopeAreas">区域名数组（结构化）。</param>
public sealed record RoutingTraceScreenDto(
    Guid TerminalId,
    string TerminalCode,
    string TerminalName,
    string? Role,
    string Type,
    bool Online,
    bool EnableOperate,
    string TableScope,
    IReadOnlyList<string> TableScopeTables,
    IReadOnlyList<string> TableScopeAreas);

// ═══════════════════════════ 路由矩阵（§5.3） ═══════════════════════════

/// <summary>
/// <c>GET /api/Admin/Routing/Matrix</c> 响应信封（§5.3 / Q2）：<c>{ ErrorCode:"OK", Item:{…} }</c>。
/// </summary>
/// <param name="ErrorCode">线上错误码（成功恒 <c>OK</c>）。</param>
/// <param name="Item">路由矩阵结果。</param>
public sealed record RoutingMatrixEnvelope(string ErrorCode, RoutingMatrixDto Item);

/// <summary>路由矩阵结果（§5.3）。</summary>
/// <param name="Total">筛选后的总行数（<c>onlyAbnormal</c>/<c>keyword</c>/<c>typeIds</c> 作用后；未分页）。</param>
/// <param name="Page">当前页（1 起）。</param>
/// <param name="PageSize">每页条数（1..200，默认 50；超 200 夹到 200）。</param>
/// <param name="CalculatedAt">计算时刻（本地时间带时区，秒级 ISO 8601）。</param>
/// <param name="CacheRevision">路由快照 <c>ConfigRevision</c>。</param>
/// <param name="Stations">当前筛选后的列清单（<c>stationIds</c>/<c>role</c>），按 <c>(SortOrder, StationId)</c>。</param>
/// <param name="Rows">当前页的行。</param>
public sealed record RoutingMatrixDto(
    int Total,
    int Page,
    int PageSize,
    DateTimeOffset CalculatedAt,
    long CacheRevision,
    IReadOnlyList<RoutingMatrixStationDto> Stations,
    IReadOnlyList<RoutingMatrixRowDto> Rows);

/// <summary>矩阵列（档口）。</summary>
/// <param name="StationId">档口 Uid。</param>
/// <param name="StationCode">档口编码。</param>
/// <param name="StationName">档口名。</param>
/// <param name="SortOrder">排序序号。</param>
public sealed record RoutingMatrixStationDto(
    Guid StationId,
    string StationCode,
    string StationName,
    int SortOrder);

/// <summary>矩阵一行（品项）。</summary>
/// <param name="ItemUid">品项 Uid。</param>
/// <param name="ItemCode">品项编码。</param>
/// <param name="ItemName">品项名。</param>
/// <param name="DishTypeId">品类 Uid。</param>
/// <param name="DishTypeName">品类名。</param>
/// <param name="IsEnabled">是否启用。</param>
/// <param name="IsSoldOut">是否沽清。</param>
/// <param name="StagePath">工序路径。</param>
/// <param name="Cells">每列一格（与 <see cref="RoutingMatrixDto.Stations"/> 同序；四态互斥）。</param>
/// <param name="Abnormal">行级异常码闭集：<c>NO_STATION</c> / <c>MULTI_STATION_SAME_STAGE</c> / <c>ACTIVE_NO_SCREEN</c> / <c>SKIPPED_STAGE</c> / <c>SOLD_OUT</c> / <c>ITEM_DISABLED</c>。</param>
/// <param name="MaxSeverity">最高严重度：<c>Error</c> | <c>Warn</c> | <c>Info</c> | <c>None</c>。</param>
public sealed record RoutingMatrixRowDto(
    Guid ItemUid,
    string ItemCode,
    string ItemName,
    Guid? DishTypeId,
    string DishTypeName,
    bool IsEnabled,
    bool IsSoldOut,
    IReadOnlyList<string> StagePath,
    IReadOnlyList<RoutingMatrixCellDto> Cells,
    IReadOnlyList<string> Abnormal,
    string MaxSeverity);

/// <summary>矩阵单元（§5.3）。</summary>
/// <param name="StationId">档口 Uid（列）。</param>
/// <param name="State">四态：<c>Active</c> | <c>Skipped</c> | <c>None</c> | <c>ActiveNoScreen</c>。</param>
/// <param name="MatchedBy">命中规则来源（<c>TypeInclude</c> | <c>ItemInclude</c>）；<c>None</c> 时为 <see langword="null"/>。</param>
/// <param name="ServedStages">有屏承接的工序（<c>StagePath</c> 内按系统序）。</param>
/// <param name="MissingStages">缺失工序（<c>StagePath \ Served</c>）。</param>
public sealed record RoutingMatrixCellDto(
    Guid StationId,
    string State,
    string? MatchedBy,
    IReadOnlyList<string> ServedStages,
    IReadOnlyList<string> MissingStages);
