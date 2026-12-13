using Kds.Core;
using Kds.Core.Domain.Enums;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// 设计 §2.3 <see cref="StageStatus"/> 转换矩阵：4×4×7 穷举，合法/非法路径全覆盖。
/// </summary>
public sealed class StageStatusTransitionsTests
{
    private static readonly IReadOnlySet<(StageStatus From, StageStatus To, TransitionCause Cause)> Allowed =
        new HashSet<(StageStatus, StageStatus, TransitionCause)>
        {
            // Waiting → Doing（首次操作）/ Completed（一次划完）/ Skipped（引擎跳过）
            (StageStatus.Waiting, StageStatus.Doing, TransitionCause.Bump),
            (StageStatus.Waiting, StageStatus.Completed, TransitionCause.Bump),
            (StageStatus.Waiting, StageStatus.Skipped, TransitionCause.Bump),
            (StageStatus.Waiting, StageStatus.Skipped, TransitionCause.EngineEnterFirstStage),

            // Doing → Completed（划完剩余）；部分划单不改状态（仍是 Doing，不产生转换）
            (StageStatus.Doing, StageStatus.Completed, TransitionCause.Bump),

            // Completed → Waiting 仅 Undo（回 Waiting）
            (StageStatus.Completed, StageStatus.Waiting, TransitionCause.Undo),
        };

    public static TheoryData<StageStatus, StageStatus, TransitionCause, bool> AllCombinations()
    {
        var data = new TheoryData<StageStatus, StageStatus, TransitionCause, bool>();
        foreach (var cause in Enum.GetValues<TransitionCause>())
        {
            foreach (var from in Enum.GetValues<StageStatus>())
            {
                foreach (var to in Enum.GetValues<StageStatus>())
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
        StageStatus from,
        StageStatus to,
        TransitionCause cause,
        bool expected)
    {
        Assert.Equal(expected, StageStatusTransitions.IsAllowed(from, to, cause));
    }

    [Fact]
    public void Whitelist_CoversEveryDocumentedLegalCell()
    {
        Assert.Equal(6, Allowed.Count);
    }

    [Theory]
    [InlineData(StageStatus.Waiting)]
    [InlineData(StageStatus.Doing)]
    [InlineData(StageStatus.Completed)]
    public void SameState_IsNotATransition(StageStatus status)
    {
        // 矩阵「—」：同态不产生转换（幂等重放由 Version / ClientEventId 兜底，不是状态机职责）
        foreach (var cause in Enum.GetValues<TransitionCause>())
        {
            Assert.False(StageStatusTransitions.IsAllowed(status, status, cause));
        }
    }

    [Fact]
    public void Skipped_IsAbsorbing()
    {
        // A2：Skipped 只能由引擎写入，之后不可再变（时长记 null 不是 0）
        foreach (var to in Enum.GetValues<StageStatus>())
        {
            foreach (var cause in Enum.GetValues<TransitionCause>())
            {
                Assert.False(StageStatusTransitions.IsAllowed(StageStatus.Skipped, to, cause));
            }
        }
    }

    [Fact]
    public void Completed_OnlyRevertsToWaitingByUndo()
    {
        Assert.True(StageStatusTransitions.IsAllowed(StageStatus.Completed, StageStatus.Waiting, TransitionCause.Undo));
        Assert.False(StageStatusTransitions.IsAllowed(StageStatus.Completed, StageStatus.Waiting, TransitionCause.Bump));
        Assert.False(StageStatusTransitions.IsAllowed(StageStatus.Completed, StageStatus.Doing, TransitionCause.Undo));
        Assert.False(StageStatusTransitions.IsAllowed(StageStatus.Completed, StageStatus.Skipped, TransitionCause.Bump));
    }
}
