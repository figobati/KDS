namespace Kds.Workflow.Display;

/// <summary>
/// 屏幕运行时视图模式（PRD 04 §3.0.2：屏幕两模式 Tab，实时切换）。
/// </summary>
/// <remarks>
/// 只决定**渲染层分组键**，不改变任何业务状态：切换是本地重新分组 + 重绘，
/// 不发请求、不递增 Revision、不影响流转与提交粒度（PRD 04 §3.0.2 切换规则 1/2）。
/// </remarks>
public enum DisplayViewMode
{
    /// <summary>桌台模式：按业务键 <c>(OrderId, TableId)</c> 分组，一条关联 = 一卡，卡内不合并。</summary>
    TableMode = 0,

    /// <summary>菜品模式：按品项名分桶后按 <c>MergeKey</c> 归集成卡（「拆成单份」时退化为一行一卡）。</summary>
    DishMode = 1,
}

/// <summary>
/// 行集合来源（PRD 04 §3.9 已完成视图 vs 作业视图）。
/// </summary>
/// <remarks>
/// **同口径**：两种来源走完全相同的「过滤 → 分组 → MergeKey」实现，只换数据来源
/// （已完成视图的行主状态是 <c>Done/Cancelled/Void</c>，工序取完成时所在工序）。
/// 任何按本枚举分叉过滤/分组/归集的实现都是缺陷（设计 §6.5）。
/// </remarks>
public enum DisplayRowsetKind
{
    /// <summary>作业视图（在制行）。</summary>
    Pending = 0,

    /// <summary>已完成视图（PRD 04 §3.9，按完成时刻回看）。</summary>
    Completed = 1,
}
