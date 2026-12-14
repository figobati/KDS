namespace Kds.Api.Contracts;

/// <summary>管理端列表响应（配置查询走内存快照，0 查库）。</summary>
/// <typeparam name="T">条目类型。</typeparam>
/// <param name="ErrorCode">线上错误码（成功为 <c>OK</c>）。</param>
/// <param name="Total">条目总数。</param>
/// <param name="Items">条目。</param>
public sealed record AdminListResponse<T>(string ErrorCode, int Total, IReadOnlyList<T> Items);

/// <summary>屏配置条目（终端管理端查询）。</summary>
/// <remarks>
/// <c>IsOnline</c> 是**运行态**而非配置（不落库、不进 <c>ConfigVersion</c>）：
/// 只说「此刻有没有 SignalR 连接」，来自 <c>TerminalPresenceService</c> 内存计数。
/// </remarks>
public sealed record AdminTerminalDto(
    Guid Uid,
    string TerminalCode,
    string TerminalName,
    string TerminalType,
    string? Role,
    IReadOnlyList<string> VisibleStages,
    IReadOnlyList<Guid> StationIds,
    IReadOnlyList<Guid> TableIds,
    IReadOnlyList<string> TableAreaIds,
    bool EnableOperate,
    bool IsEnabled,
    int ConfigVersion,
    bool IsOnline);

/// <summary>档口条目（含反选规则三列，D1 口径）。</summary>
public sealed record AdminStationDto(
    Guid Uid,
    string StationCode,
    string Name,
    int SortOrder,
    bool IsEnabled,
    IReadOnlyList<Guid> IncludeTypeIds,
    IReadOnlyList<Guid> ExcludeItemIds,
    IReadOnlyList<Guid> IncludeItemIds);

/// <summary>桌台条目。</summary>
public sealed record AdminTableDto(
    Guid Uid,
    string TableCode,
    string TableName,
    string? AreaName,
    int SortOrder,
    bool IsEnabled);

/// <summary>品项条目。</summary>
public sealed record AdminDishDto(
    Guid Uid,
    string ItemCode,
    string Name,
    Guid? DishTypeId,
    string SaleMode,
    decimal QtyStep,
    string? Unit,
    int? TotalTimeoutSeconds,
    bool IsEnabled,
    bool IsSoldOut);
