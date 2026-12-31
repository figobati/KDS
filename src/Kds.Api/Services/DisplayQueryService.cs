namespace Kds.Api.Services;

using Kds.Api.Contracts;
using Kds.Api.Snapshot;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Core.Engine;
using Kds.Core.Reference;
using Kds.Workflow.Display;

/// <summary>
/// 屏幕数据查询（<c>GET /api/Terminal/{terminalId}/ActiveItems</c>）。
/// </summary>
/// <remarks>
/// 全程吃 <see cref="MasterSnapshot"/> 的内存投影：**0 次 DB 查询**（红线 1），
/// 组装顺序交给 Workflow 的 <see cref="DisplayAssembler"/>（过滤 → 分组 → MergeKey），本服务只做参数解析与 DTO 映射。
/// </remarks>
public sealed class DisplayQueryService(MasterSnapshot snapshot)
{
    /// <summary>取一块屏的当前全量菜品。</summary>
    /// <param name="terminalId">终端 <c>Uid</c>。</param>
    /// <param name="stagesCsv"><c>?stages=Prep,Cook</c>：本次请求的工序子集；空 = 本屏可见工序全部。</param>
    /// <param name="view"><c>?view=TableMode|DishMode</c>；空 = 本屏缺省视图。</param>
    /// <param name="singlePortion"><c>?singlePortion=true</c>：屏端「拆成单份」开关。</param>
    /// <param name="now">ServerNow。</param>
    public ApiOutcome<ActiveItemsResponse> GetActiveItems(
        Guid terminalId,
        string? stagesCsv,
        string? view,
        bool singlePortion,
        DateTimeOffset now)
    {
        if (!snapshot.TryGetTerminal(terminalId, out var terminal))
        {
            // 屏不存在：按 PRD「terminalId 无效 → 重新绑定终端」口径返回 UNAUTHORIZED（401），不在闭合错误码里新造值
            return ApiOutcome<ActiveItemsResponse>.Fail(ErrorCode.Unauthorized, "TerminalNotFound");
        }

        if (!terminal.IsEnabled)
        {
            return ApiOutcome<ActiveItemsResponse>.Fail(ErrorCode.TerminalDisabled);
        }

        var stagesError = ResolveStages(terminal, stagesCsv, out var screen);
        if (stagesError is not null)
        {
            return ApiOutcome<ActiveItemsResponse>.Fail(stagesError);
        }

        var viewError = ResolveView(view, terminal.DefaultView, out var viewMode);
        if (viewError is not null)
        {
            return ApiOutcome<ActiveItemsResponse>.Fail(viewError);
        }

        var lineByDetailId = new Dictionary<Guid, LineState>();
        var timeoutByDetailId = new Dictionary<Guid, TimeoutPolicy.TimeoutState>();
        var rows = new List<DisplayRow>();
        foreach (var line in snapshot.QueryLines())
        {
            if (!line.TryGetStage(out var stage))
            {
                continue;
            }

            // 超时/预警按**请求时刻**重算（不改快照，快照里的 IsTimeoutNow 只是加载时刻的值）；
            // 同时刷新 MergeKeyInput.IsTimeoutNow，保证 Merge_Timeout 归集键与展示同口径。
            var timeout = EvaluateTimeout(line, now);
            var fresh = RefreshTimeout(line, timeout);
            lineByDetailId[line.DetailId] = fresh;
            timeoutByDetailId[line.DetailId] = timeout;
            rows.Add(fresh.ToDisplayRow(stage, singlePortion));
        }

        var assembly = DisplayAssembler.Assemble(new DisplayAssemblyRequest(
            screen,
            viewMode,
            rows)
        {
            BaseRule = terminal.MergeRule,
            StageOverrides = terminal.StageOverrides,
            SinglePortion = singlePortion,
        });

        var details = new List<DetailRowDto>(assembly.Rows.Count);
        foreach (var row in assembly.Rows)
        {
            if (lineByDetailId.TryGetValue(row.DetailId, out var line)
                && timeoutByDetailId.TryGetValue(row.DetailId, out var timeout))
            {
                details.Add(ToDto(row, line, timeout, now));
            }
        }

        var cards = new List<CardSummaryDto>(assembly.Cards.Count);
        foreach (var card in assembly.Cards)
        {
            cards.Add(ToDto(card));
        }

        var warnings = new List<string>(assembly.Warnings.Count);
        foreach (var warning in assembly.Warnings)
        {
            warnings.Add(warning.ToString());
        }

        return ApiOutcome<ActiveItemsResponse>.Ok(new ActiveItemsResponse(
            ErrorCode.Ok.ToWireName(),
            snapshot.Revision,
            now,
            details,
            cards,
            assembly.SourceRowCount,
            assembly.FilteredOutCount,
            warnings));
    }

