namespace Kds.Api.Diagnostics;

using System.Globalization;
using System.Text;
using Dapper;
using Kds.Api.Configuration;
using Kds.Api.Contracts;
using Kds.Core;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// <c>GET /api/Admin/Logs</c> 服务（设计 <c>docs/Design/archive-businessday-logs.md</c> §10.1）：
/// 管理端只读查询 <c>OperationLog</c> / <c>EventLog</c>（Dapper 读主库，走
/// <c>IX_OperationLog_Biz_Action</c> / <c>IX_EventLog_Time</c>；不涉作业热路径、不缓存、不写库）。
/// </summary>
/// <remarks>
/// 查询契约：
/// <list type="bullet">
/// <item><c>kind</c>：<c>Operation</c>（缺省）| <c>Event</c>；非法 → <c>InvalidKind</c>；</item>
/// <item><c>from</c>/<c>to</c>：<c>yyyy-MM-dd</c> 营业日，缺省 = 今日（<c>BusinessDayOf(now)</c>）；<c>from&gt;to</c> → <c>InvalidDateRange</c>；跨度 ≤ 31 天（含首尾）否则 <c>DateRangeTooLarge</c>；</item>
/// <item><c>page</c> 默认 1（&lt;1 → <c>InvalidPage</c>）；<c>pageSize</c> 1..200 默认 50（&gt;200 夹 200，&lt;1 → <c>InvalidPageSize</c>）；</item>
/// <item>排序：Operation <c>BusinessDate DESC, CreatedAt DESC, Uid ASC</c>；Event <c>ReceivedAt DESC, Uid ASC</c>；</item>
/// <item>Event 默认不返 <c>Payload</c>；<c>includePayload=true</c> 时含且截前 8KB、脱敏。</item>
/// </list>
/// </remarks>
public sealed class AdminLogsService
{
    private const string KindOperation = "Operation";
    private const string KindEvent = "Event";
    private const int DefaultPageSize = 50;
    private const int MaxPageSize = 200;
    private const int MaxDateRangeDays = 31;
    private const int MaxKeywordLength = 64;
    private const int MaxPayloadBytes = 8 * 1024;

    private static readonly string[] CanonicalActions =
    [
        "Approve", "BusinessDaySwitch", "CallTable", "ConfigChange", "CrossDayClose", "CrossDayResume",
        "DiningTableSync", "DiagnosticsExport", "ItemNotice", "ItemNotify", "ItemRemove", "ItemRename",
        "ItemSoldOut", "ItemSoldOutApprove", "ItemSoldOutExpire", "ItemSoldOutRelease", "ItemUnableToCook",
        "ItemVoid", "ItemVoidReason", "Maintenance", "MenuSync", "OrderCancel", "OrderCreate", "OrderHold",
        "OrderNotice", "OrderRelease", "OrderRemind", "OrderRush", "OrderSplit", "OrderUpdate", "Release",
        "RoutingSelfCheck", "StaffSync", "StageComplete", "StageUndo", "StationSync",
    ];

    private static readonly string[] CanonicalResults = ["Success", "Rejected"];

    private static readonly string[] CanonicalProcessStatuses = ["Pending", "Processed", "Failed", "Ignored"];

    private readonly KdsDbContext _db;
    private readonly KdsApiOptions _apiOptions;

