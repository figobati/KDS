using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Core.Engine;
using Kds.Core.Reference;

namespace Kds.Workflow.Display;

/// <summary>
/// 桌台模式的卡片分组键（D10）。
/// </summary>
/// <remarks>
/// <para>
/// 语义 = **一条 <c>OrderTableRel</c>（订单在某张桌上的一份）**，即关联行的身份
/// <c>(OrderId, TableId)</c>；联台天然多卡（每桌一张）、拼桌天然多卡（每单一张）。
/// </para>
/// <para>
/// **禁字符串分组**（D10 / AGENTS.md）：这里是强类型值对象，键比较走结构相等，
/// <see cref="ToString"/> 只用于诊断日志，不参与任何字典键。
/// </para>
/// </remarks>
/// <param name="OrderId">订单 <c>OrderHeader.Uid</c>。</param>
/// <param name="TableId">桌台 <c>DiningTable.Uid</c>；外卖/自提为 <see cref="Guid.Empty"/> 哨兵。</param>
public readonly record struct TableCardKey(Guid OrderId, Guid TableId)
{
    /// <inheritdoc />
    public override string ToString() => $"ZT:{OrderId:D}:{TableId:D}";
}

/// <summary>
/// 组装输入行：一行 = 一个 POS <c>LineNo</c>（D13 行粒度，不合并同品项多行）。
/// </summary>
/// <remarks>
/// <para>
/// 三个组成各管一件事，别混：<see cref="Line"/> 提供身份与份数，
/// <see cref="Merge"/> 提供归集输入，<see cref="Stage"/> 提供**工序**（过滤维度）。
/// </para>
/// <para>
/// <b><see cref="Stage"/> 必须由调用方显式给出，禁止拿 <see cref="LineSnapshot.WorkflowStage"/> 强转</b>：
/// 主状态是 8 态，<c>Done/Cancelled/Void/Closed</c> 不是工序（数值 4–7 会撞上/越界），
/// 强转会把已完成视图的整片行静默丢掉。已完成视图的行取「完成时所在工序」（<c>StageLog.Stage</c> 快照）。
/// </para>
/// <para>约定：<c>Merge.DetailId == Line.DetailId</c> 且 <c>Merge.OrderId == Line.OrderId</c>。</para>
/// </remarks>
/// <param name="Line">行快照（身份、份数、桌台）。</param>
/// <param name="Merge">归集输入（主名 / 规格 / 口味 / 做法 / 订单 / 标记位 / 售卖方式）。</param>
/// <param name="Stage">该行的工序（作业视图 = 当前工序；已完成视图 = 完成时工序）。</param>
/// <param name="MatchedStationIds">档口反选命中集合（<see cref="StationMatcher.Match"/> 结果，Master 内存现成值）。</param>
/// <param name="AreaName">桌台区域名快照；无区域/外卖为 <see langword="null"/>。</param>
public readonly record struct DisplayRow(
    LineSnapshot Line,
    MergeKeyInput Merge,
    Stage Stage,
    IReadOnlySet<Guid> MatchedStationIds,
    string? AreaName)
{
    /// <summary>明细行主键（= <c>OrderDetail.Uid</c>）。</summary>
    public Guid DetailId => Line.DetailId;

    /// <summary>本行的可见性判定入参（三维：工序 × 档口 × 桌台/区域）。</summary>
    public LineVisibilityInput VisibilityInput =>
        new(Line.DetailId, Stage, MatchedStationIds, Line.TableId, AreaName);
}

/// <summary>
/// 一次屏幕组装的请求（内存投影，0 查库；红线 1）。
/// </summary>
/// <remarks>
/// 组装顺序固定为 **过滤 → 分组 → MergeKey**（设计 §6.2 <c>DisplayProjection</c> / §6.5），
/// 顺序不可交换：先过滤保证卡/桶只含本屏可见行，先分组再算键保证键只对存活行计算。
/// </remarks>
/// <param name="Screen">屏的三维范围（已推导的有效工序 + 档口 + 桌台/区域）。</param>
/// <param name="View">运行时视图模式（桌台 / 菜品）。</param>
/// <param name="Rows">候选行（Master 内存投影；<see langword="null"/> 视为空，不抛异常）。</param>
public sealed record DisplayAssemblyRequest(
    ScreenScope Screen,
    DisplayViewMode View,
    IReadOnlyList<DisplayRow>? Rows)
{
    /// <summary>行集合来源（作业 / 已完成）；**只用于结果标记，不得改变组装口径**。</summary>
    public DisplayRowsetKind Kind { get; init; } = DisplayRowsetKind.Pending;

    /// <summary>
    /// 屏端「拆成单份」开关（PRD 04 §3.3，屏端可切、本地记忆）。
    /// **以本字段为准**：组装时覆盖行上的 <see cref="MergeKeyInput.SinglePortion"/>，
    /// 避免同一开关两处真值（屏级 vs 行级）打架。
    /// </summary>
    public bool SinglePortion { get; init; }

    /// <summary>屏级 7 项合并条件（PRD 04 §3.0.5：配置项，不是运行时开关）。</summary>
    public MergeRule BaseRule { get; init; } = MergeRule.AllOn;

    /// <summary>每工序覆盖（<c>MergeRuleByStageJson</c> 解析结果）；<see langword="null"/> = 全部用屏级。</summary>
    public MergeRuleByStage? StageOverrides { get; init; }
}
