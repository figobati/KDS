namespace Kds.Api.Services;

using System.Globalization;
using System.Text;
using Dapper;
using Kds.Api.Contracts;
using Kds.Api.Snapshot;
using Kds.Core;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// 已完成查询（<c>GET /api/Terminal/{terminalId}/Completed</c>，PRD 06 §181 ③ / PRD 08 §10.5.5 / PRD 04 §3.9）。
/// </summary>
/// <remarks>
/// <para>
/// <b>唯一的非热路径读</b>：走 Dapper 只读 SQL（复用 <see cref="KdsDbContext"/> 的库连接），
/// 只读 <c>OrderDetail</c> 终态行 + <c>OrderHeader</c> / <c>DiningTable</c> 关联 + <c>OperationLog</c>（实时算可撤销性），
/// 不碰写路径、不查内存投影（内存投影只装在制行）。
/// </para>
/// <para>
/// <b>条目口径</b>：本营业日（<c>BusinessDate</c>）内的终态行 <c>Done</c> / <c>Cancelled</c> / <c>Closed</c>
/// （<c>Void</c> 不进本视图，PRD 03 §2.15.1）。退菜行直达 <c>Cancelled</c> 进本视图；
/// 半退行拆两条（<c>Cancelled</c> 退 N 份 + <c>Done</c> 完成 M 份，按 <c>DetailId + 终态类型</c>，PRD 04 §3.9）。
/// </para>
/// <para>
/// <b>双引擎</b>：SQL 走标准子集（SQLite 的 <c>decimal</c> 存 TEXT，故份数比较用 <c>CAST(... AS REAL)</c>；
/// 分页子句按 provider 选 <c>LIMIT/OFFSET</c> 或 <c>OFFSET/FETCH</c>，集中在本类一处）。
/// </para>
/// </remarks>
/// <param name="db">门店运行库上下文（只取其连接做只读 Dapper 查询）。</param>
/// <param name="snapshot">内存投影（门店撤销配置 / 屏配置校验）。</param>
public sealed class CompletedQueryService(KdsDbContext db, MasterSnapshot snapshot)
{
    /// <summary>缺省每页条数（客户端未传 <c>pageSize</c> 时）。</summary>
    public const int DefaultPageSize = 30;

    /// <summary>服务端兜底每页上限（PRD 08 §10.5.5：客户端按屏高算 pageSize，服务端仍兜底 200）。</summary>
    public const int MaxPageSize = 200;

    private const string MarkDone = "Done";
    private const string MarkCancelled = "Cancelled";
    private const string MarkClosed = "Closed";

    private const string UndoDisabled = "UNDO_DISABLED";
    private const string UndoNoOperation = "NO_OPERATION";
    private const string UndoTerminalBlocked = "TERMINAL_BLOCKED";

