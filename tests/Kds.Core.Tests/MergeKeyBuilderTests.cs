using Kds.Core.Domain.Enums;
using Kds.Core.Reference;
using Kds.Core.Engine;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// <see cref="MergeKeyBuilder"/> 验收：设计文档 §3.2 算法 + §3.5 M1–M17、M21–M23、M25。
/// 约定：<see cref="MergeRule.AllOn"/> 为默认全开的 7 项合并条件。
/// </summary>
public sealed class MergeKeyBuilderTests
{
    private static readonly MergeRule AllOn = MergeRule.AllOn;

    /// <summary>同一行算两次必须同键（稳定性，刷新周期内不得抖动）。</summary>
    [Fact]
    public void Build_SameInputTwice_ReturnsSameKey()
    {
        var line = LineFactory.Create();

        var first = MergeKeyBuilder.Build(line, AllOn);
        var second = MergeKeyBuilder.Build(line, AllOn);

        Assert.Equal(first.Value, second.Value);
        Assert.False(first.IsDetailUnique);
    }

    // ---- M1 / M2：不同订单合并 ----

    [Fact]
    public void M1_DiffOrderOn_DifferentOrders_SameKey()
    {
        var left = MergeKeyBuilder.Build(LineFactory.Create(orderId: LineFactory.OrderA), AllOn);
        var right = MergeKeyBuilder.Build(LineFactory.Create(orderId: LineFactory.OrderB), AllOn);

        Assert.Equal(left.Value, right.Value);
    }

    [Fact]
    public void M2_DiffOrderOff_DifferentOrders_DifferentKeys()
    {
        var rule = AllOn with { Merge_DiffOrder = false };

        var left = MergeKeyBuilder.Build(LineFactory.Create(orderId: LineFactory.OrderA), rule);
        var right = MergeKeyBuilder.Build(LineFactory.Create(orderId: LineFactory.OrderB), rule);

        Assert.NotEqual(left.Value, right.Value);
        Assert.Contains($"o={LineFactory.OrderA:D}", left.Value, StringComparison.Ordinal);
        Assert.Contains($"o={LineFactory.OrderB:D}", right.Value, StringComparison.Ordinal);
    }

    // ---- M3 / M4 / M4b：不同口味/做法合并 ----

    [Fact]
    public void M3_DiffFlavorOn_DifferentTaste_SameKey()
    {
        var left = MergeKeyBuilder.Build(LineFactory.Create(taste: "少辣"), AllOn);
        var right = MergeKeyBuilder.Build(LineFactory.Create(taste: "正常"), AllOn);

        Assert.Equal(left.Value, right.Value);
    }

    [Fact]
    public void M4_DiffFlavorOff_DifferentTaste_DifferentKeys()
    {
        var rule = AllOn with { Merge_DiffFlavor = false };

        var left = MergeKeyBuilder.Build(LineFactory.Create(taste: "少辣"), rule);
        var right = MergeKeyBuilder.Build(LineFactory.Create(taste: "正常"), rule);

        Assert.NotEqual(left.Value, right.Value);
    }

    [Fact]
    public void M4b_DiffFlavorOff_DifferentMethod_DifferentKeys()
    {
        // 段 m 与段 t 由同一开关 Merge_DiffFlavor 控制
        var rule = AllOn with { Merge_DiffFlavor = false };

        var left = MergeKeyBuilder.Build(LineFactory.Create(method: "清蒸"), rule);
        var right = MergeKeyBuilder.Build(LineFactory.Create(method: "红烧"), rule);

        Assert.NotEqual(left.Value, right.Value);
    }

    [Fact]
    public void M4b_DiffFlavorOn_DifferentMethod_SameKey()
    {
        var left = MergeKeyBuilder.Build(LineFactory.Create(method: "清蒸"), AllOn);
        var right = MergeKeyBuilder.Build(LineFactory.Create(method: "红烧"), AllOn);

        Assert.Equal(left.Value, right.Value);
    }

