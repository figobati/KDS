namespace Kds.Core;

using Kds.Core.Domain.Enums;

/// <summary>
/// <see cref="StageStatus"/> 转换矩阵（设计 §2.3）：与主状态正交，判定同样带原因。
/// </summary>
/// <remarks>
/// 部分划单**不产生转换**：<c>0 &lt; CompletedQty</c> 且 <c>RemainingQty &gt; 0</c> 时仍为 Doing
/// （由 <see cref="StageProgression.ResolveStatusAfterBump"/> 给出），因此同态之间的组合一律为「无转换」。
/// </remarks>
public static class StageStatusTransitions
{
    /// <summary>判定 <paramref name="from"/> → <paramref name="to"/> 在给定原因下是否合法。</summary>
    public static bool IsAllowed(StageStatus from, StageStatus to, TransitionCause cause) => (from, to, cause) switch
    {
        // Waiting → Doing（首次操作）
        (StageStatus.Waiting, StageStatus.Doing, TransitionCause.Bump) => true,

        // Waiting → Completed（一次划完）
        (StageStatus.Waiting, StageStatus.Completed, TransitionCause.Bump) => true,

        // Waiting → Skipped（不在 StagePath / 无屏承接，引擎跳过）
        (StageStatus.Waiting, StageStatus.Skipped, TransitionCause.Bump) => true,
        (StageStatus.Waiting, StageStatus.Skipped, TransitionCause.EngineEnterFirstStage) => true,

        // Doing → Completed（划完剩余）
        (StageStatus.Doing, StageStatus.Completed, TransitionCause.Bump) => true,

        // Completed → Waiting（仅 Undo）
        (StageStatus.Completed, StageStatus.Waiting, TransitionCause.Undo) => true,

        _ => false,
    };
}
