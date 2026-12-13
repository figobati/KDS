using Kds.Core;
using Kds.Core.Domain.Enums;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// 设计 §2.2 主状态转换矩阵：合法/非法路径穷举。
/// </summary>
/// <remarks>
/// 矩阵按「原因」分列（同一格在 Bump 下合法、在 Undo 下禁止），下表把 §2.2 的 8×8 矩阵
/// 按脚注 ①~⑩ 展开成 (from, to, cause) 白名单；测试对 8×8×7 = 448 个组合全部断言，
/// 白名单外的组合一律为非法（非法转换不静默成功）。
/// </remarks>
public sealed class WorkflowStageTransitionsTests
{
    private static readonly IReadOnlySet<(WorkflowStage From, WorkflowStage To, TransitionCause Cause)> Allowed =
        new HashSet<(WorkflowStage, WorkflowStage, TransitionCause)>
        {
            // ① Pending → 第一个有效阶段（可为 Cook/Expo，不是恒为 Prep）；全部无屏承接 → 直接 Done
            (WorkflowStage.Pending, WorkflowStage.Prep, TransitionCause.EngineEnterFirstStage),
            (WorkflowStage.Pending, WorkflowStage.Cook, TransitionCause.EngineEnterFirstStage),
            (WorkflowStage.Pending, WorkflowStage.Expo, TransitionCause.EngineEnterFirstStage),
            (WorkflowStage.Pending, WorkflowStage.Done, TransitionCause.EngineEnterFirstStage),

            // ⑤ Bump：Path.Next 命中该阶段；⑥ 跳过无服务目标的阶段（Prep→Expo）；⑦ 已到末尾 → Done
            (WorkflowStage.Prep, WorkflowStage.Cook, TransitionCause.Bump),
            (WorkflowStage.Prep, WorkflowStage.Expo, TransitionCause.Bump),
            (WorkflowStage.Prep, WorkflowStage.Done, TransitionCause.Bump),
            (WorkflowStage.Cook, WorkflowStage.Expo, TransitionCause.Bump),
            (WorkflowStage.Cook, WorkflowStage.Done, TransitionCause.Bump),
            (WorkflowStage.Expo, WorkflowStage.Done, TransitionCause.Bump),

            // ⑧ Undo 从 Done 回 Expo；活跃工序回退一格（§5.5 回滚清单：ToStage = op.FromStage）
            (WorkflowStage.Done, WorkflowStage.Expo, TransitionCause.Undo),
            (WorkflowStage.Expo, WorkflowStage.Cook, TransitionCause.Undo),
            (WorkflowStage.Cook, WorkflowStage.Prep, TransitionCause.Undo),

            // ② PosCancel：任意未完成阶段直达 Cancelled，绕过中间阶段；Done 不可退（D14）
            (WorkflowStage.Pending, WorkflowStage.Cancelled, TransitionCause.PosCancel),
            (WorkflowStage.Prep, WorkflowStage.Cancelled, TransitionCause.PosCancel),
            (WorkflowStage.Cook, WorkflowStage.Cancelled, TransitionCause.PosCancel),
            (WorkflowStage.Expo, WorkflowStage.Cancelled, TransitionCause.PosCancel),

            // ③⑨ Void（报损）：Pending 无已完成份不可报损；Cancelled/Closed 不可报损
            (WorkflowStage.Prep, WorkflowStage.Void, TransitionCause.Void),
            (WorkflowStage.Cook, WorkflowStage.Void, TransitionCause.Void),
            (WorkflowStage.Expo, WorkflowStage.Void, TransitionCause.Void),
            (WorkflowStage.Done, WorkflowStage.Void, TransitionCause.Void),

            // ④ CrossDayClose：BusinessDate < 当前营业日且非终态
            (WorkflowStage.Pending, WorkflowStage.Closed, TransitionCause.CrossDayClose),
            (WorkflowStage.Prep, WorkflowStage.Closed, TransitionCause.CrossDayClose),
            (WorkflowStage.Cook, WorkflowStage.Closed, TransitionCause.CrossDayClose),
            (WorkflowStage.Expo, WorkflowStage.Closed, TransitionCause.CrossDayClose),

            // ⑩ CrossDayRecover：管理端【恢复】回原阶段（PRD 03 §2.14.3「WorkflowStage 回到原阶段」）
            (WorkflowStage.Closed, WorkflowStage.Prep, TransitionCause.CrossDayRecover),
            (WorkflowStage.Closed, WorkflowStage.Cook, TransitionCause.CrossDayRecover),
            (WorkflowStage.Closed, WorkflowStage.Expo, TransitionCause.CrossDayRecover),
        };

