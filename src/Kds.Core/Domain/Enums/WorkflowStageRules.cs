using System.Collections.Frozen;

namespace Kds.Core.Domain.Enums;

/// <summary>
/// <see cref="WorkflowStage"/> 的唯一真源规则（设计 §2.1）。终态集合只在这里定义，禁止各处散写。
/// </summary>
public static class WorkflowStageRules
{
    private static readonly FrozenSet<WorkflowStage> Terminal = new[]
    {
        WorkflowStage.Done,
        WorkflowStage.Cancelled,
        WorkflowStage.Void,
        WorkflowStage.Closed,
    }.ToFrozenSet();

    private static readonly FrozenSet<WorkflowStage> Active = new[]
    {
        WorkflowStage.Prep,
        WorkflowStage.Cook,
        WorkflowStage.Expo,
    }.ToFrozenSet();

    /// <summary>终态集合（A1）：任何写操作先判终态。</summary>
    public static IReadOnlySet<WorkflowStage> TerminalStages => Terminal;

    /// <summary>活跃工序集合（Prep/Cook/Expo）：只有这些状态有作业屏、可划单。</summary>
    public static IReadOnlySet<WorkflowStage> ActiveStages => Active;

    /// <summary>是否终态（Done / Cancelled / Void / Closed）。</summary>
    public static bool IsTerminal(WorkflowStage stage) => Terminal.Contains(stage);

    /// <summary>是否为可作业的工序阶段（Prep / Cook / Expo）。</summary>
    public static bool IsActive(WorkflowStage stage) => Active.Contains(stage);

    /// <summary>
    /// 主状态 → 工序。Pending / Done / 终态返回 <see langword="false"/>（设计 §2.1）。
    /// </summary>
    public static bool TryGetStage(WorkflowStage stage, out Stage workStage)
    {
        switch (stage)
        {
            case WorkflowStage.Prep:
                workStage = Stage.Prep;
                return true;
            case WorkflowStage.Cook:
                workStage = Stage.Cook;
                return true;
            case WorkflowStage.Expo:
                workStage = Stage.Expo;
                return true;
            default:
                workStage = default;
                return false;
        }
    }

    /// <summary>工序 → 主状态（Prep→Prep、Cook→Cook、Expo→Expo）。</summary>
    /// <exception cref="ArgumentOutOfRangeException">传入未定义的工序值（编程错误，不是业务失败）。</exception>
    public static WorkflowStage FromStage(Stage stage) => stage switch
    {
        Stage.Prep => WorkflowStage.Prep,
        Stage.Cook => WorkflowStage.Cook,
        Stage.Expo => WorkflowStage.Expo,
        _ => throw new ArgumentOutOfRangeException(nameof(stage), stage, "未定义的工序值。"),
    };

    /// <summary>
    /// 撤销回执 <c>Item.Undo.UndoStage</c> 的唯一取值规则：被撤销操作**实际到达的最后业务阶段**。
    /// </summary>
    /// <param name="stage">被撤销操作当时到达的主状态（<c>OperationLog.ToStage</c>）。</param>
    /// <remarks>
    /// <para>
    /// 回执字段按 <c>docs/Prd/schema/outbound.schema.json#/$defs/ItemUndo</c> 引用
    /// <c>common.schema.json#/$defs/Stage</c>，枚举<b>只有 Prep | Cook | Expo</b>。
    /// <b><c>Done</c> 不是可发阶段</b>：它是末段（Expo）划满后的终态，不是工序；
    /// 撤销 Done 行 = 撤销「传菜划满」那一手 → 回执阶段发最后业务阶段 <see cref="Stage.Expo"/>。
    /// 二态模式一步到位（…→Done）同理发 Expo。
    /// </para>
    /// <para>
    /// 返回值类型是 <see cref="Stage"/>（三值枚举），编译期就发不出 <c>Done</c> / <c>Pending</c> 这类越界值。
    /// </para>
    /// </remarks>
    public static Stage ToUndoReceiptStage(WorkflowStage stage) => stage switch
    {
        WorkflowStage.Prep => Stage.Prep,
        WorkflowStage.Cook => Stage.Cook,
        WorkflowStage.Expo => Stage.Expo,
        WorkflowStage.Done => Stage.Expo,
        // Pending（毫秒级瞬时态）/ Cancelled / Void / Closed（终态已被撤销门禁 StageGuards.CheckUndoStage 拦下）
        // 都不是「划单到达的业务阶段」；兜底按末段 Expo，保证 UndoStage 恒落在 schema 枚举内。
        _ => Stage.Expo,
    };

    /// <summary>
    /// 工序在系统序中的位置（Prep &lt; Cook &lt; Expo &lt; Done）：用于「只许向前」的推进判定。
    /// </summary>
    internal static int ForwardRank(WorkflowStage stage) => stage switch
    {
        WorkflowStage.Prep => 1,
        WorkflowStage.Cook => 2,
        WorkflowStage.Expo => 3,
        WorkflowStage.Done => 4,
        _ => 0,
    };
}
