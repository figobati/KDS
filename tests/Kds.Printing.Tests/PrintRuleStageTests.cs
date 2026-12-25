namespace Kds.Printing.Tests;

using Kds.Core.Domain.Enums;
using Kds.Printing.Rules;
using Xunit;

/// <summary>
/// <c>PrintRule.Stage</c> 值域扩 <c>*</c>（二态门店）：允许值 / 归一 / 模式一致 / 路由命中。
/// </summary>
public sealed class PrintRuleStageTests
{
    [Theory]
    [InlineData("Prep")]
    [InlineData("Cook")]
    [InlineData("Expo")]
    [InlineData("*")]
    public void IsAllowed_AcceptsWorkflowStagesAndTwoStateWildcard(string stage)
    {
        Assert.True(PrintRuleStage.IsAllowed(stage));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("prep")]
    [InlineData("All")]
    [InlineData("**")]
    [InlineData("OnStageComplete")]
    public void IsAllowed_RejectsAnythingElse(string? stage)
    {
        Assert.False(PrintRuleStage.IsAllowed(stage));
    }

    [Fact]
    public void Allowed_ListsThreeStagesPlusWildcard()
    {
        Assert.Equal(["Prep", "Cook", "Expo", "*"], PrintRuleStage.Allowed);
    }

    [Theory]
    [InlineData("prep", "Prep")]
    [InlineData(" Cook ", "Cook")]
    [InlineData("EXPO", "Expo")]
    [InlineData("*", "*")]
    public void TryNormalize_NormalizesCaseAndWhitespace(string raw, string expected)
    {
        Assert.True(PrintRuleStage.TryNormalize(raw, out var stage, out var reason));
        Assert.Equal(expected, stage);
        Assert.Null(reason);
    }

    [Theory]
    [InlineData(null, "StageRequired")]
    [InlineData("   ", "StageRequired")]
    [InlineData("All", "StageInvalid:All")]
    public void TryNormalize_RejectsInvalidValues(string? raw, string expectedReason)
    {
        Assert.False(PrintRuleStage.TryNormalize(raw, out var stage, out var reason));
        Assert.Null(stage);
        Assert.Equal(expectedReason, reason);
    }

    [Fact]
    public void IsStageModeCompatible_WildcardOnlyInTwoStateStore()
    {
        // 二态门店（EnableWorkflowState=false）只能配 *；三态门店只能配 Prep/Cook/Expo —— 混用即 StageModeMismatch
        Assert.True(PrintRuleStage.IsStageModeCompatible("*", enableWorkflowState: false));
        Assert.False(PrintRuleStage.IsStageModeCompatible("Prep", enableWorkflowState: false));

        Assert.True(PrintRuleStage.IsStageModeCompatible("Prep", enableWorkflowState: true));
        Assert.False(PrintRuleStage.IsStageModeCompatible("*", enableWorkflowState: true));
    }

    [Fact]
    public void Matches_WildcardHitsOnlyNullStage()
    {
        // 二态门店划单 Stage=null → 命中 * 规则
        Assert.True(PrintRuleStage.Matches("*", null));

        // 不跨模式：* 规则不得命中三态划单（B19）
        Assert.False(PrintRuleStage.Matches("*", Stage.Prep));
        Assert.False(PrintRuleStage.Matches("*", Stage.Cook));
    }

    [Fact]
    public void Matches_StageRuleHitsSameStageOnly()
    {
        Assert.True(PrintRuleStage.Matches("Prep", Stage.Prep));
        Assert.False(PrintRuleStage.Matches("Prep", Stage.Cook));
        Assert.False(PrintRuleStage.Matches("Prep", null));

        Assert.True(PrintRuleStage.Matches("Expo", Stage.Expo));
        Assert.False(PrintRuleStage.Matches("Expo", Stage.Prep));
    }

    [Fact]
    public void Matches_UnknownRuleStageNeverMatches()
    {
        Assert.False(PrintRuleStage.Matches(null, null));
        Assert.False(PrintRuleStage.Matches("Bogus", Stage.Cook));
        Assert.False(PrintRuleStage.Matches("bogus", null));
    }
}
