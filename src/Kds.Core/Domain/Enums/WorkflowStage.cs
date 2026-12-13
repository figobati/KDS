namespace Kds.Core.Domain.Enums;

/// <summary>
/// 主状态 8 态（设计文档 §2.1，PRD <c>03 §2.15.1</c>）。
/// 终态集合见 <c>WorkflowStageRules</c>（由状态机卡实现）。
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

/// <summary>阶段状态 4 态（设计文档 §2.1，PRD <c>03 §2.15.2</c>）：无 Accepted（D5）。</summary>
public enum StageStatus
{
    /// <summary>待处理。</summary>
    Waiting = 0,

    /// <summary>进行中（部分划单不改此值）。</summary>
    Doing = 1,

    /// <summary>已完成。</summary>
    Completed = 2,

    /// <summary>被引擎跳过（不在 StagePath / 无屏承接）。</summary>
    Skipped = 3,
}

/// <summary>
/// 工序（StagePath / StageLog / MergeKey 覆盖键，设计文档 §2.1）。
/// 与 <see cref="WorkflowStage"/> 的 Prep/Cook/Expo 一一对应。
/// </summary>
public enum Stage
{
    /// <summary>待切配。</summary>
    Prep = 1,

    /// <summary>待制作。</summary>
    Cook = 2,

    /// <summary>待传菜。</summary>
    Expo = 3,
}
