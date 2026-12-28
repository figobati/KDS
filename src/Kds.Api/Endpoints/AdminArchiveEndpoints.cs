namespace Kds.Api.Endpoints;

using System.Globalization;
using Kds.Api.Archive;
using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Core.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

/// <summary>
/// 归档只读查询三端点（设计 <c>docs/Design/archive-businessday-logs.md</c> §7.2–§7.4 / 附录 A）：
/// <c>GET /api/Admin/Archive/List</c>、<c>GET /api/Admin/Archive/Query</c>、<c>POST /api/Admin/Archive/Export</c>。
/// </summary>
/// <remarks>
/// <para>权限一律 <c>.RequireAdminPermission(AdminPermission.ViewReports)</c>（Q10）；<c>POST</c> 走既有 CSRF 中间件（<c>X-Kds-Request: 1</c>），不绕。</para>
/// <para>端点只做「解析入参 → 调服务 → 按错误码映射 HTTP 状态」；校验与读取全在 <see cref="ArchiveQueryService"/> / <see cref="ArchiveExportService"/>。</para>
/// </remarks>
internal static class AdminArchiveEndpoints
{
    /// <summary>归档卷列表端点路径（<c>GET</c>）。</summary>
    public const string ListRoute = "/api/Admin/Archive/List";

    /// <summary>归档单查询端点路径（<c>GET</c>）。</summary>
    public const string QueryRoute = "/api/Admin/Archive/Query";

    /// <summary>归档导出端点路径（<c>POST</c>，需 <c>X-Kds-Request: 1</c>）。</summary>
    public const string ExportRoute = "/api/Admin/Archive/Export";

    /// <summary>注册归档只读查询三端点。</summary>
    /// <param name="app">端点路由。</param>
    public static void MapAdminArchiveEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // GET /api/Admin/Archive/List?year=&status=&page=&pageSize=
        app.MapGet(
            ListRoute,
            async (
                string? year,
                string? status,
                int? page,
                int? pageSize,
                ArchiveQueryService service,
                CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .GetListAsync(year, status, page, pageSize, cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ViewReports);

        // GET /api/Admin/Archive/Query?posOrderNo=&month=&from=&to=&lineNo=&page=&pageSize=
        app.MapGet(
            QueryRoute,
            async (
                string? posOrderNo,
                string? month,
                string? from,
                string? to,
                int? lineNo,
                int? page,
                int? pageSize,
                ArchiveQueryService service,
                CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .QueryAsync(posOrderNo, month, from, to, lineNo, page, pageSize, cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ViewReports);

        // POST /api/Admin/Archive/Export（同步流式：失败在开流前判完走 JSON 信封；成功不套 {ErrorCode} 信封）
        app.MapPost(
            ExportRoute,
            async (
                ArchiveExportRequest? request,
                ArchiveExportService service,
                TimeProvider clock,
                CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .PrepareAsync(request ?? new ArchiveExportRequest(null, null, null, null), clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? new ArchiveExportResult(service, outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ViewReports);
    }

    /// <summary>
    /// 导出文件流响应（§7.4）：<c>200 OK</c> + <c>Content-Type</c>（CSV 带 BOM / NDJSON）+ <c>Content-Disposition: attachment</c>
    /// + <c>X-Kds-RowCount</c> + <c>Cache-Control: no-store</c>；不套 <c>{ErrorCode}</c> 信封。
    /// </summary>
    private sealed class ArchiveExportResult(ArchiveExportService service, ArchiveExportPlan plan) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            var response = httpContext.Response;
            response.StatusCode = StatusCodes.Status200OK;
            response.ContentType = plan.ContentType;
            response.Headers.ContentDisposition = $"attachment; filename=\"{plan.FileName}\"";
            response.Headers["X-Kds-RowCount"] = plan.RowCount.ToString(CultureInfo.InvariantCulture);
            response.Headers.CacheControl = "no-store";
            await service.WriteAsync(plan, response.Body, httpContext.RequestAborted).ConfigureAwait(false);
        }
    }

    private static IResult Success<T>(T payload) => TypedResults.Json(payload, statusCode: StatusCodes.Status200OK);

    private static IResult Failure(ApiError error) => TypedResults.Json(error, statusCode: error.HttpStatus);
}
