namespace Kds.Core;

using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports;

/// <summary>
/// 阶段推进判定（设计 §2.5）。
/// </summary>
/// <remarks>
/// PRD D13 口径：一行 = 一个 POS <c>LineNo</c>，同品项多行不合并；该行 <c>RemainingQty</c> 归零才允许推进阶段。
/// </remarks>
public static class StageProgression
{
    /// <summary>
    /// 判断当前行是否已具备推进阶段的条件（int 重载，保留既有调用方，内部转 <see cref="decimal"/>）。
    /// </summary>
    /// <param name="remainingQty">该行的剩余数量（已按 LineNo 拆分的行粒度）。</param>
    public static bool CanAdvanceStage(int remainingQty) => CanAdvanceStage((decimal)remainingQty);

    /// <summary>判断当前行是否已具备推进阶段的条件（<c>QtyMath.IsZero</c>，不是 <c>== 0</c>）。</summary>
    /// <param name="remainingQty">该行的剩余数量。</param>
    public static bool CanAdvanceStage(decimal remainingQty) => QtyMath.IsZero(remainingQty);

    /// <summary>
    /// 该行本阶段是否已划完（D13：<c>RemainingQty = 0</c> 才推进；**不是** <c>CompletedQty == Qty</c>，含退份也成立）。
    /// </summary>
    public static bool IsStageComplete(decimal qty, decimal cancelledQty, decimal completedQty)
        => QtyMath.IsZero(QtyMath.Remaining(qty, cancelledQty, completedQty));

    /// <summary>
    /// 订单接入时解析「第一个有效阶段」：从 <see cref="StagePathSnapshot.First"/> 起找第一个有屏承接的工序
    /// （设计 §2.2 脚注 ①，可为 Cook/Expo，不是恒为 Prep）。
    /// </summary>
    /// <param name="path">下单快照的工序序列。</param>
    /// <param name="served">档口承接探针（内存拓扑，0 查库）。</param>
    /// <param name="matchedStationIds">该行档口反选命中的档口集合。</param>
    /// <returns>
    /// 命中工序的推进目标；全部无屏承接时 <see cref="StageAdvanceTarget.Stage"/> 为 <see langword="null"/>
    /// （该行直接进 Done，调用方记 <c>ROLE_NO_SCREEN</c>）。
    /// </returns>
    public static StageAdvanceTarget ResolveEntryStage(
        StagePathSnapshot path,
        IServedStageProbe served,
        IReadOnlySet<Guid> matchedStationIds)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(served);
        ArgumentNullException.ThrowIfNull(matchedStationIds);