    /// <summary>
    /// 已完成条目的统一投影：三条终态分支 <c>UNION ALL</c> 成同一行结构（列名与 <see cref="EntryRow"/> 对齐）。
    /// </summary>
    /// <remarks>
    /// 排序 / 分页 / 筛选都在外层做；内层只产出「条目」并给出统一的 <c>CompletedAt</c>（排序键）。
    /// <c>CompletedAt</c> 取 EF 落库的统一文本格式，SQLite 下同偏移的文本序与时间序一致。
    /// </remarks>
    private const string EntrySql = """
        SELECT
            d.DetailId AS DetailId,
            d.OrderId AS OrderId,
            h.PosOrderNo AS PosOrderNo,
            d.LineNo AS LineNo,
            d.DishName AS DishName,
            COALESCE(NULLIF(d.TableNo, ''), t.TableCode) AS TableNo,
            d.Qty AS Qty,
            d.CompletedQty AS CompletedQty,
            d.CancelledQty AS CancelledQty,
            d.VoidQty AS VoidQty,
            d.WorkflowStage AS WorkflowStage,
            d.LastBumpStage AS LastBumpStage,
            d.LastBumpTerminalId AS LastBumpTerminalId,
            d.LastBumpOperator AS LastBumpOperator,
            d.StageCompleteTime AS StageCompleteTime,
            d.LastBumpAt AS LastBumpAt,
            d.CancelReason AS CancelReason,
            d.CancelAt AS CancelAt,
            d.CancelBy AS CancelBy,
            d.ClosedAt AS ClosedAt,
            d.StatusUpdatedAt AS StatusUpdatedAt,
            d.Version AS Version,
            'Done' AS TerminalMark,
            COALESCE(d.StageCompleteTime, d.LastBumpAt, d.StatusUpdatedAt) AS CompletedAt
        FROM OrderDetail d
        INNER JOIN OrderHeader h ON h.OrderId = d.OrderId
        LEFT JOIN DiningTable t ON t.Uid = d.TableId
        WHERE d.WorkflowStage = 'Done' AND d.IsDeleted = 0 AND h.IsDeleted = 0 AND d.BusinessDate = @BusinessDate
        UNION ALL
        SELECT
            d.DetailId AS DetailId,
            d.OrderId AS OrderId,
            h.PosOrderNo AS PosOrderNo,
            d.LineNo AS LineNo,
            d.DishName AS DishName,
            COALESCE(NULLIF(d.TableNo, ''), t.TableCode) AS TableNo,
            d.Qty AS Qty,
            d.CompletedQty AS CompletedQty,
            d.CancelledQty AS CancelledQty,
            d.VoidQty AS VoidQty,
            d.WorkflowStage AS WorkflowStage,
            d.LastBumpStage AS LastBumpStage,
            d.LastBumpTerminalId AS LastBumpTerminalId,
            d.LastBumpOperator AS LastBumpOperator,
            d.StageCompleteTime AS StageCompleteTime,
            d.LastBumpAt AS LastBumpAt,
            d.CancelReason AS CancelReason,
            d.CancelAt AS CancelAt,
            d.CancelBy AS CancelBy,
            d.ClosedAt AS ClosedAt,
            d.StatusUpdatedAt AS StatusUpdatedAt,
            d.Version AS Version,
            'Cancelled' AS TerminalMark,
            COALESCE(d.CancelAt, d.StatusUpdatedAt) AS CompletedAt
        FROM OrderDetail d
        INNER JOIN OrderHeader h ON h.OrderId = d.OrderId
        LEFT JOIN DiningTable t ON t.Uid = d.TableId
        WHERE d.WorkflowStage IN ('Cancelled', 'Done', 'Closed')
            AND CAST(d.CancelledQty AS REAL) > 0
            AND d.IsDeleted = 0 AND h.IsDeleted = 0 AND d.BusinessDate = @BusinessDate
        UNION ALL
        SELECT
            d.DetailId AS DetailId,
            d.OrderId AS OrderId,
            h.PosOrderNo AS PosOrderNo,
            d.LineNo AS LineNo,
            d.DishName AS DishName,
            COALESCE(NULLIF(d.TableNo, ''), t.TableCode) AS TableNo,
            d.Qty AS Qty,
            d.CompletedQty AS CompletedQty,
            d.CancelledQty AS CancelledQty,
            d.VoidQty AS VoidQty,
            d.WorkflowStage AS WorkflowStage,
            d.LastBumpStage AS LastBumpStage,
            d.LastBumpTerminalId AS LastBumpTerminalId,
            d.LastBumpOperator AS LastBumpOperator,
            d.StageCompleteTime AS StageCompleteTime,
            d.LastBumpAt AS LastBumpAt,
            d.CancelReason AS CancelReason,
            d.CancelAt AS CancelAt,
            d.CancelBy AS CancelBy,
            d.ClosedAt AS ClosedAt,
            d.StatusUpdatedAt AS StatusUpdatedAt,
            d.Version AS Version,
            'Closed' AS TerminalMark,
            COALESCE(d.ClosedAt, d.StatusUpdatedAt) AS CompletedAt
        FROM OrderDetail d
        INNER JOIN OrderHeader h ON h.OrderId = d.OrderId
        LEFT JOIN DiningTable t ON t.Uid = d.TableId
        WHERE d.WorkflowStage = 'Closed' AND d.IsDeleted = 0 AND h.IsDeleted = 0 AND d.BusinessDate = @BusinessDate
        """;

