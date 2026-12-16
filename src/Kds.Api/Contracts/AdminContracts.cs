namespace Kds.Api.Contracts;

using Kds.Core.Domain.Enums;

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

/// <summary><c>POST/PUT /api/Admin/terminals</c> 请求：整块终端配置（PRD 04 §3.11.2 保存口径）。</summary>
/// <remarks>
/// <c>EnableOperate</c> / <c>IsEnabled</c> 省略时默认 <see langword="true"/>；
/// <c>VisibleStages</c> 空 = 回落 <c>Role</c> / <c>TerminalType</c>（<c>EffectiveStages.Resolve</c> 口径）；
/// Id 列表空 = 该维不限（PRD v7.9）。
/// </remarks>
public sealed class AdminTerminalRequest
{
    /// <summary>终端编码（必填，门店内唯一，≤64）。</summary>
    public string? TerminalCode { get; init; }

    /// <summary>终端名（必填，≤200）。</summary>
    public string? TerminalName { get; init; }

    /// <summary>屏类型（必填：<c>Station</c> / <c>Composite</c>）。</summary>
    public TerminalType? TerminalType { get; init; }

    /// <summary>屏角色（可选；等价于只看这一道工序）。</summary>
    public Stage? Role { get; init; }

    /// <summary>可见工序（<c>Prep</c>/<c>Cook</c>/<c>Expo</c> 文本列表；空 = 按角色/类型推导）。</summary>
    public IReadOnlyList<string>? VisibleStages { get; init; }

    /// <summary>绑定档口（必须存在）。</summary>
    public IReadOnlyList<Guid>? StationIds { get; init; }

    /// <summary>绑定桌台（必须存在）。</summary>
    public IReadOnlyList<Guid>? TableIds { get; init; }

    /// <summary>绑定桌台区域名（必须存在）。</summary>
    public IReadOnlyList<string>? TableAreaIds { get; init; }

    /// <summary>是否有划单权限（省略 = <see langword="true"/>）。</summary>
    public bool EnableOperate { get; init; } = true;

    /// <summary>是否启用（省略 = <see langword="true"/>）。</summary>
    public bool IsEnabled { get; init; } = true;
}

/// <summary><c>POST/PUT /api/Admin/stations</c> 请求：整块档口配置（D1 反选规则三列）。</summary>
public sealed class AdminStationRequest
{
    /// <summary>档口编码（必填，门店内唯一，≤64）。</summary>
    public string? StationCode { get; init; }

    /// <summary>档口名（必填）。</summary>
    public string? Name { get; init; }

    /// <summary>排序序号（越小越靠前）。</summary>
    public int SortOrder { get; init; }

    /// <summary>是否启用（省略 = <see langword="true"/>）。</summary>
    public bool IsEnabled { get; init; } = true;

    /// <summary>类型白名单（D1：类型命中 AND NOT 黑名单）。</summary>
    public IReadOnlyList<Guid>? IncludeTypeIds { get; init; }

    /// <summary>品项黑名单（D1：黑名单优先）。</summary>
    public IReadOnlyList<Guid>? ExcludeItemIds { get; init; }

    /// <summary>品项白名单（D1：类型未命中 AND 白名单）。</summary>
    public IReadOnlyList<Guid>? IncludeItemIds { get; init; }
}

/// <summary>管理端配置写入响应（<c>POST</c> / <c>PUT</c> / <c>DELETE</c>）：<c>ErrorCode=OK</c> + 写入后的条目。</summary>
/// <typeparam name="T">条目类型（<see cref="AdminTerminalDto"/> / <see cref="AdminStationDto"/>）。</typeparam>
/// <param name="ErrorCode">线上错误码（成功为 <c>OK</c>）。</param>
/// <param name="Item">写入后的配置（取自刷新后的内存投影）。</param>
public sealed record AdminWriteResponse<T>(string ErrorCode, T Item);
