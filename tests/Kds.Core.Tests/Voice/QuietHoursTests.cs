using Kds.Core.Voice;
using Xunit;

namespace Kds.Core.Tests.Voice;

/// <summary>
/// <see cref="QuietHours"/>：<c>HH:mm-HH:mm</c> 逗号多段、<c>[start,end)</c> 左闭右开、跨夜、非法串整串忽略（设计 §5.6；B5/B6/B7）。
/// </summary>
public sealed class QuietHoursTests
{
    private static TimeOnly T(int hour, int minute, int second = 0) => new(hour, minute, second);

    // ===== B5 静音边界 [start, end) =====

    [Theory]
    [InlineData(14, 0, 0, true)]      // 14:00:00 静音（左闭）
    [InlineData(15, 30, 0, true)]
    [InlineData(16, 59, 59, true)]
    [InlineData(17, 0, 0, false)]     // 17:00:00 不静音（右开）
    [InlineData(17, 0, 1, false)]
    [InlineData(13, 59, 59, false)]
    public void B5_SameDayRange_IsLeftClosedRightOpen(int hour, int minute, int second, bool expected)
    {
        Assert.Equal(expected, QuietHours.IsQuiet("14:00-17:00", T(hour, minute, second)));
    }

    [Fact]
    public void B5_MidnightEdgeOfSameDayRange_IsNotQuiet()
    {
        Assert.False(QuietHours.IsQuiet("14:00-17:00", T(0, 0)));
        Assert.False(QuietHours.IsQuiet("14:00-17:00", T(23, 59, 59)));
    }

    // ===== B6 跨夜 =====

    [Theory]
    [InlineData(1, 30, 0, true)]      // 01:30 静音
    [InlineData(22, 0, 0, true)]      // 22:00 静音（左闭）
    [InlineData(2, 0, 0, false)]      // 02:00 不静音（右开）
    [InlineData(23, 59, 59, true)]
    [InlineData(0, 0, 0, true)]
    [InlineData(21, 59, 59, false)]
    [InlineData(2, 0, 1, false)]
    public void B6_OvernightRange_WrapsMidnight(int hour, int minute, int second, bool expected)
    {
        Assert.Equal(expected, QuietHours.IsQuiet("22:00-02:00", T(hour, minute, second)));
    }

    [Fact]
    public void OvernightRange_IsFlaggedOnParsedRange()
    {
        var parse = QuietHours.Parse("22:00-02:00");

        Assert.True(parse.IsValid);
        var range = Assert.Single(parse.Ranges);
        Assert.Equal(T(22, 0), range.Start);
        Assert.Equal(T(2, 0), range.End);
        Assert.True(range.CrossesMidnight);
    }

    [Fact]
    public void SameDayRange_IsNotFlaggedAsOvernight()
    {
        var range = Assert.Single(QuietHours.Parse("14:00-17:00").Ranges);

        Assert.False(range.CrossesMidnight);
    }

    // ===== B7 非法串：任一段非法 → 整串忽略（不静音） =====

    [Theory]
    [InlineData("14:00~17:00")]          // 分隔符不是 '-'
    [InlineData("25:00-26:00")]          // 小时越界
    [InlineData("17:00-17:00")]          // end == start
    [InlineData("14:00-17:00,bad")]      // 有一段非法 → 整串忽略
    [InlineData("bad,14:00-17:00")]      // 非法段在前同理
    [InlineData("9:00-10:00")]           // 未补零
    [InlineData("14:00-17:60")]          // 分钟越界
    [InlineData("14:0-17:00")]
    [InlineData("14:00-17:00,")]         // 空段
    [InlineData(",14:00-17:00")]
    [InlineData("14:00-17:00,,22:00-02:00")]
    [InlineData("14:00")]                // 缺 end
    [InlineData("-14:00-17:00")]
    [InlineData("14:00-17:00-18:00")]
    [InlineData("aa:bb-cc:dd")]
    [InlineData("１４:００-１７:００")]   // 全角数字
    public void B7_InvalidSpec_IsWholeStringIgnored_NotQuiet(string spec)
    {
        var parse = QuietHours.Parse(spec);

        Assert.False(parse.IsValid);
        Assert.False(QuietHours.IsValid(spec));
        Assert.Empty(parse.Ranges);
        Assert.NotEmpty(parse.InvalidSegments);
        // 即使其中有一段合法（14:00-17:00），整串也忽略 → 15:00 不静音
        Assert.False(QuietHours.IsQuiet(spec, T(15, 0)));
    }

    [Fact]
    public void B7_InvalidSegment_IsReportedInInvalidSegments()
    {
        var parse = QuietHours.Parse("14:00-17:00,bad");

        Assert.False(parse.IsValid);
        Assert.Equal(["bad"], parse.InvalidSegments);
    }

    [Fact]
    public void B7_EndEqualsStart_IsInvalid()
    {
        Assert.False(QuietHours.IsValid("17:00-17:00"));
        Assert.False(QuietHours.IsQuiet("17:00-17:00", T(17, 0)));
    }

