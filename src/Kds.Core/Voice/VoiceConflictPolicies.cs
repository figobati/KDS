namespace Kds.Core.Voice;

/// <summary>屏端语音播报冲突策略（设计 docs/Design/voice-playback-conflict-policy.md §4.2）。</summary>
public static class VoiceConflictPolicies
{
    /// <summary>排队：单通道 FIFO 顺序播（默认 = 现状，容量 4，满则 PlayQueueFull）。</summary>
    public const string Queue = "Queue";

    /// <summary>抢占打断：停当前 → 清排队 → 播新条（被中断/被清空记 Failed/Preempted）。</summary>
    public const string Preempt = "Preempt";

    /// <summary>是否合法：去空白后不区分大小写等于 <see cref="Queue"/> 或 <see cref="Preempt"/>。</summary>
    public static bool IsValid(string? raw)
    {
        var trimmed = raw?.Trim();
        return string.Equals(trimmed, Queue, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, Preempt, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>归一化：去空白 + 不区分大小写匹配 <c>Preempt</c>，其它（含空 / <see langword="null"/> / 脏值）→ <see cref="Queue"/>。</summary>
    public static string Normalize(string? raw)
        => string.Equals(raw?.Trim(), Preempt, StringComparison.OrdinalIgnoreCase) ? Preempt : Queue;
}
