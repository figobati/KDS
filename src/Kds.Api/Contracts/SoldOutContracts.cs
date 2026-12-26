namespace Kds.Api.Contracts;

/// <summary>管理端沽清记录条目（<c>GET /api/Admin/SoldOuts</c> 主表格；设计 sold-out-void.md §5.1）。</summary>
/// <remarks>
/// <c>EndAt</c> 双态（设计 C3）：<c>Status=Active &amp;&amp; SoldOutType=UntilTime</c> 时 = 计划恢复时刻；
/// 进入 <c>Ended/Rejected</c> 后 = 实际结束时刻。
/// <c>RemainingQty</c> 仅 <c>LimitedQty</c> 且 <c>LimitQty != null</c> 时有值（<c>max(0, LimitQty − SoldQty)</c>）；
/// <c>IsEffective</c> 来自 <see cref="Kds.Core.Domain.SoldOutRules.IsEffective"/>。
/// </remarks>
/// <param name="Uid">沽清记录 <c>Uid</c>。</param>
/// <param name="DishItemId">品项 <c>Uid</c>。</param>
/// <param name="DishTypeId">品类 <c>Uid</c>（可空）。</param>
/// <param name="DishName">写入时的品名快照（<c>DishNameSnapshot</c>）。</param>
/// <param name="ItemCode">品项编码（分页去重后一次补查；品项被删/找不到 → <see langword="null"/>）。</param>
/// <param name="SoldOutType">时效类型：<c>UntilManual</c> / <c>UntilTime</c> / <c>LimitedQty</c>。</param>
/// <param name="LimitQty">限量份数（仅 <c>LimitedQty</c>）。</param>
/// <param name="SoldQty">已下单份数。</param>
/// <param name="RemainingQty">剩余可售份数（仅 <c>LimitedQty</c> 且 <c>LimitQty</c> 非空；否则 <see langword="null"/>）。</param>
/// <param name="ReasonCode">沽清原因序号。</param>
/// <param name="Remark">备注。</param>
/// <param name="StartAt">沽清开始时刻。</param>
/// <param name="EndAt">双态：计划恢复时刻（Active+UntilTime）/ 实际结束时刻（Ended/Rejected）。</param>
/// <param name="EndReason">结束原因：<c>Manual</c> / <c>AutoTime</c> / <c>LimitReached</c> / <c>CrossDay</c>。</param>
/// <param name="Status">四态：<c>Requested</c> / <c>Active</c> / <c>Rejected</c> / <c>Ended</c>。</param>
/// <param name="RequestedBy">发起人。</param>
/// <param name="RequestedFrom">发起来源：<c>Kds</c> / <c>Admin</c> / <c>Pos</c>。</param>
/// <param name="ApprovedBy">审批人（只在首次进入 Active 写）。</param>
/// <param name="ApprovedAt">进入 Active 的时刻（首次）。</param>
/// <param name="BusinessDate">营业日（<c>yyyy-MM-dd</c>）。</param>
/// <param name="CreatedAt">创建时刻。</param>
/// <param name="UpdatedAt">更新时刻。</param>
/// <param name="IsEffective">当前是否「导致已沽清」（限量未耗尽不算）。</param>
public sealed record AdminSoldOutLogDto(
    Guid Uid,
    Guid DishItemId,
    Guid? DishTypeId,
    string? DishName,
    string? ItemCode,
    string SoldOutType,
    decimal? LimitQty,
    decimal SoldQty,
    decimal? RemainingQty,
    int ReasonCode,
    string? Remark,
    DateTimeOffset StartAt,
    DateTimeOffset? EndAt,
    string? EndReason,
    string Status,
    string? RequestedBy,
    string RequestedFrom,
    string? ApprovedBy,
    DateTimeOffset? ApprovedAt,
    string BusinessDate,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    bool IsEffective);

/// <summary><c>POST /api/Admin/SoldOuts</c> 响应里的单条沽清记录（设计 §5.2）。</summary>
/// <param name="Uid">本次写入 / 更新的 <c>SoldOutLog.Uid</c>。</param>
/// <param name="DishItemId">品项 <c>Uid</c>。</param>
/// <param name="ItemCode">品项编码（可空）。</param>
/// <param name="DishName">品名快照（主语言解析后）。</param>
/// <param name="Status">写入后的状态：<c>Requested</c> / <c>Active</c>。</param>
/// <param name="SoldOutType">时效类型。</param>
/// <param name="LimitQty">限量份数（仅 <c>LimitedQty</c>）。</param>
/// <param name="IsEffective">当前是否「导致已沽清」（限量未耗尽为 <see langword="false"/>）。</param>
public sealed record AdminSoldOutItemResult(
    Guid Uid,
    Guid DishItemId,
    string? ItemCode,
    string? DishName,
    string Status,
    string SoldOutType,
    decimal? LimitQty,
    bool IsEffective);

/// <summary><c>POST /api/Admin/SoldOuts</c> 响应（设计 §5.2；替代原 <see cref="AdminOutboxResponse"/> 返回值）。</summary>
/// <remarks>
/// 既有测试按子集反序列化为 <see cref="AdminOutboxResponse"/> 仍通过（<c>ErrorCode</c> / <c>EventType</c> /
/// <c>OutboxUid</c> / <c>IdempotencyKey</c> 字段名与类型不变）。
/// <c>LocalOnly=true</c>（POS 不支持沽清事件）时 <c>EventType</c> / <c>OutboxUid</c> / <c>IdempotencyKey</c> 为 <see langword="null"/>。
/// </remarks>
/// <param name="ErrorCode">线上错误码（成功为 <c>OK</c>）。</param>
/// <param name="EventType">出站事件类型（<c>Item.SoldOutRequest</c>）；<c>LocalOnly</c> 时 <see langword="null"/>。</param>
/// <param name="OutboxUid">入队回执 <c>Uid</c>；<c>LocalOnly</c> 时 <see langword="null"/>。</param>
/// <param name="IdempotencyKey">回执幂等键；<c>LocalOnly</c> 时 <see langword="null"/>。</param>
/// <param name="LocalOnly"><see langword="true"/> = POS 不支持沽清事件，本次仅本地生效（不入队任何 Outbox）。</param>
/// <param name="Items">本次写入的每个 <c>SoldOutLog</c>（顺序 = 请求 <c>Items[]</c> 展开顺序，同品项去重）。</param>
public sealed record AdminSoldOutResponse(
    string ErrorCode,
    string? EventType,
    Guid? OutboxUid,
    string? IdempotencyKey,
    bool LocalOnly,
    IReadOnlyList<AdminSoldOutItemResult> Items);