    // ---- M5 / M6：堂食外卖合并 ----

    [Fact]
    public void M5_DineInTakeawayOn_DifferentOrderTypes_SameKey()
    {
        var left = MergeKeyBuilder.Build(LineFactory.Create(orderType: OrderType.DineIn), AllOn);
        var right = MergeKeyBuilder.Build(LineFactory.Create(orderType: OrderType.Takeaway), AllOn);

        Assert.Equal(left.Value, right.Value);
    }

    [Fact]
    public void M6_DineInTakeawayOff_DifferentOrderTypes_DifferentKeys()
    {
        var rule = AllOn with { Merge_DineInTakeaway = false };

        var left = MergeKeyBuilder.Build(LineFactory.Create(orderType: OrderType.DineIn), rule);
        var right = MergeKeyBuilder.Build(LineFactory.Create(orderType: OrderType.Takeaway), rule);

        Assert.NotEqual(left.Value, right.Value);
        Assert.Contains("y=DineIn", left.Value, StringComparison.Ordinal);
        Assert.Contains("y=Takeaway", right.Value, StringComparison.Ordinal);
    }

    // ---- M7 / M8：套餐与普通菜合并 ----

    [Fact]
    public void M7_ComboAndNormalOn_ComboVsNormal_SameKey()
    {
        var left = MergeKeyBuilder.Build(LineFactory.Create(isComboItem: false), AllOn);
        var right = MergeKeyBuilder.Build(LineFactory.Create(isComboItem: true), AllOn);

        Assert.Equal(left.Value, right.Value);
    }

    [Fact]
    public void M8_ComboAndNormalOff_ComboVsNormal_DifferentKeys()
    {
        var rule = AllOn with { Merge_ComboAndNormal = false };

        var left = MergeKeyBuilder.Build(LineFactory.Create(isComboItem: false), rule);
        var right = MergeKeyBuilder.Build(LineFactory.Create(isComboItem: true), rule);

        Assert.NotEqual(left.Value, right.Value);
        Assert.Contains("c=0", left.Value, StringComparison.Ordinal);
        Assert.Contains("c=1", right.Value, StringComparison.Ordinal);
    }

    // ---- M9 / M10：超时菜与未超时菜合并 ----

    [Fact]
    public void M9_TimeoutOn_TimeoutVsNormal_SameKey()
    {
        var left = MergeKeyBuilder.Build(LineFactory.Create(isTimeoutNow: false), AllOn);
        var right = MergeKeyBuilder.Build(LineFactory.Create(isTimeoutNow: true), AllOn);

        Assert.Equal(left.Value, right.Value);
    }

    [Fact]
    public void M10_TimeoutOff_TimeoutVsNormal_DifferentKeys()
    {
        var rule = AllOn with { Merge_Timeout = false };

        var left = MergeKeyBuilder.Build(LineFactory.Create(isTimeoutNow: false), rule);
        var right = MergeKeyBuilder.Build(LineFactory.Create(isTimeoutNow: true), rule);

        Assert.NotEqual(left.Value, right.Value);
        Assert.Contains("x=0", left.Value, StringComparison.Ordinal);
        Assert.Contains("x=1", right.Value, StringComparison.Ordinal);
    }

    // ---- M11 / M12：催菜/加急与正常菜合并 ----

    [Fact]
    public void M11_RushOn_RushVsNormal_SameKey()
    {
        var left = MergeKeyBuilder.Build(LineFactory.Create(isRushOrRemind: false), AllOn);
        var right = MergeKeyBuilder.Build(LineFactory.Create(isRushOrRemind: true), AllOn);

        Assert.Equal(left.Value, right.Value);
    }

    [Fact]
    public void M12_RushOff_CalledVsNormal_DifferentKeys()
    {
        // 最容易跑偏：段 r = IsRush ∨ IsRemind，催菜屏「叫菜」也必须算进去
        var rule = AllOn with { Merge_Rush = false };

        var left = MergeKeyBuilder.Build(LineFactory.Create(isRushOrRemind: false), rule);
        var right = MergeKeyBuilder.Build(LineFactory.Create(isRushOrRemind: true), rule);

        Assert.NotEqual(left.Value, right.Value);
        Assert.Contains("r=1", right.Value, StringComparison.Ordinal);
    }

