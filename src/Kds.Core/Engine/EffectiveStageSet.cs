using Kds.Core.Domain.Enums;

namespace Kds.Core.Engine;

/// <summary>
/// 有效可见工序（设计文档 §1.3 / §4.2）。由 <c>EffectiveStages.Resolve</c>（档口可见性卡）产出，
/// 这里只承载值，不含推导逻辑。
/// </summary>
/// <param name="Stages">该屏实际可见的工序集合；空集 = 一个工序都不展示。</param>
public readonly record struct EffectiveStageSet(IReadOnlySet<Stage> Stages)
{
    /// <summary>空集（不展示任何工序）。</summary>
    public static EffectiveStageSet Empty { get; } = new(new HashSet<Stage>());

    /// <summary>该工序是否可见。</summary>
    public bool Contains(Stage stage) => Stages is not null && Stages.Contains(stage);

    /// <summary>可见工序数（<c>Stages</c> 为 <c>null</c> 时按 0 计）。</summary>
    public int Count => Stages?.Count ?? 0;
}
