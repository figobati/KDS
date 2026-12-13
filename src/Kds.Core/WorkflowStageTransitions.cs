namespace Kds.Core;

using Kds.Core.Domain.Enums;

/// <summary>
/// 主状态转换矩阵（设计 §2.2）。同一 (from, to) 在不同 <see cref="TransitionCause"/> 下合法性不同。
/// </summary>
/// <remarks>
/// <para>
/// 矩阵本身只写「方向」（如 Cook→Prep 一栏为 ⛔ 不可逆），判定按原因展开，逐条对应设计 §2.2 的脚注：
/// </para>
/// <list type="bullet">
/// <item>① <c>EngineEnterFirstStage</c>：Pending → 第一个有效阶段，可为 Cook/Expo；全部无屏承接 → 直接 Done。</item>
/// <item>⑤⑥⑦ <c>Bump</c>：活跃工序只许向前（Prep→Cook→Expo→Done），允许越级（路径缺站 / 无屏）。</item>
/// <item>⑧ <c>Undo</c>：Done → Expo；活跃工序回退一格（§5.5 回滚清单要求 <c>ToStage = op.FromStage</c>）。</item>
/// <item>② <c>PosCancel</c>：未完成阶段直达 Cancelled，Done 不可退（D14）。</item>
/// <item>③⑨ <c>Void</c>：Prep/Cook/Expo/Done → Void；Pending（无已完成份）与 Cancelled/Closed 不可报损。</item>
/// <item>④ <c>CrossDayClose</c>：未完成阶段 → Closed。</item>
/// <item>⑩ <c>CrossDayRecover</c>：Closed → 原阶段（PRD 03 §2.14.3「WorkflowStage 回到原阶段」）。</item>
/// </list>
/// <para>非法转换统一为拒绝 + 错误码（由 <see cref="StageGuards"/> 给出具体码），不静默成功、不部分落库。</para>
/// </remarks>
public static class WorkflowStageTransitions
{
    /// <summary>判定 <paramref name="from"/> → <paramref name="to"/> 在给定原因下是否合法。</summary>
    public static bool IsAllowed(WorkflowStage from, WorkflowStage to, TransitionCause cause) => cause switch
    {
        TransitionCause.EngineEnterFirstStage => IsEnterFirstStage(from, to),
        TransitionCause.Bump => IsForwardBump(from, to),
        TransitionCause.Undo => IsUndoRollback(from, to),
        TransitionCause.PosCancel => IsPosCancel(from, to),
        TransitionCause.Void => IsVoid(from, to),
        TransitionCause.CrossDayClose => IsCrossDayClose(from, to),
        TransitionCause.CrossDayRecover => IsCrossDayRecover(from, to),
        _ => false,
    };

    /// <summary>①：Pending → 活跃工序或 Done（全部无屏承接）。</summary>
    private static bool IsEnterFirstStage(WorkflowStage from, WorkflowStage to)
        => from == WorkflowStage.Pending && (WorkflowStageRules.IsActive(to) || to == WorkflowStage.Done);

    /// <summary>⑤⑥⑦：活跃工序 → 更靠前的活跃工序或 Done（严格向前，允许越级）。</summary>
    private static bool IsForwardBump(WorkflowStage from, WorkflowStage to)
    {
        if (!WorkflowStageRules.IsActive(from))
        {
            return false;
        }

        if (!WorkflowStageRules.IsActive(to) && to != WorkflowStage.Done)
        {
            return false;
        }

        return WorkflowStageRules.ForwardRank(to) > WorkflowStageRules.ForwardRank(from);
    }

    /// <summary>⑧：Done → Expo；活跃工序回退一格（撤销回到本操作的 FromStage）。</summary>
    private static bool IsUndoRollback(WorkflowStage from, WorkflowStage to) => (from, to) switch
    {
        (WorkflowStage.Done, WorkflowStage.Expo) => true,
        (WorkflowStage.Expo, WorkflowStage.Cook) => true,
        (WorkflowStage.Cook, WorkflowStage.Prep) => true,
        _ => false,
    };

    /// <summary>②：未完成阶段（含 Pending）直达 Cancelled；Done / 终态不可退。</summary>
    private static bool IsPosCancel(WorkflowStage from, WorkflowStage to)
        => to == WorkflowStage.Cancelled
           && (from == WorkflowStage.Pending || WorkflowStageRules.IsActive(from));

    /// <summary>③⑨：Prep/Cook/Expo/Done → Void；Pending / Cancelled / Closed 不可报损。</summary>
    private static bool IsVoid(WorkflowStage from, WorkflowStage to)
        => to == WorkflowStage.Void
           && (WorkflowStageRules.IsActive(from) || from == WorkflowStage.Done);

    /// <summary>④：未完成阶段 → Closed。</summary>
    private static bool IsCrossDayClose(WorkflowStage from, WorkflowStage to)
        => to == WorkflowStage.Closed
           && (from == WorkflowStage.Pending || WorkflowStageRules.IsActive(from));

    /// <summary>⑩：Closed → 原阶段。</summary>
    private static bool IsCrossDayRecover(WorkflowStage from, WorkflowStage to)
        => from == WorkflowStage.Closed && WorkflowStageRules.IsActive(to);
}