    // ---- M13：等叫菜与正常菜合并（开 / 关） ----

    [Fact]
    public void M13_HoldOn_HeldVsNormal_SameKey()
    {
        var left = MergeKeyBuilder.Build(LineFactory.Create(isHold: false), AllOn);
        var right = MergeKeyBuilder.Build(LineFactory.Create(isHold: true), AllOn);

        Assert.Equal(left.Value, right.Value);
    }

    [Fact]
    public void M13_HoldOff_HeldVsNormal_DifferentKeys()
    {
        var rule = AllOn with { Merge_Hold = false };

        var left = MergeKeyBuilder.Build(LineFactory.Create(isHold: false), rule);
        var right = MergeKeyBuilder.Build(LineFactory.Create(isHold: true), rule);

        Assert.NotEqual(left.Value, right.Value);
        Assert.Contains("h=1", right.Value, StringComparison.Ordinal);
    }

    // ---- M14：规格恒参与（唯一硬性不可配维度） ----

    [Fact]
    public void M14_SpecAlwaysParticipates_EvenWithAllOn_DifferentKeys()
    {
        var left = MergeKeyBuilder.Build(LineFactory.Create(spec: "大杯"), AllOn);
        var right = MergeKeyBuilder.Build(LineFactory.Create(spec: "中杯"), AllOn);

        Assert.NotEqual(left.Value, right.Value);
    }

    [Fact]
    public void M14_SpecAlwaysParticipates_EvenWithAllMergeConditionsOff_DifferentKeys()
    {
        var rule = new MergeRule(
            Merge_DiffOrder: false,
            Merge_DiffFlavor: false,
            Merge_DineInTakeaway: false,
            Merge_ComboAndNormal: false,
            Merge_Timeout: false,
            Merge_Rush: false,
            Merge_Hold: false);

        var left = MergeKeyBuilder.Build(LineFactory.Create(spec: "大杯"), rule);
        var right = MergeKeyBuilder.Build(LineFactory.Create(spec: "中杯"), rule);

        Assert.NotEqual(left.Value, right.Value);
    }

    [Fact]
    public void M14_SameSpec_SameKey()
    {
        var left = MergeKeyBuilder.Build(LineFactory.Create(spec: "大杯"), AllOn);
        var right = MergeKeyBuilder.Build(LineFactory.Create(spec: "大杯"), AllOn);

        Assert.Equal(left.Value, right.Value);
    }

    // ---- M15 / M16：归一化（只 Trim + ToLowerInvariant） ----

    [Fact]
    public void M15_Normalize_TrimmedAndLowered_SameKey()
    {
        var left = MergeKeyBuilder.Build(LineFactory.Create(mergeBaseName: " 可乐 "), AllOn);
        var right = MergeKeyBuilder.Build(LineFactory.Create(mergeBaseName: "可乐"), AllOn);

        Assert.Equal(left.Value, right.Value);
    }

    [Fact]
    public void M15_Normalize_CaseInsensitive_SameKey()
    {
        var left = MergeKeyBuilder.Build(LineFactory.Create(mergeBaseName: "Cola"), AllOn);
        var right = MergeKeyBuilder.Build(LineFactory.Create(mergeBaseName: "COLA"), AllOn);

        Assert.Equal(left.Value, right.Value);
    }

    [Fact]
    public void M15_Normalize_SpecAlsoTrimmedAndLowered_SameKey()
    {
        var left = MergeKeyBuilder.Build(LineFactory.Create(spec: " Large "), AllOn);
        var right = MergeKeyBuilder.Build(LineFactory.Create(spec: "large"), AllOn);

        Assert.Equal(left.Value, right.Value);
    }