    /// <summary>
    /// 该明细最近的划单操作（实时可撤销性判定用；按 <c>OccurredAt DESC, CAST(VersionAt AS INTEGER) DESC</c> 取第一条）。
    /// 时间戳秒级截断，同秒多划时须用逐次递增的 <c>VersionAt</c> 作数值化决胜键，否则返回顺序不定会取到前一划。
    /// </summary>
    private const string OperationSql = """
        SELECT
            Uid AS Uid,
            DetailId AS DetailId,
            FromStage AS FromStage,
            ToStage AS ToStage,
            FromStatus AS FromStatus,
            VersionAt AS VersionAt,
            RevertedAt AS RevertedAt,
            OccurredAt AS OccurredAt
        FROM OperationLog
        WHERE Action = 'StageComplete' AND Result = 'Success' AND DetailId IN @DetailIds
        ORDER BY OccurredAt DESC, CAST(VersionAt AS INTEGER) DESC
        """;

    /// <summary>查询已完成视图（分页）。</summary>
    /// <param name="terminalId">终端 <c>Uid</c>（路由参数）。</param>
    /// <param name="businessDate">营业日（必填，PRD 08 §10.5.5：客户端不得用本机日期）。</param>
    /// <param name="keyword">关键词（菜品名 / 桌号 / 单号 LIKE，忽略首尾空格）。</param>
    /// <param name="onlySelf">只看本机完成（任务卡参数名）。</param>
    /// <param name="mine">只看本机完成（PRD 参数名：<c>mine=1</c>）；与 <paramref name="onlySelf"/> 任一为真即生效。</param>
    /// <param name="stage">工序筛选：<c>Prep</c>/<c>Cook</c>/<c>Expo</c> 按完成工序；<c>Done</c>/<c>Cancelled</c>/<c>Closed</c> 按终止标记。</param>
    /// <param name="page">页码（1 起；缺省 / 非正数 = 1）。</param>
    /// <param name="pageSize">每页条数（缺省 / 非正数 = 30；上限 200）。</param>
    /// <param name="now">服务端当前时刻（可撤销时间窗判定）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<CompletedResponse>> GetCompletedAsync(
        Guid terminalId,
        DateOnly? businessDate,
        string? keyword,
        bool? onlySelf,
        string? mine,
        string? stage,
        int? page,
        int? pageSize,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (!snapshot.TryGetTerminal(terminalId, out var terminal))
        {
            return ApiOutcome<CompletedResponse>.Fail(ErrorCode.Unauthorized, "TerminalNotFound");
        }

        if (!terminal.IsEnabled)
        {
            return ApiOutcome<CompletedResponse>.Fail(ErrorCode.TerminalDisabled);
        }

        if (businessDate is null)
        {
            return ApiOutcome<CompletedResponse>.Fail(ErrorCode.ValidationFailed, "MissingBusinessDate");
        }

        var selfFilter = ResolveOnlySelf(onlySelf, mine, out var mineError);
        if (mineError is not null)
        {
            return ApiOutcome<CompletedResponse>.Fail(mineError);
        }

        var stageError = ResolveStage(terminal, stage, out var stageColumn, out var stageValue);
        if (stageError is not null)
        {
            return ApiOutcome<CompletedResponse>.Fail(stageError);
        }

        var resolvedPage = page is > 0 ? page.Value : 1;
        var resolvedPageSize = pageSize is > 0 ? pageSize.Value : DefaultPageSize;
        if (resolvedPageSize > MaxPageSize)
        {
            resolvedPageSize = MaxPageSize;
        }

