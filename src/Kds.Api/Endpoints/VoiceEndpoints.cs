namespace Kds.Api.Endpoints;

using Kds.Api.Contracts;
using Kds.Api.Services;
using Kds.Core.Domain.Enums;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

/// <summary>
/// 语音叫号端点（设计 <c>docs/Design/voice-call.md</c> §5.1）：<c>POST /api/Terminal/{terminalId}/Call</c> +
/// 离线补发 <c>Action="CallTable"</c>（<c>/api/Terminal/{terminalId}/Action</c> 与 <c>/ReportAction</c>，走同一个
/// <see cref="CallService.CallAsync"/>）。
/// </summary>
public static class VoiceEndpoints
{
    /// <summary>离线补发动作名（PRD 08 §10.5.3：<c>CallTable</c>）。</summary>
    public const string ActionCallTable = "CallTable";

    /// <summary>注册叫号端点。</summary>
    /// <param name="app">端点路由。</param>
    public static IEndpointRouteBuilder MapVoiceEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // 手动叫号（PRD 08 §10.5；写 CallLog + 入队 TTS 在后台）
        app.MapPost(
            "/api/Terminal/{terminalId:guid}/Call",
            async (Guid terminalId, CallRequest request, CallService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .CallAsync(terminalId, request, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            });

        // 离线补发 / 操作提交（PRD 08 §10.5.3）：Action="CallTable" → 同一 CallService.CallAsync
        app.MapPost(
            "/api/Terminal/{terminalId:guid}/Action",
            HandleActionAsync);

        // /ReportAction 同语义别名（设计 §5.1「/Action（与 /ReportAction）」；不新增 Hub 方法）
        app.MapPost(
            "/api/Terminal/{terminalId:guid}/ReportAction",
            HandleActionAsync);

        return app;
    }

    private static async Task<IResult> HandleActionAsync(
        Guid terminalId,
        TerminalActionRequest request,
        CallService service,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var action = request.Action?.Trim();
        if (!string.Equals(action, ActionCallTable, StringComparison.OrdinalIgnoreCase))
        {
            // 本卡只落 CallTable 的离线补发；其它 Action 走各自既有端点 / Hub 通道
            return Failure(ApiError.From(ErrorCode.ValidationFailed, "UnsupportedAction:" + (action ?? string.Empty)));
        }

        // 载荷同 POST /Call；ClientEventId / OccurredAt 不落 CallLog（设计 Q6：冷却窗口兜底）
        var callRequest = new CallRequest(request.TableId, request.OrderId, request.TableNo, request.OperatorName);
        var outcome = await service
            .CallAsync(terminalId, callRequest, clock.GetLocalNow(), cancellationToken)
            .ConfigureAwait(false);
        return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
    }

    private static IResult Success<T>(T payload) => TypedResults.Json(payload, statusCode: StatusCodes.Status200OK);

    private static IResult Failure(ApiError error) => TypedResults.Json(error, statusCode: error.HttpStatus);
}