    [Fact]
    public void M16_Normalize_DoesNotStripPunctuation_DifferentKeys()
    {
        // D3 边界 1：禁止去标点 / 去括号 / 同义词归一
        var left = MergeKeyBuilder.Build(LineFactory.Create(mergeBaseName: "牛肉面"), AllOn);
        var right = MergeKeyBuilder.Build(LineFactory.Create(mergeBaseName: "牛肉面（加辣）"), AllOn);

        Assert.NotEqual(left.Value, right.Value);
    }

    [Fact]
    public void M16_Normalize_DoesNotStripWhitespaceInsideName_DifferentKeys()
    {
        var left = MergeKeyBuilder.Build(LineFactory.Create(mergeBaseName: "宫保鸡丁"), AllOn);
        var right = MergeKeyBuilder.Build(LineFactory.Create(mergeBaseName: "宫保 鸡丁"), AllOn);

        Assert.NotEqual(left.Value, right.Value);
    }

    // ---- M17：空值统一按 "" ----

    [Fact]
    public void M17_NullSpecVsEmptySpec_SameKey()
    {
        var left = MergeKeyBuilder.Build(LineFactory.Create(spec: null), AllOn);
        var right = MergeKeyBuilder.Build(LineFactory.Create(spec: string.Empty), AllOn);

        Assert.Equal(left.Value, right.Value);
    }

    [Fact]
    public void M17_NullVsEmptyTasteAndMethod_SameKeyWithFlavorSegmentsOn()
    {
        var rule = AllOn with { Merge_DiffFlavor = false };

        var left = MergeKeyBuilder.Build(LineFactory.Create(taste: null, method: null), rule);
        var right = MergeKeyBuilder.Build(LineFactory.Create(taste: string.Empty, method: string.Empty), rule);

        Assert.Equal(left.Value, right.Value);
    }

    [Fact]
    public void M17_NullSpecNeverProducesLiteralNullSegment()
    {
        var key = MergeKeyBuilder.Build(LineFactory.Create(spec: null), AllOn);

        Assert.DoesNotContain("null", key.Value, StringComparison.OrdinalIgnoreCase);
    }

    // ---- M21 / M22：称重菜、拆成单份恒不合并 ----

    [Fact]
    public void M21_ByWeight_ReturnsDetailUniqueKey()
    {
        var left = MergeKeyBuilder.Build(
            LineFactory.Create(saleMode: SaleMode.ByWeight, detailId: LineFactory.DetailA), AllOn);
        var right = MergeKeyBuilder.Build(
            LineFactory.Create(saleMode: SaleMode.ByWeight, detailId: LineFactory.DetailB), AllOn);

        Assert.True(left.IsDetailUnique);
        Assert.Equal($"DETAIL:{LineFactory.DetailA:D}", left.Value);
        Assert.NotEqual(left.Value, right.Value);
    }

    [Fact]
    public void M21_ByPiece_StillMerges()
    {
        var left = MergeKeyBuilder.Build(
            LineFactory.Create(saleMode: SaleMode.ByPiece, detailId: LineFactory.DetailA), AllOn);
        var right = MergeKeyBuilder.Build(
            LineFactory.Create(saleMode: SaleMode.ByPiece, detailId: LineFactory.DetailB), AllOn);

        Assert.False(left.IsDetailUnique);
        Assert.Equal(left.Value, right.Value);
    }

    [Fact]
    public void M22_SinglePortion_ReturnsDetailUniqueKey()
    {
        var left = MergeKeyBuilder.Build(
            LineFactory.Create(singlePortion: true, detailId: LineFactory.DetailA), AllOn);
        var right = MergeKeyBuilder.Build(
            LineFactory.Create(singlePortion: true, detailId: LineFactory.DetailB), AllOn);

        Assert.True(left.IsDetailUnique);
        Assert.Equal($"DETAIL:{LineFactory.DetailA:D}", left.Value);
        Assert.NotEqual(left.Value, right.Value);
    }

