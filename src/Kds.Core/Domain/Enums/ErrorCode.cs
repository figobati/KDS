namespace Kds.Core.Domain.Enums;

/// <summary>
/// 业务错误码（PRD 08 §10.6 + 设计附录 A）。铁律 E3：策略返回错误码，不抛异常。
/// </summary>
/// <remarks>
/// 枚举名只做 C# 载体，线上值一律用 <see cref="ErrorCodeExtensions.ToWireName"/> 派生出的
/// UPPER_SNAKE 字符串；**已发布的码只增不改**（同对 <c>NotifyState</c> 的约束）。
/// </remarks>
public enum ErrorCode
{
    /// <summary>成功。</summary>
    Ok = 0,

    /// <summary>事件已处理（幂等命中）。</summary>
    DuplicateEvent,

    /// <summary>载荷校验失败。</summary>
    ValidationFailed,

    /// <summary>赠菜份数超过整行份数。</summary>
    GiftQtyExceedsQty,

    /// <summary>本次划单份数超过剩余份数。</summary>
    QtyExceedsRemaining,

    /// <summary>份数不符合 QtyStep。</summary>
    QtyStepMismatch,

    /// <summary>称重菜不允许分份处理。</summary>
    WeighedItemNotSplittable,

    /// <summary>退菜份数超过剩余待制作份数。</summary>
    CancelExceedsRemaining,

    /// <summary>明细已被跨营业日清理。</summary>
    DetailClosed,

    /// <summary>撤销时间窗已过。</summary>
    UndoWindowExpired,

    /// <summary>明细状态已被推进，不能跳状态撤销。</summary>
    UndoStateAdvanced,

    /// <summary>该操作已被撤销过一次。</summary>
    UndoAlreadyReverted,

    /// <summary>撤销时乐观锁冲突。</summary>
    UndoConflict,

    /// <summary>整批撤销批次内有行已不可撤。</summary>
    BatchUndoPartialBlocked,

    /// <summary>重划目标行已被推进或撤销。</summary>
    RedoTargetGone,

    /// <summary>整桌划时该卡该工序已无可划行。</summary>
    NothingToBump,

    /// <summary>品项未命中任何启用档口（03 §2.11.2，致命配置错误）。</summary>
    StageNoStation,

    /// <summary>非综合屏未绑定任何档口（03 §2.11.2）。</summary>
    ScreenNoStation,

    /// <summary>请求的工序不在这块屏的可见范围内。</summary>
    StageNotVisible,

    /// <summary>检索索引落后于 MenuRevision（提示，不是错误）。</summary>
    SearchIndexStale,

    /// <summary>订单不存在。</summary>
    OrderNotFound,

    /// <summary>明细不存在。</summary>
    DetailNotFound,

    /// <summary>阶段不匹配。</summary>
    StageMismatch,

    /// <summary>明细该阶段已完成。</summary>
    DetailAlreadyCompleted,

    /// <summary>乐观锁冲突。</summary>
    VersionConflict,

    /// <summary>已退菜，禁止划单。</summary>
    DetailCancelled,

    /// <summary>叠台：该桌台已有进行中订单。</summary>
    TableOccupied,

    /// <summary>桌台编号重复。</summary>
    DuplicateTableCode,

    /// <summary>终端无划单权限。</summary>
    TerminalNotAllowed,

    /// <summary>终端未绑定该档口。</summary>
    TerminalNotBound,

    /// <summary>deviceKey 无效。</summary>
    Unauthorized,

    /// <summary>终端已停用。</summary>
    TerminalDisabled,

    /// <summary>流转未开启却提交阶段操作。</summary>
    WorkflowDisabled,

    /// <summary>服务内部错误。</summary>
    InternalError,

    /// <summary>撤销功能未开启（设计 §7 待裁决 5 新增码）。</summary>
    UndoDisabled,

    /// <summary>撤销的不是自己 / 本终端的操作（设计 §7 待裁决 5 新增码）。</summary>
    UndoNotOwnAction,

    /// <summary>报损份数超过已完成份数（PRD 03 §2.17.4：VoidQty ≤ CompletedQty − 已报损）。</summary>
    VoidExceedsCompleted,

    /// <summary>未登录或会话失效（401，权限门禁方案 D10）。</summary>
    AuthRequired,

