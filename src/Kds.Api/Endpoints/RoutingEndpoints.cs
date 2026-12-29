namespace Kds.Api.Endpoints;

using System.Globalization;
using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Api.Routing;
using Kds.Core.Auth;
using Kds.Core.Domain.Enums;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

/// <summary>
/// 路由自检端点（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §3.7 / §4.1 / §5.2 / §5.4）：
/// <c>GET /api/Admin/Routing/SelfCheck</c>、<c>GET /api/Admin/Routing/Trace</c>、
/// <c>GET /api/Admin/Routing/Matrix</c>、<c>GET /api/Admin/Routing/Matrix/Export</c>
/// （只读；<c>RequireAdminSession</c>；不写 <c>OperationLog</c>）。
/// </summary>
/// <remarks>
/// 只做「鉴权复核 → 解析查询串 → 调服务 → <c>Success(Item)</c> 信封 / 错误映射 / CSV 流」；
/// 判定与聚合在 <see cref="RoutingSelfCheckService"/> / <see cref="RoutingQueryService"/> /
/// <see cref="Kds.Core.Routing.RouteResolver"/>。
/// 内部异常由端点 try/catch → <c>500 INTERNAL_ERROR</c> + 日志（<c>RouteResolver</c> 不抛；缓存重建 DB 异常走这里）。
/// </remarks>
internal static class RoutingEndpoints
{
    /// <summary><c>GET /api/Admin/Routing/SelfCheck</c> 路由。</summary>
    public const string SelfCheckRoute = "/api/Admin/Routing/SelfCheck";

    /// <summary><c>GET /api/Admin/Routing/Trace</c> 路由。</summary>
    public const string TraceRoute = "/api/Admin/Routing/Trace";

    /// <summary><c>GET /api/Admin/Routing/Matrix</c> 路由。</summary>
    public const string MatrixRoute = "/api/Admin/Routing/Matrix";

    /// <summary><c>GET /api/Admin/Routing/Matrix/Export</c> 路由（流式 CSV，不套 <c>{ErrorCode}</c> 信封）。</summary>
    public const string MatrixExportRoute = "/api/Admin/Routing/Matrix/Export";

    private const string CsvContentType = "text/csv; charset=utf-8";

    private const string LoggerCategory = "Kds.Api.Routing";

    /// <summary>注册路由自检端点。</summary>
    /// <param name="app">端点路由。</param>
    public static void MapRoutingEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // GET /api/Admin/Routing/SelfCheck（无参数；全量扫描；任意已登录管理端角色 / 只读 Viewer 均可看）
        app.MapGet(
            SelfCheckRoute,
            async (
                HttpContext httpContext,
                RoutingSelfCheckService service,
                ILoggerFactory loggerFactory,
                CancellationToken cancellationToken) =>
            {
                if (!HasAdminAccess(httpContext))
                {
                    return Failure(ApiError.From(ErrorCode.Forbidden, AuthConstants.ForbiddenReasons.NotAdmin));
                }

                try
                {
                    var item = await service.GetSelfCheckAsync(cancellationToken).ConfigureAwait(false);
                    return Success(new RoutingSelfCheckEnvelope(ErrorCode.Ok.ToWireName(), item));
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    loggerFactory.CreateLogger(LoggerCategory).LogError(exception, "路由自检执行失败");
                    return Failure(ApiError.From(ErrorCode.InternalError));
                }
            }).RequireAdminSession();

        // GET /api/Admin/Routing/Trace?itemCode=|itemUid=（§4.1；未知品项 404 ITEM_NOT_FOUND）
        app.MapGet(
            TraceRoute,
            async (
                HttpContext httpContext,
                RoutingQueryService service,
                ILoggerFactory loggerFactory,
                CancellationToken cancellationToken) =>
            {
                if (!HasAdminAccess(httpContext))
                {
                    return Failure(ApiError.From(ErrorCode.Forbidden, AuthConstants.ForbiddenReasons.NotAdmin));
                }

                var query = httpContext.Request.Query;
                try
                {
                    var outcome = await service
                        .GetTraceAsync(FirstValue(query, "itemCode"), FirstValue(query, "itemUid"), cancellationToken)
                        .ConfigureAwait(false);
                    return outcome.IsSuccess
                        ? Success(new RoutingTraceEnvelope(ErrorCode.Ok.ToWireName(), outcome.Value!))
                        : Failure(outcome.Error!);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    loggerFactory.CreateLogger(LoggerCategory).LogError(exception, "路由追溯执行失败");
                    return Failure(ApiError.From(ErrorCode.InternalError));
                }
            }).RequireAdminSession();

