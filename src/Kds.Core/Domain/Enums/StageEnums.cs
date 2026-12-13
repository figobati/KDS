namespace Kds.Core.Domain.Enums;

/// <summary>
/// 主状态 8 态（设计 §2.1 / PRD 03 §2.15.1）。终态由 <see cref="WorkflowStageRules.TerminalStages"/> 集中定义。
/// </summary>
public enum WorkflowStage
{
    /// <summary>待分配（毫秒级瞬时态，不是终态）。</summary>
    Pending = 0,

    /// <summary>待切配。</summary>
    Prep = 1,

    /// <summary>待制作。</summary>
    Cook = 2,

    /// <summary>待传菜。</summary>
    Expo = 3,

    /// <summary>已完成（终态）。</summary>
    Done = 4,

    /// <summary>已退菜（终态，POS 直达）。</summary>
    Cancelled = 5,

    /// <summary>已报损（终态）。</summary>
    Void = 6,

    /// <summary>已清理（终态，跨营业日）。</summary>
    Closed = 7,
}

/// <summary>
/// 阶段状态 4 态（设计 §2.1 / PRD 03 §2.15.2），与主状态正交。**无 Accepted**（D5：无接单步骤）。
/// </summary>
public enum StageStatus
{
    /// <summary>待处理（已进入该阶段，尚未动手；阶段计时未开始）。</summary>
    Waiting = 0,

    /// <summary>处理中（首次操作后；计时中）。</summary>
    Doing = 1,

    /// <summary>已完成（份数全部完成或退完；计时停止）。</summary>
    Completed = 2,

    /// <summary>已跳过（不在 StagePath 或无屏承接；时长记 null 不是 0）。</summary>
    Skipped = 3,
}

/// <summary>
/// 工序（设计 §2.1）：StagePath / StageLog / MergeKey 覆盖键，与 <see cref="WorkflowStage"/> 的 Prep/Cook/Expo 一一对应。
/// </summary>
public enum Stage
{
    /// <summary>切配。</summary>
    Prep = 1,

    /// <summary>制作。</summary>
    Cook = 2,

    /// <summary>传菜。</summary>
    Expo = 3,
}
