using System.Text;
using Kds.Core.Domain.Enums;
using Kds.Core.Reference;

namespace Kds.Core.Engine;

/// <summary>
/// MergeKey 归集键构造（设计文档 §3.2，**算法逐字照做**；D3）。
/// </summary>
/// <remarks>
/// <para>前置（不做任何合并，一行一卡）：<c>SinglePortion == true</c> 或 <c>SaleMode == ByWeight</c> → <c>DETAIL:{DetailId}</c>。</para>
/// <para>否则固定 10 段拼接，段序固定、非参与段留空并保留 tag：
/// <c>n</c> 名字（恒参与）、<c>s</c> 规格（恒参与）、<c>t</c> 口味、<c>m</c> 做法、<c>o</c> 订单、<c>y</c> 订单类型、
/// <c>c</c> 套餐、<c>x</c> 超时、<c>r</c> 催/叫、<c>h</c> 等叫。</para>
/// <para>纯函数：无状态、无 IO、不读时钟；同一输入两次调用必得同一键。</para>
/// </remarks>
public static class MergeKeyBuilder
{
    /// <summary>单工序键（纯函数）。</summary>
    /// <param name="line">行输入。</param>
    /// <param name="rule">该工序的生效 7 项合并条件。</param>
    public static MergeKey Build(in MergeKeyInput line, in MergeRule rule)
    {
        if (line.SinglePortion || line.SaleMode == SaleMode.ByWeight)
        {
            return MergeKey.DetailUnique(line.DetailId);
        }

        var n = Normalize(line.MergeBaseName);
        var s = Normalize(line.Spec);
        var t = rule.Merge_DiffFlavor ? string.Empty : Normalize(line.Taste);
        var m = rule.Merge_DiffFlavor ? string.Empty : Normalize(line.Method);
        var o = rule.Merge_DiffOrder ? string.Empty : line.OrderId.ToString("D");
        var y = rule.Merge_DineInTakeaway ? string.Empty : line.OrderType.ToString();
        var c = rule.Merge_ComboAndNormal ? string.Empty : (line.IsComboItem ? "1" : "0");
        var x = rule.Merge_Timeout ? string.Empty : (line.IsTimeoutNow ? "1" : "0");
        var r = rule.Merge_Rush ? string.Empty : (line.IsRushOrRemind ? "1" : "0");
        var h = rule.Merge_Hold ? string.Empty : (line.IsHold ? "1" : "0");

        var builder = new StringBuilder(capacity: 64);
        builder.Append("n=").Append(Escape(n))
            .Append("|s=").Append(Escape(s))
            .Append("|t=").Append(Escape(t))
            .Append("|m=").Append(Escape(m))
            .Append("|o=").Append(Escape(o))
            .Append("|y=").Append(Escape(y))
            .Append("|c=").Append(Escape(c))
            .Append("|x=").Append(Escape(x))
            .Append("|r=").Append(Escape(r))
            .Append("|h=").Append(Escape(h));

        return new MergeKey(builder.ToString(), IsDetailUnique: false);
    }

    /// <summary>
    /// 每工序一份键（设计文档 §3.3 / §3.4）：**只计算 <paramref name="visibleStages"/> 内的工序**，
    /// 每工序先按 <c>MergeRuleByStageJson</c> 覆盖再算（未覆盖的项继承 <paramref name="baseRule"/>）。
    /// </summary>
    /// <param name="line">行输入。</param>
    /// <param name="baseRule">屏级 7 项合并条件。</param>
    /// <param name="stageOverrides">每工序覆盖；<c>null</c> = 全部用屏级。</param>
    /// <param name="visibleStages">该屏可见工序。</param>
    public static MergeKeySet BuildForStages(
        in MergeKeyInput line,
        in MergeRule baseRule,
        MergeRuleByStage? stageOverrides,
        EffectiveStageSet visibleStages)
    {
        var result = new Dictionary<Stage, MergeKey>();
        var stages = visibleStages.Stages;
        if (stages is not null && stages.Count > 0)
        {
            // 按工序系统序（Prep→Cook→Expo）插入，保证 key 集合迭代顺序稳定、可 diff
            foreach (var stage in stages.OrderBy(static s => (int)s))
            {
                var rule = stageOverrides is null ? baseRule : stageOverrides.Resolve(stage, baseRule);
                result[stage] = Build(line, rule);
            }
        }

        return new MergeKeySet(result);
    }

    /// <summary>称重菜 / 拆成单份的唯一键：<c>DETAIL:{detailId:D}</c>。</summary>
    public static MergeKey DetailUnique(Guid detailId) => MergeKey.DetailUnique(detailId);

    /// <summary><c>Normalize(v) = (v ?? "").Trim().ToLowerInvariant()</c>：**只这两步**，禁止简繁转换/去标点/同义词（M16）。</summary>
    private static string Normalize(string? value) => (value ?? string.Empty).Trim().ToLowerInvariant();

    /// <summary><c>Escape(v)</c>：先补反斜杠再补竖线，防止 <c>|</c> 造成段错位（M23）。</summary>
    private static string Escape(string value)
        => value.IndexOf('\\') < 0 && value.IndexOf('|') < 0
            ? value
            : value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("|", "\\|", StringComparison.Ordinal);
}
