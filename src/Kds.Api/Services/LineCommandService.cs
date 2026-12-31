namespace Kds.Api.Services;

using System.Text.Json;
using Kds.Api.Contracts;
using Kds.Api.Outbox;
using Kds.Api.Realtime;
using Kds.Api.Reporting;
using Kds.Api.Snapshot;
using Kds.Core;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Core.Engine;
using Kds.Core.Reference;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// 划单 / 撤单命令服务：**判定（Core 策略，0 查库）→ 七步写路径的落库部分 → 更新内存投影 → 推送 + 回执**。
/// </summary>
/// <remarks>
/// <para>
/// 判定一律交给 <see cref="BumpPolicy"/> / <see cref="UndoPolicy"/>：本类不重算任何业务口径，
/// 只负责「判定结果 → 单条条件 UPDATE（乐观锁）→ 审计行 → Outbox 回执 → 投影替换 → 推送」。
/// </para>
/// <para>
/// 写路径按设计 §5.6 的 ②–④：<c>OrderDetail</c> 单条 <c>ExecuteUpdate</c>（<c>Version</c> 守卫）、
/// <c>OrderDetailStageLog</c>（阶段完成时 1 行）、<c>OperationLog</c>（1 行，含 <c>ClientEventId</c> 幂等键）、
/// <c>OutboxMessage</c>（POS 回执，与业务写**同一事务**，PRD 08 §10.4 可靠性要求①）。
/// 推送（SignalR）在提交之后走内存投影，失败不影响已提交的业务（连不上的屏靠 <c>Poll</c> 兜底）。
/// </para>
/// <para>所有业务失败都返回错误码（E3），不抛异常；只有真正的程序错误才冒泡到端点的兜底。</para>
/// </remarks>
public sealed class LineCommandService(
    MasterSnapshot snapshot,
    KdsDbContext db,
    RevisionJournal journal,
    TerminalSyncService sync,
    CallService callService,
    ILogger<LineCommandService> logger,
    ReportDirtyTracker dirtyTracker)
{
    private const string ActionStageComplete = "StageComplete";
    private const string ActionStageUndo = "StageUndo";
    private const string ResultSuccess = "Success";

    /// <summary>划单（<c>POST /api/Terminal/{terminalId}/Bump</c>）：落库即确认，无接单步骤（D5）。</summary>
    /// <param name="terminalId">终端 <c>Uid</c>。</param>
    /// <param name="request">划单请求。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<BumpResponse>> BumpAsync(
        Guid terminalId,
        BumpRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!snapshot.TryGetTerminal(terminalId, out var terminal))
        {
            return ApiOutcome<BumpResponse>.Fail(ErrorCode.Unauthorized, "TerminalNotFound");
        }

        if (!terminal.IsEnabled)
        {
            return ApiOutcome<BumpResponse>.Fail(ErrorCode.TerminalDisabled);
        }

        if (!snapshot.TryGetLine(request.DetailId, out var line))
        {
            return ApiOutcome<BumpResponse>.Fail(ErrorCode.DetailNotFound);
        }

        var stageError = ParseStage(request.Stage, out var stage);
        if (stageError is not null)
        {
            return ApiOutcome<BumpResponse>.Fail(stageError);
        }

        var clientEventId = request.ClientEventId ?? Guid.NewGuid();
        var occurredAt = TruncateToSeconds(request.OccurredAt ?? now);

        // 幂等：重复投递必须原样返回「已处理」，不能因为快照已变而改报版本冲突（B10）
        var alreadyProcessed = await db.OperationLogs
            .AnyAsync(x => x.ClientEventId == clientEventId, cancellationToken)
            .ConfigureAwait(false);

        var store = snapshot.Store;
        var command = new BumpCommand(
            DetailId: request.DetailId,
            Stage: stage,
            Qty: request.Qty ?? line.Line.RemainingQty,
            ExpectedVersion: request.Version,
            TerminalId: terminalId,
            OperatorName: request.OperatorName,
            ClientEventId: clientEventId,
            OccurredAt: occurredAt);

        var context = new BumpContext
        {
            EnableOperate = terminal.EnableOperate,
            EnableWorkflowState = store.EnableWorkflowState,
            FlowMode = store.FlowMode,
            VisibleStages = terminal.VisibleStages,
            Path = StagePathParser.Normalize(line.Line.StagePathSnapshot),
            MatchedStationIds = line.MatchedStationIds,
            Served = snapshot,
            SaleMode = line.SaleMode,
            OrderCreateTime = line.OrderCreateTime,
            Now = now,
            ProcessedClientEventIds = alreadyProcessed ? new HashSet<Guid> { clientEventId } : null,
        };

        var decision = BumpPolicy.DecideStageComplete(command, line.Line, context);
        if (!decision.IsAllowed)
        {
            if (decision.IsDuplicate)
            {
                // 200 + DUPLICATE_EVENT：幂等命中不是失败
                snapshot.MarkProcessed(clientEventId);
                return ApiOutcome<BumpResponse>.Ok(new BumpResponse(
                    ErrorCode.DuplicateEvent.ToWireName(),
                    line.DetailId,
                    Guid.Empty,
                    command.Qty,
                    line.Line.RemainingQty,
                    line.Line.Version,
                    line.Line.WorkflowStage.ToString(),
                    line.Line.WorkflowStage.ToString(),
                    line.Line.StageStatus.ToString(),
                    IsFullComplete: false,
                    Advances: false,
                    NextStage: null,
                    snapshot.Revision,
                    now,
                    Warnings: []));
            }

            return ApiOutcome<BumpResponse>.Fail(ApiError.From(decision.ErrorCode, decision.Reason));
        }

        var plan = decision.Plan!;
        var operationUid = Guid.NewGuid();
        var writeOutcome = await ApplyBumpAsync(
                terminalId,
                line,
                plan,
                request,
                command,
                operationUid,
                occurredAt,
                now,
                cancellationToken)
            .ConfigureAwait(false);

        if (writeOutcome is not null)
        {
            return ApiOutcome<BumpResponse>.Fail(writeOutcome);
        }

        // 提交后更新内存投影（设计 §5.6 第 ⑦ 步）：先入 Revision 环缓冲再推送，
        // 两条通道（推送 / Poll）拿到的增量来自同一份变更记录
        var updatedLine = ApplyBumpToSnapshot(line, plan, now);
        var revision = journal.Record(line, updatedLine, KdsHub.ActionLineCompleted, now, snapshot.UpdateLine);
        snapshot.MarkProcessed(clientEventId);

        await PublishAsync(
                new RevisionEntry(revision, RevisionChangeKind.Upsert, line, updatedLine, KdsHub.ActionLineCompleted, now),
                now)
            .ConfigureAwait(false);

        // 自动叫号钩子（voice-call §5.2）：提交 + 快照更新 + 推送之后；内部全 catch 只记 Warning，绝不影响划单返回
        await RunAutoAllExpoHookAsync(terminalId, line, plan, request.OperatorName, now, cancellationToken)
            .ConfigureAwait(false);

        return ApiOutcome<BumpResponse>.Ok(new BumpResponse(
            ErrorCode.Ok.ToWireName(),
            updatedLine.DetailId,
            operationUid,
            plan.Qty,
            plan.RemainingQtyAfter,
            updatedLine.Line.Version,
            plan.FromStage.ToString(),
            plan.ToStage.ToString(),
            plan.ToStatus.ToString(),
            plan.IsFullComplete,
            plan.Advances,
            plan.NextStage?.ToString(),
            revision,
            now,
            [.. plan.WarningCodes]));
    }

    /// <summary>撤单（<c>POST /api/Terminal/{terminalId}/Undo</c>）：四条判定全部满足才允许，时间窗默认 120s。</summary>
    /// <param name="terminalId">终端 <c>Uid</c>。</param>
    /// <param name="request">撤销请求。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<UndoResponse>> UndoAsync(
        Guid terminalId,
        UndoRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!snapshot.TryGetTerminal(terminalId, out var terminal))
        {
            return ApiOutcome<UndoResponse>.Fail(ErrorCode.Unauthorized, "TerminalNotFound");
        }

        if (!terminal.IsEnabled)
        {
            return ApiOutcome<UndoResponse>.Fail(ErrorCode.TerminalDisabled);
        }

        var operation = await db.OperationLogs
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Uid == request.OperationUid, cancellationToken)
            .ConfigureAwait(false);

        if (operation is null || operation.DetailId is not { } detailId)
        {
            return ApiOutcome<UndoResponse>.Fail(ErrorCode.DetailNotFound, "OperationNotFound");
        }

        if (!snapshot.TryGetLine(detailId, out var line))
        {
            return ApiOutcome<UndoResponse>.Fail(ErrorCode.DetailNotFound, "LineNotInSnapshot");
        }

        var occurredAt = TruncateToSeconds(request.OccurredAt ?? now);
        var command = new UndoCommand(
            OperationUid: request.OperationUid,
            TerminalId: terminalId,
            OperatorName: request.OperatorName,
            ExpectedVersion: request.Version,
            ClientEventId: request.ClientEventId ?? Guid.NewGuid(),
            OccurredAt: occurredAt);

        var decision = UndoPolicy.Decide(
            command,
            ToSnapshot(operation),
            line.Line,
            snapshot.Store.ToUndoOptions(),
            now);

        if (!decision.IsAllowed)
        {
            return ApiOutcome<UndoResponse>.Fail(ApiError.From(decision.ErrorCode, decision.Reason));
        }

        var writeOutcome = await ApplyUndoAsync(request, operation, line, now, cancellationToken).ConfigureAwait(false);
        if (writeOutcome is not null)
        {
            return ApiOutcome<UndoResponse>.Fail(writeOutcome);
        }

        var updatedLine = ApplyUndoToSnapshot(line, operation, now);
        var revision = journal.Record(line, updatedLine, KdsHub.ActionLineReverted, now, snapshot.UpdateLine);

        await PublishAsync(
                new RevisionEntry(revision, RevisionChangeKind.Upsert, line, updatedLine, KdsHub.ActionLineReverted, now),
                now)
            .ConfigureAwait(false);

        return ApiOutcome<UndoResponse>.Ok(new UndoResponse(
            ErrorCode.Ok.ToWireName(),
            updatedLine.DetailId,
            request.OperationUid,
            updatedLine.Line.WorkflowStage.ToString(),
            updatedLine.Line.StageStatus.ToString(),
            updatedLine.Line.CompletedQty,
            updatedLine.Line.RemainingQty,
            updatedLine.Line.Version,
            revision,
            now));
    }

    /// <summary>
    /// 自动叫号钩子（设计 <c>docs/Design/voice-call.md</c> §5.2）：把本次划单的
    /// <c>plan.FromStage → plan.ToStage</c> 交给 <see cref="CallService.TryAutoAllExpoAsync"/>；
    /// 后者内部已全 catch，这里再兜一层 —— 钩子任何异常只记 Warning，**绝不改变划单返回**。
    /// </summary>
    private async Task RunAutoAllExpoHookAsync(
        Guid terminalId,
        LineState line,
        LineTransitionPlan plan,
        string? operatorName,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        try
        {
            await callService.TryAutoAllExpoAsync(
                    line.Line.OrderId,
                    line.Line.TableId,
                    plan.FromStage,
                    plan.ToStage,
                    terminalId,
                    operatorName,
                    now,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "自动叫号钩子异常（不影响划单返回）：detailId={DetailId} from={FromStage} to={ToStage}",
                line.DetailId,
                plan.FromStage,
                plan.ToStage);
        }
    }

    /// <summary>
    /// 增量推送到能看到这一行的屏；推送失败只记日志，**不影响已提交的写操作**。
    /// </summary>
    private async Task PublishAsync(RevisionEntry entry, DateTimeOffset now)
    {
        try
        {
            await sync.PublishAsync(entry, now).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "增量推送失败（该屏将靠 Poll 兜底）：revision={Revision} detailId={DetailId}",
                entry.Revision,
                entry.DetailId);
        }
    }

    private async Task<ApiError?> ApplyBumpAsync(
        Guid terminalId,
        LineState line,
        LineTransitionPlan plan,
        BumpRequest request,
        BumpCommand command,
        Guid operationUid,
        DateTimeOffset occurredAt,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var expectedVersion = request.Version;
        // 口径 A：CompletedQty = 当前阶段已划单份数（推进下一阶段归零）
        var completedQty = CompletedQtyAfterBump(line.Line, plan);
        var writtenAt = TruncateToSeconds(now);
        var toStage = plan.ToStage;
        var toStatus = plan.ToStatus;
        var fromStage = plan.FromStage;
        var producedAt = plan.ProducedAt;
        var producedSeconds = plan.ProducedSeconds;
        var isTimeout = plan.IsTimeout;
        var timeoutSeconds = plan.TimeoutSeconds;
        var stageCompleteTime = plan.WritesStageCompleteTime ? writtenAt : (DateTimeOffset?)null;
        var stageElapsedSeconds = plan.WritesStageCompleteTime && line.StageBeginTime is { } begin
            ? (int)Math.Max(0, Math.Round((now - begin).TotalSeconds, MidpointRounding.AwayFromZero))
            : (int?)null;
        var stageBeginTime = plan.Advances ? writtenAt : (DateTimeOffset?)null;
        var lastBumpStage = WorkflowStageRules.TryGetStage(fromStage, out var fromWorkStage)
            ? fromWorkStage
            : (Stage?)null;
        var skippedStages = plan.WritesSkippedStages
            ? string.Join(',', plan.SkippedStages.Select(stage => stage.ToString()))
            : null;
        var advancesToNextStation = plan.Advances;
        var nextStationId = ResolveNextStation(line, plan);
        // 清零挂点（设计 archive-businessday-logs §9.1）：划单进入终态 Done（或 Void）→ 跨日标记清零
        var clearsCrossDay = toStage is WorkflowStage.Done or WorkflowStage.Void;

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var affected = await db.OrderDetails
            .Where(detail => detail.DetailId == line.DetailId && detail.Version == expectedVersion)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(detail => detail.CompletedQty, _ => completedQty)
                    .SetProperty(detail => detail.WorkflowStage, _ => toStage)
                    .SetProperty(detail => detail.StageStatus, _ => toStatus)
                    .SetProperty(detail => detail.Version, _ => expectedVersion + 1)
                    .SetProperty(detail => detail.StatusUpdatedAt, _ => writtenAt)
                    .SetProperty(detail => detail.UpdatedAt, _ => writtenAt)
                    .SetProperty(detail => detail.UpdatedBy, _ => request.OperatorName)
                    .SetProperty(detail => detail.LastBumpStage, _ => lastBumpStage)
                    .SetProperty(detail => detail.LastBumpTerminalId, _ => terminalId)
                    .SetProperty(detail => detail.LastBumpOperator, _ => request.OperatorName)
                    .SetProperty(detail => detail.LastBumpAt, _ => occurredAt)
                    .SetProperty(detail => detail.ProducedAt, detail => producedAt ?? detail.ProducedAt)
                    .SetProperty(detail => detail.ProducedSeconds, detail => producedSeconds ?? detail.ProducedSeconds)
                    .SetProperty(detail => detail.IsTimeout, detail => isTimeout ?? detail.IsTimeout)
                    .SetProperty(detail => detail.TimeoutSeconds, detail => timeoutSeconds ?? detail.TimeoutSeconds)
                    .SetProperty(detail => detail.StageCompleteTime, detail => stageCompleteTime ?? detail.StageCompleteTime)
                    .SetProperty(detail => detail.StageElapsedSeconds, detail => stageElapsedSeconds ?? detail.StageElapsedSeconds)
                    .SetProperty(detail => detail.StageBeginTime, detail => stageBeginTime ?? detail.StageBeginTime)
                    .SetProperty(detail => detail.SkippedStages, detail => skippedStages ?? detail.SkippedStages)
                    // 清零挂点（设计 §9.1）：进入终态 Done/Void 时清 IsCrossDay/CrossDayDays；未终态保留原值
                    .SetProperty(detail => detail.IsCrossDay, detail => clearsCrossDay ? false : detail.IsCrossDay)
                    .SetProperty(detail => detail.CrossDayDays, detail => clearsCrossDay ? 0 : detail.CrossDayDays)
                    // 档口只在推进到下一站时重算（BumpContracts：进入下一站才重算）；部分划单保留原值
                    .SetProperty(detail => detail.CurrentStationId, detail => advancesToNextStation ? nextStationId : detail.CurrentStationId),
                cancellationToken)
            .ConfigureAwait(false);

        if (affected == 0)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return ApiError.From(await ClassifyWriteFailureAsync(line.DetailId, expectedVersion, cancellationToken).ConfigureAwait(false));
        }

        if (plan.IsFullComplete)
        {
            await AppendStageLogAsync(line, writtenAt, request.OperatorName, cancellationToken).ConfigureAwait(false);
        }

        // POS 回执与业务写同事务落 Outbox（PRD 08 §10.4 ①：先落库再发送，保证不丢）
        var posOrderNo = await ResolvePosOrderNoAsync(line.Line.OrderId, cancellationToken).ConfigureAwait(false);
        db.OutboxMessages.Add(PosReceipts.ItemComplete(
            snapshot.Store.StoreId,
            terminalId,
            line.Line,
            posOrderNo,
            fromStage.ToString(),
            plan.Qty,
            plan.RemainingQtyAfter,
            plan.IsFullComplete,
            plan.Advances ? nextStationId : line.Line.CurrentStationId,
            occurredAt,
            stageElapsedSeconds,
            plan.WritesSkippedStages ? [.. plan.SkippedStages.Select(stage => stage.ToString())] : [],
            operationUid,
            writtenAt));

        // 整单完成回执（Order.Done）：本行落到终态且是该订单最后一条非终态明细时同事务入队
        await EnqueueOrderDoneAsync(line, plan, posOrderNo, occurredAt, writtenAt, cancellationToken)
            .ConfigureAwait(false);

        db.OperationLogs.Add(new OperationLog
        {
            Uid = operationUid,
            StoreId = snapshot.Store.StoreId,
            TerminalId = terminalId,
            OperatorName = request.OperatorName,
            Action = ActionStageComplete,
            OrderId = line.Line.OrderId,
            DetailId = line.DetailId,
            Stage = fromStage,
            FromStage = fromStage,
            ToStage = toStage,
            FromStatus = line.Line.StageStatus.ToString(),
            ToStatus = toStatus.ToString(),
            Qty = plan.Qty,
            VersionAt = expectedVersion,
            IsUndoable = true,
            ClientEventId = command.ClientEventId,
            BeforeState = SerializeState(line.Line),
            AfterState = SerializeState(line.Line with
            {
                CompletedQty = completedQty,
                WorkflowStage = toStage,
                StageStatus = toStatus,
                Version = expectedVersion + 1,
            }),
            Result = ResultSuccess,
            // 有痕降级（设计 stage-no-station-degradation §4.5 写点 A）：Result 仍 Success、Remark 仍不写、SkippedStages 不动；
            // 无告警码 = NULL（不是空串）。
            WarningCodes = StageWarningCodes.ToColumnValue(plan.WarningCodes),
            BusinessDate = BusinessDateOf(occurredAt),
            OccurredAt = occurredAt,
            CreatedAt = writtenAt,
        });

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        if (plan.WarningCodes.Contains(StageWarningCodes.StageNoStation, StringComparer.Ordinal))
        {
            // 运维可查：一条 Error 日志（含 DetailId/OrderId/DishName/MatchedStations=0/SkippedStages）
            logger.LogError(
                "STAGE_NO_STATION 无档口降级完成：detailId={DetailId} orderId={OrderId} dishName={DishName} matchedStations={MatchedStations} skippedStages={SkippedStages}",
                line.Line.DetailId,
                line.Line.OrderId,
                line.Merge.MergeBaseName,
                0,
                skippedStages ?? string.Empty);
        }

        // 报表 L3 脏日挂点（设计 §4.5，只登记不改业务）：划单（含跨日行）提交后按 detail.BusinessDate 登记脏日（当日忽略）。
        await MarkDetailDirtyAsync(line.DetailId, now, cancellationToken).ConfigureAwait(false);

        return null;
    }

    private async Task<ApiError?> ApplyUndoAsync(
        UndoRequest request,
        OperationLog operation,
        LineState line,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var writtenAt = TruncateToSeconds(now);
        var qty = operation.Qty ?? 0m;
        var restoredStage = operation.FromStage ?? line.Line.WorkflowStage;
        var restoredStatus = ParseStatus(operation.FromStatus) ?? StageStatus.Waiting;
        var completedQty = CompletedQtyAfterUndo(line.Line, operation);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var affected = await db.OrderDetails
            .Where(detail => detail.DetailId == line.DetailId && detail.Version == request.Version)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(detail => detail.CompletedQty, _ => completedQty)
                    .SetProperty(detail => detail.WorkflowStage, _ => restoredStage)
                    .SetProperty(detail => detail.StageStatus, _ => restoredStatus)
                    .SetProperty(detail => detail.Version, _ => request.Version + 1)
                    .SetProperty(detail => detail.StatusUpdatedAt, _ => writtenAt)
                    .SetProperty(detail => detail.UpdatedAt, _ => writtenAt)
                    .SetProperty(detail => detail.UpdatedBy, _ => request.OperatorName)
                    // B19 幽灵超时：撤销制作完成必须把四件套清空
                    .SetProperty(detail => detail.ProducedAt, _ => (DateTimeOffset?)null)
                    .SetProperty(detail => detail.ProducedSeconds, _ => (int?)null)
                    .SetProperty(detail => detail.IsTimeout, _ => false)
                    .SetProperty(detail => detail.TimeoutSeconds, _ => (int?)null)
                    // B20 越级撤销：SkippedStages 一并清空
                    .SetProperty(detail => detail.SkippedStages, _ => (string?)null),
                cancellationToken)
            .ConfigureAwait(false);

        if (affected == 0)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return ApiError.From(await ClassifyWriteFailureAsync(line.DetailId, request.Version, cancellationToken).ConfigureAwait(false));
        }

        var revertedAt = writtenAt;
        var revertedBy = request.OperatorName;
        await db.OperationLogs
            .Where(log => log.Uid == request.OperationUid)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(log => log.RevertedAt, _ => revertedAt)
                    .SetProperty(log => log.RevertedBy, _ => revertedBy)
                    .SetProperty(log => log.IsUndoable, _ => false),
                cancellationToken)
            .ConfigureAwait(false);

        // 撤销回执（Item.Undo）同事务落 Outbox：POS 要把这道菜的出餐状态退回一格（PRD 08 §10.4）
        // UndoStage 必须落在 common.schema.json#/$defs/Stage（Prep|Cook|Expo）——Done 不是可发阶段：
        // 撤销「已划满(Done)」的行发最后业务阶段 Expo，映射只此一处（WorkflowStageRules.ToUndoReceiptStage）。
        db.OutboxMessages.Add(PosReceipts.ItemUndo(
            snapshot.Store.StoreId,
            line.Line,
            await ResolvePosOrderNoAsync(line.Line.OrderId, cancellationToken).ConfigureAwait(false),
            WorkflowStageRules.ToUndoReceiptStage(operation.ToStage ?? operation.Stage ?? restoredStage).ToString(),
            restoredStage.ToString(),
            qty,
            request.OperationUid,
            TruncateToSeconds(request.OccurredAt ?? now),
            writtenAt));

        // 撤销也是一条操作记录（审计完整：谁在什么时候撤了哪一条）
        db.OperationLogs.Add(new OperationLog
        {
            Uid = Guid.NewGuid(),
            StoreId = snapshot.Store.StoreId,
            TerminalId = operation.TerminalId,
            OperatorName = request.OperatorName,
            Action = ActionStageUndo,
            OrderId = operation.OrderId,
            DetailId = line.DetailId,
            Stage = operation.ToStage,
            FromStage = operation.ToStage,
            ToStage = restoredStage,
            FromStatus = operation.ToStatus,
            ToStatus = restoredStatus.ToString(),
            Qty = qty,
            VersionAt = request.Version,
            IsUndoable = false,
            RedoOfOperationUid = null,
            ClientEventId = request.ClientEventId,
            Result = ResultSuccess,
            BusinessDate = BusinessDateOf(writtenAt),
            OccurredAt = TruncateToSeconds(request.OccurredAt ?? now),
            CreatedAt = writtenAt,
        });

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        // 报表 L3 脏日挂点（设计 §4.5，只登记不改业务）：撤销（含跨日行）提交后按 detail.BusinessDate 登记脏日（当日忽略）。
        await MarkDetailDirtyAsync(line.DetailId, now, cancellationToken).ConfigureAwait(false);

        return null;
    }

    /// <summary>提交后的投影更新：划单（部分划单不推进、整段划完推进到下一站）。</summary>
    private LineState ApplyBumpToSnapshot(LineState line, LineTransitionPlan plan, DateTimeOffset now)
    {
        var updated = line.Line with
        {
            CompletedQty = CompletedQtyAfterBump(line.Line, plan),
            WorkflowStage = plan.ToStage,
            StageStatus = plan.ToStatus,
            Version = line.Line.Version + 1,
            ProducedAt = plan.ProducedAt ?? line.Line.ProducedAt,
            ProducedSeconds = plan.ProducedSeconds ?? line.Line.ProducedSeconds,
            // 与写路径同口径：只有推进到下一站才重算档口
            CurrentStationId = plan.Advances ? ResolveNextStation(line, plan) : line.Line.CurrentStationId,
        };

        return RefreshTimeout(line with { Line = updated }, now);
    }

    /// <summary>提交后的投影更新：撤销回原阶段，并清空超时定格（B19）。</summary>
    private LineState ApplyUndoToSnapshot(LineState line, OperationLog operation, DateTimeOffset now)
    {
        var restoredStage = operation.FromStage ?? line.Line.WorkflowStage;
        var restoredStatus = ParseStatus(operation.FromStatus) ?? StageStatus.Waiting;

        var updated = line.Line with
        {
            CompletedQty = CompletedQtyAfterUndo(line.Line, operation),
            WorkflowStage = restoredStage,
            StageStatus = restoredStatus,
            Version = line.Line.Version + 1,
            ProducedAt = null,
            ProducedSeconds = null,
        };

        return RefreshTimeout(line with { Line = updated }, now);
    }

    /// <summary>
    /// 口径 A：划单后的 <c>CompletedQty</c>（= 当前阶段已划单份数）。
    /// </summary>
    /// <remarks>
    /// 推进到下一阶段归零（新阶段进度从 0 起）；未推进的三种情形都累加——部分划单、
    /// 三态最后一站落 <c>Done</c>、二态落 <c>Done</c>（此时 <c>CompletedQty + Qty = Qty - CancelledQty</c>，终态定格）。
    /// DB 写路径与快照写路径共用本函数，两处绝不分叉。
    /// </remarks>
    private static decimal CompletedQtyAfterBump(LineSnapshot line, LineTransitionPlan plan) =>
        plan.Advances
            ? 0m
            : QtyMath.Normalize(line.CompletedQty + plan.Qty);

    /// <summary>
    /// 口径 A：撤销后的 <c>CompletedQty</c>（= 当前阶段已划单份数）。
    /// </summary>
    /// <remarks>
    /// 「整段完成」那笔被撤（推进到下一阶段 <c>ToStage != FromStage</c> / 落 <c>Done</c> / 二态 Done）：
    /// 恢复为 <c>Qty - CancelledQty - 本次份数</c>，保留推进前的部分进度；
    /// 部分划单那笔被撤：回扣本次份数。结果下限 0。DB 写路径与快照写路径共用本函数。
    /// </remarks>
    private static decimal CompletedQtyAfterUndo(LineSnapshot line, OperationLog operation)
    {
        var qty = operation.Qty ?? 0m;

        // 推进那一笔的 ToStatus 是 Waiting（HasTarget=true），落 Done 才是 Completed：
        // 「整段完成」必须同时认「阶段发生了推进」与「ToStatus == Completed」两种形态。
        var wasFullComplete = ParseStatus(operation.ToStatus) == StageStatus.Completed
            || operation.ToStage != operation.FromStage;
        var restored = wasFullComplete
            ? line.Qty - line.CancelledQty - qty
            : line.CompletedQty - qty;

        return Math.Max(0m, QtyMath.Normalize(restored));
    }

    /// <summary>
    /// 重算实时超时（<c>MergeKeyInput.IsTimeoutNow</c> 是派生量，不落库；改动后必须按同一口径重算）。
    /// 这一步纯内存，不查库。
    /// </summary>
    private LineState RefreshTimeout(LineState line, DateTimeOffset now)
    {
        var store = snapshot.Store;
        var input = new LineTimeoutInput(
            line.Line.DetailId,
            line.Line.LastFireAt,
            line.OrderCreateTime,
            line.Line.ProducedAt,
            line.Line.ProducedSeconds,
            line.Line.IsHold,
            line.Line.WorkflowStage,
            line.Line.NotifyState,
            store.TreatPlacedAsFired);

        var isTimeoutNow = TimeoutPolicy
            .Evaluate(input, line.Line.TotalTimeoutSeconds, store.WarnRatio, now)
            .IsTimeout;

        return line with
        {
            IsTimeoutNow = isTimeoutNow,
            Merge = line.Merge with { IsTimeoutNow = isTimeoutNow },
        };
    }

    /// <summary>推进到下一站时重算主档口（<c>StationMatcher.ResolveCurrentStation</c>，内存拓扑）。</summary>
    private Guid? ResolveNextStation(LineState line, LineTransitionPlan plan)
    {
        if (!plan.Advances || plan.NextStage is not { } nextStage)
        {
            return null;
        }

        var rules = snapshot.ResolveStationRules(line.MatchedStationIds);
        return StationMatcher.ResolveStationId(rules, nextStage, new EngineProbe(snapshot));
    }

    /// <summary>
    /// 适配 <see cref="Kds.Core.Engine.IServedStageProbe"/>（<c>StationMatcher</c> 用的那份）到内存投影。
    /// Core 里 <c>Ports</c> 与 <c>Engine</c> 各有一份同签名探针，这里只做桥接，不改 Core。
    /// </summary>
    private sealed class EngineProbe(MasterSnapshot snapshot) : Kds.Core.Engine.IServedStageProbe
    {
        /// <inheritdoc />
        public bool IsServed(Guid stationId, Stage stage) => snapshot.IsServed(stationId, stage);
    }

    /// <summary>
    /// 整单完成回执（<c>Order.Done</c>）：**最后一笔非终态明细**落到 <c>Done</c> 时入队（PRD 08 §10.4）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 只在「本行本次划单把整单走完」时判：本行按 <c>plan.SendsOrderDone</c>（Core 口径：三态下最后一次落 Done），
    /// 同订单其余明细的状态取内存投影（<see cref="MasterSnapshot.QueryLines"/>，热路径不逐行查库），
    /// 仍有非终态明细就不发（部分完成不发）。
    /// </para>
    /// <para>
    /// 幂等键固定 <c>Order.Done:{OrderId}</c>（<see cref="PosReceipts.OrderDoneIdempotencyKey"/>）：
    /// 入队前先查同键（撤销后再划完也不重发），表上的 <c>UX_Outbox_IdempotencyKey</c> 唯一索引兜底。
    /// </para>
    /// </remarks>
    private async Task EnqueueOrderDoneAsync(
        LineState line,
        LineTransitionPlan plan,
        string posOrderNo,
        DateTimeOffset occurredAt,
        DateTimeOffset writtenAt,
        CancellationToken cancellationToken)
    {
        if (!plan.SendsOrderDone)
        {
            return;
        }

        var orderId = line.Line.OrderId;
        foreach (var other in snapshot.QueryLines())
        {
            if (other.Line.OrderId == orderId
                && other.DetailId != line.DetailId
                && !WorkflowStageRules.IsTerminal(other.Line.WorkflowStage))
            {
                return;
            }
        }

        var idempotencyKey = PosReceipts.OrderDoneIdempotencyKey(orderId);
        var alreadyQueued = await db.OutboxMessages
            .AsNoTracking()
            .AnyAsync(message => message.IdempotencyKey == idempotencyKey, cancellationToken)
            .ConfigureAwait(false);
        if (alreadyQueued)
        {
            return;
        }

        var detailCount = await db.OrderDetails
            .AsNoTracking()
            .CountAsync(detail => detail.OrderId == orderId && !detail.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        var completedAt = TruncateToSeconds(occurredAt);
        var totalElapsedSeconds = (int)Math.Max(
            0,
            Math.Round((completedAt - line.OrderCreateTime).TotalSeconds, MidpointRounding.AwayFromZero));

        db.OutboxMessages.Add(PosReceipts.OrderDone(
            snapshot.Store.StoreId,
            orderId,
            posOrderNo,
            completedAt,
            detailCount,
            totalElapsedSeconds,
            writtenAt));
    }

    /// <summary>
    /// 取 POS 订单号（回执 <c>PosOrderNo</c> 是 schema required 字段）。
    /// </summary>
    /// <remarks>
    /// 这是写路径上**唯一**为回执补的一列，按主键取 1 行、与业务写在同一个事务里：
    /// 不满足「零反查」的是循环里逐行拼展示字段（铁律 7/8），这里是单次主键查找、不进循环。
    /// 真的查不到（历史脏数据）返回空串，宁可回执缺号也不阻断划单。
    /// </remarks>
    private async Task<string> ResolvePosOrderNoAsync(Guid orderId, CancellationToken cancellationToken)
    {
        var posOrderNo = await db.OrderHeaders
            .AsNoTracking()
            .Where(order => order.OrderId == orderId)
            .Select(order => order.PosOrderNo)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(posOrderNo))
        {
            logger.LogWarning("回执缺 PosOrderNo：orderId={OrderId} 在 OrderHeader 里取不到 POS 订单号", orderId);
            return string.Empty;
        }

        return posOrderNo;
    }

    /// <summary>阶段完成时补一行 <c>OrderDetailStageLog</c>（(DetailId, Stage) 唯一，重复跳过）。</summary>
    private async Task AppendStageLogAsync(
        LineState line,
        DateTimeOffset writtenAt,
        string? operatorName,
        CancellationToken cancellationToken)
    {
        if (!line.TryGetStage(out var stage))
        {
            return;
        }

        var exists = await db.OrderDetailStageLogs
            .AnyAsync(log => log.DetailId == line.DetailId && log.Stage == stage, cancellationToken)
            .ConfigureAwait(false);

        if (exists)
        {
            return;
        }

        db.OrderDetailStageLogs.Add(new OrderDetailStageLog
        {
            Uid = Guid.NewGuid(),
            DetailId = line.DetailId,
            OrderId = line.Line.OrderId,
            BusinessDate = BusinessDateOf(writtenAt),
            Stage = stage,
            EnterAt = line.StageBeginTime ?? writtenAt,
            ExitAt = writtenAt,
            ElapsedSeconds = line.StageBeginTime is { } begin
                ? (int)Math.Max(0, Math.Round((writtenAt - begin).TotalSeconds, MidpointRounding.AwayFromZero))
                : null,
            StationId = line.Line.CurrentStationId,
            OperatorName = operatorName,
            EnterSource = "Order",
            ExitReason = "StageComplete",
            IsReverted = false,
            CreatedAt = writtenAt,
        });
    }

    /// <summary>条件更新影响 0 行时区分原因：版本变了 → <c>VERSION_CONFLICT</c>；份数已不够 → <c>QTY_EXCEEDS_REMAINING</c>。</summary>
    private async Task<ErrorCode> ClassifyWriteFailureAsync(
        Guid detailId,
        int expectedVersion,
        CancellationToken cancellationToken)
    {
        var current = await db.OrderDetails
            .AsNoTracking()
            .Where(detail => detail.DetailId == detailId)
            .Select(detail => new { detail.Version, detail.Qty, detail.CompletedQty, detail.CancelledQty })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (current is null)
        {
            return ErrorCode.DetailNotFound;
        }

        if (current.Version != expectedVersion)
        {
            return ErrorCode.VersionConflict;
        }

        return QtyMath.IsPositive(QtyMath.Remaining(current.Qty, current.CancelledQty, current.CompletedQty))
            ? ErrorCode.VersionConflict
            : ErrorCode.QtyExceedsRemaining;
    }

    /// <summary>解析请求里的工序文本（<c>null</c> = 二态划单，允许）；非法值返回错误信封。</summary>
    private static ApiError? ParseStage(string? raw, out Stage? stage)
    {
        stage = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (!Enum.TryParse<Stage>(raw, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
        {
            return ApiError.From(ErrorCode.ValidationFailed, "UnknownStage:" + raw);
        }

        stage = parsed;
        return null;
    }

    private static StageStatus? ParseStatus(string? raw) =>
        Enum.TryParse<StageStatus>(raw, ignoreCase: true, out var status) && Enum.IsDefined(status)
            ? status
            : null;

    private static OperationSnapshot ToSnapshot(OperationLog operation) => new(
        operation.Uid,
        operation.DetailId ?? Guid.Empty,
        operation.TerminalId,
        operation.OperatorName,
        operation.FromStage,
        operation.ToStage,
        ParseStatus(operation.FromStatus),
        ParseStatus(operation.ToStatus),
        operation.Qty,
        operation.VersionAt,
        operation.OccurredAt,
        operation.RevertedAt,
        operation.RedoOfOperationUid?.ToString("D"));

    private static string SerializeState(LineSnapshot line) => JsonSerializer.Serialize(new
    {
        line.DetailId,
        WorkflowStage = line.WorkflowStage.ToString(),
        StageStatus = line.StageStatus.ToString(),
        line.Version,
        line.Qty,
        line.CompletedQty,
        line.CancelledQty,
    });

    /// <summary>
    /// 报表 L3 脏日挂点（设计 §4.5）：写事务提交后读明细 <c>BusinessDate</c> 与门店
    /// <c>BusinessDayStartHour</c>，调用 <see cref="ReportDirtyTracker.Mark"/>（当日 / 未来日由其内部忽略，B23）。
    /// </summary>
    private async Task MarkDetailDirtyAsync(Guid detailId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var businessDate = await db.OrderDetails
            .AsNoTracking()
            .Where(detail => detail.DetailId == detailId)
            .Select(detail => (DateOnly?)detail.BusinessDate)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (businessDate is null)
        {
            return;
        }

        var startHour = await db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .Select(config => (int?)config.BusinessDayStartHour)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false) ?? 6;
        dirtyTracker.Mark(businessDate.Value, BusinessDateOf(now, startHour));
    }

    /// <summary>营业日：以 <c>BusinessDayStartHour</c> 为界（PRD 03 §2.13；未指定时按既有口径默认 6）。</summary>
    private DateOnly BusinessDateOf(DateTimeOffset at) => BusinessDateOf(at, 6);

    /// <summary>营业日：以 <c>BusinessDayStartHour</c> 为界（PRD 03 §2.13）。</summary>
    private static DateOnly BusinessDateOf(DateTimeOffset at, int businessDayStartHour)
    {
        var local = at.LocalDateTime;
        var date = DateOnly.FromDateTime(local);
        return local.Hour < businessDayStartHour ? date.AddDays(-1) : date;
    }

    /// <summary>写库时间统一秒级精度（AGENTS.md 双引擎约定）。</summary>
    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var offset = value.Offset;
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(offset);
    }
}