    /// <summary>解析 <c>?stages=</c>：缺省 = 本屏可见工序；显式值必须全部落在本屏可见范围内（越权返回 <c>STAGE_NOT_VISIBLE</c>）。</summary>
    private static ApiError? ResolveStages(TerminalState terminal, string? stagesCsv, out ScreenScope screen)
    {
        screen = terminal.Screen;
        if (string.IsNullOrWhiteSpace(stagesCsv))
        {
            return null;
        }

        var requested = new List<Stage>();
        foreach (var token in stagesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Enum.TryParse<Stage>(token, ignoreCase: true, out var stage) || !Enum.IsDefined(stage))
            {
                return ApiError.From(ErrorCode.ValidationFailed, "UnknownStage:" + token);
            }

            if (!terminal.SeesStage(stage))
            {
                return ApiError.From(ErrorCode.StageNotVisible, "Stage:" + token);
            }

            requested.Add(stage);
        }

        if (requested.Count > 0)
        {
            screen = terminal.ScreenWith(EffectiveStageSet.Of([.. requested]));
        }

        return null;
    }

    /// <summary>
    /// 单行是否落在该屏三维范围内（增量推送 / <c>Poll</c> 判定「这一屏该不该看到这一行」）。
    /// </summary>
    /// <remarks>
    /// 复用组装 pipeline 的**同一条过滤规则**（<c>RowVisibility</c> 三维：工序 × 档口 × 桌台/区域），
    /// 不另写一份判定——两份判定迟早会分歧，那正是「全量能看见、增量看不见」这类幽灵 bug 的来源。
    /// </remarks>
    /// <param name="terminal">屏配置。</param>
    /// <param name="line">行投影（当前或变更前）。</param>
    /// <param name="singlePortion">屏端「拆成单份」开关。</param>
    public bool IsVisibleTo(TerminalState terminal, LineState line, bool singlePortion)
        => TryAssembleSingle(terminal, line, singlePortion, out _);

    /// <summary>
    /// 把单行组装成 <see cref="DetailRowDto"/>（不可见则返回 <see langword="false"/>，<paramref name="row"/> 为 <see langword="null"/>）。
    /// </summary>
    /// <param name="terminal">屏配置。</param>
    /// <param name="line">行投影（**当前**状态，增量里不带历史快照）。</param>
    /// <param name="view">视图（缺省 = 本屏缺省视图）。</param>
    /// <param name="singlePortion">屏端「拆成单份」开关。</param>
    /// <param name="now">ServerNow（等待时长基准）。</param>
    /// <param name="row">组装结果。</param>
    public bool TryBuildDetailRow(
        TerminalState terminal,
        LineState line,
        DisplayViewMode view,
        bool singlePortion,
        DateTimeOffset now,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out DetailRowDto? row)
    {
        row = null;
        var timeout = EvaluateTimeout(line, now);
        var fresh = RefreshTimeout(line, timeout);
        if (!TryAssembleSingle(terminal, fresh, singlePortion, out var assembled, view))
        {
            return false;
        }

        row = ToDto(assembled, fresh, timeout, now);
        return true;
    }

    /// <summary>
    /// 按 <paramref name="now"/> 实时判定超时 / 预警（与 <c>SnapshotLoader</c> 同一套输入、同一条 <see cref="TimeoutPolicy"/> 公式）。
    /// </summary>
    private TimeoutPolicy.TimeoutState EvaluateTimeout(LineState line, DateTimeOffset now)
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

        return TimeoutPolicy.Evaluate(input, line.Line.TotalTimeoutSeconds, store.WarnRatio, now);
    }

    /// <summary>把实时超时结果刷进行投影（<see cref="LineState.IsTimeoutNow"/> + 归集输入，纯内存不改快照）。</summary>
    private static LineState RefreshTimeout(LineState line, TimeoutPolicy.TimeoutState timeout)
    {
        var isTimeout = timeout.IsTimeout;
        return line.IsTimeoutNow == isTimeout && line.Merge.IsTimeoutNow == isTimeout
            ? line
            : line with
            {
                IsTimeoutNow = isTimeout,
                Merge = line.Merge with { IsTimeoutNow = isTimeout },
            };
    }

    private static bool TryAssembleSingle(
        TerminalState terminal,
        LineState line,
        bool singlePortion,
        out AssembledRow assembled,
        DisplayViewMode? view = null)
    {
        assembled = default;
        if (!line.TryGetStage(out var stage))
        {
            // 终态行（Done / Cancelled / Closed）不作业视图，也不推增量
            return false;
        }

        var assembly = DisplayAssembler.Assemble(new DisplayAssemblyRequest(
            terminal.Screen,
            view ?? terminal.DefaultView,
            [line.ToDisplayRow(stage, singlePortion)])
        {
            BaseRule = terminal.MergeRule,
            StageOverrides = terminal.StageOverrides,
            SinglePortion = singlePortion,
        });

        if (assembly.Rows.Count == 0)
        {
            return false;
        }

        assembled = assembly.Rows[0];
        return true;
    }

    /// <summary>解析 <c>?view=</c>。</summary>
    internal static ApiError? ResolveView(string? view, DisplayViewMode fallback, out DisplayViewMode mode)
    {
        mode = fallback;
        if (string.IsNullOrWhiteSpace(view))
        {
            return null;
        }

        if (!Enum.TryParse<DisplayViewMode>(view, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
        {
            return ApiError.From(ErrorCode.ValidationFailed, "UnknownView:" + view);
        }

        mode = parsed;
        return null;
    }

    private DetailRowDto ToDto(AssembledRow row, LineState line, TimeoutPolicy.TimeoutState timeout, DateTimeOffset now)
    {
        var snapshotLine = line.Line;
        var waitSeconds = snapshotLine.IsHold
            ? 0
            : (int)Math.Max(
                0,
                Math.Round(
                    (now - (snapshotLine.LastFireAt ?? snapshotLine.ProducedAt ?? now)).TotalSeconds,
                    MidpointRounding.AwayFromZero));

        string? tableNo = line.TableNo;
        string? tableName = line.TableName;
        if (snapshot.TryGetTable(snapshotLine.TableId, out var table))
        {
            tableNo ??= table.TableCode;
            tableName ??= table.TableName;
        }

        string? unit = null;
        var isSoldOut = false;
        var soldOutPending = false;
        if (line.DishItemId is { } dishItemId)
        {
            if (snapshot.TryGetDish(dishItemId, out var dish))
            {
                unit = dish.Unit;
                isSoldOut = dish.IsSoldOut;
            }

            // 沽清「申请中」标（设计 sold-out-void §9.4）：快照内存派生，0 查库
            soldOutPending = snapshot.TryGetSoldOut(dishItemId, out var soldOut) && soldOut.Pending;
        }

        // 行级告警 / 降级码（设计 stage-no-station-degradation §4.2）：0 查库（MatchedStationIds 是投影现成值）；
        // 二态门店恒 []；三态且该行命中档口集合为空 → ["STAGE_NO_STATION"]。屏端不得反推。
        string[] warnings = snapshot.Store.EnableWorkflowState && line.MatchedStationIds.Count == 0
            ? [StageWarningCodes.StageNoStation]
            : [];

        return new DetailRowDto(
            snapshotLine.DetailId,
            snapshotLine.OrderId,
            snapshotLine.TableId,
            snapshotLine.TableId == Guid.Empty ? null : tableNo,
            snapshotLine.TableId == Guid.Empty ? null : tableName,
            row.Row.AreaName,
            snapshotLine.LineNo,
            row.Row.Merge.MergeBaseName,
            row.Row.Merge.Spec,
            row.Row.Merge.Taste,
            row.Row.Merge.Method,
            snapshotLine.Qty,
            snapshotLine.CompletedQty,
            snapshotLine.CancelledQty,
            snapshotLine.RemainingQty,
            unit,
            row.Stage.ToString(),
            snapshotLine.StageStatus.ToString(),
            snapshotLine.Version,
            snapshotLine.IsRush,
            snapshotLine.IsRemind,
            snapshotLine.IsHold,
            (snapshotLine.GiftQty ?? 0m) > 0m,
            row.Row.Merge.IsComboItem,
            snapshotLine.GiftQty,
            timeout.IsTimeout,
            snapshotLine.TotalTimeoutSeconds,
            waitSeconds,
            row.CurrentKey.Value,
            isSoldOut,
            line.ItemNoticeName,
            line.OrderNoticeName,
            soldOutPending,
            snapshotLine.QtyStepSnapshot,
            snapshotLine.IsCrossDay,
            snapshotLine.CrossDayDays,
            line.SaleMode.ToString(),
            line.TableSortOrder,
            timeout.IsWarn,
            // 套餐标注字段（PRD 03 §2.12.2 / 08 §10.5.1）：行投影现成值，0 查库；ComboName 已在投影时按主语言解析
            line.ComboNo,
            line.ComboName,
            line.ComboSeq)
        {
            Warnings = warnings,
        };
    }

    private static CardSummaryDto ToDto(DisplayCard card)
    {
        var orderId = card.TableKey?.OrderId;
        var tableId = card.TableKey?.TableId;

        return new CardSummaryDto(
            card.Kind.ToString(),
            orderId,
            tableId,
            null,
            card.DishName,
            card.Stage?.ToString(),
            card.Key?.Value,
            card.RowCount,
            card.TotalQty,
            card.TotalRemainingQty);
    }
}
