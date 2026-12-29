namespace Kds.Printing.Tests;

using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

/// <summary>
/// G1 门禁对账「打印语言包 key 三语一致」：<c>docs/Design/lang/*.json</c> 三语 key 集合全等，
/// 且 §9.9 新增的 19 条 <c>print.*</c> 三语齐备、占位符一律命名式 <c>{name}</c> 且三语占位符集合一致、
/// 不带 <c>print.print.</c> 双段（PRD 09 §11.8）。
/// </summary>
public sealed class PrintLanguageKeyGateTests
{
    private static readonly string[] NewPrintKeys =
    [
        "print.title.orderSummary", "print.title.itemSummary", "print.title.itemSlip",
        "print.label.table", "print.label.orderNo", "print.label.printTime", "print.label.operator",
        "print.label.qty", "print.label.itemCount", "print.label.dishTotal",
        "print.header.dish", "print.header.table", "print.header.taste", "print.header.unit", "print.header.qty",
        "print.unit.default", "print.footer.reprint", "print.banner.fallback", "print.test.sample",
    ];

    private static readonly string[] Langs = ["zh-CN", "en-US", "zh-TW"];

    [Fact]
    public void ThreeLanguagePacks_HaveIdenticalKeySets()
    {
        var packs = LoadPacks();

        var baseKeys = packs["zh-CN"].Keys.Order(StringComparer.Ordinal).ToList();
        foreach (var lang in Langs)
        {
            var keys = packs[lang].Keys.Order(StringComparer.Ordinal).ToList();
            Assert.Equal(baseKeys, keys);
        }
    }

    [Fact]
    public void NewPrintKeys_ExistInAllThreeLanguages_WithIdenticalNamedPlaceholders()
    {
        var packs = LoadPacks();
        var placeholder = new Regex(@"\{([A-Za-z0-9_]+)\}", RegexOptions.Compiled);

        foreach (var key in NewPrintKeys)
        {
            Assert.DoesNotContain("print.print.", key, StringComparison.Ordinal);

            foreach (var lang in Langs)
            {
                Assert.True(packs[lang].TryGetValue(key, out var value), $"{lang} 缺 key {key}");
                Assert.False(string.IsNullOrWhiteSpace(value), $"{lang} 的 {key} 为空");
            }

            var zh = packs["zh-CN"][key];
            var zhPlaceholders = placeholder.Matches(zh).Select(m => m.Groups[1].Value).Order(StringComparer.Ordinal).ToList();
            foreach (var lang in Langs.Skip(1))
            {
                var translated = packs[lang][key];
                var other = placeholder.Matches(translated).Select(m => m.Groups[1].Value).Order(StringComparer.Ordinal).ToList();
                Assert.Equal(zhPlaceholders, other);
            }
        }
    }

    private static Dictionary<string, Dictionary<string, string>> LoadPacks()
    {
        var dir = Path.Combine(LayoutTestFixtures.RepoRoot, "docs", "Design", "lang");
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var lang in Langs)
        {
            var json = File.ReadAllText(Path.Combine(dir, lang + ".json"));
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            Assert.NotNull(parsed);
            result[lang] = parsed!;
        }

        return result;
    }
}
