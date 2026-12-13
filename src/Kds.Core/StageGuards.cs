namespace Kds.Core;

using Kds.Core.Domain.Enums;

/// <summary>
/// 状态机层的写操作守卫（设计 §5.2 第 2/4/5 步与 §5.5 第 5 步的**状态**部分）。
/// </summary>
/// <remarks>
/// <para>
/// 职责边界：本类只回答「这个状态/工序是否允许这次操作」，并给出错误码；
/// 权限、工序可见性、份数、乐观锁、回执与计划组装属划单编排（<c>BumpPolicy</c> / §5.6 七步），不在本类。
/// </para>
/// <para>判定顺序固定（决定返回哪个错误码，不许自行调整）：配置合法性 → 终态守卫 → 阶段匹配。</para>
/// </remarks>
public static class StageGuards
{
    /// <summary>
    /// 划单（<c>StageComplete</c>）前的状态守卫：二态/三态配置 → 终态 → 阶段匹配。
    /// </summary>
    /// <param name="currentStage">行的当前主状态。</param>
    /// <param name="requestedStage">请求的工序；二态模式必须为 <see langword="null"/>。</param>
    /// <param name="enableWorkflowState">是否开启三态流转（<c>EnableWorkflowState</c>）。</param>
    public static TransitionDecision CheckStageComplete(
        WorkflowStage currentStage,
        Stage? requestedStage,
        bool enableWorkflowState)
    {
        // ① 配置合法性（§5.2 第 2 步）：二态误传工序 / 三态漏传工序
        if (!enableWorkflowState)
        {
            if (requestedStage is not null)
            {
                return TransitionDecision.Reject(ErrorCode.WorkflowDisabled, "TwoStateWithStage");
            }
        }
        else if (requestedStage is null)
        {
            return TransitionDecision.Reject(ErrorCode.ValidationFailed, "MissingStage");
        }

        // ② 终态守卫（§5.2 第 4 步 / A1 / A4）：Done、Cancelled、Closed、Void 都不接受划单
        var terminal = RejectIfTerminal(currentStage);
        if (terminal is not null)
        {
            return terminal;
        }

        // 二态模式到这里就合法：行直接置 Done（设计 §2.8 S13）
        if (!enableWorkflowState)
        {
            return TransitionDecision.Allow();
        }

        // ③ 阶段匹配（§5.2 第 5 步 / S10）：请求工序必须等于行当前工序
        if (!WorkflowStageRules.TryGetStage(currentStage, out var activeStage))
        {
            // Pending 是毫秒级瞬时态，屏上不该停留；收到划单说明状态已漂移
            return TransitionDecision.Reject(ErrorCode.StageMismatch, "Pending");
        }

        return activeStage == requestedStage!.Value
            ? TransitionDecision.Allow()
            : TransitionDecision.Reject(ErrorCode.StageMismatch);
    }

    /// <summary>
    /// 撤销前的状态守卫（§5.5 第 5 步）：行必须还停在「本操作产生的状态」上，且不得是终态。
    /// </summary>
    /// <param name="currentStage">行的当前主状态。</param>
    /// <param name="operationToStage">被撤销操作当时的目标状态。</param>
    /// <remarks>
    /// <see cref="WorkflowStage.Done"/> 允许撤销（撤销「交付」= 回退到 Expo，设计 §2.2 脚注 ⑧）；
    /// <see cref="WorkflowStage.Cancelled"/> / <see cref="WorkflowStage.Void"/> / <see cref="WorkflowStage.Closed"/>
    /// 永不可撤销（A4 / D14），用 <c>Reason=Terminal</c> 与「已被推进」区分。
    /// </remarks>
    public static TransitionDecision CheckUndoStage(WorkflowStage currentStage, WorkflowStage? operationToStage)
    {
        if (currentStage is WorkflowStage.Cancelled or WorkflowStage.Void or WorkflowStage.Closed)
        {
            return TransitionDecision.Reject(ErrorCode.UndoStateAdvanced, "Terminal");
        }

        if (operationToStage is null || currentStage != operationToStage.Value)
        {
            return TransitionDecision.Reject(ErrorCode.UndoStateAdvanced);
        }

        return TransitionDecision.Allow();
    }

    private static TransitionDecision? RejectIfTerminal(WorkflowStage stage) => stage switch
    {
        WorkflowStage.Done => TransitionDecision.Reject(ErrorCode.DetailAlreadyCompleted, "Done"),
        WorkflowStage.Cancelled => TransitionDecision.Reject(ErrorCode.DetailCancelled, "Cancelled"),
        WorkflowStage.Closed => TransitionDecision.Reject(ErrorCode.DetailClosed, "Closed"),

        // 已报损没有独立错误码（PRD 08 §10.6 未给），归入「已完成」语义并用 Reason 区分
        WorkflowStage.Void => TransitionDecision.Reject(ErrorCode.DetailAlreadyCompleted, "Void"),
        _ => null,
    };
}
