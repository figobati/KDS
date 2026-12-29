namespace Kds.Api.Endpoints;

using Kds.Api.Contracts;
using Kds.Api.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

/// <summary>
/// 屏端播放端点（设计 <c>docs/Design/voice-screen-playback.md</c> §4.8 / §4.9）：
/// <c>GET /api/Terminal/{terminalId}/Voice/Audio/{callLogUid}</c>（200 二进制 <c>audio/wav</c> / 404 <c>VOICE_AUDIO_NOT_FOUND</c>）+
/// <c>POST /api/Terminal/{terminalId}/Voice/Ack</c>（200 <c>{ErrorCode:"OK", Item:{Accepted}}</c>）。
/// </summary>
/// <remarks>
/// <para>
/// 端点职责只有三件：解析入参（含 <c>X-Kds-DeviceKey</c>）→ 调 <see cref="VoicePlaybackService"/> → 按错误码映射 HTTP 状态。
/// 鉴权链（快照存在 → 启用 → <c>DeviceKey</c>）与 <c>PUT …/CardRows</c> 同口径，全在服务层；屏端无管理端会话。
/// </para>
/// <para>
/// 成功返回二进制时**不走 JSON 信封**（<c>Content-Type</c> / <c>Content-Length</c> / <c>Cache-Control: no-store</c>）；
/// 失败一律 <see cref="ApiError"/> 失败信封（404 / 401 / 403 / 400）。
/// </para>
/// </remarks>
public static class VoicePlaybackEndpoints
{
    /// <summary>注册屏端播放端点（在 <c>KdsApiHost</c> 加一行 Map）。</summary>
    /// <param name="app">端点路由。</param>
    /// <returns>同一个路由构建器（便于链式调用）。</returns>
    public static IEndpointRouteBuilder MapVoicePlaybackEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // 拉音频（§4.8）：命中且归属屏一致 → 200 二进制；否则 404 VOICE_AUDIO_NOT_FOUND；不消费删除（幂等）
        app.MapGet(
            "/api/Terminal/{terminalId:guid}/Voice/Audio/{callLogUid:guid}",
            (Guid terminalId, Guid callLogUid, HttpContext httpContext, VoicePlaybackService service) =>
            {
                var outcome = service.GetAudio(terminalId, callLogUid, DeviceKeyOf(httpContext.Request));
                if (!outcome.IsSuccess)
                {
                    return Failure(outcome.Error!);
                }

                var entry = outcome.Value!;
                httpContext.Response.Headers.CacheControl = "no-store";
                httpContext.Response.ContentType = entry.ContentType;
                httpContext.Response.ContentLength = entry.Bytes.Length;
                return Results.Bytes(entry.Bytes, entry.ContentType);
            });

        // 回执（§4.9）：重复 / 迟到 / 未知也 200，幂等；Accepted=false = 未命中（不写库）
        app.MapPost(
            "/api/Terminal/{terminalId:guid}/Voice/Ack",
            async (
                Guid terminalId,
                VoiceAckRequest request,
                HttpContext httpContext,
                VoicePlaybackService service,
                CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .AckAsync(terminalId, request, DeviceKeyOf(httpContext.Request), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            });

        return app;
    }

    private static string? DeviceKeyOf(HttpRequest request)
    {
        var header = request.Headers[VoicePlaybackService.DeviceKeyHeaderName];
        return header.Count == 0 ? null : header.ToString();
    }

    private static IResult Success<T>(T payload) => TypedResults.Json(payload, statusCode: StatusCodes.Status200OK);

    private static IResult Failure(ApiError error) => TypedResults.Json(error, statusCode: error.HttpStatus);
}
