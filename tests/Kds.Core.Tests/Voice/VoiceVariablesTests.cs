using Kds.Core.Voice;
using Xunit;

namespace Kds.Core.Tests.Voice;

/// <summary>
/// <see cref="VoiceVariables"/>：8 变量白名单 + 场景×变量矩阵（设计 §4.4 真值表逐格）+ 分隔符 / <c>tts.list.more</c>（§4.2）。
/// </summary>
public sealed class VoiceVariablesTests
{
    [Fact]
    public void All_IsEightVariablesInDesignOrder()
    {
        Assert.Equal(
            ["TableNo", "TableNos", "TableName", "DishNames", "DishName", "DishCount", "GuestCount", "StoreName"],
            VoiceVariables.All);
        Assert.Equal(8, VoiceVariables.All.Count);
    }

    [Fact]
    public void Scenes_AreFiveInDesignOrder()
    {
        Assert.Equal(["Call", "AllDone", "Timeout", "Remind", "SoldOut"], VoiceVariables.Scenes);
        Assert.Equal(["zh-CN", "en-US", "zh-TW"], VoiceVariables.Langs);
    }

    [Fact]
    public void IsKnown_CaseSensitive_AndRejectsBlanks()
    {
        Assert.True(VoiceVariables.IsKnown("TableNo"));
        Assert.True(VoiceVariables.IsKnown("DishNames"));
        Assert.False(VoiceVariables.IsKnown("tableno"));
        Assert.False(VoiceVariables.IsKnown(" TableNo"));
        Assert.False(VoiceVariables.IsKnown("TableNumber"));
        Assert.False(VoiceVariables.IsKnown(""));
        Assert.False(VoiceVariables.IsKnown(null));
    }

    [Fact]
    public void IsKnownScene_OnlyAcceptsFiveExactNames()
    {
        Assert.All(VoiceVariables.Scenes, scene => Assert.True(VoiceVariables.IsKnownScene(scene)));
        Assert.False(VoiceVariables.IsKnownScene("call"));
        Assert.False(VoiceVariables.IsKnownScene("Unknown"));
        Assert.False(VoiceVariables.IsKnownScene(null));
    }

    // ===== 场景 × 变量矩阵：40 格逐格正反（设计 §4.4 真值表） =====

    [Theory]
    // Call
    [InlineData("Call", "TableNo", true)]
    [InlineData("Call", "TableNos", true)]
    [InlineData("Call", "TableName", true)]
    [InlineData("Call", "DishNames", true)]
    [InlineData("Call", "DishName", false)]
    [InlineData("Call", "DishCount", true)]
    [InlineData("Call", "GuestCount", true)]
    [InlineData("Call", "StoreName", true)]
    // AllDone
    [InlineData("AllDone", "TableNo", true)]
    [InlineData("AllDone", "TableNos", true)]
    [InlineData("AllDone", "TableName", true)]
    [InlineData("AllDone", "DishNames", false)]
    [InlineData("AllDone", "DishName", false)]
    [InlineData("AllDone", "DishCount", true)]
    [InlineData("AllDone", "GuestCount", true)]
    [InlineData("AllDone", "StoreName", true)]
    // Timeout
    [InlineData("Timeout", "TableNo", true)]
    [InlineData("Timeout", "TableNos", true)]
    [InlineData("Timeout", "TableName", true)]
    [InlineData("Timeout", "DishNames", true)]
    [InlineData("Timeout", "DishName", true)]
    [InlineData("Timeout", "DishCount", false)]
    [InlineData("Timeout", "GuestCount", true)]
    [InlineData("Timeout", "StoreName", true)]
    // Remind
    [InlineData("Remind", "TableNo", true)]
    [InlineData("Remind", "TableNos", true)]
    [InlineData("Remind", "TableName", true)]
    [InlineData("Remind", "DishNames", true)]
    [InlineData("Remind", "DishName", false)]
    [InlineData("Remind", "DishCount", false)]
    [InlineData("Remind", "GuestCount", true)]
    [InlineData("Remind", "StoreName", true)]
    // SoldOut
    [InlineData("SoldOut", "TableNo", true)]
    [InlineData("SoldOut", "TableNos", true)]
    [InlineData("SoldOut", "TableName", true)]
    [InlineData("SoldOut", "DishNames", false)]
    [InlineData("SoldOut", "DishName", true)]
    [InlineData("SoldOut", "DishCount", false)]
    [InlineData("SoldOut", "GuestCount", true)]
    [InlineData("SoldOut", "StoreName", true)]
    public void Matrix_EachCell_MatchesDesignTruthTable(string scene, string variable, bool expected)
    {
        Assert.Equal(expected, VoiceVariables.IsAllowed(scene, variable));
    }

