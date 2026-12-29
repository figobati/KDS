namespace Kds.Api.Services;

using Kds.Api.Contracts;
using Kds.Api.Snapshot;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Voice;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// 屏端播放端点服务（设计 <c>docs/Design/voice-screen-playback.md</c> §4.8 / §4.9）：
/// <c>GET /api/Terminal/{terminalId}/Voice/Audio/{callLogUid}</c> 拉音频 +
/// <c>POST /api/Terminal/{terminalId}/Voice/Ack</c> 回执。
/// </summary>
/// <remarks>
/// <para>
/// 鉴权链与 <c>PUT …/CardRows</c> 同口径（<see cref="AdminCommandService.UpdateTerminalCardRowsFromScreenAsync"/>）：
/// 快照存在（401 <c>UNAUTHORIZED</c> <c>TerminalNotFound</c>）→ 启用（403 <c>TERMINAL_DISABLED</c>）→
/// <c>DeviceKey</c> 已配置才校验 <c>X-Kds-DeviceKey</c>（缺失/空白/不等 → 401 <c>UNAUTHORIZED</c> <c>DeviceKeyMismatch</c>；
/// 未配置放行）。头值不落日志。
/// </para>
/// <para>
/// 拉音频：命中缓存且归属屏一致 → 返回条目（端点出二进制 <c>audio/wav</c>，不进 JSON 信封）；
/// 否则 404 <c>VOICE_AUDIO_NOT_FOUND</c>（别屏与不存在同码，不泄露）。**不消费删除**（TTL 内可重复拉，幂等）。
/// </para>
/// <para>
/// 回执：<c>_ackTracker.TryComplete</c> 命中且归属屏一致才走条件 UPDATE
/// （<c>WHERE Uid=@uid AND SpeakResult='Skipped' AND SkipReason IS NULL</c>，单条 <c>ExecuteUpdate</c>）；
/// 未命中 / 条件 UPDATE 命中 0 行 → 200 <c>{ErrorCode:"OK", Item:{Accepted:false}}</c>，<b>不改已终值行</b>。
/// 不写新表、不写 <c>OperationLog</c>、不占冷却。
/// </para>
/// </remarks>
public sealed class VoicePlaybackService(
    MasterSnapshot snapshot,
    KdsDbContext db,
    VoiceAudioCache audioCache,
    VoiceAckTracker ackTracker,
    ILogger<VoicePlaybackService> logger)
{
    /// <summary>屏端设备密钥请求头名（口径对齐 <c>PUT /api/Terminal/{terminalId}/CardRows</c>）。</summary>
    public const string DeviceKeyHeaderName = "X-Kds-DeviceKey";

    /// <summary>回执结果 <c>Played</c>（Ordinal 精确匹配）。</summary>
    public const string AckResultPlayed = "Played";

    /// <summary>回执结果 <c>Failed</c>（Ordinal 精确匹配）。</summary>
    public const string AckResultFailed = "Failed";

    /// <summary>成功信封错误码。</summary>
    public const string ErrorCodeOk = "OK";

    /// <summary>请求 <c>CallLogUid</c> 缺省 / 空 guid（400 <c>VALIDATION_FAILED</c>）。</summary>
    public const string ReasonMissingCallLogUid = "MissingCallLogUid";

    /// <summary>请求 <c>Result</c> 非 <c>Played</c>/<c>Failed</c>（400 <c>VALIDATION_FAILED</c>）。</summary>
    public const string ReasonInvalidAckResult = "InvalidAckResult";

    /// <summary>请求 <c>Error</c> 长 &gt; 200（400 <c>VALIDATION_FAILED</c>）。</summary>
    public const string ReasonAckErrorTooLong = "AckErrorTooLong";

    /// <summary>鉴权：终端不在快照（401 <c>UNAUTHORIZED</c>）。</summary>
    public const string ReasonTerminalNotFound = "TerminalNotFound";

    /// <summary>鉴权：<c>DeviceKey</c> 不匹配（401 <c>UNAUTHORIZED</c>）。</summary>
    public const string ReasonDeviceKeyMismatch = "DeviceKeyMismatch";

    /// <summary><c>Result=Failed</c> 且 <c>Error</c> 缺省/空白时的缺省 <c>ErrorMessage</c>（设计 §4.9）。</summary>
    public const string ErrorMessagePlayFailed = "PlayFailed";

    /// <summary>
    /// 拉屏端播报音频（设计 §4.8）。
    /// </summary>
    /// <param name="terminalId">请求方屏 <c>Uid</c>（条目归属屏必须与之一致）。</param>
    /// <param name="callLogUid">键（<c>CallLog.Uid</c>）。</param>
    /// <param name="deviceKeyHeader">请求头 <c>X-Kds-DeviceKey</c> 原值（缺失 = <see langword="null"/>）。</param>
    /// <returns>命中 → 音频条目；否则错误信封（401 / 403 / 404 <c>VOICE_AUDIO_NOT_FOUND</c>）。</returns>
    public ApiOutcome<VoiceAudioEntry> GetAudio(Guid terminalId, Guid callLogUid, string? deviceKeyHeader)
    {
        var authError = Authorize(terminalId, deviceKeyHeader, "拉音频");
        if (authError is not null)
        {
            return ApiOutcome<VoiceAudioEntry>.Fail(authError);
        }

        var entry = audioCache.TryGet(callLogUid, terminalId);
        if (entry is null)
        {
            // 未知 / TTL 过期 / 被逐出 / 别屏：一律同码 404，不泄露
            return ApiOutcome<VoiceAudioEntry>.Fail(ErrorCode.VoiceAudioNotFound);
        }

        return ApiOutcome<VoiceAudioEntry>.Ok(entry);
    }

    /// <summary>
    /// 屏端回执（设计 §4.9）：<c>Played</c> → 条件 UPDATE <c>SpeakResult=Success, ErrorMessage=NULL</c>；
    /// <c>Failed</c> → 条件 UPDATE <c>SpeakResult=Failed, ErrorMessage=Error ?? "PlayFailed"</c>（截断 200）。
    /// </summary>
    /// <param name="terminalId">回执方屏 <c>Uid</c>（必须等于登记时的目标屏）。</param>
    /// <param name="request">回执请求（<c>CallLogUid</c> / <c>Result</c> / <c>Error</c>）。</param>
    /// <param name="deviceKeyHeader">请求头 <c>X-Kds-DeviceKey</c> 原值（缺失 = <see langword="null"/>）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>
    /// 200 <c>{ErrorCode:"OK", Item:{Accepted:true|false}}</c>（重复/迟到/未知也 200，幂等）；
    /// 鉴权失败 401 / 403；入参非法 400 <c>VALIDATION_FAILED</c> + <c>Reason</c>。
    /// </returns>
    public async Task<ApiOutcome<VoiceAckResponse>> AckAsync(
        Guid terminalId,
        VoiceAckRequest request,
        string? deviceKeyHeader,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var authError = Authorize(terminalId, deviceKeyHeader, "回执");
        if (authError is not null)
        {
            return ApiOutcome<VoiceAckResponse>.Fail(authError);
        }

        // 校验顺序（设计 §4.9 表行序）：CallLogUid → Result → Error 长度
        if (request.CallLogUid is not { } callLogUid || callLogUid == Guid.Empty)
        {
            return ApiOutcome<VoiceAckResponse>.Fail(ErrorCode.ValidationFailed, ReasonMissingCallLogUid);
        }

        var played = string.Equals(request.Result, AckResultPlayed, StringComparison.Ordinal);
        var failed = string.Equals(request.Result, AckResultFailed, StringComparison.Ordinal);
        if (!played && !failed)
        {
            return ApiOutcome<VoiceAckResponse>.Fail(ErrorCode.ValidationFailed, ReasonInvalidAckResult);
        }

        if (request.Error is { Length: > VoiceErrorMessages.MaxLength })
        {
            return ApiOutcome<VoiceAckResponse>.Fail(ErrorCode.ValidationFailed, ReasonAckErrorTooLong);
        }

        // pending 未命中（已超时 / 已终值 / 别屏 / 未知 id）→ 不写库，200 Accepted=false
        if (!ackTracker.TryComplete(callLogUid, terminalId, out _))
        {
            logger.LogInformation(
                "[Voice/Ack] 未命中待回执（超时/已终值/别屏/未知）：CallLog={CallLogUid} Terminal={TerminalId} Result={Result}",
                callLogUid,
                terminalId,
                request.Result);
            return OkAccepted(accepted: false);
        }

        var speakResult = played ? VoiceSpeakResults.Success : VoiceSpeakResults.Failed;
        var errorMessage = played
            ? null
            : (string.IsNullOrWhiteSpace(request.Error)
                ? ErrorMessagePlayFailed
                : Truncate(request.Error, VoiceErrorMessages.MaxLength));

        // 条件 UPDATE（设计 §4.6 / §4.9，单条 ExecuteUpdate）：只回填「待播」行（Skipped + SkipReason IS NULL）；
        // 已终值行（Success/Failed/ScreenAckTimeout）与静音/无 TTS 行永不被覆盖
        var affected = await db.CallLogs
            .Where(log => log.Uid == callLogUid
                          && log.SpeakResult == VoiceSpeakResults.Skipped
                          && log.SkipReason == null)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(log => log.SpeakResult, speakResult)
                    .SetProperty(log => log.ErrorMessage, errorMessage),
                cancellationToken)
            .ConfigureAwait(false);

        var accepted = affected > 0;
        if (!accepted)
        {
            // 条件 UPDATE 的 WHERE 兜底命中 0 行：pending 已被消费但行已是终值/不存在 → 不算受理
            logger.LogInformation(
                "[Voice/Ack] 条件 UPDATE 未命中（行已终值或不存在）：CallLog={CallLogUid} Terminal={TerminalId} Result={Result}",
                callLogUid,
                terminalId,
                request.Result);
        }
        else
        {
            logger.LogInformation(
                "[Voice/Ack] 回执受理：CallLog={CallLogUid} Terminal={TerminalId} SpeakResult={SpeakResult}",
                callLogUid,
                terminalId,
                speakResult);
        }

        return OkAccepted(accepted);
    }

    /// <summary>
    /// 屏端写端点鉴权链（与 <c>PUT …/CardRows</c> 同口径）：快照存在 → 启用 → <c>DeviceKey</c>（已配置才校验）。
    /// </summary>
    /// <param name="terminalId">终端 <c>Uid</c>。</param>
    /// <param name="deviceKeyHeader">请求头 <c>X-Kds-DeviceKey</c> 原值。</param>
    /// <param name="operation">日志用操作名。</param>
    /// <returns>通过 = <see langword="null"/>；否则错误信封。</returns>
    private ApiError? Authorize(Guid terminalId, string? deviceKeyHeader, string operation)
    {
        if (!snapshot.TryGetTerminal(terminalId, out var terminal))
        {
            logger.LogWarning("屏端{Operation}拒绝：terminalId={TerminalId} 不存在", operation, terminalId);
            return ApiError.From(ErrorCode.Unauthorized, ReasonTerminalNotFound);
        }

        if (!terminal.IsEnabled)
        {
            logger.LogWarning("屏端{Operation}拒绝：terminalId={TerminalId} 已停用", operation, terminalId);
            return ApiError.From(ErrorCode.TerminalDisabled);
        }

        if (!string.IsNullOrWhiteSpace(terminal.DeviceKey)
            && (string.IsNullOrWhiteSpace(deviceKeyHeader)
                || !string.Equals(terminal.DeviceKey, deviceKeyHeader, StringComparison.Ordinal)))
        {
            // 头值不落日志（沿用 CardRows 口径）
            logger.LogWarning("屏端{Operation}拒绝：terminalId={TerminalId} 的 deviceKey 不匹配", operation, terminalId);
            return ApiError.From(ErrorCode.Unauthorized, ReasonDeviceKeyMismatch);
        }

        return null;
    }

    private static ApiOutcome<VoiceAckResponse> OkAccepted(bool accepted)
        => ApiOutcome<VoiceAckResponse>.Ok(new VoiceAckResponse(ErrorCodeOk, new VoiceAckItem(accepted)));

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];
}
