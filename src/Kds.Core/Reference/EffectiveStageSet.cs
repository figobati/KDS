using System.Collections.Frozen;
using Kds.Core.Domain.Enums;

namespace Kds.Core.Reference;

/// <summary>
/// 屏的有效可见工序集合（派生量，不落库）。
/// </summary>
/// <remarks>
/// 由 <see cref="Engine.EffectiveStages.Resolve"/> 按 <c>VisibleStages</c> / <c>Role</c> / 屏类型推导得出；
/// 过滤与越权判定都只认这一份集合（两处各算 = 两套口径）。
/// </remarks>
/// <param name="Stages">有效工序集合；空集 = 该屏任何工序都不可见。</param>
public readonly record struct EffectiveStageSet(IReadOnlySet<Stage> Stages)
{
    private static readonly IReadOnlySet<Stage> NoStages = FrozenSet<Stage>.Empty;

    private static readonly IReadOnlySet<Stage> AllStages =
        new HashSet<Stage> { Stage.Prep, Stage.Cook, Stage.Expo }.ToFrozenSet();

    /// <summary>空集（该屏无任何可见工序）。</summary>
    public static EffectiveStageSet Empty => new(NoStages);

    /// <summary>全集 <c>{Prep, Cook, Expo}</c>（综合屏缺省）。</summary>
    public static EffectiveStageSet Full => new(AllStages);

    /// <summary>按给定工序构造（自动去重）。</summary>
    /// <param name="stages">工序序列。</param>
    /// <returns>有效工序集合。</returns>
    public static EffectiveStageSet Of(params Stage[] stages) =>
        new(stages is null ? new HashSet<Stage>() : new HashSet<Stage>(stages));

    /// <summary>该工序是否可见。</summary>
    /// <param name="stage">工序。</param>
    /// <returns>可见返回 <see langword="true"/>。</returns>
    public bool Contains(Stage stage) => Stages is not null && Stages.Contains(stage);

    /// <summary>是否为空集。</summary>
    public bool IsEmpty => Stages is null || Stages.Count == 0;
}
