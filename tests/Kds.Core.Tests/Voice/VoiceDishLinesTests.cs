using Kds.Core.Domain.Enums;
using Kds.Core.Voice;
using Xunit;

namespace Kds.Core.Tests.Voice;

/// <summary>
/// <see cref="VoiceDishLines"/>：<c>{DishNames}</c> 取值行口径（设计 §4.1 Q2）——
/// 排除退菜/报损/关闭行（B15）、同名多行去重（B14）、空行集（B16）、按 <c>LineNo</c> 升序。
/// </summary>
public sealed class VoiceDishLinesTests
{
    [Theory]
    [InlineData(WorkflowStage.Pending, true)]
    [InlineData(WorkflowStage.Prep, true)]
    [InlineData(WorkflowStage.Cook, true)]
    [InlineData(WorkflowStage.Expo, true)]
    [InlineData(WorkflowStage.Done, true)]
    [InlineData(WorkflowStage.Cancelled, false)]
    [InlineData(WorkflowStage.Void, false)]
    [InlineData(WorkflowStage.Closed, false)]
    public void IsIncluded_ExcludesOnlyCancelledVoidClosed(WorkflowStage stage, bool expected)
    {
        Assert.Equal(expected, VoiceDishLines.IsIncluded(stage));
    }

    [Fact]
    public void B15_CancelledAndVoidRows_AreExcludedFromDishNames()
    {
        VoiceDishLine[] lines =
        [
            new(1, WorkflowStage.Cook, "宫保鸡丁"),
            new(2, WorkflowStage.Cancelled, "凉菜"),
            new(3, WorkflowStage.Void, "牛肉"),
            new(4, WorkflowStage.Expo, "米饭"),
        ];

        var names = VoiceDishLines.CollectDishNames(lines);

        Assert.Equal(["宫保鸡丁", "米饭"], names);
        Assert.Equal("宫保鸡丁、米饭", VoiceVariables.FormatDishNames(names, "zh-CN"));
    }

    [Fact]
    public void B15_ClosedRow_IsExcludedToo()
    {
        VoiceDishLine[] lines =
        [
            new(1, WorkflowStage.Closed, "例汤"),
            new(2, WorkflowStage.Expo, "米饭"),
        ];

        Assert.Equal(["米饭"], VoiceDishLines.CollectDishNames(lines));
    }

    [Fact]
    public void B15_AllRowsCancelled_YieldsEmptyListAndZeroDishCount()
    {
        // B16 空行集：本卡有效行 0（全退）
        VoiceDishLine[] lines =
        [
            new(1, WorkflowStage.Cancelled, "凉菜"),
            new(2, WorkflowStage.Void, "牛肉"),
        ];

        var names = VoiceDishLines.CollectDishNames(lines);

        Assert.Empty(names);
        Assert.Equal(string.Empty, VoiceVariables.FormatDishNames(names, "zh-CN"));
        Assert.Equal("0", VoiceVariables.DedupeDishNames(names).Count.ToString());
    }

    [Fact]
    public void B14_SameNameOnMultipleLines_DedupesToSingleDish()
    {
        VoiceDishLine[] lines =
        [
            new(1, WorkflowStage.Expo, "米饭"),
            new(2, WorkflowStage.Expo, "米饭"),
        ];

        var names = VoiceDishLines.CollectDishNames(lines);

        // CollectDishNames 保留两行（去重在 FormatDishNames 里做，保证 DishCount 与 DishNames 的 N 同源）
        Assert.Equal(["米饭", "米饭"], names);
        Assert.Equal("米饭", VoiceVariables.FormatDishNames(names, "zh-CN"));

        var ctx = new VoiceRenderContext { Lang = "zh-CN", DishNames = names };
        Assert.Equal("米饭|1", VoiceTemplateRenderer.Render("{DishNames}|{DishCount}", ctx).Text);
    }

    [Fact]
    public void CollectDishNames_OrdersByLineNo_Ascending()
    {
        VoiceDishLine[] lines =
        [
            new(3, WorkflowStage.Expo, "例汤"),
            new(1, WorkflowStage.Expo, "宫保鸡丁"),
            new(2, WorkflowStage.Expo, "米饭"),
        ];

        Assert.Equal(["宫保鸡丁", "米饭", "例汤"], VoiceDishLines.CollectDishNames(lines));
    }

    [Fact]
    public void CollectDishNames_SkipsBlankNames_SoMissingTranslationDoesNotProduceEmptyDish()
    {
        VoiceDishLine[] lines =
        [
            new(1, WorkflowStage.Expo, null),
            new(2, WorkflowStage.Expo, "  "),
            new(3, WorkflowStage.Expo, "米饭"),
        ];

        Assert.Equal(["米饭"], VoiceDishLines.CollectDishNames(lines));
    }

    [Fact]
    public void CollectDishNames_NullInput_ReturnsEmpty_NoException()
    {
        Assert.Empty(VoiceDishLines.CollectDishNames(null));
        Assert.Empty(VoiceDishLines.CollectDishNames([]));
    }

    [Fact]
    public void B17_TableNosFromRelCodes_JoinsWithPlusInGivenOrder()
    {
        // 订单关联 A06(SortOrder 2)、A05(SortOrder 1) → SQL 已按 SortOrderSnapshot, TableId 排好 → ["A05", "A06"]
        var tableNos = VoiceVariables.JoinTableNos(["A05", "A06"]);

        var ctx = new VoiceRenderContext { Lang = "zh-CN", TableNo = "A05", TableNos = tableNos };
        Assert.Equal("A05|A05+A06", VoiceTemplateRenderer.Render("{TableNo}|{TableNos}", ctx).Text);
    }
}