    [Fact]
    public void Matrix_UnknownSceneOrVariable_IsNotAllowed()
    {
        Assert.False(VoiceVariables.IsAllowed("Unknown", "TableNo"));
        Assert.False(VoiceVariables.IsAllowed("call", "TableNo"));
        Assert.False(VoiceVariables.IsAllowed("Call", "tableNo"));
        Assert.False(VoiceVariables.IsAllowed("Call", "TableNumber"));
        Assert.False(VoiceVariables.IsAllowed(null, "TableNo"));
        Assert.False(VoiceVariables.IsAllowed("Call", null));
    }

    [Fact]
    public void AllowedVariables_PerScene_AreSubsetsOfWhitelist()
    {
        Assert.Equal(
            ["TableNo", "TableNos", "TableName", "DishNames", "DishCount", "GuestCount", "StoreName"],
            VoiceVariables.AllowedVariables("Call"));
        Assert.Equal(
            ["TableNo", "TableNos", "TableName", "DishCount", "GuestCount", "StoreName"],
            VoiceVariables.AllowedVariables("AllDone"));
        Assert.Equal(
            ["TableNo", "TableNos", "TableName", "DishNames", "DishName", "GuestCount", "StoreName"],
            VoiceVariables.AllowedVariables("Timeout"));
        Assert.Equal(
            ["TableNo", "TableNos", "TableName", "DishNames", "GuestCount", "StoreName"],
            VoiceVariables.AllowedVariables("Remind"));
        Assert.Equal(
            ["TableNo", "TableNos", "TableName", "DishName", "GuestCount", "StoreName"],
            VoiceVariables.AllowedVariables("SoldOut"));
        Assert.Empty(VoiceVariables.AllowedVariables("Nope"));
        Assert.Empty(VoiceVariables.AllowedVariables(null));
    }

    [Fact]
    public void AllowedScenes_PerVariable_InSceneOrder()
    {
        Assert.Equal(["Timeout", "SoldOut"], VoiceVariables.AllowedScenes("DishName"));
        Assert.Equal(["Call", "Timeout", "Remind"], VoiceVariables.AllowedScenes("DishNames"));
        Assert.Equal(["Call", "AllDone"], VoiceVariables.AllowedScenes("DishCount"));
        Assert.Equal(["Call", "AllDone", "Timeout", "Remind", "SoldOut"], VoiceVariables.AllowedScenes("GuestCount"));
        Assert.Empty(VoiceVariables.AllowedScenes("TableNumber"));
        Assert.Empty(VoiceVariables.AllowedScenes(null));
    }

    [Fact]
    public void Token_WrapsNameInBraces()
    {
        Assert.Equal("{TableNo}", VoiceVariables.Token("TableNo"));
        Assert.Equal("{DishNames}", VoiceVariables.Token("DishNames"));
    }

    // ===== 分隔符 / tts.list.more（设计 §4.2） =====

    [Theory]
    [InlineData("zh-CN", "、")]
    [InlineData("zh-TW", "、")]
    [InlineData("zh-cn", "、")]
    [InlineData("en-US", ", ")]
    [InlineData("ja-JP", ", ")]
    [InlineData(null, ", ")]
    public void Separator_PerLanguage(string? lang, string expected)
    {
        Assert.Equal(expected, VoiceVariables.Separator(lang));
    }

    [Fact]
    public void ListMore_TemplateAndSuffix_PerLanguage()
    {
        Assert.Equal("等 {n} 道", VoiceVariables.ListMoreTemplate("zh-CN"));
        Assert.Equal("等 {n} 道", VoiceVariables.ListMoreTemplate("zh-TW"));
        Assert.Equal("and {n} more", VoiceVariables.ListMoreTemplate("en-US"));

        Assert.Equal("等 5 道", VoiceVariables.ListMoreSuffix("zh-CN", 5));
        Assert.Equal("等 5 道", VoiceVariables.ListMoreSuffix("zh-TW", 5));
        // en-US：拉丁语系后缀前带一个空格（设计 §4.2 例句 "Soup of the Day and 5 more"）
        Assert.Equal(" and 5 more", VoiceVariables.ListMoreSuffix("en-US", 5));
    }

    // ===== {DishNames} 算法（设计 §4.2；B13） =====

