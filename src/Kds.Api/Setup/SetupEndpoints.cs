namespace Kds.Api.Setup;

using Kds.Api.Auth;
using Kds.Api.Configuration;
using Kds.Api.Contracts;
using Kds.Core.Auth;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Setup;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

/// <summary>
/// 数据库设置端点（设计 <c>routing-selfcheck-and-dbsetup.md</c> §11.6）：<c>POST /api/Admin/Setup/TestDb</c>。
/// </summary>
/// <remarks>
/// <para>
/// <b>只读</b>：与 <c>Kds.DbSetup.exe</c> 共用 <see cref="DbProbeService"/>（检测代码只此一份）；不建库、不改配置、
/// 不写 <c>connection.json</c>、不写库、不落 <c>OperationLog</c>；日志只记 1 行 Info（来源 IP、Provider、计数、耗时——不含密码 / 连接串 / 用户名）。
/// </para>
/// <para>
/// 鉴权（D23）：<c>RequireAdminSessionOrUninitialized(AdminPermission.DbAdmin)</c> —— 系统未初始化（无 Owner 或无 StoreConfig）
/// 允许匿名（B-02 网页向导登录前唯一入口）；已初始化必须有效管理端会话 + <c>DB_ADMIN</c>（Owner）。所有情况都要 <c>X-Kds-Request: 1</c>。
/// </para>
/// </remarks>
internal static class SetupEndpoints
{
    /// <summary>数据库只读检测端点（§11.6）。</summary>
    public const string TestDbRoute = "/api/Admin/Setup/TestDb";

    /// <summary>注册数据库设置端点。</summary>
    /// <param name="app">端点路由。</param>
    /// <returns>原端点路由。</returns>
    public static IEndpointRouteBuilder MapSetupEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // POST /api/Admin/Setup/TestDb（只读 12 项检测；未初始化匿名 / 已初始化 DB_ADMIN）
        // 限频（§11.6 D23 / Q6）：默认「不做」——同一来源 IP 10 次/分钟（原方案 403 FORBIDDEN Reason=RateLimited）本期不加，仅未初始化开放；
        // 若要加：在 handler 最前面用 IMemoryCache 按 RemoteIpAddress 计数，超限 return Failure(ApiError.From(ErrorCode.Forbidden, "RateLimited"))。
        app.MapPost(
            TestDbRoute,
            async (
                SetupTestDbRequest request,
                HttpContext httpContext,
                DbProbeService probe,
                KdsApiOptions options,
                ILoggerFactory loggerFactory,
                CancellationToken cancellationToken) =>
            {
                var probeRequest = request.ToProbeRequest();
                var invalidReason = DbProbeRequestValidator.Validate(probeRequest);
                if (invalidReason is not null)
                {
                    return Failure(ApiError.From(ErrorCode.ValidationFailed, invalidReason));
                }

                var probeOptions = new DbProbeOptions
                {
                    TimeoutMs = options.ProbeTimeoutMs,
                    // 管理端只读检测按「自动建库」口径定级（#5 无建库权限 → Error，提示可改用【使用已有库】；§11.6 响应示例）
                    InitMode = DbProbeInitModes.AutoCreate,
                    DataRoot = options.DataRoot ?? options.ContentRootPath ?? AppContext.BaseDirectory,
                };

                var report = await probe
                    .ProbeAsync(probeRequest, probeOptions, cancellationToken)
                    .ConfigureAwait(false);

                // 1 行 Info：来源 IP、Provider、ErrorCount（§11.6；不含密码 / 连接串 / 用户名）
                var provider = string.Equals(probeRequest.Provider?.Trim(), KdsApiProviderNames.Sqlite, StringComparison.OrdinalIgnoreCase)
                    ? KdsApiProviderNames.Sqlite
                    : KdsApiProviderNames.SqlServer;
                loggerFactory.CreateLogger("Kds.Api.Setup").LogInformation(
                    "Setup/TestDb 只读检测：source={Source} provider={Provider} errorCount={ErrorCount} warnCount={WarnCount} durationMs={DurationMs}",
                    ClientInfo.From(httpContext).IpAddress ?? "unknown",
                    provider,
                    report.Summary.ErrorCount,
                    report.Summary.WarnCount,
                    report.DurationMs);

                return Success(new SetupTestDbResponse(ErrorCode.Ok.ToWireName(), report));
            }).RequireAdminSessionOrUninitialized(AdminPermission.DbAdmin);

        return app;
    }

    private static IResult Success<T>(T payload) => TypedResults.Json(payload, statusCode: StatusCodes.Status200OK);

    private static IResult Failure(ApiError error) => TypedResults.Json(error, statusCode: error.HttpStatus);
}
