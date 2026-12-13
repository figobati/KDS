namespace Kds.Core;

using Kds.Core.Domain;
using Kds.Core.Domain.Enums;

/// <summary>
/// 整批撤销判定（设计 §5.5「整批撤销是原子的」/ 08 §10.5.4）。
/// </summary>
/// <remarks>
/// 逐行用 <see cref="UndoPlanPolicy.Decide"/> 判（同一套四条件，无特殊化），
/// 但**结果按整批口径收敛**：任一行不可撤 → 整批拒绝 <see cref="ErrorCode.BatchUndoPartialBlocked"/>，
/// 不返回任何可执行计划（撤一半 = 半个界面回不去，比不撤更难解释）。
/// </remarks>
public static class UndoBatchPolicy
{
    /// <summary>判定一整批撤销。</summary>
    /// <param name="items">批次内的行（命令 + 操作快照 + 行快照）。</param>
    /// <param name="options">撤销配置。</param>
    /// <param name="now">当前时刻。</param>
    public static UndoBatchDecision Decide(IReadOnlyList<UndoBatchItem> items, in UndoOptions options, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(items);

        if (items.Count == 0)
        {
            return new UndoBatchDecision
            {
                IsAllowed = false,
                ErrorCode = ErrorCode.ValidationFailed,
                Reason = "EmptyBatch",
            };
        }

        var results = new List<UndoItemResult>(items.Count);
        var plans = new List<UndoPlan>(items.Count);
        ErrorCode firstFailure = ErrorCode.Ok;
        string? firstFailureReason = null;

        foreach (var item in items)
        {
            var decision = UndoPlanPolicy.Decide(item.Command, item.Operation, item.Line, options, now);
            results.Add(new UndoItemResult(
                OperationUid: item.Command.OperationUid,
                Success: decision.IsAllowed,
                ErrorCode: decision.IsAllowed ? null : decision.ErrorCode,
                Plan: decision.Plan));

            if (decision.IsAllowed)
            {
                plans.Add(decision.Plan!);
            }
            else if (firstFailure == ErrorCode.Ok)
            {
                firstFailure = decision.ErrorCode;
                firstFailureReason = decision.Reason;
            }
        }

        if (firstFailure != ErrorCode.Ok)
        {
            return new UndoBatchDecision
            {
                IsAllowed = false,
                ErrorCode = ErrorCode.BatchUndoPartialBlocked,
                Reason = firstFailureReason ?? firstFailure.ToWireName(),
                Results = results,
            };
        }

        return new UndoBatchDecision
        {
            IsAllowed = true,
            ErrorCode = ErrorCode.Ok,
            Results = results,
            Plans = plans,
        };
    }
}