        return ScanFrom(path.Stages, startIndex: 0, current: null, served, matchedStationIds);
    }

    /// <summary>
    /// 本阶段划完后的下一站（设计 §2.5「判定顺序」）：从 <paramref name="current"/> 之后按序找第一个
    /// 有屏承接的工序；找不到 → <see cref="StageAdvanceTarget.Stage"/> 为 <see langword="null"/>（进 Done）。
    /// </summary>
    /// <param name="current">当前工序。</param>
    /// <param name="path">下单快照的工序序列。</param>
    /// <param name="served">档口承接探针。</param>
    /// <param name="matchedStationIds">
    /// 该行档口反选命中的档口集合。设计 §2.5 的伪码用 <c>MatchedStationIds</c>，
    /// 但签名漏了该入参（探针只回答「某档口是否承接某工序」），这里补上，否则判定不可实现。
    /// </param>
    public static StageAdvanceTarget Advance(
        Stage current,
        StagePathSnapshot path,
        IServedStageProbe served,
        IReadOnlySet<Guid> matchedStationIds)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(served);
        ArgumentNullException.ThrowIfNull(matchedStationIds);

        var stages = path.Stages;
        var index = -1;
        for (var i = 0; i < stages.Count; i++)
        {
            if (stages[i] == current)
            {
                index = i;
                break;
            }
        }

        // 当前阶段不在快照 Path 内（配置漂移 / 历史数据）→ 视作已到末尾，不抛异常（铁律 E3）
        return index < 0
            ? new StageAdvanceTarget(stage: null)
            : ScanFrom(stages, index + 1, current, served, matchedStationIds);
    }

    /// <summary>
    /// 本阶段完成后的主状态（Done 或下一阶段）。无下一站 → <paramref name="fallbackDone"/>
    /// （默认 <see cref="WorkflowStage.Done"/>；二态模式同样落到 Done）。
    /// </summary>
    public static WorkflowStage ResolveStageAfterBump(
        StageAdvanceTarget target,
        WorkflowStage fallbackDone = WorkflowStage.Done)
        => target.Stage is { } nextStage ? WorkflowStageRules.FromStage(nextStage) : fallbackDone;

    /// <summary>
    /// 本阶段划完后的 <see cref="StageStatus"/>（设计 §2.3）：
    /// <c>RemainingQty = 0</c> → <see cref="StageStatus.Completed"/>；否则<b>不推进</b>，仍是
    /// <see cref="StageStatus.Doing"/>（部分划单不改阶段状态）。
    /// </summary>
    /// <param name="current">当前阶段状态（保留入参以便调用方读起来完整；判定只看剩余数量）。</param>
    /// <param name="remainingQtyAfterBump">本次划单后的剩余份数。</param>
    public static StageStatus ResolveStatusAfterBump(StageStatus current, decimal remainingQtyAfterBump)
        => QtyMath.IsZero(remainingQtyAfterBump) ? StageStatus.Completed : StageStatus.Doing;

    private static StageAdvanceTarget ScanFrom(
        IReadOnlyList<Stage> stages,
        int startIndex,
        Stage? current,
        IServedStageProbe served,
        IReadOnlySet<Guid> matchedStationIds)
    {
        // 越级口径（设计 §2.5 用例表 + PRD 03 §2.15.2）：SkippedStages = 系统序上被跨过的工序，
        // 既包括「Path 里没有的站」（Prep→Expo 记 Cook），也包括「Path 里有但无屏承接的站」。
        if (stages.Count == 0)
        {
            return new StageAdvanceTarget(stage: null);
        }

        var fromRank = current is { } fromStage
            ? RankOf(fromStage)
            : RankOf(stages[startIndex]) - 1;   // 接入：起点前一格（Path 首站之前的站不算跳过）

        for (var i = startIndex; i < stages.Count; i++)
        {
            var stage = stages[i];
            if (IsServedByAny(stage, served, matchedStationIds))
            {
                return new StageAdvanceTarget(stage, SkippedBetween(fromRank, RankOf(stage)));
            }
        }

        // 没有下一站 → 该行进 Done；current 之后的所有工序都算被跨过
        return new StageAdvanceTarget(stage: null, SkippedBetween(fromRank, DoneRank));
    }

    /// <summary>系统序里的 Done 位置（Prep 1 &lt; Cook 2 &lt; Expo 3 &lt; Done 4）。</summary>
    private const int DoneRank = 4;

    private static int RankOf(Stage stage) => WorkflowStageRules.ForwardRank(WorkflowStageRules.FromStage(stage));

    private static IReadOnlyList<Stage> SkippedBetween(int fromRankExclusive, int toRankExclusive)
    {
        List<Stage>? skipped = null;
        foreach (var stage in SystemOrder)
        {
            var rank = RankOf(stage);
            if (rank > fromRankExclusive && rank < toRankExclusive)
            {
                (skipped ??= []).Add(stage);
            }
        }

        return skipped ?? (IReadOnlyList<Stage>)[];
    }

    private static readonly Stage[] SystemOrder = [Stage.Prep, Stage.Cook, Stage.Expo];

    private static bool IsServedByAny(Stage stage, IServedStageProbe served, IReadOnlySet<Guid> matchedStationIds)
    {
        foreach (var stationId in matchedStationIds)
        {
            if (served.IsServed(stationId, stage))
            {
                return true;
            }
        }

        return false;
    }
}
