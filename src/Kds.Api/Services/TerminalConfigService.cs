namespace Kds.Api.Services;

using Kds.Api.Contracts;
using Kds.Api.Outbox;
using Kds.Api.Snapshot;
using Kds.Core.Domain.Enums;
using Kds.Core.Voice;
using Microsoft.Extensions.Options;

/// <summary>
/// 作业屏配置服务（<c>GET /api/Terminal/{terminalId}/Config</c>）：读内存投影 <see cref="MasterSnapshot"/>，
/// 返回本终端自己的 <c>EnableScreenWindowControls</c> / <c>ConfigVersion</c> / <c>IsEnabled</c> 与
/// 屏端动作显隐数据源（<c>EnableOperate</c> / <c>SoldOutMode</c> / <c>SupportsUnableToCook</c> / <c>SupportsSoldOut</c>），
/// **0 查库**（红线 1）。</summary>
/// <remarks>
/// 鉴权 / 错误口径与 <c>TerminalSyncService.Poll</c> 一致：终端不存在 → <c>UNAUTHORIZED</c>（<c>Reason=TerminalNotFound</c>），
/// 终端已停用 → <c>TERMINAL_DISABLED</c>。本卡只落地窗口控制开关最小子集，PRD §10.5 其余 Config 字段后续卡增量补（字段只增不改）。
/// </remarks>
public sealed class TerminalConfigService(MasterSnapshot snapshot, IOptions<PosCapabilities> posCapabilities)
{
    private const string PolicyFailTerminalNotFound = "TerminalNotFound";
    private const string SoldOutModeDefault = "PosConfirm";

    /// <summary>读取指定终端自己的配置（屏级独立：每块屏只读自己的行）。</summary>
    /// <param name="terminalId">终端 <c>Uid</c>（REST 路径里的 <c>terminalId</c>）。</param>
    public ApiOutcome<TerminalConfigResponse> GetConfig(Guid terminalId)
    {
        if (!snapshot.TryGetTerminal(terminalId, out var terminal))
        {
            // 与 ActiveItems / Poll 同口径：屏不存在 → UNAUTHORIZED（重新绑定终端）
            return ApiOutcome<TerminalConfigResponse>.Fail(ErrorCode.Unauthorized, PolicyFailTerminalNotFound);
        }

        if (!terminal.IsEnabled)
        {
            return ApiOutcome<TerminalConfigResponse>.Fail(ErrorCode.TerminalDisabled);
        }

        // 设计 §9.3：EnableOperate=TerminalState / SoldOutMode=StoreState（快照，0 额外查询）/ 能力位=PosCapabilities options
        var soldOutMode = string.IsNullOrWhiteSpace(snapshot.Store.SoldOutMode)
            ? SoldOutModeDefault
            : snapshot.Store.SoldOutMode;
        var store = snapshot.Store;

        return ApiOutcome<TerminalConfigResponse>.Ok(new TerminalConfigResponse(
            ErrorCode.Ok.ToWireName(),
            terminal.Uid,
            terminal.ConfigVersion,
            terminal.IsEnabled,
            terminal.EnableScreenWindowControls,
            terminal.CardRows,
            terminal.EnableOperate,
            soldOutMode,
            posCapabilities.Value.SupportsUnableToCook,
            posCapabilities.Value.SupportsSoldOut,
            terminal.EnableCall,
            terminal.EnableVoice,
            terminal.CurrentLang,
            terminal.CallRepeatCount,
            VoiceOutputModes.Normalize(store.VoiceOutput),
            store.VoiceTerminalId,
            terminal.VoiceConflictPolicy,
            terminal.TableViewSortMode,
            terminal.ItemViewSortMode));
    }
}
