using Kds.Core.Domain.Enums;
using Kds.Core.Engine;

namespace Kds.Workflow.Display;

/// <summary>卡片形态（渲染层据此选布局；见 PRD 04 §3.1 / §3.2）。</summary>
public enum DisplayCardKind
{
    /// <summary>桌台卡：一条 <c>OrderTableRel</c> 一卡，卡内逐条展示、不合并。</summary>
    Table = 0,

    /// <summary>菜品卡：同一品项名下的同一 <c>MergeKey</c> 一张卡。</summary>
    Dish = 1,
}

/// <summary>
/// 组装后的行：过滤存活的行 + **按可见工序预计算的归集键**。
/// </summary>
/// <remarks>
/// 键按全屏可见工序各算一份（PRD 04 §3.0.3「一套数据、两种分组」）：
/// 桌台模式也要算，切到菜品模式才不用重新请求/重算。
/// </remarks>
/// <param name="Row">原始行输入。</param>
/// <param name="MergeKeys">每工序一份归集键（只含该屏可见工序）。</param>
public readonly record struct AssembledRow(DisplayRow Row, MergeKeySet MergeKeys)
{
    /// <summary>明细行主键。</summary>
    public Guid DetailId => Row.Line.DetailId;

    /// <summary>该行的工序（归集键以工序为维度）。</summary>
    public Stage Stage => Row.Stage;

    /// <summary>取该工序的归集键。</summary>
    /// <param name="key">归集键。</param>
    /// <returns>该工序在屏可见工序内返回 <see langword="true"/>。</returns>
    public bool TryGetCurrentKey(out MergeKey key) => MergeKeys.TryGet(Row.Stage, out key);

    /// <summary>
    /// 该行在其工序上的归集键。过滤保证了工序可见，故必然存在；
    /// 万一缺失则退化为一行一卡（<c>DETAIL:{DetailId}</c>）——宁可多一张卡，绝不误合并。
    /// </summary>
    public MergeKey CurrentKey =>
        MergeKeys.TryGet(Row.Stage, out var key) ? key : MergeKey.DetailUnique(Row.Line.DetailId);
}

/// <summary>
/// 组装出的卡片：桌台模式携带 <see cref="TableKey"/>，菜品模式携带 <see cref="DishName"/> + <see cref="Key"/>。
/// </summary>
/// <remarks>
/// 卡内份数按**本屏口径**统计（只含可见行），与卡上展示的「待出 N 份」一致（PRD 04 §3.1）。
/// 卡片排序（桌台排序号 / 等待时长 / 分页）属渲染层职责，本 pipeline 只保证顺序确定。
/// </remarks>
/// <param name="Kind">卡形态。</param>
/// <param name="TableKey">桌台模式的分组键；菜品模式为 <see langword="null"/>。</param>
/// <param name="DishName">菜品模式的品项名（归集主名，已 Trim）；桌台模式为 <see langword="null"/>。</param>
/// <param name="Stage">菜品模式的工序；桌台模式为 <see langword="null"/>。</param>
/// <param name="Key">菜品模式的归集键；桌台模式为 <see langword="null"/>。</param>
/// <param name="Rows">卡内行（保持输入顺序）。</param>
public sealed record DisplayCard(
    DisplayCardKind Kind,
    TableCardKey? TableKey,
    string? DishName,
    Stage? Stage,
    MergeKey? Key,
    IReadOnlyList<AssembledRow> Rows)
{
    /// <summary>卡内行数（= 本屏可见的明细行数，不是份数）。</summary>
    public int RowCount => Rows.Count;

    /// <summary>卡内份数合计（Σ<c>Qty</c>）。</summary>
    public decimal TotalQty
    {
        get
        {
            var total = 0m;
            foreach (var row in Rows)
            {
                total += row.Row.Line.Qty;
            }

            return total;
        }
    }

    /// <summary>卡内待出份数合计（Σ<see cref="Kds.Core.Domain.LineSnapshot.RemainingQty"/>，退菜/已完成份数已扣除）。</summary>
    public decimal TotalRemainingQty
    {
        get
        {
            var total = 0m;
            foreach (var row in Rows)
            {
                total += row.Row.Line.RemainingQty;
            }

            return total;
        }
    }
}

/// <summary>
/// 组装结果（E3：正常返回，不抛异常；输入缺失降级为「空结果 + 警告」）。
/// </summary>
/// <param name="Kind">行集合来源（作业 / 已完成），原样回传供渲染层区分入口。</param>
/// <param name="Rows">过滤存活的行（保持输入顺序；切换模式时直接复用，零请求）。</param>
/// <param name="Cards">分组后的卡片（首现顺序，确定性）。</param>
/// <param name="SourceRowCount">输入行总数（含被过滤的）。</param>
/// <param name="Warnings">诊断告警（屏配置缺陷 / 主名为空）；正常过滤不产生警告。</param>
public sealed record DisplayAssemblyResult(
    DisplayRowsetKind Kind,
    IReadOnlyList<AssembledRow> Rows,
    IReadOnlyList<DisplayCard> Cards,
    int SourceRowCount,
    IReadOnlyList<EngineWarning> Warnings)
{
    /// <summary>被三维过滤掉的行数（工序 / 档口 / 桌台范围），不是错误。</summary>
    public int FilteredOutCount => SourceRowCount - Rows.Count;
}

/// <summary>
/// 组装告警码（字符串常量，追加不改旧值；由 Workflow 统一记日志）。
/// </summary>
public static class DisplayWarningCodes
{
    /// <summary>
    /// 非综合屏未绑任何档口 → 该屏永远无数据（PRD 04 §4.3 V6）。
    /// 与 <see cref="ErrorCode.ScreenNoStation"/> **同一个线上码**，不另立新码。
    /// </summary>
    public static string ScreenNoStation => ErrorCode.ScreenNoStation.ToWireName();

    /// <summary>屏的有效可见工序为空（配置错误）→ 任何行都不会出现在该屏。</summary>
    public const string ScreenNoVisibleStage = "SCREEN_NO_VISIBLE_STAGE";
}