        var parameters = new DynamicParameters();
        parameters.Add("@BusinessDate", businessDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        var filterSql = new StringBuilder();
        if (selfFilter)
        {
            // 只看本机完成：只算 Done 条目，且最后划单终端 = 本屏（PRD 08 §10.5.5：按 LastBumpTerminalId 过滤）
            filterSql.Append(" AND e.TerminalMark = 'Done' AND e.LastBumpTerminalId = @TerminalId");
            parameters.Add("@TerminalId", terminalId);
        }

        var trimmedKeyword = keyword?.Trim();
        if (!string.IsNullOrEmpty(trimmedKeyword))
        {
            filterSql.Append(
                " AND (e.DishName LIKE @Keyword ESCAPE '\\' OR e.TableNo LIKE @Keyword ESCAPE '\\' OR e.PosOrderNo LIKE @Keyword ESCAPE '\\')");
            parameters.Add("@Keyword", "%" + EscapeLike(trimmedKeyword) + "%");
        }

        if (stageColumn is not null)
        {
            filterSql.Append(" AND ").Append(stageColumn).Append(" = @Stage");
            parameters.Add("@Stage", stageValue);
        }

        var filter = filterSql.ToString();
        var connection = db.Database.GetDbConnection();
        var total = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            $"SELECT COUNT(*) FROM ({EntrySql}) e WHERE 1 = 1{filter}",
            parameters,
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        var items = new List<CompletedItemDto>();
        var offset = (resolvedPage - 1) * resolvedPageSize;
        if (total > 0 && offset < total)
        {
            var paging = db.Database.IsSqlite()
                ? " LIMIT @PageSize OFFSET @Offset"
                : " OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY";
            parameters.Add("@PageSize", resolvedPageSize);
            parameters.Add("@Offset", offset);

            var rows = (await connection.QueryAsync<EntryRow>(new CommandDefinition(
                $"SELECT e.* FROM ({EntrySql}) e WHERE 1 = 1{filter}"
                + $" ORDER BY e.CompletedAt DESC, e.DetailId ASC, e.TerminalMark ASC{paging}",
                parameters,
                cancellationToken: cancellationToken)).ConfigureAwait(false)).ToList();

            if (rows.Count > 0)
            {
                var operations = await LoadLatestOperationsAsync(connection, rows, cancellationToken).ConfigureAwait(false);
                var store = snapshot.Store;
                foreach (var row in rows)
                {
                    items.Add(ToDto(row, terminalId, operations, store, now));
                }
            }
        }

        return ApiOutcome<CompletedResponse>.Ok(new CompletedResponse(
            ErrorCode.Ok.ToWireName(),
            businessDate.Value,
            total,
            resolvedPage,
            resolvedPageSize,
            items));
    }

