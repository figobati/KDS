namespace Kds.Api.Endpoints;

using Kds.Api.Auth;
using Kds.Api.Config;
using Kds.Api.Contracts;
using Kds.Core.Domain.Enums;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

/// <summary>
/// 配置快照导出端点（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §9.2 / §13 B121–B122）：
/// <c>GET /api/Admin/Config/Snapshot/Export</c>（<c>RequireAdminSession</c>；只读；不写 <c>OperationLog</c>）。
/// </summary>
/// <remarks>
/// 响应<b>不套</b> <c>{ErrorCode}</c> 信封：<c>application/json; charset=utf-8</c> +
/// <c>Content-Disposition: attachment; filename="ConfigSnapshot-{StoreId}-{yyyyMMdd-HHmmss}.json"</c> +
/// <c>Cache-Control: no-store</c>；UTF-8 无 BOM、PascalCase、时间 ISO 8601 带时区（秒级）。
/// <para>
/// <b>导入本期不实现</b>（Q9）：<c>POST /api/Admin/Config/Snapshot/Import</c> 不注册路由（→ 404，B122）。
/// </para>
/// </remarks>
internal static class ConfigEndpoints
{
    /// <summary>配置快照导出路由（<c>GET</c>）。</summary>
    public const string SnapshotExportRoute = "/api/Admin/Config/Snapshot/Export";

    private const string LoggerCategory = "Kds.Api.Config";

    /// <summary>注册配置快照导出端点（不注册导入路由）。</summary>
    /// <param name="app">端点路由。</param>
    public static void MapConfigEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapGet(
            SnapshotExportRoute,
            async (
                ConfigSnapshotService service,
                ILoggerFactory loggerFactory,
                CancellationToken cancellationToken) =>
            {
                try
                {
                    var export = await service.ExportAsync(cancellationToken).ConfigureAwait(false);
                    return new ConfigSnapshotJsonResult(export);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    loggerFactory.CreateLogger(LoggerCategory).LogError(exception, "配置快照导出失败");
                    return Failure(ApiError.From(ErrorCode.InternalError), StatusCodes.Status500InternalServerError);
                }
            }).RequireAdminSession();
    }

    private static IResult Failure(ApiError error, int statusCode) =>
        TypedResults.Json(error, statusCode: statusCode);

    /// <summary>
    /// 配置快照下载响应（§9.2）：<c>200 OK</c> + <c>application/json; charset=utf-8</c> +
    /// <c>Content-Disposition: attachment; filename="ConfigSnapshot-{StoreId}-{yyyyMMdd-HHmmss}.json"</c> +
    /// <c>Cache-Control: no-store</c>。
    /// </summary>
    private sealed class ConfigSnapshotJsonResult(ConfigSnapshotExport export) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            var response = httpContext.Response;
            response.StatusCode = StatusCodes.Status200OK;
            response.ContentType = "application/json; charset=utf-8";
            response.Headers.ContentDisposition = $"attachment; filename=\"{export.FileName}\"";
            response.Headers.CacheControl = "no-store";
            await response.Body.WriteAsync(export.Content, httpContext.RequestAborted).ConfigureAwait(false);
        }
    }
}