        // GET /api/Admin/Routing/Matrix（§5.2 / §5.3；筛选 / 排序 / 分页）
        app.MapGet(
            MatrixRoute,
            async (
                HttpContext httpContext,
                RoutingQueryService service,
                ILoggerFactory loggerFactory,
                CancellationToken cancellationToken) =>
            {
                if (!HasAdminAccess(httpContext))
                {
                    return Failure(ApiError.From(ErrorCode.Forbidden, AuthConstants.ForbiddenReasons.NotAdmin));
                }

                try
                {
                    var outcome = await service
                        .GetMatrixAsync(BuildMatrixQuery(httpContext.Request.Query, includePaging: true), cancellationToken)
                        .ConfigureAwait(false);
                    return outcome.IsSuccess
                        ? Success(new RoutingMatrixEnvelope(ErrorCode.Ok.ToWireName(), outcome.Value!))
                        : Failure(outcome.Error!);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    loggerFactory.CreateLogger(LoggerCategory).LogError(exception, "路由矩阵执行失败");
                    return Failure(ApiError.From(ErrorCode.InternalError));
                }
            }).RequireAdminSession();

        // GET /api/Admin/Routing/Matrix/Export（§5.4；写响应头前先判 2000 行 / 50 列上限，超限 400 JSON；成功流式 CSV）
        app.MapGet(
            MatrixExportRoute,
            async (
                HttpContext httpContext,
                RoutingQueryService service,
                ILoggerFactory loggerFactory,
                CancellationToken cancellationToken) =>
            {
                if (!HasAdminAccess(httpContext))
                {
                    return Failure(ApiError.From(ErrorCode.Forbidden, AuthConstants.ForbiddenReasons.NotAdmin));
                }

                var logger = loggerFactory.CreateLogger(LoggerCategory);
                try
                {
                    var outcome = await service
                        .PrepareExportAsync(BuildMatrixQuery(httpContext.Request.Query, includePaging: false), cancellationToken)
                        .ConfigureAwait(false);
                    return outcome.IsSuccess
                        ? (IResult)new MatrixExportResult(outcome.Value!, logger)
                        : Failure(outcome.Error!);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogError(exception, "路由矩阵 CSV 导出准备失败");
                    return Failure(ApiError.From(ErrorCode.InternalError));
                }
            }).RequireAdminSession();
    }

    /// <summary>会话复核：要求有效管理端会话且账号可访问管理端（Viewer / Manager / Owner 均可，只读端点不要求权限点）。</summary>
    private static bool HasAdminAccess(HttpContext httpContext)
    {
        var session = httpContext.Items[AdminSessionContext.ItemKey] as AdminSessionContext;
        return session is not null
            && AdminPermissionMatrix.CanAccessAdmin(
                session.Account.AccountType,
                session.Account.Role,
                session.Account.IsEnabled,
                session.Account.IsDeleted);
    }

    private static string? FirstValue(IQueryCollection query, string key) =>
        query.TryGetValue(key, out var values) && values.Count > 0 ? values[0] : null;

    private static bool ReadBool(IQueryCollection query, string key)
    {
        var raw = FirstValue(query, key);
        return !string.IsNullOrWhiteSpace(raw) && bool.TryParse(raw.Trim(), out var value) && value;
    }

    private static RoutingMatrixQuery BuildMatrixQuery(IQueryCollection query, bool includePaging) => new(
        FirstValue(query, "keyword"),
        FirstValue(query, "typeIds"),
        FirstValue(query, "stationIds"),
        FirstValue(query, "role"),
        ReadBool(query, "onlyAbnormal"),
        ReadBool(query, "includeDisabled"),
        FirstValue(query, "sort"),
        includePaging ? FirstValue(query, "page") : null,
        includePaging ? FirstValue(query, "pageSize") : null);

    private static IResult Success<T>(T payload) => TypedResults.Json(payload, statusCode: StatusCodes.Status200OK);

    private static IResult Failure(ApiError error) => TypedResults.Json(error, statusCode: error.HttpStatus);

    /// <summary>
    /// 导出文件流响应（§5.4）：200 + <c>text/csv; charset=utf-8</c> + <c>Content-Disposition: attachment</c>
    /// + <c>X-Kds-RowCount</c> / <c>X-Kds-StationCount</c> + <c>Cache-Control: no-store</c>；不套 <c>{ErrorCode}</c> 信封。
    /// </summary>
    private sealed class MatrixExportResult(RoutingMatrixCsvData data, ILogger logger) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            var response = httpContext.Response;
            response.StatusCode = StatusCodes.Status200OK;
            response.ContentType = CsvContentType;
            response.Headers.ContentDisposition =
                $"attachment; filename=\"routing-matrix-{data.ExportedAt.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.csv\"";
            response.Headers["X-Kds-RowCount"] = data.Rows.Count.ToString(CultureInfo.InvariantCulture);
            response.Headers["X-Kds-StationCount"] = data.Stations.Count.ToString(CultureInfo.InvariantCulture);
            response.Headers.CacheControl = "no-store";

            // 先把响应头写出去（流式：响应头先于全部内容写出）
            await response.StartAsync(httpContext.RequestAborted).ConfigureAwait(false);
            try
            {
                await RoutingQueryService
                    .WriteMatrixCsvAsync(response.Body, data, httpContext.RequestAborted)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // 已开始流式 → 断流并记日志，不再改状态码
                logger.LogError(exception, "路由矩阵 CSV 导出流式写出失败");
                httpContext.Abort();
            }
        }
    }
}