    public static TheoryData<WorkflowStage, WorkflowStage, TransitionCause, bool> AllCombinations()
    {
        var data = new TheoryData<WorkflowStage, WorkflowStage, TransitionCause, bool>();
        foreach (var cause in Enum.GetValues<TransitionCause>())
        {
            foreach (var from in Enum.GetValues<WorkflowStage>())
            {
                foreach (var to in Enum.GetValues<WorkflowStage>())
                {
                    data.Add(from, to, cause, Allowed.Contains((from, to, cause)));
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AllCombinations))]
    public void IsAllowed_MatchesMatrixWhitelist(
        WorkflowStage from,
        WorkflowStage to,
        TransitionCause cause,
        bool expected)
    {
        var allowed = WorkflowStageTransitions.IsAllowed(from, to, cause);

        Assert.Equal(expected, allowed);
    }

    [Fact]
    public void Whitelist_CoversEveryDocumentedLegalCell()
    {
        // 反向自检：白名单数量 = ①4 + ⑤⑥⑦6 + ⑧3 + ②4 + ③⑨4 + ④4 + ⑩3
        Assert.Equal(28, Allowed.Count);
    }

    [Theory]
    [InlineData(WorkflowStage.Cook, WorkflowStage.Prep, TransitionCause.Bump)]
    [InlineData(WorkflowStage.Expo, WorkflowStage.Cook, TransitionCause.Bump)]
    [InlineData(WorkflowStage.Expo, WorkflowStage.Prep, TransitionCause.Bump)]
    [InlineData(WorkflowStage.Done, WorkflowStage.Cook, TransitionCause.Bump)]
    [InlineData(WorkflowStage.Pending, WorkflowStage.Done, TransitionCause.Bump)]
    public void Bump_NeverMovesBackward(WorkflowStage from, WorkflowStage to, TransitionCause cause)
    {
        // PRD 03 §2.1 / 设计 §2.2：Cook→Prep 不可逆
        Assert.False(WorkflowStageTransitions.IsAllowed(from, to, cause));
    }

    [Theory]
    [InlineData(WorkflowStage.Cancelled)]
    [InlineData(WorkflowStage.Void)]
    [InlineData(WorkflowStage.Closed)]
    public void TerminalStages_HaveNoOutgoingTransition(WorkflowStage terminal)
    {
        // A1：任何写操作先判终态；终态没有任何出边（Closed 的恢复走 CrossDayRecover 单列，见下）
        foreach (var to in Enum.GetValues<WorkflowStage>())
        {
            foreach (var cause in Enum.GetValues<TransitionCause>())
            {
                if (cause == TransitionCause.CrossDayRecover && terminal == WorkflowStage.Closed)
                {
                    continue;
                }

                Assert.False(
                    WorkflowStageTransitions.IsAllowed(terminal, to, cause),
                    $"{terminal} → {to}（{cause}）非法");
            }
        }
    }

    [Fact]
    public void CancelledAndVoidAndClosed_CanNeverEnterCancelled()
    {
        // D14：已出品/已退/已清理都不再接受 POS 退菜
        Assert.False(WorkflowStageTransitions.IsAllowed(WorkflowStage.Done, WorkflowStage.Cancelled, TransitionCause.PosCancel));
        Assert.False(WorkflowStageTransitions.IsAllowed(WorkflowStage.Cancelled, WorkflowStage.Cancelled, TransitionCause.PosCancel));
        Assert.False(WorkflowStageTransitions.IsAllowed(WorkflowStage.Closed, WorkflowStage.Cancelled, TransitionCause.PosCancel));
    }

    [Fact]
    public void Pending_CannotBeVoided()
    {
        // ③：VoidQty ≤ CompletedQty − 已报损；Pending 时 CompletedQty = 0 → 不可报损
        Assert.False(WorkflowStageTransitions.IsAllowed(WorkflowStage.Pending, WorkflowStage.Void, TransitionCause.Void));
    }

    [Fact]
    public void Pending_IsNeverAValidTargetAfterCreation()
    {
        // §2.2：整列 Pending 全 ⛔（Pending 是创建瞬时态，只能作为起点）
        foreach (var from in Enum.GetValues<WorkflowStage>())
        {
            foreach (var cause in Enum.GetValues<TransitionCause>())
            {
                Assert.False(
                    WorkflowStageTransitions.IsAllowed(from, WorkflowStage.Pending, cause),
                    $"{from} → Pending（{cause}）不得成立");
            }
        }
    }

    [Fact]
    public void ReversedPair_IsAllowedOnlyUnderUndo()
    {
        // 同一对 from/to 在 Undo 下合法、在 Bump 下非法：证明原因参与判定，而不是单看状态对
        Assert.True(WorkflowStageTransitions.IsAllowed(WorkflowStage.Cook, WorkflowStage.Prep, TransitionCause.Undo));
        Assert.False(WorkflowStageTransitions.IsAllowed(WorkflowStage.Cook, WorkflowStage.Prep, TransitionCause.Bump));
    }
}
