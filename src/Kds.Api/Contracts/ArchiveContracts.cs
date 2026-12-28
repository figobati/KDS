namespace Kds.Api.Contracts;

/// <summary>
/// 归档三端点的请求/响应契约（设计 <c>docs/Design/archive-businessday-logs.md</c> §7.2–§7.4；PascalCase，时间秒级 ISO-8601 带偏移）。
/// </summary>
/// <param name="ErrorCode">线上错误码；成功恒为 <c>OK</c>。</param>
/// <param name="ArchiveEnabled">门店归档开关（<c>StoreConfig.ArchiveEnabled</c>）；关闭时 <c>Items</c> 恒空。</param>
/// <param name="Total">过滤后总行数（不受分页影响）。</param>
/// <param name="Page">当前页码（≥1）。</param>
/// <param name="PageSize">页大小（1..200）。</param>
/// <param name="Items">卷列表（<c>VolumeMonth DESC</c>）。</param>
public sealed record ArchiveListResponse(
    string ErrorCode,
    bool ArchiveEnabled,
    int Total,
    int Page,
    int PageSize,
    IReadOnlyList<ArchiveVolumeItemDto> Items);

/// <summary>归档卷列表项（§7.2；不返回内部主键 <c>Uid</c>，管理端按 <c>VolumeMonth</c> 定位）。</summary>
/// <param name="VolumeMonth">卷月份 <c>yyyy-MM</c>。</param>
/// <param name="BusinessDateFrom">卷内最小营业日。</param>
/// <param name="BusinessDateTo">卷内最大营业日。</param>
/// <param name="FileName">卷文件名 <c>orders-{yyyy-MM}.db</c>（SQL Server = 归档库名）。</param>
/// <param name="FilePath">相对数据根路径 <c>archive/{yyyy}/{yyyy-MM}/orders-{yyyy-MM}.db</c>（SQL Server = 库名）。</param>
/// <param name="Engine">卷引擎 <c>Sqlite</c> / <c>SqlServer</c>。</param>
/// <param name="RowCount">卷内订单明细行数。</param>
/// <param name="SizeBytes">卷文件字节数（封卷时回填）。</param>
/// <param name="Checksum">封卷 SHA-256 小写 hex（64 字符）。</param>
/// <param name="Status">五态 <c>Writing|Sealed|Uploaded|Corrupted|Deleted</c>。</param>
/// <param name="LastMovedBusinessDate">MOVE 水位（已完整迁出主库的最大营业日）。</param>
/// <param name="SealedAt">封卷时刻。</param>
/// <param name="HqUploadedAt">总部上传时刻（V2；恒 null）。</param>
/// <param name="HqRecordCount">总部上传记录数（V2；恒 null）。</param>
/// <param name="DeletedAt">删除时刻（V2；恒 null）。</param>
/// <param name="FileExists">卷文件是否存在（SQLite <c>File.Exists</c>）。</param>
/// <param name="Queryable"><c>Status ∈ {Writing, Sealed, Uploaded} &amp;&amp; FileExists</c>。</param>
/// <param name="CreatedAt">建行时刻。</param>
/// <param name="UpdatedAt">最后修改时刻。</param>
public sealed record ArchiveVolumeItemDto(
    string VolumeMonth,
    DateOnly? BusinessDateFrom,
    DateOnly? BusinessDateTo,
    string? FileName,
    string? FilePath,
    string Engine,
    int? RowCount,
    long? SizeBytes,
    string? Checksum,
    string Status,
    DateOnly? LastMovedBusinessDate,
    DateTimeOffset? SealedAt,
    DateTimeOffset? HqUploadedAt,
    int? HqRecordCount,
    DateTimeOffset? DeletedAt,
    bool FileExists,
    bool Queryable,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>归档单查询响应（§7.3；<c>Source ∈ Main|Archive</c>）。</summary>
/// <param name="ErrorCode">线上错误码；成功恒为 <c>OK</c>。</param>
/// <param name="Source">命中来源：<c>Main</c>（主库）/ <c>Archive</c>（归档卷）。</param>
/// <param name="VolumeMonth">命中卷月份；<c>Source=Main</c> 时为 null。</param>
/// <param name="SearchedVolumes">本次实际查找过的卷月份（显式回显；主库命中时为空）。</param>
/// <param name="BusinessDate">命中订单的营业日。</param>
/// <param name="Orders">命中订单（含明细 <c>Lines</c>；<c>page/pageSize</c> 作用于 <c>Lines</c>）。</param>
/// <param name="Total">命中订单的全部明细数（<c>lineNo</c> 过滤后、分页前）。</param>
/// <param name="Page">当前页码（≥1）。</param>
/// <param name="PageSize">页大小（1..200）。</param>
public sealed record ArchiveQueryResponse(
    string ErrorCode,
    string Source,
    string? VolumeMonth,
    IReadOnlyList<string> SearchedVolumes,
    DateOnly? BusinessDate,
    IReadOnlyList<ArchiveOrderDto> Orders,
    int Total,
    int Page,
    int PageSize);

/// <summary>归档单查询命中订单（§7.3）。</summary>
/// <param name="OrderId">订单 ID。</param>
/// <param name="PosOrderNo">POS 单号。</param>
/// <param name="OrderType">订单类型枚举名（<c>DineIn</c> / <c>Takeaway</c> / <c>Pickup</c>）。</param>
/// <param name="GuestCount">客数。</param>
/// <param name="TableUids">桌台 UID 列表（冗余投影）。</param>
/// <param name="OrderCreateTime">POS 点菜时间。</param>
/// <param name="CompletedAt">整单完成时间。</param>
/// <param name="BusinessDate">营业日。</param>
/// <param name="MealPeriod">餐段枚举名。</param>
/// <param name="OrderStatus">订单状态枚举名。</param>
/// <param name="Version">乐观锁版本。</param>
/// <param name="Remark">备注。</param>
/// <param name="NoticeName">整桌通知名。</param>
/// <param name="NoticeAt">整桌通知时刻。</param>
/// <param name="TotalLines">该单全部明细行数。</param>
/// <param name="TotalQty">该单份数合计。</param>
/// <param name="Lines">该单明细（本页；<c>LineNo ASC</c>）。</param>
public sealed record ArchiveOrderDto(
    Guid OrderId,
    string PosOrderNo,
    string? OrderType,
    int? GuestCount,
    string? TableUids,
    DateTimeOffset? OrderCreateTime,
    DateTimeOffset? CompletedAt,
    DateOnly BusinessDate,
    string? MealPeriod,
    string? OrderStatus,
    int Version,
    string? Remark,
    string? NoticeName,
    DateTimeOffset? NoticeAt,
    int TotalLines,
    decimal TotalQty,
    IReadOnlyList<ArchiveLineDto> Lines);

/// <summary>归档单查询明细行（§7.3；归档保真：<c>IsDeleted=1</c> 的行也返回）。</summary>
/// <param name="DetailId">明细 ID。</param>
/// <param name="LineNo">行号。</param>
/// <param name="DishItemId">菜品 ID（可空）。</param>
/// <param name="DishName">菜品名。</param>
/// <param name="Spec">规格。</param>
/// <param name="Taste">口味。</param>
/// <param name="Method">做法。</param>
/// <param name="Qty">份数。</param>
/// <param name="CompletedQty">已完成份数。</param>
/// <param name="CancelledQty">退菜份数。</param>
/// <param name="VoidQty">报损份数。</param>
/// <param name="Unit">单位。</param>
/// <param name="QtyStepSnapshot">份数步长快照。</param>
/// <param name="WorkflowStage">工序阶段枚举名。</param>
/// <param name="StageStatus">阶段状态枚举名。</param>
/// <param name="IsGift">是否赠菜。</param>
/// <param name="GiftQty">赠菜份数。</param>
/// <param name="IsRush">是否加急。</param>
/// <param name="IsRemind">是否催菜。</param>
/// <param name="IsRemindCount">催菜次数（列名按设计 §7.3 JSON 契约）。</param>
/// <param name="IsTimeout">是否超时。</param>
/// <param name="ProducedAt">出品时间。</param>
/// <param name="ProducedSeconds">出品耗时（秒）。</param>
/// <param name="CancelAt">退菜时间。</param>
/// <param name="CancelReason">退菜原因。</param>
/// <param name="VoidAt">报损时间。</param>
/// <param name="VoidReasonCode">报损原因码。</param>
/// <param name="BusinessDate">营业日。</param>
/// <param name="MealPeriod">餐段枚举名。</param>
/// <param name="IsDeleted">软删标志（归档保真，原样返回）。</param>
public sealed record ArchiveLineDto(
    Guid DetailId,
    int LineNo,
    Guid? DishItemId,
    string DishName,
    string? Spec,
    string? Taste,
    string? Method,
    decimal Qty,
    decimal CompletedQty,
    decimal CancelledQty,
    decimal VoidQty,
    string Unit,
    decimal QtyStepSnapshot,
    string? WorkflowStage,
    string? StageStatus,
    bool IsGift,
    decimal GiftQty,
    bool IsRush,
    bool IsRemind,
    int IsRemindCount,
    bool IsTimeout,
    DateTimeOffset? ProducedAt,
    int? ProducedSeconds,
    DateTimeOffset? CancelAt,
    string? CancelReason,
    DateTimeOffset? VoidAt,
    int? VoidReasonCode,
    DateOnly BusinessDate,
    string? MealPeriod,
    bool IsDeleted);

/// <summary>归档导出请求体（<c>POST /api/Admin/Archive/Export</c>，§7.4）。</summary>
/// <param name="From">营业日起 <c>yyyy-MM-dd</c>（含）。</param>
/// <param name="To">营业日止 <c>yyyy-MM-dd</c>（含；须 <c>&lt; today − OrderRetentionDays</c>）。</param>
/// <param name="Format">导出格式：<c>csv</c> | <c>ndjson</c>（必填）。</param>
/// <param name="Type"><c>Details</c>（缺省）| <c>Orders</c>。</param>
public sealed record ArchiveExportRequest(
    string? From,
    string? To,
    string? Format,
    string? Type);
