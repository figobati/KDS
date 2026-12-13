namespace Kds.Core.Domain.Enums;

/// <summary>
/// 工序（StagePath / StageLog / MergeKey 覆盖键），与 <c>WorkflowStage.Prep/Cook/Expo</c> 一一对应。
/// </summary>
/// <remarks>
/// 枚举值即系统序（Prep → Cook → Expo），解析与比较一律依赖该顺序（PRD 02 §2.4）。
/// </remarks>
public enum Stage
{
    /// <summary>待切配。</summary>
    Prep = 1,

    /// <summary>待制作。</summary>
    Cook = 2,

    /// <summary>待传菜。</summary>
    Expo = 3,
}
