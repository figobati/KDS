namespace Kds.Api.Endpoints;

using System.Text;
using Kds.Api.Contracts;
using Kds.Api.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

/// <summary>
/// POS 入站事件端点（PRD 08 §10.2 / §10.3）。
/// </summary>
/// <remarks>
/// 路径：PRD §10.3 只定义了事件信封与事件类型，未写死 URL；按任务卡口径采用
/// <c>POST /api/Pos/Events</c>，一条端点按信封 <c>EventType</c> 分发（当前承接 <c>Order.Create</c>）。
/// 端点只做「读原文 → 调服务 → 状态码映射」，校验与业务全在 <see cref="PosEventService"/>。
/// </remarks>
internal static class PosEndpoints
{
    /// <summary>注册 POS 入站端点。</summary>
    /// <param name="app">端点路由。</param>
    public static void MapPosEventEndpoints(IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapPost(
            "/api/Pos/Events",
            async (HttpContext context, PosEventService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
                var body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
                var outcome = await service
                    .HandleAsync(body, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            });
    }

    private static IResult Success<T>(T payload) => TypedResults.Json(payload, statusCode: StatusCodes.Status200OK);

    private static IResult Failure(ApiError error) => TypedResults.Json(error, statusCode: error.HttpStatus);
}
