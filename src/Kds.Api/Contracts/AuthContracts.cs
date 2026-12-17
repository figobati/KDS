namespace Kds.Api.Contracts;

/// <summary><c>POST /api/Auth/Login</c> 请求（权限门禁方案 §3.2）。</summary>
/// <param name="UserName">账号（服务端 trim 后必填 ≤64）。</param>
/// <param name="Password">口令（不 trim，1..128；任何日志/响应不落明文）。</param>
public sealed record AuthLoginRequest(string? UserName, string? Password);

/// <summary>管理端当前用户（<c>Login</c> / <c>Me</c> 响应体 <c>User</c>）。</summary>
/// <param name="Uid">账号 <c>Uid</c>。</param>
/// <param name="UserName">账号名。</param>
/// <param name="DisplayName">显示名。</param>
/// <param name="AccountType">账号类型（<c>Admin</c> / <c>Operator</c>）。</param>
/// <param name="Role">管理角色（Owner / Manager / Viewer；无则 null）。</param>
/// <param name="MustChangePassword">是否建议改密（U6：不阻断进入，仅回传标志）。</param>
/// <param name="CanAccessAdmin">服务端算出的管理端可访问判据。</param>
/// <param name="Permissions">权限点线上码列表（P01..P11 固定顺序）。</param>
/// <param name="CanOperate">有 <c>SCREEN_BUMP</c>（由 Permissions 派生）。</param>
/// <param name="CanManageUndo">有 <c>UNDO_OTHERS</c>（由 Permissions 派生）。</param>
/// <param name="CanConfig">有 <c>CONFIG_EDIT</c>（由 Permissions 派生）。</param>
public sealed record AuthUserDto(
    string Uid,
    string UserName,
    string DisplayName,
    string AccountType,
    string? Role,
    bool MustChangePassword,
    bool CanAccessAdmin,
    IReadOnlyList<string> Permissions,
    bool CanOperate,
    bool CanManageUndo,
    bool CanConfig);

/// <summary>管理端会话摘要（<c>Login</c> / <c>Me</c> 响应体 <c>Session</c>）。</summary>
/// <param name="ExpiresAt">绝对到期时刻（登录 + 12h，不滑动）。</param>
/// <param name="IdleTimeoutMinutes">闲置超时分钟数（<c>StoreConfig.AdminSessionIdleMinutes</c>，缺省 30）。</param>
public sealed record AuthSessionDto(DateTimeOffset? ExpiresAt, int IdleTimeoutMinutes);

/// <summary>登录 / 当前身份响应（<c>ErrorCode="OK"</c>）。</summary>
/// <param name="ErrorCode">线上错误码（成功为 <c>OK</c>）。</param>
/// <param name="User">当前用户。</param>
/// <param name="Session">会话摘要。</param>
public sealed record AuthResponse(string ErrorCode, AuthUserDto User, AuthSessionDto Session);

/// <summary>登出响应（<c>ErrorCode="OK"</c>）。</summary>
/// <param name="ErrorCode">线上错误码。</param>
public sealed record AuthLogoutResponse(string ErrorCode);

/// <summary>进入管理端留痕响应（<c>ErrorCode="OK"</c>）。</summary>
/// <param name="ErrorCode">线上错误码。</param>
public sealed record AdminAccessResponse(string ErrorCode);

/// <summary>登录日志条目（<c>GET /api/Admin/LoginLogs</c>）。</summary>
/// <param name="Uid">日志 <c>Uid</c>。</param>
/// <param name="EventType">事件类型（<c>Login</c> / <c>AdminAccess</c>）。</param>
/// <param name="UserName">账号名。</param>
/// <param name="UserId">账号 <c>Uid</c>（账号查无时为 null）。</param>
/// <param name="Success">是否成功。</param>
/// <param name="FailReason">失败原因闭集值（成功为 null）。</param>
/// <param name="IpAddress">来源 IP。</param>
/// <param name="UserAgent">浏览器 UA（截 300）。</param>
/// <param name="SessionId">会话 <c>Uid</c> N 格式。</param>
/// <param name="OccurredAt">发生时刻。</param>
public sealed record LoginLogItemDto(
    Guid Uid,
    string EventType,
    string UserName,
    Guid? UserId,
    bool Success,
    string? FailReason,
    string? IpAddress,
    string? UserAgent,
    string? SessionId,
    DateTimeOffset OccurredAt);

/// <summary>登录日志分页列表响应。</summary>
/// <param name="ErrorCode">线上错误码（成功为 <c>OK</c>）。</param>
/// <param name="Total">过滤后的总行数。</param>
/// <param name="Page">当前页（≥1）。</param>
/// <param name="PageSize">每页条数（1..200）。</param>
/// <param name="Items">当前页条目（<c>OccurredAt DESC, Uid</c>）。</param>
public sealed record LoginLogListResponse(
    string ErrorCode,
    int Total,
    int Page,
    int PageSize,
    IReadOnlyList<LoginLogItemDto> Items);
