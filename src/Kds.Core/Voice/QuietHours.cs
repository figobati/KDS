namespace Kds.Core.Voice;

/// <summary>一个静音时段（<c>[Start, End)</c> 左闭右开；<see cref="End"/> &lt; <see cref="Start"/> = 跨夜）。</summary>
/// <param name="Start">起始（含）。</param>
/// <param name="End">结束（不含）。</param>
public readonly record struct QuietHoursRange(TimeOnly Start, TimeOnly End)
{
    /// <summary>是否跨夜（<c>end &lt; start</c>，如 <c>22:00-02:00</c>）。</summary>
    public bool CrossesMidnight => End < Start;

    /// <summary>判定：<c>[Start, End)</c> 左闭右开；跨夜 = <c>t ≥ Start || t &lt; End</c>。</summary>
    /// <param name="timeOfDay">待判定的本地时刻。</param>
    public bool Contains(TimeOnly timeOfDay)
        => CrossesMidnight ? timeOfDay >= Start || timeOfDay < End : timeOfDay >= Start && timeOfDay < End;
}

/// <summary>静音时段串的解析结果。</summary>
/// <param name="IsValid">整串是否合法（任一非法段 → 整串非法 → 整串忽略）。</param>
/// <param name="Ranges">解析出的时段（<see cref="IsValid"/> 为 <see langword="false"/> 时为空 = 整串忽略）。</param>
/// <param name="InvalidSegments">非法段原文（自检/日志用）。</param>
public sealed record QuietHoursParseResult(
    bool IsValid,
    IReadOnlyList<QuietHoursRange> Ranges,
    IReadOnlyList<string> InvalidSegments)
{
    /// <summary>空串（不静音）的合法结果。</summary>
    public static QuietHoursParseResult Empty { get; } = new(true, [], []);

    /// <summary>该时刻是否处于静音时段；整串非法 → <see langword="false"/>（整串忽略，不静音）。</summary>
    /// <param name="timeOfDay">本地时刻。</param>
    public bool IsQuiet(TimeOnly timeOfDay)
    {
        if (!IsValid)
        {
            return false;
        }

        foreach (var range in Ranges)
        {
            if (range.Contains(timeOfDay))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// 静音时段纯函数（设计 §5.6 <c>StoreConfig.CallQuietHours</c>）。
/// </summary>
/// <remarks>
/// <para>
/// 语法：逗号（<c>,</c>）分隔多段，每段严格 <c>HH:mm-HH:mm</c>（24 小时制、两位补零、ASCII 数字）；段两侧空白忽略。
/// 空 / <see langword="null"/> / 全空白 = 不静音（合法）。
/// </para>
/// <para>
/// 判定：<c>[start, end)</c> 左闭右开；<c>end &gt; start</c> 同日段；<c>end &lt; start</c> 跨夜；<c>end == start</c> 视为非法。
/// </para>
/// <para>
/// 非法串：<b>任一段非法 → 整串忽略（不静音）</b> + 调用方记 <c>ILogger.Warning</c> + 自检 <c>Error: VoiceQuietHoursInvalid</c>
/// （宁可吵到人发现，不要整天哑）。
/// </para>
/// <para>参照时钟：Master 本机本地时间（<see cref="IsQuietAt"/> 用 <c>now.ToLocalTime()</c>）。</para>
/// </remarks>
public static class QuietHours
{
    /// <summary>解析静音时段串。</summary>
    /// <param name="spec">配置原文（<c>CallQuietHours</c>；可为 null/空）。</param>
    public static QuietHoursParseResult Parse(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            return QuietHoursParseResult.Empty;
        }

        var ranges = new List<QuietHoursRange>();
        var invalids = new List<string>();
        foreach (var raw in spec.Split(','))
        {
            var segment = raw.Trim();
            if (TryParseSegment(segment, out var range))
            {
                ranges.Add(range);
            }
            else
            {
                invalids.Add(segment);
            }
        }

        // 任一段非法 → 整串忽略（不静音）
        return invalids.Count == 0
            ? new QuietHoursParseResult(true, ranges, [])
            : new QuietHoursParseResult(false, [], invalids);
    }

    /// <summary>整串是否合法（自检 <c>VoiceQuietHoursInvalid</c> 用；空串合法）。</summary>
    /// <param name="spec">配置原文。</param>
    public static bool IsValid(string? spec) => Parse(spec).IsValid;

    /// <summary>某个本地时刻是否静音；空串或非法串 → <see langword="false"/>（不静音）。</summary>
    /// <param name="spec">配置原文。</param>
    /// <param name="timeOfDay">本地时刻（<c>TimeOfDay</c>）。</param>
    public static bool IsQuiet(string? spec, TimeOnly timeOfDay) => Parse(spec).IsQuiet(timeOfDay);

    /// <summary>某个时刻（按 Master 本机本地时间取 <c>TimeOfDay</c>）是否静音。</summary>
    /// <param name="spec">配置原文。</param>
    /// <param name="now">当前时间（任意偏移，内部转本地时间）。</param>
    public static bool IsQuietAt(string? spec, DateTimeOffset now)
        => IsQuiet(spec, TimeOnly.FromDateTime(now.ToLocalTime().DateTime));

    private static bool TryParseSegment(string segment, out QuietHoursRange range)
    {
        range = default;

        // 严格 "HH:mm-HH:mm" = 11 字符
        if (segment.Length != 11 || segment[5] != '-')
        {
            return false;
        }

        if (!TryParseTime(segment.AsSpan(0, 5), out var start) || !TryParseTime(segment.AsSpan(6, 5), out var end))
        {
            return false;
        }

        // end == start 视为非法
        if (end == start)
        {
            return false;
        }

        range = new QuietHoursRange(start, end);
        return true;
    }

    private static bool TryParseTime(ReadOnlySpan<char> text, out TimeOnly time)
    {
        time = default;
        if (text.Length != 5 || text[2] != ':')
        {
            return false;
        }

        if (!IsAsciiDigit(text[0]) || !IsAsciiDigit(text[1]) || !IsAsciiDigit(text[3]) || !IsAsciiDigit(text[4]))
        {
            return false;
        }

        var hour = ((text[0] - '0') * 10) + (text[1] - '0');
        var minute = ((text[3] - '0') * 10) + (text[4] - '0');
        if (hour > 23 || minute > 59)
        {
            return false;
        }

        time = new TimeOnly(hour, minute);
        return true;
    }

    private static bool IsAsciiDigit(char ch) => ch is >= '0' and <= '9';
}
