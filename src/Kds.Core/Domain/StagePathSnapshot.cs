namespace Kds.Core.Domain;

using Kds.Core.Domain.Enums;

/// <summary>
/// 品项工序序列（下单快照，设计 §2.4 / §1.3）。不可变；后续配置变更不影响进行中的订单。
/// </summary>
/// <remarks>
/// 只能由 <see cref="StagePathParser"/> 构造，保证「去空白 → 去未知值 → 去重 → 系统序」这条规范化规则
/// 只有一处实现。
/// </remarks>
public sealed class StagePathSnapshot : IEquatable<StagePathSnapshot>
{
    private static readonly Stage[] SystemDefault = [Stage.Prep, Stage.Cook, Stage.Expo];

    private readonly Stage[] _stages;
    private readonly StagePathIssue[] _issues;

    internal StagePathSnapshot(Stage[] stages, StagePathIssue[] issues)
    {
        _stages = stages;
        _issues = issues;
    }

    /// <summary>兜底路径 <c>[Prep,Cook,Expo]</c>（输入全空时使用，设计 §2.4）。</summary>
    public static StagePathSnapshot Default { get; } = new(SystemDefault, []);

    /// <summary>按系统序排列的工序序列。</summary>
    public IReadOnlyList<Stage> Stages => _stages;

    /// <summary>解析过程中产生的问题（空 = 无问题）。</summary>
    public IReadOnlyList<StagePathIssue> Issues => _issues;

    /// <summary>第一个有效阶段（可为 <see cref="Stage.Cook"/> / <see cref="Stage.Expo"/>，不是恒为 Prep）。</summary>
    public Stage? First => _stages.Length == 0 ? null : _stages[0];

    /// <summary>是否包含该工序。</summary>
    public bool Contains(Stage stage) => Array.IndexOf(_stages, stage) >= 0;

    /// <summary>该工序之后的下一站；不在路径内或已到末尾 → <see langword="null"/>。</summary>
    public Stage? Next(Stage current)
    {
        var index = Array.IndexOf(_stages, current);
        return index >= 0 && index + 1 < _stages.Length ? _stages[index + 1] : null;
    }

    /// <summary>路径中 <paramref name="from"/> 与 <paramref name="to"/> 之间被越过的工序（严格在两者之间）。</summary>
    public IReadOnlyList<Stage> Between(Stage from, Stage to)
    {
        var start = Array.IndexOf(_stages, from);
        var end = Array.IndexOf(_stages, to);
        if (start < 0 || end < 0 || end <= start + 1)
        {
            return [];
        }

        var skipped = new Stage[end - start - 1];
        Array.Copy(_stages, start + 1, skipped, 0, skipped.Length);
        return skipped;
    }

    /// <inheritdoc />
    public bool Equals(StagePathSnapshot? other)
        => other is not null && _stages.AsSpan().SequenceEqual(other._stages) && _issues.AsSpan().SequenceEqual(other._issues);

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as StagePathSnapshot);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var stage in _stages)
        {
            hash.Add(stage);
        }

        return hash.ToHashCode();
    }

    /// <summary>形如 <c>Prep,Cook,Expo</c>（系统序，逗号分隔）。</summary>
    public override string ToString() => string.Join(',', _stages.Select(stage => stage.ToString()));
}