    /// <summary>账号或密码错误（401，对外统一文案，权限门禁方案 D10）。</summary>
    AuthFailed,

    /// <summary>无权限或缺少 CSRF 头（403，权限门禁方案 D10）。</summary>
    Forbidden,

    /// <summary>同桌冷却中，本次叫号忽略（HTTP 200 + <c>Ignored=true</c>，非错误；语音叫号设计 §6.12）。</summary>
    CallCooldown,

    /// <summary>语音模板无可回滚的上一版（HTTP 409 <c>Reason=NoPreviousBody</c>；语音叫号设计 §6.6 / §6.12）。</summary>
    VoiceTemplateNoPrevious,

    /// <summary>沽清记录不存在（或已删除 / 他店；HTTP 404，设计 sold-out-void §5.6）。</summary>
    SoldOutNotFound,

    /// <summary>沽清记录当前状态不允许该迁移（HTTP 409，设计 sold-out-void §5.6）。</summary>
    SoldOutInvalidTransition,

    /// <summary>POS 未声明该能力（能力位 = false；HTTP 409，设计 sold-out-void §5.6）。</summary>
    PosCapabilityUnsupported,

    /// <summary>该明细已整行报损（HTTP 409，设计 sold-out-void §5.6）。</summary>
    DetailVoided,

    /// <summary>该明细没有报损可归因（<c>VoidQty=0</c>；HTTP 409，设计 sold-out-void §5.6）。</summary>
    VoidNotFound,

    /// <summary>归档卷不存在（卷行缺失 / 文件丢 / <c>Deleted</c>；HTTP 409，<c>Reason=Volume:{month}</c>；归档设计附录 B / Q1）。</summary>
    ArchiveVolumeMissing,

    /// <summary>归档卷已损坏（<c>Status=Corrupted</c> / 打不开 / integrity/checksum 失败；HTTP 409，<c>Reason=Volume:{month}</c>）。</summary>
    ArchiveVolumeCorrupted,

    /// <summary>归档卷 <c>SchemaVersion</c> 高于当前程序支持（HTTP 409，<c>Reason=Volume:{month}</c>）。</summary>
    ArchiveSchemaUnsupported,

    /// <summary>品项不存在（路由追溯未知品项；HTTP 404，<c>Reason=ItemNotFound:{code或uid}</c>；路由自检设计 §4.1 / 附录 B）。</summary>
    ItemNotFound,

    /// <summary>
    /// 屏端播报音频不存在 / 已过期（TTL 60 s）/ 被逐出 / 不属于本屏（HTTP 404；设计 voice-screen-playback §4.8 / §4.15）。
    /// 别屏音频与不存在同样 404，不泄露。
    /// </summary>
    VoiceAudioNotFound,

    /// <summary>打印任务不存在（或已过 60 天清理，打印子系统设计 §9.8）。</summary>
    PrintJobNotFound,

    /// <summary>打印任务状态不允许该操作（打印子系统设计 §9.8；<c>Reason</c>：<c>NotClaimedByTerminal</c> / <c>LeaseExpired</c> / <c>StatusNotPrintable</c>）。</summary>
    PrintJobStateInvalid,

    /// <summary>打印配置被引用 / 存在在途任务，不能删除（打印子系统设计 §9.8）。</summary>
    PrintConfigInUse,

    /// <summary>测试页 / 连通性检查失败（TCP 连接超时或拒绝，打印子系统设计 §9.8）。</summary>
    PrinterUnreachable,
}

/// <summary><see cref="ErrorCode"/> 与线上字符串的映射（唯一派生规则）。</summary>
public static class ErrorCodeExtensions
{
    /// <summary>枚举名 → UPPER_SNAKE 线上码（<c>DetailAlreadyCompleted</c> → <c>DETAIL_ALREADY_COMPLETED</c>）。</summary>
    public static string ToWireName(this ErrorCode code)
    {
        var name = code.ToString();
        var buffer = new char[(name.Length * 2) + 1];
        var length = 0;
        for (var i = 0; i < name.Length; i++)
        {
            var current = name[i];
            if (i > 0 && char.IsUpper(current))
            {
                buffer[length++] = '_';
            }

            buffer[length++] = char.ToUpperInvariant(current);
        }

        return new string(buffer, 0, length);
    }
}
