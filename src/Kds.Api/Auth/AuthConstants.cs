namespace Kds.Api.Auth;

/// <summary>
/// 权限门禁相关常量（方案 §3.1）：Cookie 名、CSRF 头、会话时长、节流与查询缺省值。
/// </summary>
public static class AuthConstants
{
    /// <summary>管理端会话 Cookie 名（httpOnly + SameSite=Lax，不设 Max-Age/Expires）。</summary>
    public const string AdminSessionCookie = "Kds.AdminSession";

    /// <summary>CSRF 自定义头名。</summary>
    public const string CsrfHeaderName = "X-Kds-Request";

    /// <summary>CSRF 自定义头唯一合法值。</summary>
    public const string CsrfHeaderValue = "1";

    /// <summary>管理端会话绝对上限（小时，不滑动）。</summary>
    public const int AdminSessionAbsoluteHours = 12;

    /// <summary><c>LastSeenAt</c> 滑动续期回写的节流间隔（秒）。</summary>
    public const int SessionTouchThrottleSeconds = 30;

    /// <summary>闲置超时缺省值（分钟，<c>StoreConfig.AdminSessionIdleMinutes</c> 缺失时）。</summary>
    public const int DefaultAdminSessionIdleMinutes = 30;

    /// <summary>会话类型：管理端。</summary>
    public const string AdminSessionType = "Admin";

    /// <summary><c>LoginLog.EventType</c>：登录尝试。</summary>
    public const string EventTypeLogin = "Login";

    /// <summary><c>LoginLog.EventType</c>：进入管理端。</summary>
    public const string EventTypeAdminAccess = "AdminAccess";

    /// <summary>登录失败锁定次数缺省值（0 = 不锁）。</summary>
    public const int DefaultLoginLockoutCount = 5;

    /// <summary>登录失败锁定时长缺省值（分钟）。</summary>
    public const int DefaultLoginLockoutMinutes = 15;

    /// <summary>登录日志查询缺省页大小。</summary>
    public const int DefaultLoginLogPageSize = 50;

    /// <summary>登录日志查询最大页大小（超过截断）。</summary>
    public const int MaxLoginLogPageSize = 200;

    /// <summary>会话已撤销原因闭集（只增）。</summary>
    public static class RevokedReasons
    {
        public const string Logout = "Logout";
        public const string IdleTimeout = "IdleTimeout";
        public const string Expired = "Expired";
        public const string Disabled = "Disabled";
    }

    /// <summary>登录失败原因闭集（只增）。</summary>
    public static class FailReasons
    {
        public const string BadPassword = "BadPassword";
        public const string NoSuchUser = "NoSuchUser";
        public const string Disabled = "Disabled";
        public const string LockedOut = "LockedOut";
        public const string MustChangePassword = "MustChangePassword";
        public const string NotAdmin = "NotAdmin";
    }

    /// <summary>401 <c>Reason</c> 闭集。</summary>
    public static class AuthReasons
    {
        public const string NotAuthenticated = "NotAuthenticated";
        public const string SessionExpired = "SessionExpired";
        public const string SessionRevoked = "SessionRevoked";
        public const string AccountDisabled = "AccountDisabled";
    }

    /// <summary>403 <c>Reason</c> 闭集（前缀部分）。</summary>
    public static class ForbiddenReasons
    {
        public const string MissingCsrfHeader = "MissingCsrfHeader";
        public const string NotAdmin = "NotAdmin";
        public const string MissingPermissionPrefix = "MissingPermission:";
    }
}