    /// <summary>构造（scoped，与请求同 <see cref="KdsDbContext"/>）。</summary>
    /// <param name="db">主库上下文（Dapper 连接来源 + StoreConfig 读取）。</param>
    /// <param name="apiOptions">宿主参数（StoreId 兜底）。</param>
    public AdminLogsService(KdsDbContext db, KdsApiOptions apiOptions)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(apiOptions);
        _db = db;
        _apiOptions = apiOptions;
    }

    /// <summary>查询操作日志 / 事件日志（§10.1 完整契约）。</summary>
    /// <param name="kind"><c>Operation</c> | <c>Event</c>；缺省 <c>Operation</c>。</param>
    /// <param name="from">起始营业日（<c>yyyy-MM-dd</c>；缺省今日）。</param>
    /// <param name="to">结束营业日（<c>yyyy-MM-dd</c>；缺省今日）。</param>
    /// <param name="action">动作枚举名（仅 Operation；大小写不敏感）。</param>
    /// <param name="result"><c>Success</c> | <c>Rejected</c>（仅 Operation）。</param>
    /// <param name="eventType">事件类型（仅 Event；≤64）。</param>
    /// <param name="processStatus"><c>Pending</c> | <c>Processed</c> | <c>Failed</c> | <c>Ignored</c>（仅 Event）。</param>
    /// <param name="keyword">关键字（trim ≤64）。</param>
    /// <param name="traceId">TraceId（≤64，两 kind 均可；Operation 无该列 → 返回空集）。</param>
    /// <param name="includePayload">仅 Event；true 时返回截前 8KB 且脱敏的 Payload。</param>
    /// <param name="page">页码（≥1，缺省 1）。</param>
    /// <param name="pageSize">每页条数（1..200，缺省 50；&gt;200 夹 200）。</param>
    /// <param name="now">Master 时钟当前时刻（营业日缺省基准）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>查询结果或错误信封。</returns>
    public async Task<ApiOutcome<AdminLogsQueryResult>> GetLogsAsync(
        string? kind,
        string? from,
        string? to,
        string? action,
        string? result,
        string? eventType,
        string? processStatus,
        string? keyword,
        string? traceId,
        bool? includePayload,
        int? page,
        int? pageSize,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        // ① kind
        var normalizedKind = string.IsNullOrWhiteSpace(kind) ? KindOperation : kind.Trim();
        bool isEvent;
        if (string.Equals(normalizedKind, KindOperation, StringComparison.OrdinalIgnoreCase))
        {
            isEvent = false;
            normalizedKind = KindOperation;
        }
        else if (string.Equals(normalizedKind, KindEvent, StringComparison.OrdinalIgnoreCase))
        {
            isEvent = true;
            normalizedKind = KindEvent;
        }
        else
        {
            return Fail("InvalidKind");
        }

        // ② page / pageSize
        var pageNumber = 1;
        if (page is { } requestedPage)
        {
            if (requestedPage < 1)
            {
                return Fail("InvalidPage");
            }

            pageNumber = requestedPage;
        }

        var size = DefaultPageSize;
        if (pageSize is { } requestedSize)
        {
            if (requestedSize < 1)
            {
                return Fail("InvalidPageSize");
            }

            size = Math.Min(requestedSize, MaxPageSize);
        }

        // ③ keyword / traceId 长度
        var trimmedKeyword = keyword?.Trim();
        if (!string.IsNullOrEmpty(trimmedKeyword) && trimmedKeyword.Length > MaxKeywordLength)
        {
            return Fail("InvalidKeyword");
        }

        var trimmedTraceId = traceId?.Trim();
        if (!string.IsNullOrEmpty(trimmedTraceId) && trimmedTraceId.Length > MaxKeywordLength)
        {
            return Fail("InvalidTraceId");
        }

        // ④ StoreConfig（营业日起点 / StoreId）
        var storeConfig = await _db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        var startHour = storeConfig?.BusinessDayStartHour ?? 6;
        var storeId = string.IsNullOrWhiteSpace(storeConfig?.StoreId) ? _apiOptions.StoreId : storeConfig!.StoreId;
        var today = BusinessDay.BusinessDateOf(now, startHour);

        // ⑤ from / to 营业日
        var fromDate = today;
        if (!string.IsNullOrWhiteSpace(from))
        {
            if (!DateOnly.TryParseExact(
                    from.Trim(),
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out fromDate))
            {
                return Fail("InvalidFrom");
            }
        }

        var toDate = today;
        if (!string.IsNullOrWhiteSpace(to))
        {
            if (!DateOnly.TryParseExact(
                    to.Trim(),
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out toDate))
            {
                return Fail("InvalidTo");
            }
        }

        if (fromDate > toDate)
        {
            return Fail("InvalidDateRange");
        }

        if (toDate.DayNumber - fromDate.DayNumber + 1 > MaxDateRangeDays)
        {
            return Fail("DateRangeTooLarge");
        }

        var connection = _db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        return isEvent
            ? await QueryEventsAsync(
                    connection,
                    storeId,
                    startHour,
                    fromDate,
                    toDate,
                    eventType,
                    processStatus,
                    trimmedKeyword,
                    trimmedTraceId,
                    includePayload == true,
                    pageNumber,
                    size,
                    now,
                    cancellationToken)
                .ConfigureAwait(false)
            : await QueryOperationsAsync(
                    connection,
                    storeId,
                    fromDate,
                    toDate,
                    action,
                    result,
                    trimmedKeyword,
                    trimmedTraceId,
                    pageNumber,
                    size,
                    cancellationToken)
                .ConfigureAwait(false);
    }

    private async Task<ApiOutcome<AdminLogsQueryResult>> QueryOperationsAsync(
        System.Data.Common.DbConnection connection,
        string storeId,
        DateOnly fromDate,
        DateOnly toDate,
        string? action,
        string? result,
        string? keyword,
        string? traceId,
        int pageNumber,
        int pageSize,
        CancellationToken cancellationToken)
    {
        string? canonicalAction = null;
        if (!string.IsNullOrWhiteSpace(action))
        {
            canonicalAction = CanonicalActions.FirstOrDefault(
                candidate => string.Equals(candidate, action.Trim(), StringComparison.OrdinalIgnoreCase));
            if (canonicalAction is null)
            {
                return Fail("InvalidAction");
            }
        }

        string? canonicalResult = null;
        if (!string.IsNullOrWhiteSpace(result))
        {
            canonicalResult = CanonicalResults.FirstOrDefault(
                candidate => string.Equals(candidate, result.Trim(), StringComparison.OrdinalIgnoreCase));
            if (canonicalResult is null)
            {
                return Fail("InvalidResult");
            }
        }

        var parameters = new DynamicParameters();
        parameters.Add("StoreId", storeId);
        parameters.Add("FromDate", fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        parameters.Add("ToDate", toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        var where = new StringBuilder(" WHERE StoreId = @StoreId AND BusinessDate BETWEEN @FromDate AND @ToDate");
        if (canonicalAction is not null)
        {
            where.Append(" AND Action = @Action");
            parameters.Add("Action", canonicalAction);
        }

        if (canonicalResult is not null)
        {
            where.Append(" AND Result = @Result");
            parameters.Add("Result", canonicalResult);
        }

        if (!string.IsNullOrEmpty(keyword))
        {
            where.Append(
                " AND (OperatorName LIKE @Keyword ESCAPE '\\'"
                + " OR Remark LIKE @Keyword ESCAPE '\\'"
                + " OR AfterState LIKE @Keyword ESCAPE '\\')");
            parameters.Add("Keyword", "%" + EscapeLike(keyword) + "%");
        }

        if (!string.IsNullOrEmpty(traceId))
        {
            // OperationLog 无 TraceId 列（§10.1：按 trace 串联走 Event kind）→ 恒空集
            where.Append(" AND 1 = 0");
        }

        var whereSql = where.ToString();
        var total = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT COUNT(*) FROM OperationLog" + whereSql,
                parameters,
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        var items = new List<AdminOperationLogDto>();
        var skip = (long)(pageNumber - 1) * pageSize;
        if (total > 0 && skip < total)
        {
            var paging = _db.Database.IsSqlite()
                ? " LIMIT @PageSize OFFSET @Skip"
                : " OFFSET @Skip ROWS FETCH NEXT @PageSize ROWS ONLY";
            parameters.Add("PageSize", pageSize);
            parameters.Add("Skip", skip);
            const string selectColumns =
                "Uid, BusinessDate, CreatedAt, OccurredAt, TerminalId, OperatorName, Action, Result, OrderId, DetailId,"
                + " Stage, FromStage, ToStage, Qty, VersionAt, Remark, AfterState, BeforeState, WarningCodes";
            var rows = await connection.QueryAsync<OperationLogRow>(new CommandDefinition(
                    $"SELECT {selectColumns} FROM OperationLog{whereSql}"
                    + $" ORDER BY BusinessDate DESC, CreatedAt DESC, Uid ASC{paging}",
                    parameters,
                    cancellationToken: cancellationToken))
                .ConfigureAwait(false);
            foreach (var row in rows)
            {
                items.Add(ToOperationDto(row));
            }
        }

        return ApiOutcome<AdminLogsQueryResult>.Ok(new AdminLogsQueryResult(
            KindOperation,
            fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            pageNumber,
            pageSize,
            total,
            items,
            null));
    }

    private async Task<ApiOutcome<AdminLogsQueryResult>> QueryEventsAsync(
        System.Data.Common.DbConnection connection,
        string storeId,
        int startHour,
        DateOnly fromDate,
        DateOnly toDate,
        string? eventType,
        string? processStatus,
        string? keyword,
        string? traceId,
        bool includePayload,
        int pageNumber,
        int pageSize,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var trimmedEventType = eventType?.Trim();
        if (!string.IsNullOrEmpty(trimmedEventType) && trimmedEventType.Length > MaxKeywordLength)
        {
            return Fail("InvalidEventType");
        }

        string? canonicalStatus = null;
        if (!string.IsNullOrWhiteSpace(processStatus))
        {
            canonicalStatus = CanonicalProcessStatuses.FirstOrDefault(
                candidate => string.Equals(candidate, processStatus.Trim(), StringComparison.OrdinalIgnoreCase));
            if (canonicalStatus is null)
            {
                return Fail("InvalidProcessStatus");
            }
        }

        var fromAt = BusinessDay.StartOf(fromDate, startHour, now.Offset);
        var toEnd = BusinessDay.StartOf(toDate.AddDays(1), startHour, now.Offset);

        var parameters = new DynamicParameters();
        parameters.Add("StoreId", storeId);
        parameters.Add("FromAt", fromAt);
        parameters.Add("ToEnd", toEnd);
        var where = new StringBuilder(" WHERE StoreId = @StoreId AND ReceivedAt >= @FromAt AND ReceivedAt < @ToEnd");
        if (!string.IsNullOrEmpty(trimmedEventType))
        {
            where.Append(" AND EventType = @EventType");
            parameters.Add("EventType", trimmedEventType);
        }

        if (canonicalStatus is not null)
        {
            where.Append(" AND ProcessStatus = @ProcessStatus");
            parameters.Add("ProcessStatus", canonicalStatus);
        }

        if (!string.IsNullOrEmpty(keyword))
        {
            where.Append(
                " AND (EventId LIKE @EventIdPrefix ESCAPE '\\'"
                + " OR ErrorCode LIKE @Keyword ESCAPE '\\'"
                + " OR TraceId LIKE @Keyword ESCAPE '\\')");
            parameters.Add("EventIdPrefix", EscapeLike(keyword) + "%");
            parameters.Add("Keyword", "%" + EscapeLike(keyword) + "%");
        }

        if (!string.IsNullOrEmpty(traceId))
        {
            where.Append(" AND TraceId = @TraceId");
            parameters.Add("TraceId", traceId);
        }

        var whereSql = where.ToString();
        var total = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT COUNT(*) FROM EventLog" + whereSql,
                parameters,
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        var items = new List<AdminEventLogDto>();
        var skip = (long)(pageNumber - 1) * pageSize;
        if (total > 0 && skip < total)
        {
            var paging = _db.Database.IsSqlite()
                ? " LIMIT @PageSize OFFSET @Skip"
                : " OFFSET @Skip ROWS FETCH NEXT @PageSize ROWS ONLY";
            parameters.Add("PageSize", pageSize);
            parameters.Add("Skip", skip);
            var payloadColumn = includePayload ? "Payload" : "NULL AS Payload";
            var selectColumns =
                "Uid, EventId, EventType, PosSource, ProtocolVersion, SourceTimestamp, ReceivedAt, ProcessedAt,"
                + $" ProcessStatus, ErrorCode, ErrorMessage, TraceId, {payloadColumn}";
            var rows = await connection.QueryAsync<EventLogRow>(new CommandDefinition(
                    $"SELECT {selectColumns} FROM EventLog{whereSql}"
                    + $" ORDER BY ReceivedAt DESC, Uid ASC{paging}",
                    parameters,
                    cancellationToken: cancellationToken))
                .ConfigureAwait(false);
            foreach (var row in rows)
            {
                items.Add(ToEventDto(row, includePayload));
            }
        }

        return ApiOutcome<AdminLogsQueryResult>.Ok(new AdminLogsQueryResult(
            KindEvent,
            fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            pageNumber,
            pageSize,
            total,
            null,
            items));
    }

    private static AdminOperationLogDto ToOperationDto(OperationLogRow row)
        => new(
            ParseGuid(row.Uid) ?? Guid.Empty,
            ParseNullableDate(row.BusinessDate),
            ParseTimestamp(row.CreatedAt),
            ParseTimestamp(row.OccurredAt),
            ParseGuid(row.TerminalId),
            row.OperatorName,
            row.Action ?? string.Empty,
            row.Result ?? string.Empty,
            ParseGuid(row.OrderId),
            ParseGuid(row.DetailId),
            ParseStage(row.Stage),
            ParseStage(row.FromStage),
            ParseStage(row.ToStage),
            ParseNullableDecimal(row.Qty),
            ParseNullableInt(row.VersionAt),
            row.Remark,
            row.AfterState,
            row.BeforeState,
            row.WarningCodes);

    private static AdminEventLogDto ToEventDto(EventLogRow row, bool includePayload)
    {
        string? payload = null;
        if (includePayload && !string.IsNullOrEmpty(row.Payload))
        {
            var redacted = DiagnosticsRedaction.RedactText(row.Payload);
            payload = DiagnosticsRedaction.TruncateUtf8Bytes(redacted, MaxPayloadBytes);
        }

        return new AdminEventLogDto
        {
            Uid = ParseGuid(row.Uid) ?? Guid.Empty,
            EventId = ParseGuid(row.EventId) ?? Guid.Empty,
            EventType = row.EventType ?? string.Empty,
            PosSource = row.PosSource,
            ProtocolVersion = row.ProtocolVersion,
            SourceTimestamp = ParseNullableTimestamp(row.SourceTimestamp),
            ReceivedAt = ParseTimestamp(row.ReceivedAt),
            ProcessedAt = ParseNullableTimestamp(row.ProcessedAt),
            ProcessStatus = row.ProcessStatus ?? string.Empty,
            ErrorCode = row.ErrorCode,
            ErrorMessage = row.ErrorMessage,
            TraceId = row.TraceId,
            Payload = payload,
        };
    }

    private static ApiOutcome<AdminLogsQueryResult> Fail(string reason)
        => ApiOutcome<AdminLogsQueryResult>.Fail(ErrorCode.ValidationFailed, reason);

    private static string EscapeLike(string value)
        => value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    private static Guid? ParseGuid(string? raw)
        => Guid.TryParse(raw, out var value) ? value : null;

    private static DateOnly? ParseNullableDate(string? raw)
        => DateOnly.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value) ? value : null;

    private static DateTimeOffset ParseTimestamp(string? raw)
        => ParseNullableTimestamp(raw) ?? default;

    private static DateTimeOffset? ParseNullableTimestamp(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            return parsed;
        }

        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var fallback)
            ? fallback
            : null;
    }

    private static WorkflowStage? ParseStage(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return Enum.TryParse<WorkflowStage>(raw, ignoreCase: true, out var stage) ? stage : null;
    }

    private static decimal? ParseNullableDecimal(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return decimal.TryParse(raw, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private static int? ParseNullableInt(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    /// <summary>Dapper 行（SQLite 下 Guid / DateOnly / DateTimeOffset / decimal 均为 TEXT，按字符串读）。</summary>
    private sealed class OperationLogRow
    {
        public string? Uid { get; set; }

        public string? BusinessDate { get; set; }

        public string? CreatedAt { get; set; }

        public string? OccurredAt { get; set; }

        public string? TerminalId { get; set; }

        public string? OperatorName { get; set; }

        public string? Action { get; set; }

        public string? Result { get; set; }

        public string? OrderId { get; set; }

        public string? DetailId { get; set; }

        public string? Stage { get; set; }

        public string? FromStage { get; set; }

        public string? ToStage { get; set; }

        public string? Qty { get; set; }

        public string? VersionAt { get; set; }

        public string? Remark { get; set; }

        public string? AfterState { get; set; }

        public string? BeforeState { get; set; }

        public string? WarningCodes { get; set; }
    }

    /// <summary>Dapper 行（EventLog）。</summary>
    private sealed class EventLogRow
    {
        public string? Uid { get; set; }

        public string? EventId { get; set; }

        public string? EventType { get; set; }

        public string? PosSource { get; set; }

        public string? ProtocolVersion { get; set; }

        public string? SourceTimestamp { get; set; }

        public string? ReceivedAt { get; set; }

        public string? ProcessedAt { get; set; }

        public string? ProcessStatus { get; set; }

        public string? ErrorCode { get; set; }

        public string? ErrorMessage { get; set; }

        public string? TraceId { get; set; }

        public string? Payload { get; set; }
    }
}

/// <summary>Logs 查询结果（服务层内部结果：按 kind 二选一填充 <see cref="OperationItems"/> / <see cref="EventItems"/>）。</summary>
/// <param name="Kind"><c>Operation</c> | <c>Event</c>。</param>
/// <param name="FromDate">起始营业日。</param>
/// <param name="ToDate">结束营业日。</param>
/// <param name="Page">页码。</param>
/// <param name="PageSize">每页条数。</param>
/// <param name="Total">总行数。</param>
/// <param name="OperationItems">Operation 行（kind=Operation）。</param>
/// <param name="EventItems">Event 行（kind=Event）。</param>
public sealed record AdminLogsQueryResult(
    string Kind,
    string FromDate,
    string ToDate,
    int Page,
    int PageSize,
    long Total,
    IReadOnlyList<AdminOperationLogDto>? OperationItems,
    IReadOnlyList<AdminEventLogDto>? EventItems);
