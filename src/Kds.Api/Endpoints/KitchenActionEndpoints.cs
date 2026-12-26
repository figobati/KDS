namespace Kds.Api.Endpoints;

using Kds.Api.Contracts;
using Kds.Api.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

/// <summary>
/// 屏端厨房动作端点（设计 <c>docs/Design/sold-out-void.md</c> §9.1–§9.3）：
/// <c>POST /api/Terminal/{terminalId}/UnableToCook</c>、<c>POST /api/Terminal/{terminalId}/SoldOut</c>、
/// <c>GET /api/Terminal/{terminalId}/SoldOutCandidates</c>。
/// </summary>
/// <remarks>
/// <para>
/// 端点只做「解析入参（含 <c>X-Kds-DeviceKey</c>）→ 调服务 → 按错误码映射 HTTP 状态」；鉴权（D11：终端存在 → 启用 →
/// DeviceKey → <c>EnableOperate</c>）、能力位降级与业务校验全在 <see cref="AdminOutboxService"/>。
/// </para>
/// <para>
/// 屏端沽清走在线 HTTP（设计 D12：不进离线 <c>Action</c>）；屏端「做不了」另在
/// <see cref="VoiceEndpoints"/> 的 <c>/Action</c> · <c>/ReportAction</c> 分发器挂离线别名 <c>ItemUnableToCook</c>。
/// </para>
/// </remarks>
public static class KitchenActionEndpoints
{
    /// <summary>离线补发动作名（设计 D12 / PRD 08 §10.5.3：<c>ItemUnableToCook</c>）。</summary>
    public const string ActionItemUnableToCook = "ItemUnableToCook";

    /// <summary>屏端设备密钥请求头名（口径对齐 <c>PUT /api/Terminal/{terminalId}/CardRows</c>）。</summary>
    public const string DeviceKeyHeaderName = "X-Kds-DeviceKey";

    /// <summary>注册屏端厨房动作端点。</summary>
    /// <param name="app">端点路由。</param>
    public static IEndpointRouteBuilder MapKitchenActionEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // 屏端「做不了」→ OperationLog(Action=ItemUnableToCook, TerminalId) + 入队 Item.UnableToCook（不改任何数量）
        app.MapPost(
            "/api/Terminal/{terminalId:guid}/UnableToCook",
            async (
                Guid terminalId,
                TerminalUnableToCookRequest request,
                HttpRequest httpRequest,
                AdminOutboxService service,
                TimeProvider clock,
                CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .UnableToCookFromTerminalAsync(
                        terminalId,
                        DeviceKeyOf(httpRequest),
                        request,
                        clock.GetLocalNow(),
                        cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            });

        // 屏端沽清（设计 §9.2；Q6 默认「做」）：body 同 AdminSoldOutRequest，复用沽清核心，RequestedFrom="Kds"
        app.MapPost(
            "/api/Terminal/{terminalId:guid}/SoldOut",
            async (
                Guid terminalId,
                AdminSoldOutRequest request,
                HttpRequest httpRequest,
                AdminOutboxService service,
                TimeProvider clock,
                CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .SoldOutFromTerminalAsync(
                        terminalId,
                        DeviceKeyOf(httpRequest),
                        request,
                        clock.GetLocalNow(),
                        cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            });

        // 屏端沽清候选（快照 0 查库；终端存在/启用即读）
        app.MapGet(
            "/api/Terminal/{terminalId:guid}/SoldOutCandidates",
            (Guid terminalId, AdminOutboxService service) =>
            {
                var outcome = service.GetSoldOutCandidates(terminalId);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            });

        return app;
    }

    /// <summary>取 <c>X-Kds-DeviceKey</c> 头原值（缺省 / 空 → <see langword="null"/>）。</summary>
    /// <param name="request">HTTP 请求。</param>
    internal static string? DeviceKeyOf(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var header = request.Headers[DeviceKeyHeaderName];
        return header.Count == 0 ? null : header.ToString();
    }

    private static IResult Success<T>(T payload) => TypedResults.Json(payload, statusCode: StatusCodes.Status200OK);

    private static IResult Failure(ApiError error) => TypedResults.Json(error, statusCode: error.HttpStatus);
}
