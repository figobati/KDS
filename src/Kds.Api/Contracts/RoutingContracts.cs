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
