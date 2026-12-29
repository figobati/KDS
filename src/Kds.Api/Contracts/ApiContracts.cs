namespace Kds.Api.Contracts;

using System.Text.Json.Serialization;
using Kds.Core.Domain.Enums;

/// <summary>
/// 失败信封（PRD 08 §10.6）：线上错误码一律 UPPER_SNAKE（<see cref="ErrorCodeExtensions.ToWireName"/>），不抛异常。
/// </summary>
/// <param name="ErrorCode">线上错误码。</param>
/// <param name="ErrorMessage">面向人的简短说明。</param>
/// <param name="Reason">机器可读补充原因（如 <c>MissingStage</c>）。</param>
public sealed record ApiError(string ErrorCode, string ErrorMessage, string? Reason = null)
{
    /// <summary>由业务错误码构造（线上码 / 中文说明自动带出）。</summary>
    /// <param name="code">错误码。</param>
    /// <param name="reason">机器可读补充原因。</param>
    public static ApiError From(ErrorCode code, string? reason = null) =>
        new(code.ToWireName(), ErrorCodeText.Describe(code), reason);

    /// <summary>
    /// 对应的 HTTP 状态码（PRD 08 §10.6 表）。
    /// <para>
    /// 只用于端点选状态行，**不进响应体**：§10.6 的失败信封只有 <c>ErrorCode</c> / <c>ErrorMessage</c>，
    /// 状态码已经在 HTTP 状态行上，重复塞进 JSON 只会让客户端误以为有两份真值。
    /// </para>
    /// </summary>
    [JsonIgnore]
    public int HttpStatus => ErrorCodeHttpStatus.Map(ErrorCode);
}

/// <summary>业务错误码 → HTTP 状态码（PRD 08 §10.6）。</summary>
public static class ErrorCodeHttpStatus
{
    /// <summary>映射线上错误码。</summary>
    /// <param name="wireCode">UPPER_SNAKE 线上码。</param>
    public static int Map(string wireCode) => wireCode switch
    {
        "OK" or "DUPLICATE_EVENT" or "SEARCH_INDEX_STALE" or "CALL_COOLDOWN" => 200,
        "VALIDATION_FAILED" or "GIFT_QTY_EXCEEDS_QTY" or "QTY_STEP_MISMATCH" => 400,
        "UNAUTHORIZED" or "AUTH_REQUIRED" or "AUTH_FAILED" => 401,
        "TERMINAL_NOT_ALLOWED" or "TERMINAL_NOT_BOUND" or "TERMINAL_DISABLED"
            or "STAGE_NOT_VISIBLE" or "UNDO_DISABLED" or "UNDO_NOT_OWN_ACTION" or "FORBIDDEN" => 403,
        "ORDER_NOT_FOUND" or "DETAIL_NOT_FOUND" or "SOLD_OUT_NOT_FOUND" or "ITEM_NOT_FOUND"
            or "VOICE_AUDIO_NOT_FOUND" or "PRINT_JOB_NOT_FOUND" => 404,
        "VOICE_TEMPLATE_NO_PREVIOUS" or "SOLD_OUT_INVALID_TRANSITION" or "POS_CAPABILITY_UNSUPPORTED"
            or "DETAIL_VOIDED" or "VOID_NOT_FOUND" => 409,
        "ARCHIVE_VOLUME_MISSING" or "ARCHIVE_VOLUME_CORRUPTED" or "ARCHIVE_SCHEMA_UNSUPPORTED" => 409,
        "INTERNAL_ERROR" => 500,
        _ => 409,
    };
}