    [Fact]
    public void M22_SinglePortion_AllSevenMergeSwitchesHaveNoEffect()
    {
        var allOff = new MergeRule(
            Merge_DiffOrder: false,
            Merge_DiffFlavor: false,
            Merge_DineInTakeaway: false,
            Merge_ComboAndNormal: false,
            Merge_Timeout: false,
            Merge_Rush: false,
            Merge_Hold: false);

        var split = LineFactory.Create(singlePortion: true, taste: "少辣", isRushOrRemind: true, isHold: true);

        var onKey = MergeKeyBuilder.Build(split, AllOn);
        var offKey = MergeKeyBuilder.Build(split, allOff);

        Assert.Equal(onKey.Value, offKey.Value);
        Assert.Equal($"DETAIL:{split.DetailId:D}", onKey.Value);
    }

    [Fact]
    public void DetailUnique_MatchesBuildForWeightedLine()
    {
        var direct = MergeKeyBuilder.DetailUnique(LineFactory.DetailA);
        var viaLine = MergeKeyBuilder.Build(
            LineFactory.Create(saleMode: SaleMode.ByWeight, detailId: LineFactory.DetailA), AllOn);

        Assert.Equal(direct.Value, viaLine.Value);
        Assert.True(direct.IsDetailUnique);
    }

    // ---- M23：段错位防护（Escape） ----

    [Fact]
    public void M23_NameContainingSeparator_DoesNotCollideWithSplitValues()
    {
        var left = MergeKeyBuilder.Build(LineFactory.Create(mergeBaseName: "a|b", spec: string.Empty), AllOn);
        var right = MergeKeyBuilder.Build(LineFactory.Create(mergeBaseName: "a", spec: "b"), AllOn);

        Assert.NotEqual(left.Value, right.Value);
    }

    [Fact]
    public void M23_SeparatorIsEscapedInKey()
    {
        var key = MergeKeyBuilder.Build(LineFactory.Create(mergeBaseName: "a|b"), AllOn);

        Assert.Contains(@"n=a\|b", key.Value, StringComparison.Ordinal);
    }

    [Fact]
    public void M23_BackslashIsEscapedInKey()
    {
        var key = MergeKeyBuilder.Build(LineFactory.Create(mergeBaseName: @"a\b"), AllOn);

        Assert.Contains(@"n=a\\b", key.Value, StringComparison.Ordinal);
    }

    [Fact]
    public void M23_BackslashThenPipe_IsEscapedInOrder()
    {
        // 先转 "\" 后转 "|"：a\|b -> a\\\|b
        var key = MergeKeyBuilder.Build(LineFactory.Create(mergeBaseName: @"a\|b"), AllOn);

        Assert.Contains(@"n=a\\\|b", key.Value, StringComparison.Ordinal);
    }

    // ---- 键结构：10 段、段序固定、非参与段留空并保留 tag ----

    [Fact]
    public void Build_AllMergeConditionsOn_KeepsExactlyTenTaggedSegments()
    {
        var key = MergeKeyBuilder.Build(LineFactory.Create(mergeBaseName: "可乐", spec: "大杯"), AllOn);

        Assert.Equal("n=可乐|s=大杯|t=|m=|o=|y=|c=|x=|r=|h=", key.Value);
    }

