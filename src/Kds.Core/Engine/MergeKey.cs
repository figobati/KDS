using Kds.Core.Domain.Enums;

namespace Kds.Core.Engine;

/// <summary>
/// 归集键（设计文档 §1.3）：菜品模式下是固定 10 段的可 diff 字符串；
/// 称重菜 / 屏端「拆成单份」时退化为 <c>DETAIL:{DetailId}</c>（<see cref="IsDetailUnique"/> = true）。
/// </summary>
/// <param name="Value">键值（菜品模式形如 <c>n=可乐|s=|t=|m=|o=|y=|c=|x=|r=|h=</c>）。</param>
/// <param name="IsDetailUnique">是否「一行一卡」（不参与任何合并）。</param>
public readonly record struct MergeKey(string Value, bool IsDetailUnique)
{
    /// <summary>一行一卡的唯一键：<c>DETAIL:{detailId:D}</c>。</summary>
    public static MergeKey DetailUnique(Guid detailId) => new($"DETAIL:{detailId:D}", IsDetailUnique: true);

    /// <inheritdoc />
    public override string ToString() => Value ?? string.Empty;
}

/// <summary>
/// 每工序一份键（设计文档 §1.3 / §3.4）：只含 <c>VisibleStages</c> 内的工序，按工序系统序排列。
/// </summary>
public sealed record MergeKeySet(IReadOnlyDictionary<Stage, MergeKey> ByStage)
{
    /// <summary>某个工序的键；该工序不可见时抛 <see cref="KeyNotFoundException"/>（调用方应先用 <see cref="Contains"/>）。</summary>
    public MergeKey this[Stage stage] => ByStage[stage];

    /// <summary>已计算的工序数。</summary>
    public int Count => ByStage.Count;

    /// <summary>该工序是否已计算（= 在可见工序内）。</summary>
    public bool Contains(Stage stage) => ByStage.ContainsKey(stage);

    /// <summary>尝试取某工序的键。</summary>
    public bool TryGet(Stage stage, out MergeKey key) => ByStage.TryGetValue(stage, out key);
}
