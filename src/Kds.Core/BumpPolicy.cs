namespace Kds.Core;

using Kds.Core.Domain;
using Kds.Core.Domain.Enums;

/// <summary>
/// 划单判定（设计 §5.2 / §5.3 / §5.4）：命令 + 快照 → 判定结果 + 写入计划。
/// </summary>
/// <remarks>
/// <para>
/// 落库即确认（02 §2.8）：本策略只回答「允不允许 + 要写什么」，
/// 真正的单条 <c>ExecuteUpdate</c> / 审计 / 回执 / 推送由 §5.6 七步写路径（Workflow）执行。
/// </para>
/// <para>
/// 九步校验顺序固定（**coder 不许自行调整**，顺序决定返回哪个错误码）：
/// ⓪ 幂等 → ① 权限 → ② 工序配置 → ③ 可见性 → ④ 行终态（含 Remaining=0 异常态）
/// → ⑤ 阶段匹配 → ⑥ 乐观锁 → ⑦ 份数与步长 → ⑧ 不超剩余 → ⑨ 称重不可分。
/// 设计表把幂等写在 §5.2 之外（B10），此处放在最前：重复投递必须原样返回「已处理」，
/// 不能因为快照已经变了而改报版本冲突（那会把幂等变成报错）。
/// </para>
/// <para>
/// 铁律 E3：业务失败一律返回 <see cref="ErrorCode"/>（<see cref="BumpDecision"/>），不抛异常。
/// Core 零 IO：时间一律取 <see cref="BumpContext.Now"/>，不读 <c>DateTimeOffset.Now</c>。
/// </para>
/// </remarks>
public static class BumpPolicy
{
    /// <summary>
    /// 三态/二态统一的划单判定入口：按 <see cref="BumpContext.EnableWorkflowState"/> 自动分流。
    /// </summary>
    /// <param name="command">划单命令。</param>
    /// <param name="line">行快照。</param>
    /// <param name="context">判定上下文（配置 + 内存拓扑 + now）。</param>
    public static BumpDecision DecideStageComplete(in BumpCommand command, in LineSnapshot line, in BumpContext context)
        => Decide(command, line, context, twoState: !context.EnableWorkflowState);

    /// <summary>
    /// 二态模式划单判定（<c>EnableWorkflowState = false</c>，D4「待出 / 已划单」）。
    /// </summary>
    /// <param name="command">划单命令（<see cref="BumpCommand.Stage"/> 必须为 <see langword="null"/>）。</param>
    /// <param name="line">行快照。</param>
    /// <param name="context">判定上下文。</param>
    /// <remarks>
    /// 本方法**不**再看配置开关（调用方已确认是二态屏）；误在三态屏调用会把工序校验跳过，
    /// 故三态屏请统一走 <see cref="DecideStageComplete"/>。
    /// </remarks>
    public static BumpDecision DecideTwoState(in BumpCommand command, in LineSnapshot line, in BumpContext context)
        => Decide(command, line, context, twoState: true);

    /// <summary>
    /// 整卡 / 批量划单判定（设计 §5.4，08 §10.5.4）：逐条独立乐观锁，**部分失败不回滚已成功行**。
    /// </summary>
    /// <param name="command">批量命令。</param>
    /// <param name="lines">已展开的行（整卡展开由 Workflow 用 <c>ICardIndex</c> 完成，Core 不查索引）。</param>
    /// <returns>批次结果；逐行成败 + 批次级错误码（无可划行 = <see cref="ErrorCode.NothingToBump"/>）。</returns>
    public static BatchBumpResult StageCompleteBatch(in BatchBumpCommand command, IReadOnlyList<BatchLine> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);

        if (command.Scope == BumpScope.Card && string.IsNullOrWhiteSpace(command.CardKey))
        {
            return new BatchBumpResult
            {
                BatchUid = command.ClientEventId,
                ErrorCode = ErrorCode.ValidationFailed,
                Results = [],
            };
        }

        if (command.Scope == BumpScope.Selection && command.Items.Count == 0)
        {
            return new BatchBumpResult
            {
                BatchUid = command.ClientEventId,
                ErrorCode = ErrorCode.ValidationFailed,
                Results = [],
            };
        }

        if (lines.Count == 0)
        {
            return new BatchBumpResult
            {
                BatchUid = command.ClientEventId,
                ErrorCode = ErrorCode.NothingToBump,
                Results = [],
            };
        }