    [Fact]
    public void Build_EmptyNameAndSpec_ShowsEmptyNTagOnly()
    {
        var key = MergeKeyBuilder.Build(LineFactory.Create(mergeBaseName: string.Empty), AllOn);

        Assert.StartsWith("n=|s=|", key.Value, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_AllMergeConditionsOff_ParticipatingSegmentsAreFilled()
    {
        var rule = new MergeRule(
            Merge_DiffOrder: false,
            Merge_DiffFlavor: false,
            Merge_DineInTakeaway: false,
            Merge_ComboAndNormal: false,
            Merge_Timeout: false,
            Merge_Rush: false,
            Merge_Hold: false);

        var key = MergeKeyBuilder.Build(
            LineFactory.Create(taste: "少辣", method: "红烧", isTimeoutNow: true, isRushOrRemind: true, isHold: true),
            rule);

        Assert.Contains("t=少辣", key.Value, StringComparison.Ordinal);
        Assert.Contains("m=红烧", key.Value, StringComparison.Ordinal);
        Assert.Contains($"o={LineFactory.OrderA:D}", key.Value, StringComparison.Ordinal);
        Assert.Contains("y=DineIn", key.Value, StringComparison.Ordinal);
        Assert.Contains("c=0", key.Value, StringComparison.Ordinal);
        Assert.Contains("x=1", key.Value, StringComparison.Ordinal);
        Assert.Contains("r=1", key.Value, StringComparison.Ordinal);
        Assert.Contains("h=1", key.Value, StringComparison.Ordinal);
    }

    // ---- M25：等叫不超时 → 与未超时行合并 ----

    [Fact]
    public void M25_HeldForTwoHours_IsNotTimeoutAndMergesWithNormalLine()
    {
        // 等叫期间已用时长归 0（05 §4.4.1），因此 IsTimeoutNow=false → 段 x 不参与 → 同键
        var heldLine = LineFactory.Timeout(
            lastFireAt: LineFactory.Now.AddHours(-2),
            isHold: true);
        var state = TimeoutPolicy.Evaluate(heldLine, totalTimeoutSeconds: 1200, warnRatio: 0.8m, now: LineFactory.Now);

        Assert.False(state.IsTimeout);
        Assert.Equal(TimeSpan.Zero, state.Elapsed);

        var left = MergeKeyBuilder.Build(LineFactory.Create(isHold: true, isTimeoutNow: state.IsTimeout), AllOn);
        var right = MergeKeyBuilder.Build(LineFactory.Create(isHold: false, isTimeoutNow: false), AllOn);

        Assert.Equal(left.Value, right.Value);
    }

    // ---- BuildForStages：只算可见工序 ----

    [Fact]
    public void BuildForStages_ComputesOnlyVisibleStages()
    {
        var visible = new EffectiveStageSet(new HashSet<Stage> { Stage.Prep, Stage.Cook });

        var set = MergeKeyBuilder.BuildForStages(LineFactory.Create(), AllOn, null, visible);

        Assert.Equal(2, set.Count);
        Assert.True(set.Contains(Stage.Prep));
        Assert.True(set.Contains(Stage.Cook));
        Assert.False(set.Contains(Stage.Expo));
    }

    [Fact]
    public void BuildForStages_EmptyVisibleStages_ReturnsEmptySet()
    {
        var visible = new EffectiveStageSet(new HashSet<Stage>());

        var set = MergeKeyBuilder.BuildForStages(LineFactory.Create(), AllOn, null, visible);

        Assert.Equal(0, set.Count);
    }

    [Fact]
    public void BuildForStages_NoOverrides_AllStagesUseScreenRule()
    {
        var visible = new EffectiveStageSet(new HashSet<Stage> { Stage.Prep, Stage.Cook, Stage.Expo });
        var expected = MergeKeyBuilder.Build(LineFactory.Create(), AllOn);

        var set = MergeKeyBuilder.BuildForStages(LineFactory.Create(), AllOn, null, visible);

        Assert.Equal(expected.Value, set[Stage.Prep].Value);
        Assert.Equal(expected.Value, set[Stage.Cook].Value);
        Assert.Equal(expected.Value, set[Stage.Expo].Value);
    }

    [Fact]
    public void BuildForStages_EquivalentToBuildPerStage()
    {
        var rule = AllOn with { Merge_Timeout = false, Merge_Rush = false };
        var line = LineFactory.Create(isTimeoutNow: true, isRushOrRemind: true);
        var visible = new EffectiveStageSet(new HashSet<Stage> { Stage.Cook });

        var set = MergeKeyBuilder.BuildForStages(line, rule, null, visible);

        Assert.Equal(MergeKeyBuilder.Build(line, rule).Value, set[Stage.Cook].Value);
    }
}
