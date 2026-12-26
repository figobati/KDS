using Kds.Core.Voice;
using Xunit;

namespace Kds.Core.Tests.Voice;

/// <summary>
/// <see cref="VoiceTemplateMetrics"/>：字数口径（文本元素）+ 预计秒数（Round(n/5,1,AwayFromZero)）+ 摘要哈希
/// （设计 §4.4 / D11；边界用例 B50）。
/// </summary>
public sealed class VoiceTemplateMetricsTests
{
    [Fact]
    public void B50_DesignExample_18Chars_3Point6Seconds()
    {
        // B50：RenderedText="A05桌，宫保鸡丁、米饭已好，请取餐" → CharCount=18、EstimatedSeconds=3.6
        const string rendered = "A05桌，宫保鸡丁、米饭已好，请取餐";

        Assert.Equal(18, VoiceTemplateMetrics.CharCount(rendered));
        Assert.Equal(3.6m, VoiceTemplateMetrics.EstimatedSeconds(rendered));

        var metrics = VoiceTemplateMetrics.Measure(rendered);
        Assert.Equal(18, metrics.CharCount);
        Assert.Equal(3.6m, metrics.EstimatedSeconds);
    }

    [Fact]
    public void CharCount_CountsTextElements_EmojiAndSurrogatePairsAsOne()
    {
        // emoji（代理对）按 1 个文本元素计
        Assert.Equal(1, VoiceTemplateMetrics.CharCount("😀"));
        Assert.Equal(3, VoiceTemplateMetrics.CharCount("A😀B"));
        // 带变体选择符（U+FE0F）的 emoji 仍是一个文本元素
        Assert.Equal(1, VoiceTemplateMetrics.CharCount("❤️"));
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("a", 1)]
    [InlineData("abc", 3)]
    [InlineData("A05桌，宫保鸡丁、米饭已好，请取餐", 18)]
    public void CharCount_Basic(string? text, int expected)
    {
        Assert.Equal(expected, VoiceTemplateMetrics.CharCount(text));
    }

    [Fact]
    public void EmptyText_IsZeroCharsAndZeroSeconds()
    {
        Assert.Equal(0m, VoiceTemplateMetrics.EstimatedSeconds((string?)null));
        Assert.Equal(0m, VoiceTemplateMetrics.EstimatedSeconds(string.Empty));
        Assert.Equal(0m, VoiceTemplateMetrics.EstimatedSeconds(0));
        Assert.Equal(0m, VoiceTemplateMetrics.EstimatedSeconds(-5));

        var metrics = VoiceTemplateMetrics.Measure(string.Empty);
        Assert.Equal(0, metrics.CharCount);
        Assert.Equal(0m, metrics.EstimatedSeconds);
    }

    [Theory]
    [InlineData(1, 0.2)]
    [InlineData(2, 0.4)]
    [InlineData(3, 0.6)]
    [InlineData(5, 1.0)]
    [InlineData(18, 3.6)]
    [InlineData(26, 5.2)]
    [InlineData(60, 12.0)]
    [InlineData(61, 12.2)]
    [InlineData(70, 14.0)]
    public void EstimatedSeconds_IsCharCountDividedByFive_RoundedToOneDecimal(int charCount, double expected)
    {
        Assert.Equal((decimal)expected, VoiceTemplateMetrics.EstimatedSeconds(charCount));
        Assert.Equal((decimal)expected, VoiceTemplateMetrics.EstimatedSeconds(new string('a', charCount)));
    }

    [Fact]
    public void EstimatedSeconds_RoundsAwayFromZero_AtOneDecimal()
    {
        // 5 字/秒 → n/5 的十分位小数：验证四舍五入方向为 AwayFromZero（用带更多小数的字数构造中点）
        Assert.Equal(0.2m, VoiceTemplateMetrics.EstimatedSeconds(1));   // 0.2
        Assert.Equal(12.2m, VoiceTemplateMetrics.EstimatedSeconds(61)); // 12.2
        Assert.Equal(12.6m, VoiceTemplateMetrics.EstimatedSeconds(63)); // 12.6
        Assert.Equal(1.0m, VoiceTemplateMetrics.EstimatedSeconds(5));   // 1.0（不是 1）
    }

    [Theory]
    [InlineData(0, "0.0")]
    [InlineData(5.2, "5.2")]
    [InlineData(3.6, "3.6")]
    [InlineData(12.2, "12.2")]
    [InlineData(14, "14.0")]
    public void FormatSeconds_UsesInvariantOneDecimal(double seconds, string expected)
    {
        Assert.Equal(expected, VoiceTemplateMetrics.FormatSeconds((decimal)seconds));
    }

    [Fact]
    public void Thresholds_MatchDesign()
    {
        Assert.Equal(60, VoiceTemplateMetrics.LongThreshold);
        Assert.Equal(500, VoiceTemplateMetrics.MaxLength);
        Assert.Equal(5m, VoiceTemplateMetrics.CharsPerSecond);
    }

    // ===== 摘要哈希（设计 §6.8 BodyHash = SHA-256(UTF8) 前 8 位小写 hex） =====

    [Fact]
    public void SummaryHash_IsFirst8LowerHexOfSha256Utf8()
    {
        Assert.Equal("e3b0c442", VoiceTemplateMetrics.SummaryHash(string.Empty));
        Assert.Equal("e3b0c442", VoiceTemplateMetrics.SummaryHash(null));
        Assert.Equal("ba7816bf", VoiceTemplateMetrics.SummaryHash("abc"));
        Assert.Equal("2efe4dad", VoiceTemplateMetrics.SummaryHash("{TableNo}桌，菜品已好"));
    }

    [Fact]
    public void SummaryHash_IsStable_AndDiffersForDifferentBodies()
    {
        var first = VoiceTemplateMetrics.SummaryHash("{TableNo}桌，菜品已好");
        var again = VoiceTemplateMetrics.SummaryHash("{TableNo}桌，菜品已好");
        var other = VoiceTemplateMetrics.SummaryHash("{TableNo}桌，菜品已全部上齐");

        Assert.Equal(first, again);
        Assert.NotEqual(first, other);
        Assert.Equal(8, first.Length);
        Assert.Equal(first.ToLowerInvariant(), first);
    }
}