    [Fact]
    public void FormatDishNames_ZeroNames_IsEmpty()
    {
        Assert.Equal(string.Empty, VoiceVariables.FormatDishNames(null, "zh-CN"));
        Assert.Equal(string.Empty, VoiceVariables.FormatDishNames([], "zh-CN"));
        Assert.Equal(string.Empty, VoiceVariables.FormatDishNames(["", "   "], "zh-CN"));
    }

    [Fact]
    public void FormatDishNames_TwoNames_JoinedWithoutSuffix()
    {
        Assert.Equal("宫保鸡丁、米饭", VoiceVariables.FormatDishNames(["宫保鸡丁", "米饭"], "zh-CN"));
    }

    [Fact]
    public void FormatDishNames_ThreeNames_JoinedWithoutSuffix()
    {
        Assert.Equal("宫保鸡丁、米饭、例汤", VoiceVariables.FormatDishNames(["宫保鸡丁", "米饭", "例汤"], "zh-CN"));
    }

    [Fact]
    public void FormatDishNames_FourNames_FirstThreePlusMoreWithTotal()
    {
        // B13：N=4 → 前 3 + "等 4 道"（N = 总数，不是剩余数）
        Assert.Equal("A、B、C等 4 道", VoiceVariables.FormatDishNames(["A", "B", "C", "D"], "zh-CN"));
    }

    [Fact]
    public void FormatDishNames_FiveNames_TotalInSuffix()
    {
        // B13：N=5 → "A、B、C等 5 道"（设计 §4.2 例句 "宫保鸡丁、米饭、例汤等 5 道"）
        Assert.Equal(
            "宫保鸡丁、米饭、例汤等 5 道",
            VoiceVariables.FormatDishNames(["宫保鸡丁", "米饭", "例汤", "青菜", "红烧肉"], "zh-CN"));
    }

    [Fact]
    public void FormatDishNames_English_UsesCommaAndAndNMore()
    {
        Assert.Equal(
            "Kung Pao Chicken, Steamed Rice, Soup of the Day and 5 more",
            VoiceVariables.FormatDishNames(
                ["Kung Pao Chicken", "Steamed Rice", "Soup of the Day", "Green Vegetables", "Braised Pork"],
                "en-US"));
        Assert.Equal("A, B", VoiceVariables.FormatDishNames(["A", "B"], "en-US"));
        Assert.Equal("A, B, C", VoiceVariables.FormatDishNames(["A", "B", "C"], "en-US"));
    }

    [Fact]
    public void FormatDishNames_TraditionalChinese_UsesDunhao()
    {
        Assert.Equal(
            "宮保雞丁、米飯、例湯等 5 道",
            VoiceVariables.FormatDishNames(["宮保雞丁", "米飯", "例湯", "青菜", "紅燒肉"], "zh-TW"));
    }

    [Fact]
    public void FormatDishNames_DeduplicatesKeepingFirst_TotalCountsDistinctOnly()
    {
        // B14：两行「米饭」去重为 1 个；N 计去重后数量（4 个互异 → 前 3 + 等 4 道，而不是 5 道）
        Assert.Equal("米饭", VoiceVariables.FormatDishNames(["米饭", "米饭"], "zh-CN"));
        Assert.Equal("A、B、C等 4 道", VoiceVariables.FormatDishNames(["A", "B", "A", "C", "D", "B"], "zh-CN"));
    }

    [Fact]
    public void DedupeDishNames_KeepsFirstOccurrenceOrder_AndSkipsBlanks()
    {
        Assert.Equal(["米饭", "例汤", "青菜"], VoiceVariables.DedupeDishNames([null, "米饭", "", "例汤", "米饭", "  ", "青菜"]));
        Assert.Empty(VoiceVariables.DedupeDishNames(null));
    }

    [Fact]
    public void JoinTableNos_JoinsWithPlus_SkippingBlanks()
    {
        // B17：联台 A05+A06（顺序 = 调用方给定顺序）
        Assert.Equal("A05+A06", VoiceVariables.JoinTableNos(["A05", "A06"]));
        Assert.Equal("A05", VoiceVariables.JoinTableNos(["A05"]));
        Assert.Equal("A06+A05", VoiceVariables.JoinTableNos(["A06", null, " ", "A05"]));
        Assert.Equal(string.Empty, VoiceVariables.JoinTableNos(null));
        Assert.Equal(string.Empty, VoiceVariables.JoinTableNos([null, ""]));
    }
}
