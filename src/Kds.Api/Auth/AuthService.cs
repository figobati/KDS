namespace Kds.Api.Auth;

using System.Globalization;
using System.Text;
using Dapper;
using Kds.Api.Contracts;
using Kds.Api.Snapshot;
using Kds.Core.Auth;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// 已通过校验的管理端会话上下文（中间件写入 <c>HttpContext.Items[ItemKey]</c>）。
/// </summary>
public sealed class AdminSessionContext
{
    /// <summary><c>HttpContext.Items</c> 键。</summary>
    public const string ItemKey = "Kds.AdminSessionContext";

    /// <summary>当前账号（实时读库，不缓存角色/启停）。</summary>
    public required UserAccount Account { get; init; }

    /// <summary>当前会话。</summary>
    public required UserSession Session { get; init; }

    /// <summary>闲置超时分钟数（<c>StoreConfig.AdminSessionIdleMinutes</c>，缺省 30）。</summary>
    public required int IdleTimeoutMinutes { get; init; }
}

/// <summary>会话解析结果：成功给上下文，失败给 401 <c>Reason</c> 闭集值。</summary>
/// <param name="Context">有效会话上下文；失败为 <see langword="null"/>。</param>
/// <param name="FailureReason">失败原因（<see cref="AuthConstants.AuthReasons"/>）。</param>
public sealed record SessionResolution(AdminSessionContext? Context, string? FailureReason)
{
    /// <summary>成功结果。</summary>
    /// <param name="context">会话上下文。</param>
    public static SessionResolution Ok(AdminSessionContext context) => new(context, null);

    /// <summary>失败结果。</summary>
    /// <param name="reason">失败原因。</param>
    public static SessionResolution Fail(string reason) => new(null, reason);
}

