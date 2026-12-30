namespace Kds.Api.Services;

using System.Globalization;
using System.Text.Json;
using Dapper;
using Kds.Api.Contracts;
using Kds.Api.Snapshot;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports.Voice;
using Kds.Core.Voice;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Voice;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// 手动叫号服务（<c>POST /api/Terminal/{terminalId}/Call</c> 与离线补发 <c>Action=CallTable</c>）：
/// 设计 <c>docs/Design/voice-call.md</c> §5.1 时序 / §5.3 跳过原因优先级 / §5.5 冷却与并发 / §5.6 静音时段。
/// </summary>
/// <remarks>
/// <para>
/// 时序：① 终端校验（内存快照 0 查库）→ ② 入参校验（快照有效行 / <c>Active</c> 关联）→ ③ 渲染上下文（按模板用到的变量
/// 按需 Q1 / Q2，0~2 次点查，方言中立 SQL）→ ④ <b>带锁关键段</b>（64 条带 <c>SemaphoreSlim(1,1)</c>：冷却 1 次 seek
/// <c>IX_CallLog_Cooldown</c> → 渲染 → 跳过原因优先级 → INSERT <c>CallLog</c>）→ ⑤ <c>skipReason==NULL</c> 入队（非阻塞）
/// → ⑥ 返回 200 响应契约。
/// </para>
/// <para>
/// 冷却命中 <b>不写行</b>（200 <c>CALL_COOLDOWN</c> + <c>CooldownRemainingSeconds</c>）；两阶段写：INSERT 恒为
/// <c>SpeakResult=Skipped</c>，<c>SkipReason=NULL</c> = 待播（终值由 <see cref="VoiceDispatchService"/> 条件 UPDATE 回填）。
/// </para>
/// <para>
/// 红线核对：叫号不碰 <c>OrderDetail</c>、不改状态机、不阻塞端点（TTS 在后台队列）；快照字段（桌号）用调用方内存值 /
/// 快照兜底，不为拼展示字段反查；渲染取值按模板变量集最多 2 次点查（无循环查询，非 N+1）。
/// </para>
/// </remarks>
public sealed class CallService(
    MasterSnapshot snapshot,
    KdsDbContext db,
    VoiceTemplateCache templates,
    TtsProviderRegistry registry,
    VoiceCallQueue queue,
    VoiceOptions options,
    ILogger<CallService> logger)
{
    /// <summary>桌锁条带数（设计 §5.5：64 条带，只锁「冷却检查 + INSERT」）。</summary>
    public const int LockStripeCount = 64;

    /// <summary>手动叫号触发源（<c>CallLog.TriggerSource</c>）。</summary>
    public const string TriggerManual = "Manual";

    /// <summary>手动叫号模板场景（<c>CallLog.TemplateKind</c>）。</summary>
    public const string TemplateCall = "Call";

    /// <summary>自动叫号（全部到传菜）触发源（<c>CallLog.TriggerSource</c>，设计 §5.2）。</summary>
    public const string TriggerAutoAllExpo = "AutoAllExpo";

    /// <summary>自动叫号模板场景（<c>CallLog.TemplateKind</c>，设计 §5.2）。</summary>
    public const string TemplateAllDone = VoiceVariables.SceneAllDone;

    private const string ReasonTerminalNotFound = "TerminalNotFound";
    private const string ReasonEnableCallDisabled = "EnableCallDisabled";
    private const string ReasonMissingTableId = "MissingTableId";
    private const string ReasonMissingOrderId = "MissingOrderId";
    private const string ReasonTableNotInOrder = "TableNotInOrder";

    private const string SkipTemplateEmpty = "TemplateEmpty";
    private const string SkipQuietHours = "QuietHours";
    private const string SkipVoiceDisabled = "VoiceDisabled";
    private const string SkipNoTts = "NoTts";
    private const string SkipVoiceTargetInvalid = VoiceSkipReasons.VoiceTargetInvalid;

    private const string TokenTableNo = "{TableNo}";
    private const string TokenTableNos = "{TableNos}";
    private const string TokenTableName = "{TableName}";
    private const string TokenDishNames = "{DishNames}";
    private const string TokenDishName = "{DishName}";
    private const string TokenDishCount = "{DishCount}";
    private const string TokenGuestCount = "{GuestCount}";

    /// <summary>
    /// 进程内 64 条带桌锁（静态 = 进程内全局）：索引 <c>(uint)TableId.GetHashCode() % 64</c>。
    /// 自动叫号（Card 5 在同一类内接钩子）与手动叫号共用这一组锁与同一冷却窗口。
    /// </summary>
    private static readonly SemaphoreSlim[] TableLocks = CreateTableLocks();

    // ── 方言中立 SQL（设计 §4.1 Q1 / Q2；无 TOP/LIMIT、无日期函数、无拼接函数）────────────────────────────
    private const string Q1Sql = """
        SELECT h.GuestCount AS GuestCount,
               r.TableId AS TableId,
               r.TableCodeSnapshot AS TableCodeSnapshot,
               r.SortOrderSnapshot AS SortOrderSnapshot,
               t.TableCode AS TableCode,
               t.TableName AS TableName
        FROM OrderHeader h
        LEFT JOIN OrderTableRel r ON r.OrderId = h.OrderId AND r.IsDeleted = 0 AND r.Status = 'Active'
        LEFT JOIN DiningTable t  ON t.Uid = r.TableId
        WHERE h.OrderId = @OrderId
        ORDER BY r.SortOrderSnapshot, r.TableId
        """;

    private const string Q2Sql = """
        SELECT d.DetailId AS DetailId,
               d.LineNo AS LineNo,
               d.DishName AS DishName,
               d.WorkflowStage AS WorkflowStage,
               i.ItemName AS ItemName
        FROM OrderDetail d
        LEFT JOIN DishItem i ON i.Uid = d.DishItemId
        WHERE d.OrderId = @OrderId AND d.TableId = @TableId
          AND d.WorkflowStage NOT IN ('Cancelled', 'Closed', 'Void')
        ORDER BY d.LineNo
        """;

    private const string CooldownSqliteSql = """
        SELECT CreatedAt AS CreatedAt
        FROM CallLog
        WHERE StoreId = @StoreId AND TableId = @TableId AND CreatedAt > @Since
        ORDER BY CreatedAt DESC
        LIMIT 1
        """;

    private const string CooldownSqlServerSql = """
        SELECT TOP 1 CreatedAt AS CreatedAt
        FROM CallLog
        WHERE StoreId = @StoreId AND TableId = @TableId AND CreatedAt > @Since
        ORDER BY CreatedAt DESC
        """;

    /// <summary>
    /// 手动叫号：<paramref name="terminalId"/> 屏点击【叫号】或离线补发 <c>Action=CallTable</c> 均走本方法。
    /// </summary>
    /// <param name="terminalId">发起屏 <c>Uid</c>（Rest 路径里的 <c>terminalId</c>）。</param>
    /// <param name="request">叫号请求（<c>TableId</c> / <c>OrderId</c> 必填，<c>TableNo</c> / <c>OperatorName</c> 可选）。</param>
    /// <param name="now">Master 时钟当前时刻（冷却 / 静音时段 / 营业日 / <c>CreatedAt</c> 基准）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>200 响应（<c>OK</c> / 冷却命中 <c>CALL_COOLDOWN</c>）或错误信封。</returns>
    public async Task<ApiOutcome<CallResponse>> CallAsync(
        Guid terminalId,
        CallRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // ① 终端校验（内存快照，0 查库）
        if (!snapshot.TryGetTerminal(terminalId, out var terminal))
        {
            return ApiOutcome<CallResponse>.Fail(ErrorCode.Unauthorized, ReasonTerminalNotFound);
        }

        if (!terminal.IsEnabled)
        {
            return ApiOutcome<CallResponse>.Fail(ErrorCode.TerminalDisabled);
        }

        if (!terminal.EnableCall)
        {
            return ApiOutcome<CallResponse>.Fail(ErrorCode.TerminalNotAllowed, ReasonEnableCallDisabled);
        }

        // ② 入参校验（快照：订单有效行 = 在制行投影；Active 关联 = 该订单快照行上的 TableId）
        if (request.TableId == Guid.Empty)
        {
            return ApiOutcome<CallResponse>.Fail(ErrorCode.ValidationFailed, ReasonMissingTableId);
        }

        if (request.OrderId == Guid.Empty)
        {
            return ApiOutcome<CallResponse>.Fail(ErrorCode.ValidationFailed, ReasonMissingOrderId);
        }

        var orderLines = new List<LineState>();
        var tableLines = new List<LineState>();
        foreach (var line in snapshot.QueryLines())
        {
            if (line.Line.OrderId != request.OrderId)
            {
                continue;
            }

            orderLines.Add(line);
            if (line.Line.TableId == request.TableId)
            {
                tableLines.Add(line);
            }
        }

        if (orderLines.Count == 0)
        {
            return ApiOutcome<CallResponse>.Fail(ErrorCode.OrderNotFound);
        }

        if (tableLines.Count == 0)
        {
            return ApiOutcome<CallResponse>.Fail(ErrorCode.ValidationFailed, ReasonTableNotInOrder);
        }

        var store = snapshot.Store;
        var lang = string.IsNullOrWhiteSpace(terminal.CurrentLang) ? store.DefaultLang : terminal.CurrentLang.Trim();
        var tableCode = ResolveTableCode(request, tableLines);
        var cooldown = Math.Max(0, store.CallCooldownSeconds);
        var voiceTarget = ResolveVoiceTarget(store, terminalId);

        // ③ 模板解析（5 级回退链）+ 渲染上下文（按模板用到的变量集按需 Q1 / Q2，0~2 次点查）
        var resolved = await templates.ResolveAsync(VoiceVariables.SceneCall, lang, cancellationToken).ConfigureAwait(false);
        var templateBody = resolved?.Body;
        var context = await BuildRenderContextAsync(lang, templateBody, tableCode, request.OrderId, request.TableId, cancellationToken)
            .ConfigureAwait(false);

        CallResponse response;
        Guid callLogUid;
        string? enqueueText = null;
        string? enqueueProvider = null;

        // ④ 带锁关键段（64 条带）：冷却 seek → 渲染 → 跳过原因优先级 → INSERT CallLog
        var gate = TableLocks[(int)((uint)request.TableId.GetHashCode() % (uint)LockStripeCount)];
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // a) 冷却 1 次 seek（IX_CallLog_Cooldown）：命中 → 不写行，直接 200 CALL_COOLDOWN
            var hitAt = cooldown > 0
                ? await FindCooldownHitAsync(store.StoreId, request.TableId, now.AddSeconds(-cooldown), cancellationToken)
                    .ConfigureAwait(false)
                : null;
            if (hitAt is not null)
            {
                var remaining = (int)Math.Ceiling((hitAt.Value.AddSeconds(cooldown) - now).TotalSeconds);
                if (remaining < 0)
                {
                    remaining = 0;
                }

                return ApiOutcome<CallResponse>.Ok(new CallResponse(
                    ErrorCode.CallCooldown.ToWireName(),
                    Uid: null,
                    CalledAt: null,
                    RenderedText: null,
                    Lang: lang,
                    TemplateKind: TemplateCall,
                    SpeakResult: VoiceSpeakResults.Skipped,
                    CooldownSeconds: cooldown,
                    CooldownRemainingSeconds: remaining,
                    Ignored: true,
                    VoiceOutput: voiceTarget.Output,
                    PlayTerminalId: null));
            }

            // b) 渲染（纯函数单遍；模板空时 rendered = ""）
            var rendered = string.Empty;
            if (!string.IsNullOrEmpty(templateBody))
            {
                var renderResult = VoiceTemplateRenderer.Render(templateBody, context);
                rendered = renderResult.Text;
                foreach (var warning in renderResult.Warnings)
                {
                    logger.LogWarning(
                        "[Call] 模板渲染告警 {Code}：{Message}",
                        warning.Code,
                        warning.Message);
                }
            }

            // c) 跳过原因优先级（设计 voice-screen-playback §4.5：空模板 → 静音 → 目标无效 → 语音关 → 无 TTS → 待播入队）
            var skipReason = ResolveSkipReason(
                templateBody,
                terminal,
                store,
                now,
                voiceTarget,
                out var providerColumn,
                out var providerName);
            var playTerminalId = ResolvePlayTerminalId(voiceTarget, skipReason);

            // d) INSERT CallLog 一行（单条 INSERT，无事务包裹；Skipped+SkipReason=NULL = 待播）
            callLogUid = Guid.NewGuid();
            db.CallLogs.Add(new CallLog
            {
                Uid = callLogUid,
                StoreId = store.StoreId,
                OrderId = request.OrderId,
                TableId = request.TableId,
                TableCodeSnapshot = string.IsNullOrEmpty(tableCode) ? null : tableCode,
                TerminalId = terminalId,
                PlayTerminalId = playTerminalId,
                OperatorName = request.OperatorName,
                TriggerSource = TriggerManual,
                RenderedText = rendered.Length == 0 ? null : rendered,
                TemplateKind = TemplateCall,
                Lang = lang,
                TtsProvider = providerColumn,
                SpeakResult = VoiceSpeakResults.Skipped,
                SkipReason = skipReason,
                ErrorMessage = null,
                BusinessDate = BusinessDateOf(now),
                CreatedAt = TruncateToSeconds(now),
            });
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            if (skipReason is null)
            {
                enqueueText = rendered;
                enqueueProvider = providerName;
            }

            response = new CallResponse(
                ErrorCode.Ok.ToWireName(),
                callLogUid,
                now,
                rendered,
                lang,
                TemplateCall,
                VoiceSpeakResults.Skipped,
                cooldown,
                CooldownRemainingSeconds: 0,
                Ignored: false,
                VoiceOutput: voiceTarget.Output,
                PlayTerminalId: playTerminalId);
        }
        finally
        {
            gate.Release();
        }

        // ⑤ skipReason==NULL → 入队（非阻塞；满则队列内部 DropWrite + Warning，端点不受影响）
        if (enqueueProvider is not null && enqueueText is not null)
        {
            var job = new VoiceJob(
                callLogUid,
                enqueueText,
                lang,
                Volume: store.TtsVolume,
                Rate: store.TtsRate,
                OutputDevice: options.OutputDevice,
                RepeatCount: ResolveRepeatCount(voiceTarget, terminal),
                ProviderName: enqueueProvider,
                Output: voiceTarget.Output,
                TargetTerminalId: voiceTarget.Output == VoiceOutputModes.Master ? null : voiceTarget.TargetTerminalId,
                ConflictPolicy: ResolveConflictPolicy(voiceTarget));
            if (!queue.TryEnqueue(job))
            {
                logger.LogWarning(
                    "[Call] 语音队列已满，CallLog={CallLogUid} 保留待播（不阻塞端点）",
                    callLogUid);
            }
        }

        // ⑥ 返回 200 响应契约
        return ApiOutcome<CallResponse>.Ok(response);
    }

    /// <summary>
    /// 自动叫号钩子（设计 <c>docs/Design/voice-call.md</c> §5.2）：卡片有效行全部到 <c>{Expo, Done}</c> 且本次划单
    /// 至少一行从 <c>{Pending, Prep, Cook}</c> 推进到 <c>{Expo, Done}</c> 时，写一行
    /// <c>CallLog(TriggerSource="AutoAllExpo", TemplateKind="AllDone", Lang=StoreConfig.DefaultLang)</c>，
    /// 无跳过原因则入 TTS 队列。
    /// </summary>
    /// <param name="orderId">订单 <c>Uid</c>（卡片键 = <c>OrderId × TableId</c>，D10）。</param>
    /// <param name="tableId">桌台 <c>Uid</c>（卡片键；同时也是 64 条带桌锁与冷却的键）。</param>
    /// <param name="fromStage">本次划单写前工序（<c>plan.FromStage</c>）。</param>
    /// <param name="toStage">本次划单写后工序（<c>plan.ToStage</c>）。</param>
    /// <param name="terminalId">发起屏 <c>Uid</c>（「本屏」；落 <c>CallLog.TerminalId</c>，取重复次数）。</param>
    /// <param name="operatorName">本次操作人（落 <c>CallLog.OperatorName</c>）。</param>
    /// <param name="now">Master 时钟当前时刻（冷却 / 静音时段 / 营业日 / <c>CreatedAt</c> 基准）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>钩子结果（调用方只记日志；**本方法内部全 catch 只记 Warning，绝不抛出**）。</returns>
    /// <remarks>
    /// 判定顺序（任一不中即返回，不写行）：① <c>EnableWorkflowState</c> → ② <c>CallAutoOnAllExpo</c> →
    /// ③ 本次跃迁 + 快照该卡有效行全部 ∈ {Expo, Done} 且至少 1 行 → ④ 模板 <c>AllDone@DefaultLang</c> + 渲染 +
    /// §5.3 跳过原因 → ⑤ 桌锁内冷却 seek（与手动叫号同一组 64 条带、同一冷却窗口，命中即丢弃不写行）→
    /// ⑥ 锁内 INSERT <c>CallLog</c> → 释放锁 → <c>skipReason==NULL</c> 入队。
    /// 渲染放在锁外（Q1/Q2 只读点查，不参与竞态）；自动叫号**不看单屏 <c>EnableVoice</c> / <c>EnableCall</c>**（Q3）。
    /// </remarks>
    public async Task<AutoAllExpoOutcome> TryAutoAllExpoAsync(
        Guid orderId,
        Guid tableId,
        WorkflowStage fromStage,
        WorkflowStage toStage,
        Guid? terminalId,
        string? operatorName,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await TryAutoAllExpoCoreAsync(
                    orderId,
                    tableId,
                    fromStage,
                    toStage,
                    terminalId,
                    operatorName,
                    now,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // 设计 §5.2：内部全 catch 只记 Warning，绝不影响划单返回
            logger.LogWarning(
                exception,
                "[Call] 自动叫号失败（不影响划单）：orderId={OrderId} tableId={TableId} from={FromStage} to={ToStage}",
                orderId,
                tableId,
                fromStage,
                toStage);
            return AutoAllExpoOutcome.NotTriggered;
        }
    }

    /// <summary>
    /// 自动叫号「本次推进」判定（设计 §5.2）：仅 <c>fromStage ∈ {Pending, Prep, Cook}</c> ∧
    /// <c>toStage ∈ {Expo, Done}</c> 才算「有一行从 &lt;Expo 推进到 {Expo, Done}」。
    /// 批量划（<c>BumpPolicy.StageCompleteBatch</c>）逐行取 <c>plan</c>：任意一行满足即调
    /// <see cref="TryAutoAllExpoAsync"/> 一次（一次划单最多触发 1 次）。
    /// </summary>
    /// <param name="fromStage">写前工序。</param>
    /// <param name="toStage">写后工序。</param>
    /// <returns>是否满足自动叫号的「推进」口径。</returns>
    public static bool QualifiesAutoAllExpoTransition(WorkflowStage fromStage, WorkflowStage toStage)
        => fromStage is WorkflowStage.Pending or WorkflowStage.Prep or WorkflowStage.Cook
           && toStage is WorkflowStage.Expo or WorkflowStage.Done;

    private async Task<AutoAllExpoOutcome> TryAutoAllExpoCoreAsync(
        Guid orderId,
        Guid tableId,
        WorkflowStage fromStage,
        WorkflowStage toStage,
        Guid? terminalId,
        string? operatorName,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var store = snapshot.Store;

        // ① 流转总开关（二态门店没有 Expo 概念，D4）
        if (!store.EnableWorkflowState)
        {
            return AutoAllExpoOutcome.NotTriggered;
        }

        // ② 自动叫号总开关
        if (!store.CallAutoOnAllExpo)
        {
            return AutoAllExpoOutcome.NotTriggered;
        }

        // ③ 本次推进：仅当一行从 <Expo 推进到 {Expo, Done}（其它划单 / 撤销 / 报损 / 退菜直接返回）
        if (!QualifiesAutoAllExpoTransition(fromStage, toStage))
        {
            return AutoAllExpoOutcome.NotTriggered;
        }

        // ③ 快照该卡有效行（排除 Cancelled/Closed/Void）全部 ∈ {Expo, Done}，且至少 1 行（0 查库，红线 1）
        var validLines = new List<LineState>();
        foreach (var line in snapshot.QueryLines())
        {
            if (line.Line.OrderId != orderId || line.Line.TableId != tableId)
            {
                continue;
            }

            if (line.Line.WorkflowStage is WorkflowStage.Cancelled or WorkflowStage.Void or WorkflowStage.Closed)
            {
                continue;
            }

            validLines.Add(line);
        }

        if (validLines.Count == 0)
        {
            return AutoAllExpoOutcome.NotTriggered;
        }

        foreach (var line in validLines)
        {
            if (line.Line.WorkflowStage is not (WorkflowStage.Expo or WorkflowStage.Done))
            {
                return AutoAllExpoOutcome.NotTriggered;
            }
        }

        // ④ 模板解析（Lang = StoreConfig.DefaultLang，Q1 默认）+ 渲染（锁外：只读点查，不参与竞态）
        var voiceTarget = ResolveVoiceTarget(store, terminalId);
        var lang = store.DefaultLang;
        var resolved = await templates.ResolveAsync(VoiceVariables.SceneAllDone, lang, cancellationToken).ConfigureAwait(false);
        var templateBody = resolved?.Body;
        var tableCode = ResolveTableCodeFromSnapshot(tableId, validLines);
        var context = await BuildRenderContextAsync(lang, templateBody, tableCode, orderId, tableId, cancellationToken)
            .ConfigureAwait(false);

        var rendered = string.Empty;
        if (!string.IsNullOrEmpty(templateBody))
        {
            var renderResult = VoiceTemplateRenderer.Render(templateBody, context);
            rendered = renderResult.Text;
            foreach (var warning in renderResult.Warnings)
            {
                logger.LogWarning(
                    "[Call] 自动叫号模板渲染告警 {Code}：{Message}",
                    warning.Code,
                    warning.Message);
            }
        }

        // 设计 voice-screen-playback §4.5 跳过原因优先级（terminal = null：自动叫号在 Master 模式不判本屏 EnableVoice；
        // Screen 模式看目标屏 EnableVoice）
        var skipReason = ResolveSkipReason(
            templateBody,
            terminal: null,
            store,
            now,
            voiceTarget,
            out var providerColumn,
            out var providerName);
        var playTerminalId = ResolvePlayTerminalId(voiceTarget, skipReason);

        // ⑤ 桌锁关键段（与 §5.1 步骤 4 同一组 64 条带、同一冷却窗口）：冷却 seek → INSERT CallLog
        var cooldown = Math.Max(0, store.CallCooldownSeconds);
        Guid callLogUid;
        var gate = TableLocks[(int)((uint)tableId.GetHashCode() % (uint)LockStripeCount)];
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // 冷却命中（同 §5.5 查询，任意 TriggerSource / 任意 SpeakResult）→ 丢弃，不写行
            var hitAt = cooldown > 0
                ? await FindCooldownHitAsync(store.StoreId, tableId, now.AddSeconds(-cooldown), cancellationToken)
                    .ConfigureAwait(false)
                : null;
            if (hitAt is not null)
            {
                return AutoAllExpoOutcome.CooldownDropped;
            }

            callLogUid = Guid.NewGuid();
            db.CallLogs.Add(new CallLog
            {
                Uid = callLogUid,
                StoreId = store.StoreId,
                OrderId = orderId,
                TableId = tableId,
                TableCodeSnapshot = string.IsNullOrEmpty(tableCode) ? null : tableCode,
                TerminalId = terminalId,
                PlayTerminalId = playTerminalId,
                OperatorName = operatorName,
                TriggerSource = TriggerAutoAllExpo,
                RenderedText = rendered.Length == 0 ? null : rendered,
                TemplateKind = TemplateAllDone,
                Lang = lang,
                TtsProvider = providerColumn,
                SpeakResult = VoiceSpeakResults.Skipped,
                SkipReason = skipReason,
                ErrorMessage = null,
                BusinessDate = BusinessDateOf(now),
                CreatedAt = TruncateToSeconds(now),
            });
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }

        // ⑥ 释放锁 → skipReason == NULL 入队（非阻塞；Screen 取目标屏 CallRepeatCount，Master 取最后推进屏，缺省 1）
        var enqueued = false;
        if (skipReason is null && providerName is not null)
        {
            TerminalState? advancingScreen = null;
            if (terminalId is { } screenId && snapshot.TryGetTerminal(screenId, out var screen))
            {
                advancingScreen = screen;
            }

            var job = new VoiceJob(
                callLogUid,
                rendered,
                lang,
                Volume: store.TtsVolume,
                Rate: store.TtsRate,
                OutputDevice: options.OutputDevice,
                RepeatCount: ResolveRepeatCount(voiceTarget, advancingScreen),
                ProviderName: providerName,
                Output: voiceTarget.Output,
                TargetTerminalId: voiceTarget.Output == VoiceOutputModes.Master ? null : voiceTarget.TargetTerminalId,
                ConflictPolicy: ResolveConflictPolicy(voiceTarget));
            enqueued = queue.TryEnqueue(job);
            if (!enqueued)
            {
                logger.LogWarning(
                    "[Call] 自动叫号语音队列已满，CallLog={CallLogUid} 保留待播（不阻塞划单）",
                    callLogUid);
            }
        }

        return AutoAllExpoOutcome.Written(callLogUid, skipReason, enqueued);
    }

    /// <summary>自动叫号桌号快照：快照行 <c>TableNo</c> → 桌台主数据 <c>TableCode</c>（「快照桌号」，零反查）。</summary>
    private string ResolveTableCodeFromSnapshot(Guid tableId, IReadOnlyList<LineState> lines)
    {
        foreach (var line in lines)
        {
            if (!string.IsNullOrWhiteSpace(line.TableNo))
            {
                return line.TableNo!;
            }
        }

        if (snapshot.TryGetTable(tableId, out var table) && !string.IsNullOrWhiteSpace(table.TableCode))
        {
            return table.TableCode;
        }

        return string.Empty;
    }

    private static SemaphoreSlim[] CreateTableLocks()
    {
        var locks = new SemaphoreSlim[LockStripeCount];
        for (var i = 0; i < locks.Length; i++)
        {
            locks[i] = new SemaphoreSlim(1, 1);
        }

        return locks;
    }

    /// <summary>
    /// 播报落点判定（设计 <c>docs/Design/voice-screen-playback.md</c> §4.3，纯函数）：
    /// <c>VoiceOutput=Master</c> → <c>{Master, null}</c>；否则（<c>Screen</c>）<c>cand = VoiceTerminalId ?? initiatorTerminalId</c>，
    /// 无候选 / 快照无此屏 / 屏 <c>IsEnabled=false</c> → Invalid；否则 Target=cand。
    /// </summary>
    /// <param name="store">门店快照。</param>
    /// <param name="initiatorTerminalId">发起屏 <c>Uid</c>（发起屏：手动叫号 = 本屏；自动叫号 = 最后推进屏，可空）。</param>
    /// <returns>落点判定结果（输出模式 / 目标屏 Uid / 是否有效）。</returns>
    public VoiceTargetResolution ResolveVoiceTarget(StoreState store, Guid? initiatorTerminalId)
    {
        ArgumentNullException.ThrowIfNull(store);

        var output = VoiceOutputModes.Normalize(store.VoiceOutput);
        if (output == VoiceOutputModes.Master)
        {
            return new VoiceTargetResolution(output, null, IsValid: true);
        }

        var candidate = store.VoiceTerminalId ?? initiatorTerminalId;
        if (candidate is not { } targetId)
        {
            return new VoiceTargetResolution(output, null, IsValid: false);
        }

        if (!snapshot.TryGetTerminal(targetId, out var target) || !target.IsEnabled)
        {
            return new VoiceTargetResolution(output, null, IsValid: false);
        }

        return new VoiceTargetResolution(output, targetId, IsValid: true);
    }

    /// <summary>
    /// 播报冲突策略（设计 <c>docs/Design/voice-playback-conflict-policy.md</c> §4.3，纯函数、0 查库）：
    /// 非 <c>Screen</c>（<c>Master</c>）/ 落点无效 / 无目标屏 / 快照取不到该屏 → <c>Queue</c>；
    /// 否则 <see cref="VoiceConflictPolicies.Normalize"/>（目标屏 <c>TerminalState.VoiceConflictPolicy</c>，已在投影归一化）。
    /// </summary>
    /// <param name="voiceTarget">落点判定结果。</param>
    /// <returns>规范值 <c>Queue</c> 或 <c>Preempt</c>。</returns>
    public string ResolveConflictPolicy(VoiceTargetResolution voiceTarget)
    {
        if (voiceTarget.Output != VoiceOutputModes.Screen || !voiceTarget.IsValid)
        {
            return VoiceConflictPolicies.Queue;
        }

        if (voiceTarget.TargetTerminalId is not { } targetId || !snapshot.TryGetTerminal(targetId, out var target))
        {
            return VoiceConflictPolicies.Queue;
        }

        return VoiceConflictPolicies.Normalize(target.VoiceConflictPolicy);
    }

    /// <summary>
    /// <c>CallLog.PlayTerminalId</c> 口径（设计 §4.5 表）：仅 <c>Screen</c> 模式且目标有效、且未被优先级 1/2/3
    /// （<c>TemplateEmpty</c> / <c>QuietHours</c> / <c>VoiceTargetInvalid</c>）跳过时填目标屏 Uid；否则 <see langword="null"/>。
    /// </summary>
    private static Guid? ResolvePlayTerminalId(VoiceTargetResolution voiceTarget, string? skipReason)
        => voiceTarget.Output == VoiceOutputModes.Screen
           && voiceTarget.IsValid
           && skipReason is not (SkipTemplateEmpty or SkipQuietHours or SkipVoiceTargetInvalid)
            ? voiceTarget.TargetTerminalId
            : null;

    /// <summary>
    /// 重复播报次数（设计 C3 / D7）：<c>Screen</c> 模式取目标屏 <c>CallRepeatCount</c>；<c>Master</c> 模式取发起屏
    /// （自动叫号 = 最后推进屏，可空）<c>CallRepeatCount</c>；夹紧 1~5，缺省 1。
    /// </summary>
    private int ResolveRepeatCount(VoiceTargetResolution voiceTarget, TerminalState? initiator)
    {
        TerminalState? repeatScreen = null;
        if (voiceTarget.Output == VoiceOutputModes.Screen)
        {
            if (voiceTarget.TargetTerminalId is { } targetId && snapshot.TryGetTerminal(targetId, out var target))
            {
                repeatScreen = target;
            }
        }
        else
        {
            repeatScreen = initiator;
        }

        return repeatScreen is null
            ? VoiceDispatchService.MinRepeatCount
            : Math.Clamp(repeatScreen.CallRepeatCount, VoiceDispatchService.MinRepeatCount, VoiceDispatchService.MaxRepeatCount);
    }

    /// <summary>
    /// 跳过原因 + <c>TtsProvider</c> 列值（设计 voice-screen-playback §4.5 优先级 1~6，顺序即优先级）：
    /// ① 空模板 → ② 静音时段 → ③ Screen 目标无效 <c>VoiceTargetInvalid</c> → ④ <c>VoiceDisabled</c>
    /// （Screen 看目标屏 <c>EnableVoice</c>；Master + 手动看发起屏）→ ⑤ <c>NoTts</c>（不可派发 或 Screen 下不实现
    /// <c>ITtsSynthesizer</c>）→ ⑥ 待播（<see langword="null"/>）。
    /// </summary>
    /// <param name="templateBody">模板正文。</param>
    /// <param name="terminal">手动叫号 = 发起屏；自动叫号 <see langword="null"/>。</param>
    /// <param name="store">门店快照。</param>
    /// <param name="now">当前时刻。</param>
    /// <param name="voiceTarget">落点判定。</param>
    /// <param name="providerColumn"><c>CallLog.TtsProvider</c> 列值。</param>
    /// <param name="providerName">入队用的提供者线上名（skipReason == null 时非空）。</param>
    private string? ResolveSkipReason(
        string? templateBody,
        TerminalState? terminal,
        StoreState store,
        DateTimeOffset now,
        VoiceTargetResolution voiceTarget,
        out string? providerColumn,
        out string? providerName)
    {
        providerColumn = null;
        providerName = null;

        // 1 模板空 / Body="" → TemplateEmpty
        if (string.IsNullOrEmpty(templateBody))
        {
            return SkipTemplateEmpty;
        }

        // 2 静音时段（§5.6：非法串整串忽略 + Warning、不静音）
        if (!QuietHours.IsValid(store.CallQuietHours))
        {
            logger.LogWarning(
                "[Call] StoreConfig.CallQuietHours 非法，整串忽略（不静音）：{QuietHours}",
                store.CallQuietHours);
        }

        if (QuietHours.IsQuietAt(store.CallQuietHours, now))
        {
            return SkipQuietHours;
        }

        var output = voiceTarget.Output;

        // 3 Screen 模式 ∧ 目标屏解析失败 → VoiceTargetInvalid（排在 VoiceDisabled 之前）
        TerminalState? targetScreen = null;
        if (output == VoiceOutputModes.Screen)
        {
            if (!voiceTarget.IsValid)
            {
                return SkipVoiceTargetInvalid;
            }

            if (voiceTarget.TargetTerminalId is not { } targetId
                || !snapshot.TryGetTerminal(targetId, out var foundTarget))
            {
                return SkipVoiceTargetInvalid;
            }

            targetScreen = foundTarget;

            // 4 Screen：看目标屏 EnableVoice
            if (!targetScreen.EnableVoice)
            {
                return SkipVoiceDisabled;
            }
        }

        // 4 Master：仅手动叫号看发起屏 EnableVoice（自动叫号不看任何屏，Q3 保留）
        if (output == VoiceOutputModes.Master && terminal is not null && !terminal.EnableVoice)
        {
            return SkipVoiceDisabled;
        }

        // 5 第 5 档 NoTts：Screen 模式只查合成器 ITtsSynthesizer（含仅合成实现 Meituan；Console 无合成器）；
        // Master 模式查出声实现 ITtsProvider（Console / Http / CustomWebhook / 未识别 / Meituan 仅合成 → NoTts）
        if (output == VoiceOutputModes.Screen)
        {
            var synthesizer = registry.FindSynthesizer(store.TtsProvider);
            if (synthesizer is null)
            {
                providerColumn = store.TtsProvider;
                return SkipNoTts;
            }

            providerName = synthesizer.Name;
            providerColumn = providerName;
            return null;
        }

        var provider = registry.Find(store.TtsProvider);
        if (provider is null || !registry.IsDispatchable(store.TtsProvider))
        {
            providerColumn = store.TtsProvider;
            return SkipNoTts;
        }

        // 6 否则 → 待播（SkipReason=NULL）→ 入队
        providerName = provider.Name;
        providerColumn = providerName;
        return null;
    }

    /// <summary>按模板变量集按需取 Q1 / Q2（0~2 次点查，方言中立 SQL；不构成 N+1）。</summary>
    private async Task<VoiceRenderContext> BuildRenderContextAsync(
        string lang,
        string? templateBody,
        string tableCode,
        Guid orderId,
        Guid tableId,
        CancellationToken cancellationToken)
    {
        var store = snapshot.Store;
        if (string.IsNullOrEmpty(templateBody))
        {
            // 空模板：不取值、不播报（仍走冷却 + 写行，SkipReason=TemplateEmpty）
            return new VoiceRenderContext
            {
                Lang = lang,
                TableNo = tableCode,
                StoreName = store.StoreName,
            };
        }

        var tokens = VoiceTemplateParser.DistinctTokens(templateBody).ToHashSet(StringComparer.Ordinal);
        var needQ1 = tokens.Contains(TokenTableNos) || tokens.Contains(TokenTableName) || tokens.Contains(TokenGuestCount);
        var needQ2 = tokens.Contains(TokenDishNames) || tokens.Contains(TokenDishName) || tokens.Contains(TokenDishCount);

        string? tableNos = null;
        string? tableName = null;
        int? guestCount = null;
        IReadOnlyList<string>? dishNames = null;

        if (needQ1)
        {
            var rows = await QueryQ1Async(orderId, cancellationToken).ConfigureAwait(false);
            if (rows.Count > 0)
            {
                guestCount = int.TryParse(rows[0].GuestCount, NumberStyles.Integer, CultureInfo.InvariantCulture, out var guests)
                    ? guests
                    : null;

                var tableIdText = tableId.ToString("D");
                var codes = new List<string?>();
                string? firstName = null;
                string? nameForTable = null;
                foreach (var row in rows)
                {
                    if (string.IsNullOrWhiteSpace(row.TableId))
                    {
                        // LEFT JOIN 无 Active 关联时的空行
                        continue;
                    }

                    var code = string.IsNullOrWhiteSpace(row.TableCodeSnapshot) ? row.TableCode : row.TableCodeSnapshot;
                    codes.Add(code);

                    var name = ResolveLocalized(row.TableName, lang, store.DefaultLang);
                    if (name.Length == 0)
                    {
                        continue;
                    }

                    firstName ??= name;
                    if (string.Equals(row.TableId?.Trim(), tableIdText, StringComparison.OrdinalIgnoreCase))
                    {
                        nameForTable = name;
                    }
                }

                tableNos = VoiceVariables.JoinTableNos(codes);
                tableName = nameForTable ?? firstName;
            }
        }

        if (needQ2)
        {
            var rows = await QueryQ2Async(orderId, tableId, cancellationToken).ConfigureAwait(false);
            var lines = new List<VoiceDishLine>(rows.Count);
            foreach (var row in rows)
            {
                var lineNo = int.TryParse(row.LineNo, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedLine)
                    ? parsedLine
                    : 0;
                var stage = Enum.TryParse<WorkflowStage>(row.WorkflowStage, ignoreCase: true, out var parsedStage)
                    ? parsedStage
                    : WorkflowStage.Cook;
                var name = ResolveLocalized(row.ItemName, lang, store.DefaultLang);
                if (name.Length == 0)
                {
                    // 缺译回退到 OrderDetail.DishName（入库快照）
                    name = row.DishName?.Trim() ?? string.Empty;
                }

                lines.Add(new VoiceDishLine(lineNo, stage, name));
            }

            dishNames = VoiceDishLines.CollectDishNames(lines);
        }

        return new VoiceRenderContext
        {
            Lang = lang,
            TableNo = tableCode,
            TableNos = tableNos,
            TableName = tableName,
            DishNames = dishNames,
            GuestCount = guestCount,
            StoreName = store.StoreName,
        };
    }

    /// <summary>冷却 seek：<c>IX_CallLog_Cooldown (StoreId, TableId, CreatedAt)</c>，反序扫 1 行即止；严格大于（整点边界不命中）。</summary>
    private async Task<DateTimeOffset?> FindCooldownHitAsync(
        string storeId,
        Guid tableId,
        DateTimeOffset since,
        CancellationToken cancellationToken)
    {
        var sql = db.Database.IsSqlite() ? CooldownSqliteSql : CooldownSqlServerSql;
        var connection = db.Database.GetDbConnection();
        var row = await connection.QueryFirstOrDefaultAsync<CooldownRow>(new CommandDefinition(
                sql,
                new { StoreId = storeId, TableId = tableId, Since = since },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        if (row is null || string.IsNullOrWhiteSpace(row.CreatedAt))
        {
            return null;
        }

        return DateTimeOffset.TryParse(
            row.CreatedAt,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var createdAt)
            ? createdAt
            : null;
    }

    private async Task<List<Q1Row>> QueryQ1Async(Guid orderId, CancellationToken cancellationToken)
    {
        var connection = db.Database.GetDbConnection();
        var rows = await connection.QueryAsync<Q1Row>(new CommandDefinition(
                Q1Sql,
                new { OrderId = orderId },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);
        return [.. rows];
    }

    private async Task<List<Q2Row>> QueryQ2Async(Guid orderId, Guid tableId, CancellationToken cancellationToken)
    {
        var connection = db.Database.GetDbConnection();
        var rows = await connection.QueryAsync<Q2Row>(new CommandDefinition(
                Q2Sql,
                new { OrderId = orderId, TableId = tableId },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);
        return [.. rows];
    }

    /// <summary>桌号快照：请求内存值（<c>TableNo</c>）优先 → 快照行 <c>TableNo</c> → 桌台主数据 <c>TableCode</c>（B47）。</summary>
    private string ResolveTableCode(CallRequest request, IReadOnlyList<LineState> tableLines)
    {
        if (!string.IsNullOrWhiteSpace(request.TableNo))
        {
            return request.TableNo.Trim();
        }

        foreach (var line in tableLines)
        {
            if (!string.IsNullOrWhiteSpace(line.TableNo))
            {
                return line.TableNo!;
            }
        }

        if (snapshot.TryGetTable(request.TableId, out var table) && !string.IsNullOrWhiteSpace(table.TableCode))
        {
            return table.TableCode;
        }

        return string.Empty;
    }

    /// <summary>
    /// LocalizedText 按播报语言解析（设计 §9.16 回退链）：<c>播报语言 → StoreConfig.DefaultLang → 对象内字典序第一个非空 → ""</c>；
    /// 非 JSON 原串按纯文本原样用。
    /// </summary>
    private static string ResolveLocalized(string? localizedJson, string lang, string defaultLang)
    {
        if (string.IsNullOrWhiteSpace(localizedJson))
        {
            return string.Empty;
        }

        if (!localizedJson.TrimStart().StartsWith('{'))
        {
            return localizedJson.Trim();
        }

        var values = ParseLocalizedText(localizedJson);
        if (values is null)
        {
            return string.Empty;
        }

        if (TryGetNonBlank(values, lang, out var exact))
        {
            return exact;
        }

        if (TryGetNonBlank(values, defaultLang, out var fallback))
        {
            return fallback;
        }

        foreach (var key in values.Keys.OrderBy(static key => key, StringComparer.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(values[key]))
            {
                return values[key].Trim();
            }
        }

        return string.Empty;
    }

    private static bool TryGetNonBlank(Dictionary<string, string> values, string? lang, out string value)
    {
        value = string.Empty;
        if (string.IsNullOrWhiteSpace(lang)
            || !values.TryGetValue(lang.Trim(), out var raw)
            || string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        value = raw.Trim();
        return true;
    }

    private static Dictionary<string, string>? ParseLocalizedText(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                switch (property.Value.ValueKind)
                {
                    case JsonValueKind.String:
                        values[property.Name] = property.Value.GetString() ?? string.Empty;
                        break;
                    case JsonValueKind.Null:
                        values[property.Name] = string.Empty;
                        break;
                    default:
                        return null;
                }
            }

            return values;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>营业日：以 <c>BusinessDayStartHour</c> 为界（PRD 03 §2.13；与 <c>LineCommandService</c> 同口径默认 6）。</summary>
    private static DateOnly BusinessDateOf(DateTimeOffset at)
    {
        const int startHour = 6;
        var local = at.LocalDateTime;
        var date = DateOnly.FromDateTime(local);
        return local.Hour < startHour ? date.AddDays(-1) : date;
    }

    /// <summary>写库时间统一秒级精度（AGENTS.md 双引擎约定）。</summary>
    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var offset = value.Offset;
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(offset);
    }

    /// <summary>冷却 seek 行（全按字符串读：SQLite 把 Guid/DateTimeOffset 存 TEXT，SQL Server 下由 Dapper 转字符串）。</summary>
    private sealed class CooldownRow
    {
        public string? CreatedAt { get; set; }
    }

    /// <summary>Q1 行（<c>OrderHeader</c> × Active <c>OrderTableRel</c> × <c>DiningTable</c>）。</summary>
    private sealed class Q1Row
    {
        public string? GuestCount { get; set; }

        public string? TableId { get; set; }

        public string? TableCodeSnapshot { get; set; }

        public string? SortOrderSnapshot { get; set; }

        public string? TableCode { get; set; }

        public string? TableName { get; set; }
    }

    /// <summary>Q2 行（本卡有效明细 × <c>DishItem</c>）。</summary>
    private sealed class Q2Row
    {
        public string? DetailId { get; set; }

        public string? LineNo { get; set; }

        public string? DishName { get; set; }

        public string? WorkflowStage { get; set; }

        public string? ItemName { get; set; }
    }
}

/// <summary>
/// 播报落点判定结果（设计 <c>docs/Design/voice-screen-playback.md</c> §4.3 <see cref="CallService.ResolveVoiceTarget"/>）。
/// </summary>
/// <param name="Output">归一化输出模式（<c>Screen</c> / <c>Master</c>）。</param>
/// <param name="TargetTerminalId">目标屏 <c>Uid</c>（<c>Screen</c> 模式有效时非空；<c>Master</c> 模式恒空）。</param>
/// <param name="IsValid"><see langword="false"/> = <c>Screen</c> 模式目标屏解析失败（<c>Skipped/VoiceTargetInvalid</c>）。</param>
public readonly record struct VoiceTargetResolution(string Output, Guid? TargetTerminalId, bool IsValid);

/// <summary>
/// 自动叫号钩子结果（设计 <c>docs/Design/voice-call.md</c> §5.2；调用方只记日志，不据此改划单返回）。
/// </summary>
/// <param name="Triggered">是否写入一行 <c>CallLog</c>（条件不中 / 冷却命中 / 异常 = <see langword="false"/>）。</param>
/// <param name="CallLogUid">写入的 <c>CallLog.Uid</c>。</param>
/// <param name="SkipReason">跳过原因（<see langword="null"/> = 待播）。</param>
/// <param name="Enqueued">是否已入 TTS 队列（仅 <c>SkipReason==null</c> 时可能为真）。</param>
/// <param name="DroppedByCooldown">判定全中但冷却命中被丢弃（不写行）。</param>
public sealed record AutoAllExpoOutcome(
    bool Triggered,
    Guid? CallLogUid,
    string? SkipReason,
    bool Enqueued,
    bool DroppedByCooldown = false)
{
    /// <summary>未触发（任一判定不中 / 异常兜底）。</summary>
    public static AutoAllExpoOutcome NotTriggered { get; } = new(false, null, null, false);

    /// <summary>判定全中但冷却命中 → 丢弃（不写行）。</summary>
    public static AutoAllExpoOutcome CooldownDropped { get; } = new(false, null, null, false, DroppedByCooldown: true);

    /// <summary>已写一行 <c>CallLog</c>。</summary>
    /// <param name="callLogUid">写入行主键。</param>
    /// <param name="skipReason">跳过原因（<see langword="null"/> = 待播）。</param>
    /// <param name="enqueued">是否入队。</param>
    public static AutoAllExpoOutcome Written(Guid callLogUid, string? skipReason, bool enqueued)
        => new(true, callLogUid, skipReason, enqueued);
}
