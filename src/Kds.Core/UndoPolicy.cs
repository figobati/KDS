namespace Kds.Core;

using Kds.Core.Domain;
using Kds.Core.Domain.Enums;

/// <summary>
/// 撤销判定（设计 §2.7 / PRD 03 §2.19.1）：六步全满足才允许，判定顺序固定。
/// </summary>
/// <remarks>
/// 顺序：开关 → 归属 → 已撤销 → 时间窗 → 状态未被越过 → Version。
/// 顺序即契约：同一行同时命中多条时，返回靠前那条的错误码（由测试锁死）。
/// <para>
/// 未纳入本函数：<c>UndoScope = LastActionOnly</c> 的「本屏最后一条可撤操作」校验（§5.5 第 7 步），
/// 它需要「本屏操作序列」输入，属撤销编排（Workflow）范围，本卡不臆造入参。
/// </para>
/// </remarks>
public static class UndoPolicy
{
    /// <summary>判定一次撤销是否允许。</summary>
    /// <param name="command">撤销命令。</param>
    /// <param name="operation">被撤销的操作快照。</param>
    /// <param name="line">行快照。</param>
    /// <param name="options">撤销配置（开关 / 时间窗 / 归属要求）。</param>
    /// <param name="now">当前时刻（Core 不读时钟，一律由调用方传入）。</param>
    public static TransitionDecision Decide(
        in UndoCommand command,
        in OperationSnapshot operation,
        in LineSnapshot line,
        in UndoOptions options,
        DateTimeOffset now)
    {
        // 1. 开关
        if (!options.EnableUndo)
        {
            return TransitionDecision.Reject(ErrorCode.UndoDisabled);
        }

        // 2. 归属：终端必须是同一块屏；要求同人时还要同操作员
        if (operation.TerminalId != command.TerminalId)
        {
            return TransitionDecision.Reject(ErrorCode.UndoNotOwnAction);
        }

        if (options.RequireSameOperator
            && !string.Equals(operation.OperatorName, command.OperatorName, StringComparison.Ordinal))
        {
            return TransitionDecision.Reject(ErrorCode.UndoNotOwnAction);
        }

        // 3. 已撤销（一条只能撤一次）
        if (operation.RevertedAt is not null)
        {
            return TransitionDecision.Reject(ErrorCode.UndoAlreadyReverted);
        }

        // 4. 时间窗（含右端点：now - OccurredAt == 窗口 仍然可撤）
        if (now - operation.OccurredAt > TimeSpan.FromSeconds(options.UndoWindowSeconds))
        {
            return TransitionDecision.Reject(ErrorCode.UndoWindowExpired);
        }

        // 5. 状态未被越过（终态 / 已被推进）
        var stageDecision = StageGuards.CheckUndoStage(line.WorkflowStage, operation.ToStage);
        if (!stageDecision.IsAllowed)
        {
            return stageDecision;
        }

        // 6. 乐观锁
        if (line.Version != command.ExpectedVersion)
        {
            return TransitionDecision.Reject(ErrorCode.UndoConflict);
        }

        return TransitionDecision.Allow();
    }
}
