namespace Kds.Core.Engine;

/// <summary>
/// 菜品模式 · 合并形态的 7 项合并条件（设计文档 §3.1，PRD <c>03 §2.3.2</c>，默认全开）。
/// </summary>
/// <remarks>
/// 名字与规格**不在**这 7 项里：两者恒参与归集（D3 硬边界，见 <see cref="MergeKeyBuilder"/>）。
/// </remarks>
public readonly record struct MergeRule(
    bool Merge_DiffOrder,
    bool Merge_DiffFlavor,
    bool Merge_DineInTakeaway,
    bool Merge_ComboAndNormal,
    bool Merge_Timeout,
    bool Merge_Rush,
    bool Merge_Hold)
{
    /// <summary>全开（默认口径：能合就合）。</summary>
    public static MergeRule AllOn { get; } = new(
        Merge_DiffOrder: true,
        Merge_DiffFlavor: true,
        Merge_DineInTakeaway: true,
        Merge_ComboAndNormal: true,
        Merge_Timeout: true,
        Merge_Rush: true,
        Merge_Hold: true);

    /// <summary>
    /// 用某工序的覆盖值生成生效规则：<c>null</c> 项继承本规则（屏级）值。
    /// </summary>
    public MergeRule OverrideWith(MergeRuleOverride? stage)
        => stage is { } o
            ? new MergeRule(
                Merge_DiffOrder: o.Merge_DiffOrder ?? Merge_DiffOrder,
                Merge_DiffFlavor: o.Merge_DiffFlavor ?? Merge_DiffFlavor,
                Merge_DineInTakeaway: o.Merge_DineInTakeaway ?? Merge_DineInTakeaway,
                Merge_ComboAndNormal: o.Merge_ComboAndNormal ?? Merge_ComboAndNormal,
                Merge_Timeout: o.Merge_Timeout ?? Merge_Timeout,
                Merge_Rush: o.Merge_Rush ?? Merge_Rush,
                Merge_Hold: o.Merge_Hold ?? Merge_Hold)
            : this;
}

/// <summary>
/// 某工序的覆盖项（设计文档 §3.1）：JSON 里只出现显式写出的键；未出现的键 = <c>null</c> = 继承屏级。
/// </summary>
public readonly record struct MergeRuleOverride(
    bool? Merge_DiffOrder = null,
    bool? Merge_DiffFlavor = null,
    bool? Merge_DineInTakeaway = null,
    bool? Merge_ComboAndNormal = null,
    bool? Merge_Timeout = null,
    bool? Merge_Rush = null,
    bool? Merge_Hold = null)
{
    /// <summary>全 <c>null</c>：不覆盖任何项（等价于「该工序无覆盖」）。</summary>
    public static MergeRuleOverride Empty { get; } = new();
}