/// <summary>请求来源信息（登录 / 留痕用；IP 与 UA 截断到列宽）。</summary>
/// <param name="IpAddress">IPv4 文本（≤45）。</param>
/// <param name="UserAgent">UA（≤300）。</param>
public sealed record ClientInfo(string? IpAddress, string? UserAgent)
{
    /// <summary>从当前 HTTP 请求提取来源信息（不读请求体）。</summary>
    /// <param name="context">HTTP 上下文。</param>
    public static ClientInfo From(HttpContext context)
    {
        var ip = context.Connection.RemoteIpAddress;
        if (ip is not null && ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        var ipText = ip?.ToString();
        if (ipText is { Length: > 45 })
        {
            ipText = ipText[..45];
        }

        var userAgent = context.Request.Headers.UserAgent.ToString();
        if (string.IsNullOrEmpty(userAgent))
        {
            userAgent = null;
        }
        else if (userAgent.Length > 300)
        {
            userAgent = userAgent[..300];
        }

        return new ClientInfo(ipText, userAgent);
    }
}

/// <summary>登录结果：成功返回响应体 + 明文会话令牌（仅用于写 Set-Cookie），失败返回错误信封。</summary>
/// <param name="Response">成功响应体。</param>
/// <param name="SessionToken">明文会话令牌（仅用于 Set-Cookie，不落库）。</param>
/// <param name="Error">错误信封。</param>
public sealed record AuthLoginResult(AuthResponse? Response, string? SessionToken, ApiError? Error)
{
    /// <summary>是否成功。</summary>
    public bool IsSuccess => Error is null && Response is not null;
}

/// <summary>
/// 认证 / 会话 / 留痕服务（方案 §3.2–§3.7）：登录、登出、会话解析、AdminAccess 留痕、登录日志查询。
/// </summary>
/// <remarks>
/// scoped，与请求同生命周期；<c>KdsDbContext</c> 变更在请求内保持跟踪，便于中间件解析出的会话在端点里直接撤销。
/// 任何日志 / 异常 / 响应体都不出现明文口令。时间一律本地时钟截断到秒。
/// </remarks>
public sealed class AuthService(
    KdsDbContext db,
    MasterSnapshot snapshot,
    TimeProvider clock,
    ILogger<AuthService> logger)
{
    /// <summary>解析并校验当前请求的管理端会话（方案 §3.7 会话校验顺序）。</summary>
    /// <param name="context">HTTP 上下文（读 Cookie）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>解析结果。</returns>
    public async Task<SessionResolution> ResolveSessionAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var token = context.Request.Cookies[AuthConstants.AdminSessionCookie];
        if (string.IsNullOrWhiteSpace(token))
        {
            return SessionResolution.Fail(AuthConstants.AuthReasons.NotAuthenticated);
        }

        var tokenHash = SessionTokens.HashToken(token);
        var session = await db.UserSessions
            .FirstOrDefaultAsync(x => x.TokenHash == tokenHash, cancellationToken)
            .ConfigureAwait(false);
        if (session is null || !string.Equals(session.SessionType, AuthConstants.AdminSessionType, StringComparison.Ordinal))
        {
            return SessionResolution.Fail(AuthConstants.AuthReasons.NotAuthenticated);
        }

        if (session.RevokedAt is not null)
        {
            return SessionResolution.Fail(AuthConstants.AuthReasons.SessionRevoked);
        }

        var now = Now();
        if (session.ExpiresAt is not null && now >= session.ExpiresAt.Value)
        {
            session.RevokedAt = now;
            session.RevokedReason = AuthConstants.RevokedReasons.Expired;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return SessionResolution.Fail(AuthConstants.AuthReasons.SessionExpired);
        }

        var idleMinutes = await GetIdleMinutesAsync(session.StoreId, cancellationToken).ConfigureAwait(false);
        if (now - session.LastSeenAt > TimeSpan.FromMinutes(idleMinutes))
        {
            session.RevokedAt = now;
            session.RevokedReason = AuthConstants.RevokedReasons.IdleTimeout;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return SessionResolution.Fail(AuthConstants.AuthReasons.SessionExpired);
        }

        var account = await db.UserAccounts
            .FirstOrDefaultAsync(x => x.Uid == session.UserId, cancellationToken)
            .ConfigureAwait(false);
        if (account is null || account.IsDeleted || !account.IsEnabled)
        {
            session.RevokedAt = now;
            session.RevokedReason = AuthConstants.RevokedReasons.Disabled;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return SessionResolution.Fail(AuthConstants.AuthReasons.AccountDisabled);
        }

        if (now - session.LastSeenAt >= TimeSpan.FromSeconds(AuthConstants.SessionTouchThrottleSeconds))
        {
            session.LastSeenAt = now;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return SessionResolution.Ok(new AdminSessionContext
        {
            Account = account,
            Session = session,
            IdleTimeoutMinutes = idleMinutes,
        });
    }

    /// <summary><c>POST /api/Auth/Login</c>：管理端账号登录（方案 §3.2）。</summary>
    /// <param name="request">登录请求。</param>
    /// <param name="client">来源信息。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>登录结果。</returns>
    public async Task<AuthLoginResult> LoginAsync(AuthLoginRequest request, ClientInfo client, CancellationToken cancellationToken)
    {
        var userName = request.UserName?.Trim() ?? string.Empty;
        var password = request.Password ?? string.Empty;

        // 入参校验先于任何账号查询（不写 LoginLog）
        if (userName.Length == 0)
        {
            return ValidationFailure("UserNameRequired");
        }

        if (userName.Length > 64)
        {
            return ValidationFailure("UserNameTooLong");
        }

        if (password.Length == 0)
        {
            return ValidationFailure("PasswordRequired");
        }

        if (password.Length > 128)
        {
            return ValidationFailure("PasswordTooLong");
        }

        var storeId = CurrentStoreId();
        var now = Now();
        var loweredName = userName.ToLowerInvariant();

        // SQLite 默认 BINARY 区分大小写、SQL Server 默认 CI：两侧 ToLower() 归一后比较
        // （SQLite 不支持 DateTimeOffset 的 ORDER BY → 取回后内存按 CreatedAt 取最早一条）
        var matches = await db.UserAccounts
            .Where(x => x.StoreId == storeId && !x.IsDeleted && x.UserName.ToLower() == loweredName)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var account = matches.Count > 0 ? matches.OrderBy(x => x.CreatedAt).First() : null;
        if (matches.Count > 1)
        {
            logger.LogWarning(
                "账号大小写归一后命中 {Count} 行（StoreId={StoreId}），取 CreatedAt 最早一条",
                matches.Count,
                storeId);
        }

        // 1. 账号查无
        if (account is null)
        {
            AddLoginLog(storeId, AuthConstants.EventTypeLogin, userName, null, false, AuthConstants.FailReasons.NoSuchUser, client, now, null);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return AuthFailed();
        }

        // 2. 未设口令（任一为空）
        if (string.IsNullOrEmpty(account.PasswordHash)
            || string.IsNullOrEmpty(account.PasswordSalt)
            || account.PasswordIterations is null or <= 0)
        {
            AddLoginLog(storeId, AuthConstants.EventTypeLogin, userName, account.Uid, false, AuthConstants.FailReasons.MustChangePassword, client, now, null);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return AuthFailed();
        }

        // 3. 锁定期内（不验口令、不改计数）
        if (account.LockedUntil is not null && account.LockedUntil.Value > now)
        {
            AddLoginLog(storeId, AuthConstants.EventTypeLogin, userName, account.Uid, false, AuthConstants.FailReasons.LockedOut, client, now, null);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return AuthFailed();
        }

        // 4. 口令校验
        if (!account.PasswordHash.StartsWith(PasswordHasher.Scheme + "$", StringComparison.Ordinal))
        {
            logger.LogWarning("账号 {UserId} 的口令哈希前缀未知，按口令错误处理", account.Uid);
        }

        var verified = PasswordHasher.Verify(password, account.PasswordHash, account.PasswordSalt, account.PasswordIterations);
        if (!verified)
        {
            if (account.LockedUntil is not null && account.LockedUntil.Value <= now)
            {
                account.LockedUntil = null;
            }

            var lockout = await GetLockoutPolicyAsync(storeId, cancellationToken).ConfigureAwait(false);
            account.FailedLoginCount += 1;
            if (lockout.Count > 0 && account.FailedLoginCount >= lockout.Count)
            {
                account.LockedUntil = now.AddMinutes(lockout.Minutes);
                account.FailedLoginCount = 0;
            }

            AddLoginLog(storeId, AuthConstants.EventTypeLogin, userName, account.Uid, false, AuthConstants.FailReasons.BadPassword, client, now, null);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return AuthFailed();
        }

        // 5. 口令对但停用
        if (!account.IsEnabled)
        {
            AddLoginLog(storeId, AuthConstants.EventTypeLogin, userName, account.Uid, false, AuthConstants.FailReasons.Disabled, client, now, null);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return AuthFailed();
        }

        // 6. 口令对但非 Admin 账号
        if (!string.Equals(account.AccountType, "Admin", StringComparison.Ordinal))
        {
            AddLoginLog(storeId, AuthConstants.EventTypeLogin, userName, account.Uid, false, AuthConstants.FailReasons.NotAdmin, client, now, null);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return AuthFailed();
        }

        // 7. 成功：单事务写账号 + 会话 + 登录日志
        account.FailedLoginCount = 0;
        account.LockedUntil = null;
        account.LastLoginAt = now;

        var token = SessionTokens.CreateToken();
        var session = new UserSession
        {
            Uid = Guid.NewGuid(),
            StoreId = account.StoreId,
            UserId = account.Uid,
            TokenHash = SessionTokens.HashToken(token),
            SessionType = AuthConstants.AdminSessionType,
            TerminalId = null,
            DeviceKey = null,
            ExpiresAt = now.AddHours(AuthConstants.AdminSessionAbsoluteHours),
            LastSeenAt = now,
            RevokedAt = null,
            RevokedReason = null,
            RotationCount = 0,
            IpAddress = client.IpAddress,
            UserAgent = client.UserAgent,
            CreatedAt = now,
        };
        db.UserSessions.Add(session);
        AddLoginLog(storeId, AuthConstants.EventTypeLogin, userName, account.Uid, true, null, client, now, session.Uid.ToString("N"));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var idleMinutes = await GetIdleMinutesAsync(storeId, cancellationToken).ConfigureAwait(false);
        var context = new AdminSessionContext
        {
            Account = account,
            Session = session,
            IdleTimeoutMinutes = idleMinutes,
        };

        return new AuthLoginResult(BuildAuthResponse(context), token, null);
    }

    /// <summary><c>POST /api/Auth/Logout</c>：撤销当前有效会话（幂等、不写 LoginLog）。</summary>
    /// <param name="sessionContext">当前会话上下文（可为 null）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task LogoutAsync(AdminSessionContext? sessionContext, CancellationToken cancellationToken)
    {
        if (sessionContext is null)
        {
            return;
        }

        var session = sessionContext.Session;
        if (session.RevokedAt is not null)
        {
            return;
        }

        session.RevokedAt = Now();
        session.RevokedReason = AuthConstants.RevokedReasons.Logout;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>POST /api/Auth/AdminAccess</c>：进入管理端留痕（一次进入 = 一行）。</summary>
    /// <param name="sessionContext">有效会话上下文。</param>
    /// <param name="client">来源信息。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>成功返回 <see langword="null"/>；被拒返回 403 错误信封。</returns>
    public async Task<ApiError?> RecordAdminAccessAsync(AdminSessionContext sessionContext, ClientInfo client, CancellationToken cancellationToken)
    {
        var account = sessionContext.Account;
        var now = Now();
        var sessionId = sessionContext.Session.Uid.ToString("N");

        if (!AdminPermissionMatrix.CanAccessAdmin(account.AccountType, account.Role, account.IsEnabled, account.IsDeleted))
        {
            AddLoginLog(account.StoreId, AuthConstants.EventTypeAdminAccess, account.UserName, account.Uid, false, AuthConstants.FailReasons.NotAdmin, client, now, sessionId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return ApiError.From(ErrorCode.Forbidden, AuthConstants.ForbiddenReasons.NotAdmin);
        }

        AddLoginLog(account.StoreId, AuthConstants.EventTypeAdminAccess, account.UserName, account.Uid, true, null, client, now, sessionId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return null;
    }

    /// <summary>由有效会话上下文组装 <c>Login</c> / <c>Me</c> 成功响应。</summary>
    /// <param name="sessionContext">会话上下文。</param>
    /// <returns>响应体。</returns>
    public AuthResponse BuildAuthResponse(AdminSessionContext sessionContext)
    {
        var account = sessionContext.Account;
        var permissions = AdminPermissionMatrix.WireCodesFor(account.Role);
        var canAccessAdmin = AdminPermissionMatrix.CanAccessAdmin(account.AccountType, account.Role, account.IsEnabled, account.IsDeleted);
        var user = new AuthUserDto(
            Uid: account.Uid.ToString(),
            UserName: account.UserName,
            DisplayName: account.DisplayName,
            AccountType: account.AccountType,
            Role: account.Role,
            MustChangePassword: account.MustChangePassword,
            CanAccessAdmin: canAccessAdmin,
            Permissions: permissions,
            CanOperate: AdminPermissionMatrix.Has(account.Role, AdminPermission.ScreenBump),
            CanManageUndo: AdminPermissionMatrix.Has(account.Role, AdminPermission.UndoOthers),
            CanConfig: AdminPermissionMatrix.Has(account.Role, AdminPermission.ConfigEdit));
        var session = new AuthSessionDto(sessionContext.Session.ExpiresAt, sessionContext.IdleTimeoutMinutes);
        return new AuthResponse("OK", user, session);
    }

    /// <summary><c>GET /api/Admin/LoginLogs</c>：登录日志过滤 + 倒序分页查询（Owner 专用，方案 §3.6）。</summary>
    /// <param name="from">起始时间（<c>yyyy-MM-dd</c> 或 ISO 8601）。</param>
    /// <param name="to">结束时间（<c>yyyy-MM-dd</c> 按次日 00:00 排他，或 ISO 8601）。</param>
    /// <param name="userName">账号名不区分大小写包含。</param>
    /// <param name="success">成功标志（true / false）。</param>
    /// <param name="eventType">事件类型（Login / AdminAccess）。</param>
    /// <param name="page">页码（≥1，默认 1）。</param>
    /// <param name="pageSize">页大小（1..200，默认 50，超过截到 200）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>分页结果或 400 错误信封。</returns>
    public async Task<ApiOutcome<LoginLogListResponse>> QueryLoginLogsAsync(
        string? from,
        string? to,
        string? userName,
        string? success,
        string? eventType,
        string? page,
        string? pageSize,
        CancellationToken cancellationToken)
    {
        var offset = clock.GetLocalNow().Offset;

        DateTimeOffset? fromBound = null;
        if (!string.IsNullOrWhiteSpace(from))
        {
            if (!TryParseTimeBound(from.Trim(), endOfDay: false, offset, out var parsedFrom))
            {
                return ApiOutcome<LoginLogListResponse>.Fail(ErrorCode.ValidationFailed, "InvalidFrom");
            }

            fromBound = parsedFrom;
        }

        DateTimeOffset? toBound = null;
        if (!string.IsNullOrWhiteSpace(to))
        {
            if (!TryParseTimeBound(to.Trim(), endOfDay: true, offset, out var parsedTo))
            {
                return ApiOutcome<LoginLogListResponse>.Fail(ErrorCode.ValidationFailed, "InvalidTo");
            }

            toBound = parsedTo;
        }

        if (fromBound is not null && toBound is not null && fromBound.Value >= toBound.Value)
        {
            return ApiOutcome<LoginLogListResponse>.Fail(ErrorCode.ValidationFailed, "InvalidDateRange");
        }

        string? userNameFilter = null;
        if (userName is not null)
        {
            userNameFilter = userName.Trim();
            if (userNameFilter.Length > 64)
            {
                return ApiOutcome<LoginLogListResponse>.Fail(ErrorCode.ValidationFailed, "UserNameTooLong");
            }

            if (userNameFilter.Length == 0)
            {
                userNameFilter = null;
            }
        }

        bool? successFilter = null;
        if (success is not null)
        {
            if (!bool.TryParse(success.Trim(), out var parsedSuccess))
            {
                return ApiOutcome<LoginLogListResponse>.Fail(ErrorCode.ValidationFailed, "InvalidSuccess");
            }

            successFilter = parsedSuccess;
        }

        string? eventTypeFilter = null;
        if (eventType is not null)
        {
            var trimmedEventType = eventType.Trim();
            if (string.Equals(trimmedEventType, AuthConstants.EventTypeLogin, StringComparison.OrdinalIgnoreCase))
            {
                eventTypeFilter = AuthConstants.EventTypeLogin;
            }
            else if (string.Equals(trimmedEventType, AuthConstants.EventTypeAdminAccess, StringComparison.OrdinalIgnoreCase))
            {
                eventTypeFilter = AuthConstants.EventTypeAdminAccess;
            }
            else
            {
                return ApiOutcome<LoginLogListResponse>.Fail(ErrorCode.ValidationFailed, "InvalidEventType");
            }
        }

        var pageNumber = 1;
        if (page is not null)
        {
            if (!int.TryParse(page.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out pageNumber) || pageNumber < 1)
            {
                return ApiOutcome<LoginLogListResponse>.Fail(ErrorCode.ValidationFailed, "InvalidPage");
            }
        }

        var pageSizeNumber = AuthConstants.DefaultLoginLogPageSize;
        if (pageSize is not null)
        {
            if (!int.TryParse(pageSize.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out pageSizeNumber) || pageSizeNumber < 1)
            {
                return ApiOutcome<LoginLogListResponse>.Fail(ErrorCode.ValidationFailed, "InvalidPageSize");
            }

            if (pageSizeNumber > AuthConstants.MaxLoginLogPageSize)
            {
                pageSizeNumber = AuthConstants.MaxLoginLogPageSize;
            }
        }

        var storeId = CurrentStoreId();
        var parameters = new DynamicParameters();
        parameters.Add("@StoreId", storeId);
        var where = new StringBuilder("WHERE StoreId = @StoreId");

        if (fromBound is not null)
        {
            where.Append(" AND OccurredAt >= @From");
            parameters.Add("@From", fromBound.Value);
        }

        if (toBound is not null)
        {
            where.Append(" AND OccurredAt < @To");
            parameters.Add("@To", toBound.Value);
        }

        if (userNameFilter is not null)
        {
            where.Append(" AND LOWER(UserName) LIKE @UserName ESCAPE '\\'");
            parameters.Add("@UserName", "%" + EscapeLike(userNameFilter.ToLowerInvariant()) + "%");
        }

        if (successFilter is not null)
        {
            where.Append(" AND Success = @Success");
            parameters.Add("@Success", successFilter.Value ? 1 : 0);
        }

        if (eventTypeFilter is not null)
        {
            where.Append(" AND EventType = @EventType");
            parameters.Add("@EventType", eventTypeFilter);
        }

        // 读路径走 Dapper（与 CompletedQueryService 同口径）：SQLite 不支持 DateTimeOffset 的 ORDER BY，
        // OccurredAt 在 SQLite 存统一文本格式（同偏移文本序 = 时间序）；分页子句按 provider 二选一。
        var whereSql = where.ToString();
        var connection = db.Database.GetDbConnection();
        var total = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            $"SELECT COUNT(*) FROM LoginLog {whereSql}",
            parameters,
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        var items = new List<LoginLogItemDto>();
        var skip = (pageNumber - 1) * pageSizeNumber;
        if (total > 0 && skip < total)
        {
            var paging = db.Database.IsSqlite()
                ? " LIMIT @PageSize OFFSET @Skip"
                : " OFFSET @Skip ROWS FETCH NEXT @PageSize ROWS ONLY";
            parameters.Add("@PageSize", pageSizeNumber);
            parameters.Add("@Skip", skip);

            var rows = await connection.QueryAsync<LoginLogRow>(new CommandDefinition(
                "SELECT Uid, EventType, UserName, UserId, Success, FailReason, IpAddress, UserAgent, SessionId, OccurredAt"
                + $" FROM LoginLog {whereSql} ORDER BY OccurredAt DESC, Uid ASC{paging}",
                parameters,
                cancellationToken: cancellationToken)).ConfigureAwait(false);

            foreach (var row in rows)
            {
                items.Add(new LoginLogItemDto(
                    Guid.Parse(row.Uid),
                    row.EventType,
                    row.UserName,
                    string.IsNullOrWhiteSpace(row.UserId) ? null : Guid.Parse(row.UserId),
                    row.Success,
                    row.FailReason,
                    row.IpAddress,
                    row.UserAgent,
                    row.SessionId,
                    DateTimeOffset.Parse(row.OccurredAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
            }
        }

        return ApiOutcome<LoginLogListResponse>.Ok(new LoginLogListResponse("OK", total, pageNumber, pageSizeNumber, items));
    }

    private string CurrentStoreId() => snapshot.Store.StoreId;

    private DateTimeOffset Now() => TruncateToSeconds(clock.GetLocalNow());

    private async Task<int> GetIdleMinutesAsync(string storeId, CancellationToken cancellationToken)
    {
        var configured = await db.StoreConfigs
            .AsNoTracking()
            .Where(x => x.StoreId == storeId)
            .Select(x => (int?)x.AdminSessionIdleMinutes)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        return configured is > 0 ? configured.Value : AuthConstants.DefaultAdminSessionIdleMinutes;
    }

    private async Task<(int Count, int Minutes)> GetLockoutPolicyAsync(string storeId, CancellationToken cancellationToken)
    {
        var config = await db.StoreConfigs
            .AsNoTracking()
            .Where(x => x.StoreId == storeId)
            .Select(x => new { x.LoginLockoutCount, x.LoginLockoutMinutes })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        var count = config?.LoginLockoutCount ?? AuthConstants.DefaultLoginLockoutCount;
        var minutes = config is null || config.LoginLockoutMinutes <= 0
            ? AuthConstants.DefaultLoginLockoutMinutes
            : config.LoginLockoutMinutes;
        return (count, minutes);
    }

    private void AddLoginLog(
        string storeId,
        string eventType,
        string userName,
        Guid? userId,
        bool success,
        string? failReason,
        ClientInfo client,
        DateTimeOffset occurredAt,
        string? sessionId)
    {
        db.LoginLogs.Add(new LoginLog
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            EventType = eventType,
            UserName = userName,
            UserId = userId,
            Success = success,
            FailReason = failReason,
            IpAddress = client.IpAddress,
            UserAgent = client.UserAgent,
            SessionId = sessionId,
            OccurredAt = occurredAt,
        });
    }

    private static AuthLoginResult AuthFailed() =>
        new(null, null, ApiError.From(ErrorCode.AuthFailed));

    private static AuthLoginResult ValidationFailure(string reason) =>
        new(null, null, ApiError.From(ErrorCode.ValidationFailed, reason));

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value) =>
        new(value.Year, value.Month, value.Day, value.Hour, value.Minute, value.Second, value.Offset);

    private static bool TryParseTimeBound(string raw, bool endOfDay, TimeSpan localOffset, out DateTimeOffset value)
    {
        if (DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            var dayStart = new DateTimeOffset(date.Year, date.Month, date.Day, 0, 0, 0, localOffset);
            value = endOfDay ? dayStart.AddDays(1) : dayStart;
            return true;
        }

        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out value))
        {
            return true;
        }

        value = default;
        return false;
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    /// <summary>Dapper 行（SQLite 下 Guid / DateTimeOffset 都是 TEXT；SQL Server 下由 Dapper 转字符串）。</summary>
    private sealed class LoginLogRow
    {
        public string Uid { get; set; } = string.Empty;

        public string EventType { get; set; } = string.Empty;

        public string UserName { get; set; } = string.Empty;

        public string? UserId { get; set; }

        public bool Success { get; set; }

        public string? FailReason { get; set; }

        public string? IpAddress { get; set; }

        public string? UserAgent { get; set; }

        public string? SessionId { get; set; }

        public string OccurredAt { get; set; } = string.Empty;
    }
}
