using Kds.Core;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// <see cref="BusinessDay"/> 验收用例：设计 docs/Design/archive-businessday-logs.md §8.1 / §12 B2、B39。
/// </summary>
public sealed class BusinessDayTests
{
    private static readonly TimeSpan Offset = TimeSpan.FromHours(8);

    private static DateTimeOffset At(int year, int month, int day, int hour, int minute, int second = 0)
        => new(year, month, day, hour, minute, second, Offset);

    [Fact]
    public void BusinessDateOf_BeforeStartHour_BelongsToPreviousDay()
    {
        // 06:00 边界左闭右开：05:59 仍属上一营业日
        var now = At(2026, 10, 31, 5, 59);

        Assert.Equal(new DateOnly(2026, 10, 30), BusinessDay.BusinessDateOf(now, startHour: 6));
    }

    [Fact]
    public void BusinessDateOf_AtStartHour_BelongsToNewDay()
    {
        var now = At(2026, 10, 31, 6, 0);

        Assert.Equal(new DateOnly(2026, 10, 31), BusinessDay.BusinessDateOf(now, startHour: 6));
    }

    [Fact]
    public void BusinessDateOf_OneMinuteBeforeAndAfterBoundary()
    {
        Assert.Equal(new DateOnly(2026, 10, 31), BusinessDay.BusinessDateOf(At(2026, 11, 1, 5, 59), 6));
        Assert.Equal(new DateOnly(2026, 11, 1), BusinessDay.BusinessDateOf(At(2026, 11, 1, 6, 1), 6));
    }

    [Fact]
    public void BusinessDateOf_CrossMonth_ReturnsPreviousMonthBusinessDate()
    {
        // §12 B2：2026-11-01 05:30（startHour=6）→ 营业日 2026-10-31（属 10 月卷）
        var now = At(2026, 11, 1, 5, 30);

        Assert.Equal(new DateOnly(2026, 10, 31), BusinessDay.BusinessDateOf(now, startHour: 6));
        Assert.Equal(new DateOnly(2026, 11, 1), BusinessDay.BusinessDateOf(At(2026, 11, 1, 6, 0), startHour: 6));
    }

    [Fact]
    public void BusinessDateOf_StartHourZero_IsCalendarDate()
    {
        Assert.Equal(new DateOnly(2026, 11, 1), BusinessDay.BusinessDateOf(At(2026, 11, 1, 0, 0), startHour: 0));
        Assert.Equal(new DateOnly(2026, 11, 1), BusinessDay.BusinessDateOf(At(2026, 11, 1, 23, 59), startHour: 0));
    }

    [Fact]
    public void BusinessDateOf_StartHourOutOfRange_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => BusinessDay.BusinessDateOf(At(2026, 11, 1, 6, 0), startHour: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => BusinessDay.BusinessDateOf(At(2026, 11, 1, 6, 0), startHour: 24));
    }

    [Fact]
    public void StartOf_ReturnsBoundaryWithOffset()
    {
        var start = BusinessDay.StartOf(new DateOnly(2026, 10, 31), startHour: 6, Offset);

        Assert.Equal(new DateTimeOffset(2026, 10, 31, 6, 0, 0, Offset), start);
    }

    [Fact]
    public void EffectiveToday_WithoutLastSwitch_EqualsBusinessDateOf()
    {
        var now = At(2026, 11, 1, 5, 30);

        Assert.Equal(new DateOnly(2026, 10, 31), BusinessDay.EffectiveToday(now, startHour: 6, lastSwitchDate: null));
    }

    [Fact]
    public void EffectiveToday_LastSwitchAhead_NeverRegresses()
    {
        // B39 纯函数部分：BusinessDayStartHour 调小（6→4）后 05:00 现算回退到 10-31，
        // 但已有 11-01 的切换标记 → effectiveToday 取 max，不回退
        var now = At(2026, 11, 1, 5, 0);
        var lastSwitch = new DateOnly(2026, 11, 1);

        Assert.Equal(new DateOnly(2026, 10, 31), BusinessDay.BusinessDateOf(now, startHour: 6));
        Assert.Equal(lastSwitch, BusinessDay.EffectiveToday(now, startHour: 6, lastSwitchDate: lastSwitch));
    }

    [Fact]
    public void EffectiveToday_LastSwitchBehind_UsesComputedToday()
    {
        var now = At(2026, 11, 2, 6, 30);
        var lastSwitch = new DateOnly(2026, 11, 1);

        Assert.Equal(new DateOnly(2026, 11, 2), BusinessDay.EffectiveToday(now, startHour: 6, lastSwitchDate: lastSwitch));
    }

    [Fact]
    public void EffectiveToday_LastSwitchEqual_ReturnsSameDay()
    {
        var now = At(2026, 11, 1, 7, 0);
        var lastSwitch = new DateOnly(2026, 11, 1);

        Assert.Equal(lastSwitch, BusinessDay.EffectiveToday(now, startHour: 6, lastSwitchDate: lastSwitch));
    }

    [Theory]
    [InlineData("2026-10-31", 0)]
    [InlineData("2026-10-30", 1)]
    [InlineData("2026-10-28", 3)]
    public void CrossDayDays_ReturnsCalendarDayDifference(string businessDate, int expected)
    {
        var today = new DateOnly(2026, 10, 31);

        Assert.Equal(expected, BusinessDay.CrossDayDays(today, DateOnly.Parse(businessDate)));
    }

    [Fact]
    public void CrossDayDays_FutureBusinessDate_ClampsToZero()
    {
        Assert.Equal(0, BusinessDay.CrossDayDays(new DateOnly(2026, 10, 31), new DateOnly(2026, 11, 1)));
    }
}