        var results = new List<BatchItemResult>(lines.Count);
        foreach (var entry in lines)
        {
            var itemCommand = new BumpCommand(
                DetailId: entry.Item.DetailId,
                Stage: command.Stage,
                Qty: entry.Item.Qty,
                ExpectedVersion: entry.Item.ExpectedVersion,
                TerminalId: command.TerminalId,
                OperatorName: command.OperatorName,
                ClientEventId: command.ClientEventId,
                OccurredAt: command.OccurredAt);

            var decision = DecideStageComplete(itemCommand, entry.Line, entry.Context);
            results.Add(new BatchItemResult(
                DetailId: entry.Item.DetailId,
                Qty: entry.Item.Qty,
                Success: decision.IsAllowed,
                ErrorCode: decision.IsAllowed ? null : decision.ErrorCode,
                ErrorMessage: decision.Reason,
                Warnings: decision.IsAllowed && decision.Plan is { } plan
                    ? [.. plan.WarningCodes]
                    : []));
        }

        return new BatchBumpResult
        {
            BatchUid = command.ClientEventId,
            Results = results,
            ErrorCode = null,
        };
    }

    private static BumpDecision Decide(
        in BumpCommand command,
        in LineSnapshot line,
        in BumpContext context,
        bool twoState)
    {
        // ⓪ 幂等（B10）：同 ClientEventId 重投 → DUPLICATE_EVENT，不生成任何写计划
        if (context.ProcessedClientEventIds is { } processed && processed.Contains(command.ClientEventId))
        {
            return BumpDecision.Duplicate();
        }

        // ① 终端可划单（§5.2 第 1 步）
        if (!context.EnableOperate)
        {
            return BumpDecision.Reject(ErrorCode.TerminalNotAllowed);
        }

        // ② 工序配置合法性（§5.2 第 2 步）：二态不许带工序，三态必须带工序
        if (twoState)
        {
            if (command.Stage is not null)
            {
                return BumpDecision.Reject(ErrorCode.WorkflowDisabled, "TwoStateWithStage");
            }
        }
        else if (command.Stage is null)
        {
            return BumpDecision.Reject(ErrorCode.ValidationFailed, "MissingStage");
        }

        // ③ 工序可见性（§5.2 第 3 步）：必须在「行状态」之前，顺序即契约
        if (!twoState && !context.VisibleStages.Contains(command.Stage!.Value))
        {
            return BumpDecision.Reject(ErrorCode.StageNotVisible);
        }

        // ④ 行终态（§5.2 第 4 步）：Done / Cancelled / Void / Closed 一律不接受划单
        var requestedStage = twoState ? null : command.Stage;
        if (WorkflowStageRules.IsTerminal(line.WorkflowStage))
        {
            // 复用状态机守卫的终态映射，错误码只留一处口径
            var terminal = StageGuards.CheckStageComplete(
                currentStage: line.WorkflowStage,
                requestedStage: requestedStage,
                enableWorkflowState: !twoState);
            return BumpDecision.Reject(terminal.ErrorCode, terminal.Reason);
        }

        // ④b 已无可划份数（异常态：Remaining == 0 但阶段没推进 / 整行被退）
        //     属「行终态」一族，故在阶段匹配之前判（§5.2 第 4 步先于第 5 步）
        if (QtyMath.IsZero(line.RemainingQty))
        {
            return QtyMath.IsZero(QtyMath.Remaining(line.Qty, line.CancelledQty, 0m))
                ? BumpDecision.Reject(ErrorCode.DetailCancelled, "CancelledQtyCoversLine")
                : BumpDecision.Reject(ErrorCode.DetailAlreadyCompleted, "RemainingZero");
        }

        // ⑤ 阶段匹配（§5.2 第 5 步）
        var guard = StageGuards.CheckStageComplete(
            currentStage: line.WorkflowStage,
            requestedStage: requestedStage,
            enableWorkflowState: !twoState);
        if (!guard.IsAllowed)
        {
            return BumpDecision.Reject(guard.ErrorCode, guard.Reason);
        }

        // ⑥ 乐观锁（§5.2 第 6 步）：必须在份数校验之前——快照过期时数量结论无意义
        if (command.ExpectedVersion != line.Version)
        {
            return BumpDecision.Reject(ErrorCode.VersionConflict);
        }

        // ⑦ 份数（§5.2 第 7 步）
        if (!QtyMath.IsPositive(command.Qty))
        {
            return BumpDecision.Reject(ErrorCode.ValidationFailed, "QtyNotPositive");
        }

        if (line.QtyStepSnapshot > 0m && !QtyMath.IsMultipleOf(command.Qty, line.QtyStepSnapshot))
        {
            return BumpDecision.Reject(ErrorCode.QtyStepMismatch);
        }

        // ⑧ 不得超剩余（§5.2 第 8 步）
        if (QtyMath.IsPositive(command.Qty - line.RemainingQty))
        {
            return BumpDecision.Reject(ErrorCode.QtyExceedsRemaining);
        }

        // ⑨ 称重菜不可分份（§5.2 第 9 步）：允许整行一次划完
        if (context.SaleMode == SaleMode.ByWeight && !IsSameQty(command.Qty, line.RemainingQty))
        {
            return BumpDecision.Reject(ErrorCode.WeighedItemNotSplittable);
        }

        var remainingAfter = QtyMath.Normalize(line.RemainingQty - command.Qty);

        // 部分划单（§5.3）：阶段不变、状态 Doing、不推进、不推送
        if (!QtyMath.IsZero(remainingAfter))
        {
            return BumpDecision.Allow(new LineTransitionPlan
            {
                FromStage = line.WorkflowStage,
                ToStage = line.WorkflowStage,
                ToStatus = StageStatus.Doing,
                Qty = command.Qty,
                RemainingQtyAfter = remainingAfter,
                Advances = false,
                NextStage = null,
                SkippedStages = [],
            });
        }

        // 本阶段划完：算推进目标（二态直接落 Done）
        StageAdvanceTarget? target = null;
        WorkflowStage toStage;
        StageStatus toStatus;
        IReadOnlyList<string> warningCodes = [];

        if (twoState)
        {
            toStage = WorkflowStage.Done;
            toStatus = StageStatus.Completed;
        }
        else
        {
            // 守卫已保证 WorkflowStage ∈ {Prep, Cook, Expo}；仍留兜底，绝不臆造默认工序
            if (!WorkflowStageRules.TryGetStage(line.WorkflowStage, out var currentStage))
            {
                return BumpDecision.Reject(ErrorCode.StageMismatch, "NotAnActiveStage");
            }

            var advance = StageProgression.Advance(
                currentStage,
                context.Path,
                context.Served,
                context.MatchedStationIds);

            target = advance;
            toStage = StageProgression.ResolveStageAfterBump(advance);
            toStatus = advance.HasTarget ? StageStatus.Waiting : StageStatus.Completed;

            // 有痕降级判据（设计 stage-no-station-degradation §3 D1，写死不许扩写）：
            // 三态 ∧ 本笔整行划满（此处已是划满分支，RemainingQtyAfter == 0）∧ 命中档口集合为空。
            // **不是** advance.Stage == null（那是 ROLE_NO_SCREEN 合法跳过，不得带码）。
            if (context.EnableWorkflowState && context.MatchedStationIds.Count == 0)
            {
                warningCodes = [StageWarningCodes.StageNoStation];
            }
        }

        var (producedAt, producedSeconds, isTimeout, timeoutSeconds) = ResolveProducedSnapshot(line, context, toStage);

        return BumpDecision.Allow(new LineTransitionPlan
        {
            FromStage = line.WorkflowStage,
            ToStage = toStage,
            ToStatus = toStatus,
            Qty = command.Qty,
            RemainingQtyAfter = remainingAfter,
            Advances = target?.HasTarget ?? false,
            NextStage = target?.Stage,
            SkippedStages = target?.Skipped ?? [],
            ProducedAt = producedAt,
            ProducedSeconds = producedSeconds,
            IsTimeout = isTimeout,
            TimeoutSeconds = timeoutSeconds,
            SendsOrderDone = !twoState && toStage == WorkflowStage.Done,
            WarningCodes = warningCodes,
        });
    }

    /// <summary>
    /// <c>ProducedAt</c> 四件套（§5.2 脚注，最易错）：只在「进入待传菜那一刻」写——
    /// 即本阶段完成且目标状态是 Expo / Done，且此前没写过；部分划单不写。
    /// </summary>
    private static (DateTimeOffset? ProducedAt, int? ProducedSeconds, bool? IsTimeout, int? TimeoutSeconds)
        ResolveProducedSnapshot(in LineSnapshot line, in BumpContext context, WorkflowStage toStage)
    {
        if (toStage is not (WorkflowStage.Expo or WorkflowStage.Done) || line.ProducedAt is not null)
        {
            return (null, null, null, null);
        }

        var producedAt = context.Now;
        var origin = line.LastFireAt ?? context.OrderCreateTime;
        if (origin is not { } start)
        {
            // 两个起算点都没有（异常数据）：只写 ProducedAt，不臆造耗时与超时结论
            return (producedAt, null, null, null);
        }

        var producedSeconds = (int)Math.Round((producedAt - start).TotalSeconds, MidpointRounding.AwayFromZero);
        var timeout = producedSeconds > line.TotalTimeoutSeconds;

        return (producedAt, producedSeconds, timeout, timeout ? Math.Max(0, producedSeconds - line.TotalTimeoutSeconds) : null);
    }

    private static bool IsSameQty(decimal left, decimal right) => Math.Abs(left - right) <= QtyMath.Tolerance;
}
