namespace Kds.Api.Services;

using System.Globalization;
using System.Text.Json;
using Dapper;
using Kds.Api.Contracts;
using Kds.Api.Snapshot;
using Kds.Core.Domain.Enums;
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

    private const string ReasonTerminalNotFound = "TerminalNotFound";
    private const string ReasonEnableCallDisabled = "EnableCallDisabled";
    private const string ReasonMissingTableId = "MissingTableId";
    private const string ReasonMissingOrderId = "MissingOrderId";
    private const string ReasonTableNotInOrder = "TableNotInOrder";

    private const string SkipTemplateEmpty = "TemplateEmpty";
    private const string SkipQuietHours = "QuietHours";
    private const string SkipVoiceDisabled = "VoiceDisabled";
    private const string SkipNoTts = "NoTts";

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
                    Ignored: true));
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

            // c) 跳过原因优先级（设计 §5.3：空模板 → 静音 → 本屏语音关 → 无 TTS → 待播入队）
            var skipReason = ResolveSkipReason(
                templateBody,
                terminal,
                store,
                now,
                out var providerColumn,
                out var providerName);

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
                Ignored: false);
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
                RepeatCount: Math.Clamp(terminal.CallRepeatCount, VoiceDispatchService.MinRepeatCount, VoiceDispatchService.MaxRepeatCount),
                ProviderName: enqueueProvider);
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

    private static SemaphoreSlim[] CreateTableLocks()
    {
        var locks = new SemaphoreSlim[LockStripeCount];
        for (var i = 0; i < locks.Length; i++)
        {
            locks[i] = new SemaphoreSlim(1, 1);
        }

        return locks;
    }

    /// <summary>跳过原因 + <c>TtsProvider</c> 列值（设计 §5.3 优先级 1~5）。</summary>
    private string? ResolveSkipReason(
        string? templateBody,
        TerminalState terminal,
        StoreState store,
        DateTimeOffset now,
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

        // 3 手动叫号 ∧ !EnableVoice → VoiceDisabled（自动叫号不判此项）
        if (!terminal.EnableVoice)
        {
            return SkipVoiceDisabled;
        }

        // 4 TtsProvider 取不到可派发实现（Console / Http / CustomWebhook / 未识别）→ NoTts（列记配置原值）
        if (!registry.IsDispatchable(store.TtsProvider))
        {
            providerColumn = store.TtsProvider;
            return SkipNoTts;
        }

        // 5 否则（LocalSapi 已注册）→ 待播（SkipReason=NULL）→ 入队
        providerName = registry.Find(store.TtsProvider)!.Name;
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
