namespace Kds.Api.Endpoints;

using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Api.Diagnostics;
using Kds.Core.Auth;
using Kds.Core.Domain.Enums;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

/// <summary>
/// 管理端日志与诊断端点（设计 <c>docs/Design/archive-businessday-logs.md</c> §10.1 / §10.3 / §10.5）：
/// <c>GET /api/Admin/Logs</c>、<c>GET /api/Admin/Diagnostics/Package</c>、<c>GET /api/Admin/Db/Status</c>。
/// </summary>
/// <remarks>
/// 三个端点权限统一 <c>AdminPermission.DiagnosticsExport</c>（Q10 已批；Owner/Manager 放行，Viewer 403
/// <c>MissingPermission:DIAGNOSTICS_EXPORT</c>，未登录 401 <c>AUTH_REQUIRED</c>）；均为 GET（无需 CSRF）。
/// 端点只做「解析入参 → 调服务 → 按错误码 / 下载响应映射」；业务校验在服务层。
/// </remarks>
internal static class AdminDiagnosticsEndpoints
{
    /// <summary>操作日志 / 事件日志查询端点（§10.1）。</summary>
    public const string LogsRoute = "/api/Admin/Logs";

    /// <summary>诊断包下载端点（§10.3）。</summary>
    public const string PackageRoute = "/api/Admin/Diagnostics/Package";

    /// <summary>数据库状态端点（§10.5）。</summary>
    public const string DbStatusRoute = "/api/Admin/Db/Status";

    /// <summary>注册管理端日志与诊断端点。</summary>
    /// <param name="app">端点路由。</param>
    public static void MapAdminDiagnosticsEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // GET /api/Admin/Logs（kind=Operation|Event；日期区间 ≤31 天；pageSize 1..200）
        app.MapGet(
            LogsRoute,
            async (
                string? kind,
                string? from,
                string? to,
                string? action,
                string? result,
                string? eventType,
                string? processStatus,
                string? keyword,
                string? traceId,
                bool? includePayload,
                int? page,
                int? pageSize,
                AdminLogsService service,
                TimeProvider clock,
                CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .GetLogsAsync(
                        kind,
                        from,
                        to,
                        action,
                        result,
                        eventType,
                        processStatus,
                        keyword,
                        traceId,
                        includePayload,
                        page,
                        pageSize,
                        clock.GetLocalNow(),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (!outcome.IsSuccess)
                {
                    return Failure(outcome.Error!);
                }

                var payload = outcome.Value!;
                if (string.Equals(payload.Kind, "Event", StringComparison.Ordinal))
                {
                    return Success(new AdminLogsResponse<AdminEventLogDto>(
                        ErrorCode.Ok.ToWireName(),
                        payload.Kind,
                        payload.FromDate,
                        payload.ToDate,
                        payload.Page,
                        payload.PageSize,
                        payload.Total,
                        payload.EventItems ?? []));
                }

                return Success(new AdminLogsResponse<AdminOperationLogDto>(
                    ErrorCode.Ok.ToWireName(),
                    payload.Kind,
                    payload.FromDate,
                    payload.ToDate,
                    payload.Page,
                    payload.PageSize,
                    payload.Total,
                    payload.OperationItems ?? []));
            }).RequireAdminPermission(AdminPermission.DiagnosticsExport);

        // GET /api/Admin/Diagnostics/Package（同步 ZIP；≤50MB；不套 {ErrorCode} 信封）
        app.MapGet(
            PackageRoute,
            async (
                HttpContext httpContext,
                DiagnosticsPackageService service,
                CancellationToken cancellationToken) =>
            {
                var operatorName = (httpContext.Items[AdminSessionContext.ItemKey] as AdminSessionContext)
                    ?.Account.UserName ?? string.Empty;
                var outcome = await service.BuildAsync(operatorName, cancellationToken).ConfigureAwait(false);
                return outcome.IsSuccess ? new ZipDownloadResult(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.DiagnosticsExport);

        // GET /api/Admin/Db/Status（只读：PRAGMA / 系统视图；绝不 VACUUM/SHRINK/CHECKPOINT）
        app.MapGet(
            DbStatusRoute,
            async (DbStatusService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .GetStatusAsync(clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.DiagnosticsExport);
    }

    private static IResult Success<T>(T payload) => TypedResults.Json(payload, statusCode: StatusCodes.Status200OK);

    private static IResult Failure(ApiError error) => TypedResults.Json(error, statusCode: error.HttpStatus);

    /// <summary>诊断包下载响应：<c>application/zip</c> + <c>attachment; filename</c> + <c>Cache-Control: no-store</c>。</summary>
    private sealed class ZipDownloadResult(DiagnosticsPackageResult file) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            var response = httpContext.Response;
            response.StatusCode = StatusCodes.Status200OK;
            response.ContentType = "application/zip";
            response.Headers["Content-Disposition"] = $"attachment; filename=\"{file.FileName}\"";
            response.Headers["Cache-Control"] = "no-store";
            response.ContentLength = file.Content.Length;
            await response.Body.WriteAsync(file.Content, httpContext.RequestAborted).ConfigureAwait(false);
        }
    }
}