/// <summary>错误码说明（与 PRD 08 §10.6 表同口径，供响应 <c>ErrorMessage</c> 用）。</summary>
public static class ErrorCodeText
{
    /// <summary>取错误码的中文说明。</summary>
    /// <param name="code">错误码。</param>
    public static string Describe(ErrorCode code) => code switch
    {
        ErrorCode.Ok => "成功",
        ErrorCode.DuplicateEvent => "事件已处理（幂等命中）",
        ErrorCode.ValidationFailed => "载荷校验失败",
        ErrorCode.GiftQtyExceedsQty => "赠菜份数超过整行份数",
        ErrorCode.QtyExceedsRemaining => "本次划单份数超过剩余份数",
        ErrorCode.QtyStepMismatch => "份数不符合 QtyStep",
        ErrorCode.WeighedItemNotSplittable => "称重菜不允许分份处理",
        ErrorCode.CancelExceedsRemaining => "退菜份数超过剩余待制作份数",
        ErrorCode.DetailClosed => "该明细已被跨营业日清理",
        ErrorCode.UndoWindowExpired => "撤销时间窗已过",
        ErrorCode.UndoStateAdvanced => "该明细状态已被推进，不能跳状态撤销",
        ErrorCode.UndoAlreadyReverted => "该操作已被撤销过一次",
        ErrorCode.UndoConflict => "撤销时乐观锁冲突",
        ErrorCode.BatchUndoPartialBlocked => "整批撤销批次内有行已不可撤",
        ErrorCode.RedoTargetGone => "重划目标行已被推进或撤销",
        ErrorCode.NothingToBump => "该卡该工序已无可划行",
        ErrorCode.StageNoStation => "品项未命中任何启用档口",
        ErrorCode.ScreenNoStation => "非综合屏未绑定任何档口",
        ErrorCode.StageNotVisible => "请求的工序不在这块屏的可见范围内",
        ErrorCode.SearchIndexStale => "检索索引落后于 MenuRevision",
        ErrorCode.OrderNotFound => "订单不存在",
        ErrorCode.DetailNotFound => "明细不存在",
        ErrorCode.StageMismatch => "阶段不匹配",
        ErrorCode.DetailAlreadyCompleted => "明细该阶段已完成",
        ErrorCode.VersionConflict => "乐观锁冲突",
        ErrorCode.DetailCancelled => "已退菜，禁止划单",
        ErrorCode.TableOccupied => "桌台已有进行中订单",
        ErrorCode.DuplicateTableCode => "桌台编号重复",
        ErrorCode.TerminalNotAllowed => "终端无划单权限",
        ErrorCode.TerminalNotBound => "终端未绑定该档口",
        ErrorCode.Unauthorized => "终端标识无效（terminalId 不存在）",
        ErrorCode.AuthRequired => "未登录或登录已过期",
        ErrorCode.AuthFailed => "账号或密码错误",
        ErrorCode.Forbidden => "无权限执行此操作",
        ErrorCode.TerminalDisabled => "终端已停用",
        ErrorCode.WorkflowDisabled => "流转未开启却提交阶段操作",
        ErrorCode.InternalError => "服务内部错误",
        ErrorCode.UndoDisabled => "门店未启用撤销",
        ErrorCode.UndoNotOwnAction => "该操作不是本终端 / 本操作人做的",
        ErrorCode.VoidExceedsCompleted => "报损份数超过已完成份数",
        ErrorCode.CallCooldown => "同桌冷却中，本次叫号忽略",
        ErrorCode.VoiceTemplateNoPrevious => "语音模板无可回滚的上一版",
        ErrorCode.SoldOutNotFound => "沽清记录不存在",
        ErrorCode.SoldOutInvalidTransition => "沽清记录当前状态不允许该操作",
        ErrorCode.PosCapabilityUnsupported => "POS 未声明该能力",
        ErrorCode.DetailVoided => "该明细已整行报损",
        ErrorCode.VoidNotFound => "该明细没有报损可归因",
        ErrorCode.ArchiveVolumeMissing => "归档卷不存在",
        ErrorCode.ArchiveVolumeCorrupted => "归档卷已损坏",
        ErrorCode.ArchiveSchemaUnsupported => "归档卷版本过高，当前程序不支持",
        ErrorCode.ItemNotFound => "品项不存在",
        ErrorCode.VoiceAudioNotFound => "音频不存在或已过期",
        ErrorCode.PrintJobNotFound => "打印任务不存在",
        ErrorCode.PrintJobStateInvalid => "打印任务状态不允许该操作",
        ErrorCode.PrintConfigInUse => "打印配置正在被引用",
        ErrorCode.PrinterUnreachable => "打印机不可达",
        _ => code.ToString(),
    };
}

/// <summary>统一的服务层结果：要么成功值，要么错误信封（E3：不抛异常）。</summary>
/// <typeparam name="T">成功载荷。</typeparam>
/// <param name="Value">成功载荷；失败时为 <see langword="null"/>。</param>
/// <param name="Error">错误信封；成功时为 <see langword="null"/>。</param>
public sealed record ApiOutcome<T>(T? Value, ApiError? Error)
    where T : class
{
    /// <summary>是否成功。</summary>
    public bool IsSuccess => Error is null && Value is not null;

    /// <summary>成功结果。</summary>
    /// <param name="value">载荷。</param>
    public static ApiOutcome<T> Ok(T value) => new(value, null);

    /// <summary>失败结果。</summary>
    /// <param name="error">错误信封。</param>
    public static ApiOutcome<T> Fail(ApiError error) => new(null, error);

    /// <summary>失败结果（由错误码构造）。</summary>
    /// <param name="code">错误码。</param>
    /// <param name="reason">机器可读补充原因。</param>
    public static ApiOutcome<T> Fail(ErrorCode code, string? reason = null) => Fail(ApiError.From(code, reason));
}
