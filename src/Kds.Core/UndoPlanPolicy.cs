namespace Kds.Core;

using Kds.Core.Domain;
using Kds.Core.Domain.Enums;

/// <summary>
/// 撤销判定 + 回滚清单（设计 §5.5，PRD 03 §2.19）。
/// </summary>
/// <remarks>
/// <para>
/// 判定本身复用状态机卡已落地的 <see cref="UndoPolicy.Decide"/>（开关 → 归属 → 已撤销 → 时间窗
/// → 状态未被越过 → 乐观锁，六步固定顺序），本类**不重复实现**那六步；
/// 在其之上补齐设计 §5.5 要求的「回滚清单」（<see cref="UndoPlan"/>），并在
/// 判定通过后校验「回得去」：被撤操作必须带 <c>FromStage</c>（接入类操作没得回）。
/// </para>
/// <para>
/// 不在本类范围：<c>UndoScope = LastActionOnly</c> 的「本屏最后一条可撤操作」校验（§5.5 第 7 步），
/// 它需要「本屏操作序列」输入，属撤销编排（Workflow）范围。
/// </para>
/// </remarks>
public static class UndoPlanPolicy
{
    /// <summary>判定一次撤销并生成回滚计划。</summary>
    /// <param name="command">撤销命令。</param>
    /// <param name="operation">被撤操作快照（<c>OperationLog</c> 行）。</param>
    /// <param name="line">行快照。</param>
    /// <param name="options">撤销配置（开关 / 窗口 / 归属要求）。</param>
    /// <param name="now">当前时刻（Core 不读时钟）。</param>
    /// <param name="beforeNotifyState">回退后的 <c>NotifyState</c>；留 <see langword="null"/> = 不改。</param>
    public static UndoDecision Decide(
        in UndoCommand command,
        in OperationSnapshot operation,
        in LineSnapshot line,
        in UndoOptions options,
        DateTimeOffset now,
        NotifyState? beforeNotifyState = null)
    {
        var gate = UndoPolicy.Decide(command, operation, line, options, now);
        if (!gate.IsAllowed)
        {
            return UndoDecision.Reject(gate.ErrorCode, gate.Reason);
        }

        // 回滚目标 = 本操作的 FromStage；没有 FromStage（接入 / 首次进站）就无路可回
        if (operation.FromStage is not { } fromStage)
        {
            return UndoDecision.Reject(ErrorCode.ValidationFailed, "MissingFromStage");
        }

        var revertedQty = QtyMath.Normalize(System.Math.Min(operation.Qty ?? 0m, line.CompletedQty));
        var clearProduced = line.ProducedAt is { } producedAt && producedAt >= operation.OccurredAt;

        return UndoDecision.Allow(new UndoPlan
        {
            FromStage = line.WorkflowStage,
            ToStage = fromStage,
            RevertedQty = revertedQty,
            ClearProducedSnapshot = clearProduced,
            ClearsSkippedStages = CrossesStage(fromStage, operation.ToStage),
            RestoredNotifyState = beforeNotifyState,
            OperationUid = operation.Uid,
            DetailId = operation.DetailId,
        });
    }

    /// <summary>
    /// 两状态之间是否跨过了至少一个工序（越级撤销必须清 <c>SkippedStages</c>）。
    /// </summary>
    /// <remarks>系统序 Prep 1 &lt; Cook 2 &lt; Expo 3 &lt; Done 4；相邻状态不算越级。</remarks>
    private static bool CrossesStage(WorkflowStage from, WorkflowStage? to)
        => to is { } target
           && WorkflowStageRules.ForwardRank(target) - WorkflowStageRules.ForwardRank(from) > 1;
}
