namespace Kds.Core;

/// <summary>
/// 阶段推进判定。
/// </summary>
/// <remarks>
/// PRD D13 口径：一行 = 一个 POS <c>LineNo</c>，同品项多行不合并；
/// 该行 <c>RemainingQty</c> 归零才允许推进阶段。
/// </remarks>
public static class StageProgression
{
    /// <summary>
    /// 判断当前行是否已具备推进阶段的条件。
    /// </summary>
    /// <param name="remainingQty">该行的剩余数量（已按 LineNo 拆分的行粒度）。</param>
    /// <returns>剩余数量为 0 时返回 <see langword="true"/>，否则返回 <see langword="false"/>。</returns>
    public static bool CanAdvanceStage(int remainingQty) => remainingQty == 0;
}