    // ===== 空 / NULL = 不静音（合法） =====

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void EmptyOrNullSpec_IsValidAndNeverQuiet(string? spec)
    {
        var parse = QuietHours.Parse(spec);

        Assert.True(parse.IsValid);
        Assert.Empty(parse.Ranges);
        Assert.True(QuietHours.IsValid(spec));
        Assert.False(QuietHours.IsQuiet(spec, T(15, 0)));
        Assert.False(QuietHours.IsQuiet(spec, T(0, 0)));
    }

    // ===== 多段（逗号分隔） =====

    [Theory]
    [InlineData(11, 29, false)]
    [InlineData(11, 30, true)]
    [InlineData(12, 0, true)]
    [InlineData(13, 0, false)]
    [InlineData(15, 0, false)]
    [InlineData(21, 59, false)]
    [InlineData(22, 0, true)]
    [InlineData(1, 0, true)]
    [InlineData(2, 0, false)]
    public void MultiSegment_QuietIfAnySegmentMatches(int hour, int minute, bool expected)
    {
        Assert.Equal(expected, QuietHours.IsQuiet("11:30-13:00,22:00-02:00", T(hour, minute)));
    }

    [Fact]
    public void MultiSegment_ParsesAllRangesInOrder()
    {
        var parse = QuietHours.Parse("11:30-13:00,22:00-02:00");

        Assert.True(parse.IsValid);
        Assert.Equal(2, parse.Ranges.Count);
        Assert.Equal(T(11, 30), parse.Ranges[0].Start);
        Assert.Equal(T(13, 0), parse.Ranges[0].End);
        Assert.Equal(T(22, 0), parse.Ranges[1].Start);
        Assert.Equal(T(2, 0), parse.Ranges[1].End);
        Assert.True(parse.Ranges[1].CrossesMidnight);
    }

    [Fact]
    public void MultiSegment_WhitespaceAroundSegments_IsTolerated()
    {
        var parse = QuietHours.Parse(" 14:00-17:00 , 22:00-02:00 ");

        Assert.True(parse.IsValid);
        Assert.Equal(2, parse.Ranges.Count);
        Assert.True(QuietHours.IsQuiet(" 14:00-17:00 , 22:00-02:00 ", T(15, 0)));
        Assert.True(QuietHours.IsQuiet(" 14:00-17:00 , 22:00-02:00 ", T(1, 0)));
        Assert.False(QuietHours.IsQuiet(" 14:00-17:00 , 22:00-02:00 ", T(18, 0)));
    }

    // ===== 合法边界值 =====

    [Theory]
    [InlineData("00:00-23:59")]
    [InlineData("23:59-00:00")]
    [InlineData("00:00-00:01")]
    [InlineData("22:00-02:00")]
    [InlineData("14:00-17:00,22:00-02:00,03:00-04:30")]
    public void ValidSpecs_AreAccepted(string spec)
    {
        Assert.True(QuietHours.IsValid(spec));
        Assert.True(QuietHours.Parse(spec).IsValid);
        Assert.Empty(QuietHours.Parse(spec).InvalidSegments);
    }

    [Fact]
    public void Range_Contains_HonorsExclusiveEnd()
    {
        var range = new QuietHoursRange(T(14, 0), T(17, 0));

        Assert.True(range.Contains(T(14, 0)));
        Assert.True(range.Contains(T(16, 59, 59)));
        Assert.False(range.Contains(T(17, 0)));
    }

    [Fact]
    public void OvernightRange_Contains_MidnightIsInside()
    {
        var range = new QuietHoursRange(T(22, 0), T(2, 0));

        Assert.True(range.Contains(T(0, 0)));
        Assert.True(range.Contains(T(23, 59, 59)));
        Assert.False(range.Contains(T(12, 0)));
    }

    // ===== 参照时钟：Master 本机本地时间 =====

    [Fact]
    public void IsQuietAt_UsesLocalTimeOfDay()
    {
        // 用本机本地时间构造，避免依赖测试机时区
        var fifteenLocal = new DateTimeOffset(DateTime.Now.Date.AddHours(15), TimeZoneInfo.Local.GetUtcOffset(DateTime.Now.Date.AddHours(15)));
        var twentyLocal = new DateTimeOffset(DateTime.Now.Date.AddHours(20), TimeZoneInfo.Local.GetUtcOffset(DateTime.Now.Date.AddHours(20)));

        Assert.True(QuietHours.IsQuietAt("14:00-17:00", fifteenLocal));
        Assert.False(QuietHours.IsQuietAt("14:00-17:00", twentyLocal));
        Assert.False(QuietHours.IsQuietAt(null, fifteenLocal));
    }

    [Fact]
    public void IsQuiet_InvalidSpec_ReturnsFalseEvenInsideWouldBeRange()
    {
        // 非法串整串忽略：不静音（宁可吵到人发现，不要整天哑）
        Assert.False(QuietHours.IsQuiet("14:00-17:00,bad", T(15, 0)));
    }
}
