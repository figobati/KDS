namespace Kds.Core.Domain;

using Kds.Core.Domain.Enums;

/// <summary>
/// 阶段推进目标（设计 §2.5）：下一站 + 被跳过（无屏承接 / 不在 Path）的工序。
/// </summary>
/// <remarks>
/// <see cref="Stage"/> 为 <see langword="null"/> 表示「没有下一站 → 该行进 Done」；
/// 此时 <see cref="Skipped"/> 仍要保留——全无屏时被跳过的工序要落审计（设计 §2.5 表：<c>null</c> → Done + Error）。
/// </remarks>
/// <param name="stage">下一站；<see langword="null"/> = 进 Done。</param>
/// <param name="skipped">被跳过的工序（按系统序）。</param>
public readonly record struct StageAdvanceTarget(Stage? stage, IReadOnlyList<Stage>? skipped = null)
{
    /// <summary>下一站；<see langword="null"/> = 该行进 Done。</summary>
    public Stage? Stage { get; } = stage;

    /// <summary>被跳过的工序；无跳过时为空集合（不是 <see langword="null"/>）。</summary>
    public IReadOnlyList<Stage> Skipped { get; } = skipped ?? [];

    /// <summary>是否存在下一站。</summary>
    public bool HasTarget => Stage.HasValue;
}
