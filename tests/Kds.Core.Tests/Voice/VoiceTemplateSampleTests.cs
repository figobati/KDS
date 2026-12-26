using Kds.Core.Voice;
using Xunit;

namespace Kds.Core.Tests.Voice;

/// <summary>
/// <see cref="VoiceTemplateSample"/>：样例数据 3 语言（设计 §4.5 表）+ 样例渲染字数口径（设计 §8 示例 26 字 / 5.2 秒）。
/// </summary>
public sealed class VoiceTemplateSampleTests
{
    [Fact]
    public void ThreeLanguages_AreSharedAcrossAllKinds()
    {
        Assert.Equal(["zh-CN", "en-US", "zh-TW"], VoiceTemplateSample.Langs);
    }

    [Theory]
    [InlineData("zh-CN", "A05", "A05+A06", "鸟语花香桌", "宫保鸡丁", "思乐餐厅")]
    [InlineData("zh-TW", "A05", "A05+A06", "鳥語花香桌", "宮保雞丁", "思樂餐廳")]
    [InlineData("en-US", "A05", "A05+A06", "Flower Room", "Kung Pao Chicken", "Sile Restaurant")]
    public void Sample_TableFields_PerLanguage(
        string lang,
        string tableNo,
        string tableNos,
        string tableName,
        string dishName,
        string storeName)
    {
        var sample = VoiceTemplateSample.TryGet(lang);
        Assert.NotNull(sample);

        Assert.Equal(lang, sample.Lang);
        Assert.Equal(tableNo, sample.TableNo);
        Assert.Equal(tableNos, sample.TableNos);
        Assert.Equal(tableName, sample.TableName);
        Assert.Equal(dishName, sample.DishName);
        Assert.Equal(storeName, sample.StoreName);
        Assert.Equal(4, sample.GuestCount);
        Assert.Equal(5, sample.DishNames!.Count);
        Assert.Equal(dishName, sample.DishNames[0]);
    }

    [Theory]
    [InlineData("zh-CN", new[] { "宫保鸡丁", "米饭", "例汤", "青菜", "红烧肉" })]
    [InlineData("zh-TW", new[] { "宮保雞丁", "米飯", "例湯", "青菜", "紅燒肉" })]
    [InlineData("en-US", new[] { "Kung Pao Chicken", "Steamed Rice", "Soup of the Day", "Green Vegetables", "Braised Pork" })]
    public void Sample_DishNames_AreFivePerLanguage(string lang, string[] expected)
    {
        var sample = VoiceTemplateSample.TryGet(lang);
        Assert.NotNull(sample);

        Assert.Equal(expected, sample.DishNames);
    }

    [Fact]
    public void ForLang_UnknownLanguage_FallsBackToZhCn()
    {
        var sample = VoiceTemplateSample.ForLang("ja-JP");

        Assert.Same(VoiceTemplateSample.ZhCn, sample);
        Assert.Null(VoiceTemplateSample.TryGet("ja-JP"));
        Assert.Null(VoiceTemplateSample.TryGet(null));
    }

    [Fact]
    public void SampleRender_ZhCnCallTemplate_MatchesDesignPreviewExample()
    {
        // 设计 §8 线框例句 + §6.3 响应：CharCount 26 / EstimatedSeconds 5.2
        var result = VoiceTemplateRenderer.Render(
            "{TableNo}桌，{DishNames}已好，请取餐",
            VoiceTemplateSample.ZhCn);

        Assert.Equal("A05桌，宫保鸡丁、米饭、例汤等 5 道已好，请取餐", result.Text);
        var metrics = VoiceTemplateMetrics.Measure(result.Text);
        Assert.Equal(26, metrics.CharCount);
        Assert.Equal(5.2m, metrics.EstimatedSeconds);
    }

    [Fact]
    public void SampleRender_EnUsFiveDishes_UsesAndMoreSuffix()
    {
        var result = VoiceTemplateRenderer.Render(
            "Table {TableNo}, {DishNames} ready",
            VoiceTemplateSample.EnUs);

        Assert.Equal("Table A05, Kung Pao Chicken, Steamed Rice, Soup of the Day and 5 more ready", result.Text);
    }

    [Fact]
    public void SampleRender_ZhTwFiveDishes_UsesDunhaoAndZhSuffix()
    {
        var result = VoiceTemplateRenderer.Render("{DishNames}", VoiceTemplateSample.ZhTw);

        Assert.Equal("宮保雞丁、米飯、例湯等 5 道", result.Text);
    }

    [Fact]
    public void Sample_AllEightVariablesRenderNonEmpty()
    {
        const string template =
            "{TableNo}|{TableNos}|{TableName}|{DishNames}|{DishName}|{DishCount}|{GuestCount}|{StoreName}";
        foreach (var lang in VoiceTemplateSample.Langs)
        {
            var result = VoiceTemplateRenderer.Render(template, VoiceTemplateSample.ForLang(lang));

            Assert.Empty(result.Warnings);
            Assert.DoesNotContain("||", result.Text);
            Assert.Contains("A05+A06", result.Text);
            Assert.Contains("|5|", result.Text);
            Assert.Contains("|4|", result.Text);
        }
    }
}