    /// <summary>逐个明细取最近一次成功的划单操作（一次查询取全量，循环内纯内存——红线 7）。</summary>
    private static async Task<IReadOnlyDictionary<string, OperationRow>> LoadLatestOperationsAsync(
        System.Data.Common.DbConnection connection,
        IReadOnlyList<EntryRow> rows,
        CancellationToken cancellationToken)
    {
        var detailIds = rows.Select(row => row.DetailId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var logs = await connection.QueryAsync<OperationRow>(new CommandDefinition(
            OperationSql,
            new { DetailIds = detailIds },
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        var latest = new Dictionary<string, OperationRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var log in logs)
        {
            if (!latest.ContainsKey(log.DetailId))
            {
                latest[log.DetailId] = log;
            }
        }

        return latest;
    }

    /// <summary>行 → DTO（份数 / 终止标记 / 实时可撤销性都在这里组装）。</summary>
    private static CompletedItemDto ToDto(
        EntryRow row,
        Guid terminalId,
        IReadOnlyDictionary<string, OperationRow> operations,
        StoreState store,
        DateTimeOffset now)
    {
        var detailId = Guid.Parse(row.DetailId);
        var mark = row.TerminalMark;
        var rawQty = ParseDecimal(row.Qty);
        var completedQtyRaw = ParseDecimal(row.CompletedQty);
        var cancelledQtyRaw = ParseDecimal(row.CancelledQty);
        var voidQty = ParseDecimal(row.VoidQty);
        var lastBumpTerminalId = ParseNullableGuid(row.LastBumpTerminalId);

        decimal qty;
        decimal completedQty;
        switch (mark)
        {
            case MarkCancelled:
                // 退菜直入行：Qty = 退菜份数，CompletedQty 恒 0
                qty = cancelledQtyRaw;
                completedQty = 0m;
                break;
            case MarkClosed:
                qty = Math.Max(0m, rawQty - cancelledQtyRaw);
                completedQty = completedQtyRaw;
                break;
            default:
                // 正常完成 / 半退行的「完成 M 份」：Qty = 完成份数
                completedQty = completedQtyRaw;
                qty = completedQtyRaw;
                break;
        }

        var isSelfCompleted = mark == MarkDone && lastBumpTerminalId == terminalId;
        var workflowStage = ParseWorkflowStage(row.WorkflowStage);
        var version = int.Parse(row.Version, CultureInfo.InvariantCulture);

        var undoable = false;
        string? undoBlockedReason;
        if (mark != MarkDone)
        {
            // 退菜（D14）/ 跨日清理不可撤销（PRD 03 §2.19.1：终态且已定性）
            undoBlockedReason = UndoTerminalBlocked;
        }
        else
        {
            operations.TryGetValue(row.DetailId, out var operation);
            undoBlockedReason = ComputeUndoBlockedReason(operation, workflowStage, version, store, now);
            undoable = undoBlockedReason is null;
        }

        var isCancelled = mark == MarkCancelled;
        return new CompletedItemDto(
            detailId,
            Guid.Parse(row.OrderId),
            row.PosOrderNo,
            int.Parse(row.LineNo, CultureInfo.InvariantCulture),
            row.DishName,
            string.IsNullOrEmpty(row.TableNo) ? null : row.TableNo,
            string.IsNullOrEmpty(row.TableNo) ? null : row.TableNo,
            qty,
            completedQty,
            mark,
            string.IsNullOrWhiteSpace(row.LastBumpStage) ? row.WorkflowStage : row.LastBumpStage,
            isCancelled ? row.CancelReason : null,
            isCancelled ? ParseNullableTimestamp(row.CancelAt) : null,
            isCancelled ? row.CancelBy : null,
            ParseTimestamp(row.CompletedAt),
            mark == MarkClosed ? ParseNullableTimestamp(row.ClosedAt) : null,
            undoable,
            undoBlockedReason,
            row.LastBumpOperator,
            lastBumpTerminalId,
            lastBumpTerminalId,
            isSelfCompleted,
            voidQty > 0m);
    }

    /// <summary>
    /// 服务端实时算可撤销性（PRD 03 §2.19.1 四条，判定顺序与 <see cref="UndoPolicy"/> 一致）。
    /// </summary>
    /// <returns>可撤返回 <see langword="null"/>；否则返回不可撤原因（线上错误码 / 机器可读标记）。</returns>
    private static string? ComputeUndoBlockedReason(
        OperationRow? operation,
        WorkflowStage currentStage,
        int version,
        StoreState store,
        DateTimeOffset now)
    {
        if (!store.EnableUndo)
        {
            return UndoDisabled;
        }

        if (operation is null)
        {
            // 行在 Done 但没有划单操作记录（非三态划单路径到达的终态）——没有可撤的那一手
            return UndoNoOperation;
        }

        if (!string.IsNullOrWhiteSpace(operation.RevertedAt))
        {
            return ErrorCode.UndoAlreadyReverted.ToWireName();
        }

        if (now - ParseTimestamp(operation.OccurredAt) > TimeSpan.FromSeconds(store.UndoWindowSeconds))
        {
            return ErrorCode.UndoWindowExpired.ToWireName();
        }

        var toStage = ParseNullableWorkflowStage(operation.ToStage);
        var stageDecision = StageGuards.CheckUndoStage(currentStage, toStage);
        if (!stageDecision.IsAllowed)
        {
            return stageDecision.ErrorCode.ToWireName();
        }

        if (operation.VersionAt is null
            || !int.TryParse(operation.VersionAt, NumberStyles.Integer, CultureInfo.InvariantCulture, out var versionAt)
            || version != versionAt + 1)
        {
            return ErrorCode.UndoConflict.ToWireName();
        }

        return null;
    }

    /// <summary>解析 <c>onlySelf</c>（bool）与 <c>mine</c>（PRD：<c>mine=1</c>）两个参数名。</summary>
    private static bool ResolveOnlySelf(bool? onlySelf, string? mine, out ApiError? error)
    {
        error = null;
        var mineFlag = false;
        if (!string.IsNullOrWhiteSpace(mine))
        {
            switch (mine.Trim().ToLowerInvariant())
            {
                case "1":
                case "true":
                case "yes":
                    mineFlag = true;
                    break;
                case "0":
                case "false":
                case "no":
                    break;
                default:
                    error = ApiError.From(ErrorCode.ValidationFailed, "InvalidMine:" + mine);
                    return false;
            }
        }

        return (onlySelf ?? false) || mineFlag;
    }

    /// <summary>解析 <c>?stage=</c>：工序（Prep/Cook/Expo）按完成工序过滤并校验本屏可见性；终态标记按 <c>TerminalMark</c> 过滤。</summary>
    private static ApiError? ResolveStage(
        TerminalState terminal,
        string? stage,
        out string? stageColumn,
        out string? stageValue)
    {
        stageColumn = null;
        stageValue = null;
        if (string.IsNullOrWhiteSpace(stage))
        {
            return null;
        }

        var token = stage.Trim();
        if (Enum.TryParse<Stage>(token, ignoreCase: true, out var workStage) && Enum.IsDefined(workStage))
        {
            if (!terminal.SeesStage(workStage))
            {
                return ApiError.From(ErrorCode.StageNotVisible, "Stage:" + token);
            }

            stageColumn = "e.LastBumpStage";
            stageValue = workStage.ToString();
            return null;
        }

        if (Enum.TryParse<WorkflowStage>(token, ignoreCase: true, out var terminalStage) && Enum.IsDefined(terminalStage))
        {
            stageColumn = "e.TerminalMark";
            stageValue = terminalStage.ToString();
            return null;
        }

        return ApiError.From(ErrorCode.ValidationFailed, "UnknownStage:" + token);
    }

    /// <summary>LIKE 通配符转义（配合 <c>ESCAPE '\'</c>）。</summary>
    private static string EscapeLike(string value) => value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal);

    private static decimal ParseDecimal(string raw) => decimal.Parse(raw, NumberStyles.Number, CultureInfo.InvariantCulture);

    private static Guid? ParseNullableGuid(string? raw) => string.IsNullOrWhiteSpace(raw) ? null : Guid.Parse(raw);

    private static DateTimeOffset ParseTimestamp(string raw) =>
        DateTimeOffset.Parse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static DateTimeOffset? ParseNullableTimestamp(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? null : ParseTimestamp(raw);

    private static WorkflowStage ParseWorkflowStage(string raw) =>
        Enum.TryParse<WorkflowStage>(raw, ignoreCase: true, out var stage) ? stage : WorkflowStage.Pending;

    private static WorkflowStage? ParseNullableWorkflowStage(string? raw) =>
        string.IsNullOrWhiteSpace(raw) || !Enum.TryParse<WorkflowStage>(raw, ignoreCase: true, out var stage)
            ? null
            : stage;

    /// <summary>Dapper 行（全按字符串读：SQLite 把 decimal/Guid/DateTimeOffset 都存 TEXT，SQL Server 下由 Dapper 转字符串）。</summary>
    private sealed class EntryRow
    {
        public string DetailId { get; set; } = string.Empty;

        public string OrderId { get; set; } = string.Empty;

        public string PosOrderNo { get; set; } = string.Empty;

        public string LineNo { get; set; } = string.Empty;

        public string DishName { get; set; } = string.Empty;

        public string? TableNo { get; set; }

        public string Qty { get; set; } = string.Empty;

        public string CompletedQty { get; set; } = string.Empty;

        public string CancelledQty { get; set; } = string.Empty;

        public string VoidQty { get; set; } = string.Empty;

        public string WorkflowStage { get; set; } = string.Empty;

        public string? LastBumpStage { get; set; }

        public string? LastBumpTerminalId { get; set; }

        public string? LastBumpOperator { get; set; }

        public string? StageCompleteTime { get; set; }

        public string? LastBumpAt { get; set; }

        public string? CancelReason { get; set; }

        public string? CancelAt { get; set; }

        public string? CancelBy { get; set; }

        public string? ClosedAt { get; set; }

        public string? StatusUpdatedAt { get; set; }

        public string Version { get; set; } = string.Empty;

        public string TerminalMark { get; set; } = string.Empty;

        public string CompletedAt { get; set; } = string.Empty;
    }

    /// <summary>Dapper 行（<c>OperationLog</c> 最近划单操作）。</summary>
    private sealed class OperationRow
    {
        public string Uid { get; set; } = string.Empty;

        public string DetailId { get; set; } = string.Empty;

        public string? FromStage { get; set; }

        public string? ToStage { get; set; }

        public string? FromStatus { get; set; }

        public string? VersionAt { get; set; }

        public string? RevertedAt { get; set; }

        public string OccurredAt { get; set; } = string.Empty;
    }
}
