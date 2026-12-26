namespace Kds.Printing.Tests;

using Kds.Printing.Layout;
using Xunit;

/// <summary>
/// 语言解析链（设计 §6.2）：主语言 <c>PrimaryLang → StoreMainLang → StoreDefaultLang → 字典序第一个非空 → ""</c>；
/// 副语言 <c>json[SecondaryLang]</c>，缺失/为空/与主语言逐字符相同 → 缺失；纯字符串输入视作单语言值。
/// 语言包解析链：目标语言 → 门店主语言 → 门店缺省语言 → zh-CN → key 原文。
/// </summary>
public sealed class LayoutDocumentTests
{
    // ── LayoutLocalizedText ───────────────────────────────────────────────

    [Fact]
    public void Primary_ResolvesInDesignOrder()
    {
        var text = LayoutLocalizedText.From(new Dictionary<string, string>
        {
            ["en-US"] = "Table",
            ["zh-TW"] = "桌位",
            ["zh-CN"] = "桌台",
        });

        Assert.Equal("桌台", text.ResolvePrimary("zh-CN", "zh-CN", "zh-CN"));
        Assert.Equal("桌位", text.ResolvePrimary("zh-TW", "zh-CN", "zh-CN"));
        // 主语言缺 → StoreMainLang
        Assert.Equal("桌台", text.ResolvePrimary("ja-JP", "zh-CN", "en-US"));
        // 主语言/门店主语言都缺 → StoreDefaultLang
        var sparse = LayoutLocalizedText.From(new Dictionary<string, string> { ["en-US"] = "A", ["zh-CN"] = "甲" });
        Assert.Equal("A", sparse.ResolvePrimary("ja-JP", "ko-KR", "en-US"));
        // 全链缺 → 按 key 字典序第一个非空（en-US < zh-TW）
        Assert.Equal("A", sparse.ResolvePrimary("ja-JP", "ko-KR", "fr-FR"));
    }

    [Fact]
    public void Primary_PlainString_UsedDirectly_AndEmptyReturnsEmpty()
    {
        Assert.Equal("宫保鸡丁", LayoutLocalizedText.Plain("宫保鸡丁").ResolvePrimary("zh-CN", "zh-CN", "zh-CN"));
        Assert.Equal(string.Empty, LayoutLocalizedText.Empty.ResolvePrimary("zh-CN", "zh-CN", "zh-CN"));
        Assert.True(LayoutLocalizedText.Empty.IsEmpty);
        Assert.True(LayoutLocalizedText.Plain(null).IsEmpty);
    }

    [Fact]
    public void Secondary_IndependentTranslation_Returned()
    {
        var text = LayoutLocalizedText.From(new Dictionary<string, string>
        {
            ["zh-CN"] = "黑胡椒牛肉粒",
            ["en-US"] = "Black Pepper Beef",
        });
        var primary = text.ResolvePrimary("zh-CN", "zh-CN", "zh-CN");

        Assert.Equal("Black Pepper Beef", text.ResolveSecondary("en-US", primary));
    }

    [Fact]
    public void Secondary_MissingKey_EmptyValue_OrSameAsPrimary_ReturnNull()
    {
        var noEn = LayoutLocalizedText.From(new Dictionary<string, string> { ["zh-CN"] = "宫保鸡丁" });
        Assert.Null(noEn.ResolveSecondary("en-US", "宫保鸡丁"));

        var emptyEn = LayoutLocalizedText.From(new Dictionary<string, string> { ["zh-CN"] = "宫保鸡丁", ["en-US"] = "" });
        Assert.Null(emptyEn.ResolveSecondary("en-US", "宫保鸡丁"));

        var same = LayoutLocalizedText.From(new Dictionary<string, string> { ["zh-CN"] = "A05", ["en-US"] = "A05" });
        Assert.Null(same.ResolveSecondary("en-US", "A05"));

        // 反：不同值 → 返回
        var different = LayoutLocalizedText.From(new Dictionary<string, string> { ["zh-CN"] = "A05", ["en-US"] = "A06" });
        Assert.Equal("A06", different.ResolveSecondary("en-US", "A05"));
    }

    [Fact]
    public void Secondary_PlainStringInput_TreatedAsSingleLanguage_Missing()
    {
        var plain = LayoutLocalizedText.Plain("宫保鸡丁");
        Assert.Null(plain.ResolveSecondary("en-US", "宫保鸡丁"));

        Assert.Null(LayoutLocalizedText.Empty.ResolveSecondary("en-US", string.Empty));

        var text = LayoutLocalizedText.From(new Dictionary<string, string> { ["zh-CN"] = "A", ["en-US"] = "B" });
        Assert.Null(text.ResolveSecondary(null, "A"));
        Assert.Null(text.ResolveSecondary(string.Empty, "A"));
    }

    // ── LayoutLanguagePacks ───────────────────────────────────────────────

    [Fact]
    public void LanguagePacks_Resolve_FallbackChain_TargetThenStoreThenZhCnThenKey()
    {
        var packs = new LayoutLanguagePacks(new Dictionary<string, IReadOnlyDictionary<string, string>>
        {
            ["zh-CN"] = new Dictionary<string, string> { ["k"] = "中文", ["only.zh"] = "只有中文" },
            ["en-US"] = new Dictionary<string, string> { ["k"] = "English" },
            ["zh-TW"] = new Dictionary<string, string> { ["k"] = "繁體" },
        });

        Assert.Equal("English", packs.Resolve("k", "en-US", "zh-CN", "zh-CN"));
        // en-US 缺 key → 门店主语言 zh-CN
        Assert.Equal("只有中文", packs.Resolve("only.zh", "en-US", "zh-CN", "zh-CN"));
        // 完全缺 key → key 原文（绝不空白/key 名）
        Assert.Equal("missing.key", packs.Resolve("missing.key", "en-US", "zh-CN", "zh-CN"));
        // 目标语言不存在 → zh-CN 回退
        Assert.Equal("中文", packs.Resolve("k", "ja-JP", "ja-JP", "ja-JP"));
        Assert.Equal("missing.key", LayoutLanguagePacks.Empty.Resolve("missing.key", "zh-CN", "zh-CN", "zh-CN"));
    }

    [Fact]
    public void LanguagePacks_RealPack_ContainsAllPrintKeysUsedBySeeds()
    {
        var packs = LayoutTestFixtures.Packs;
        Assert.Equal("整桌划菜汇总单", packs.Resolve("print.title.orderSummary", "zh-CN", "zh-CN", "zh-CN"));
        Assert.Equal("Total Items: {n}", packs.Resolve("print.label.itemCount", "en-US", "zh-CN", "zh-CN"));
        Assert.Equal("桌位：{table}", packs.Resolve("print.label.table", "zh-TW", "zh-CN", "zh-CN"));
        Assert.Equal("菜品", packs.Resolve("print.header.dish", "zh-CN", "zh-CN", "zh-CN"));
        Assert.Equal("Qty", packs.Resolve("print.header.qty", "en-US", "zh-CN", "zh-CN"));
    }
}
