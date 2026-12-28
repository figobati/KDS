namespace Kds.Core;

/// <summary>
/// 营业日纯函数（设计 <c>docs/Design/archive-businessday-logs.md</c> §8.1）：
/// 新代码统一用本类计算营业日，不复刻各服务里的私有副本。
/// <para>
/// 口径：营业日以 <c>BusinessDayStartHour</c> 为边界<b>左闭右开</b>——本地时刻 <c>hour &lt; startHour</c>
/// 归上一自然日，否则归当日（PRD 03 §2.13）。历史 <c>BusinessDate</c> 永不重算（PRD 03 §2.13.2 规则 2）。
/// </para>
/// </summary>
public static class BusinessDay
{
    /// <summary>本地时刻所属营业日。</summary>
    /// <param name="at">本地时钟时刻（<c>TimeProvider.GetLocalNow()</c> 或带门店偏移的 <see cref="DateTimeOffset"/>，取它自己的墙钟）。</param>
    /// <param name="startHour">营业日起点小时（0..23）；0 表示等于自然日。</param>
    /// <returns>该时刻归属的营业日。</returns>
    public static DateOnly BusinessDateOf(DateTimeOffset at, int startHour)
    {
        ValidateStartHour(startHour);
        var date = DateOnly.FromDateTime(at.DateTime);
        return at.Hour < startHour ? date.AddDays(-1) : date;
    }

    /// <summary>某营业日的起点时刻（边界，含）。</summary>
    /// <param name="businessDate">营业日。</param>
    /// <param name="startHour">营业日起点小时（0..23）。</param>
    /// <param name="offset">门店时区偏移（窗口计算一律用 <c>now.Offset</c>）。</param>
    /// <returns>该营业日 <paramref name="startHour"/>:00:00 的带偏移时刻。</returns>
    public static DateTimeOffset StartOf(DateOnly businessDate, int startHour, TimeSpan offset)
    {
        ValidateStartHour(startHour);
        return new DateTimeOffset(businessDate.Year, businessDate.Month, businessDate.Day, startHour, 0, 0, offset);
    }

    /// <summary>
    /// 当前有效营业日：<c>max(BusinessDateOf(now, startHour), lastSwitchDate)</c>——单调不回退（设计 §8.1 / C20）。
    /// <para>
    /// <c>BusinessDayStartHour</c> 调小（如 6→4）会让现算结果回退到昨天；已有切换标记时取 <c>max</c>，
    /// 避免同一营业日重复触发切换/重复写标记（PRD 03 §2.13.2 规则 2）。<c>lastSwitchDate</c> 为 null（全新库/首次运行）时取现算值。
    /// </para>
    /// </summary>
    /// <param name="now">当前本地时刻。</param>
    /// <param name="startHour">营业日起点小时（0..23）。</param>
    /// <param name="lastSwitchDate">最近一次 <c>OperationLog(Action='BusinessDaySwitch')</c> 标记的营业日；无则 null。</param>
    /// <returns>有效营业日（早于/等于 <paramref name="lastSwitchDate"/> 时取 <paramref name="lastSwitchDate"/>）。</returns>
    public static DateOnly EffectiveToday(DateTimeOffset now, int startHour, DateOnly? lastSwitchDate)
    {
        var today = BusinessDateOf(now, startHour);
        return lastSwitchDate is { } last && last > today ? last : today;
    }

    /// <summary>跨日天数：<c>today − businessDate</c>（自然日差，非负；未来日期夹取为 0）。</summary>
    /// <param name="today">当前有效营业日。</param>
    /// <param name="businessDate">明细所属营业日。</param>
    /// <returns>跨日天数（同日 = 0）。</returns>
    public static int CrossDayDays(DateOnly today, DateOnly businessDate)
    {
        var days = today.DayNumber - businessDate.DayNumber;
        return days < 0 ? 0 : days;
    }

    private static void ValidateStartHour(int startHour)
    {
        if (startHour is < 0 or > 23)
        {
            throw new ArgumentOutOfRangeException(nameof(startHour), startHour, "BusinessDayStartHour 须在 0..23 之间");
        }
    }
}
