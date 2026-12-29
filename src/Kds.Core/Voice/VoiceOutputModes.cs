namespace Kds.Core.Voice;

/// <summary>
/// <c>StoreConfig.VoiceOutput</c> 播报落点模式值域与归一化（设计 <c>docs/Design/voice-screen-playback.md</c> §4.1 / §5.1）。
/// </summary>
/// <remarks>
/// 只认 <c>Screen</c>（作业屏本地播放，默认）/ <c>Master</c>（Master 本机音箱兼容模式）；
/// 去空白后不区分大小写匹配，非法值（含空串）按 <c>Screen</c> 跑（B38：<c>"Screen "</c> / <c>"screen"</c> 归一化，
/// <c>"both"</c> 等脏值落 <c>Screen</c> 并由自检报 <c>VOICE_OUTPUT_INVALID</c>，库内原值不改写）。
/// </remarks>
public static class VoiceOutputModes
{
    /// <summary>作业屏本地播放（默认）。</summary>
    public const string Screen = "Screen";

    /// <summary>Master 本机音箱播报（兼容旧行为）。</summary>
    public const string Master = "Master";

    /// <summary>是否合法：去空白后不区分大小写等于 <see cref="Screen"/> 或 <see cref="Master"/>。</summary>
    /// <param name="raw">配置原文（可能为 <see langword="null"/> / 带空白 / 大小写不一致）。</param>
    /// <returns><see langword="true"/> = 值域内；<see langword="false"/> = 脏值（自检报 <c>VOICE_OUTPUT_INVALID</c>，运行时按 <see cref="Screen"/>）。</returns>
    public static bool IsValid(string? raw)
    {
        var trimmed = raw?.Trim();
        return string.Equals(trimmed, Screen, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, Master, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>归一化：去空白 + 不区分大小写匹配 <c>Screen</c> / <c>Master</c>，其它值（含空 / <see langword="null"/>）→ <see cref="Screen"/>。</summary>
    /// <param name="raw">配置原文。</param>
    /// <returns>规范值（恒为 <see cref="Screen"/> 或 <see cref="Master"/>）。</returns>
    public static string Normalize(string? raw)
        => string.Equals(raw?.Trim(), Master, StringComparison.OrdinalIgnoreCase) ? Master : Screen;
}
