namespace Kds.Api.Reporting;

using System.Data;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Dapper;
using Kds.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// 明细查询的数据源段（主库 / 某个归档卷）。设计 <c>docs/Design/reporting.md</c> §9 唯一分段形状。
/// </summary>
/// <param name="Kind"><c>Main</c>（主库）或 <c>Archive</c>（归档卷）。</param>
/// <param name="From">段首日（含）。</param>
/// <param name="To">段尾日（含）。</param>
/// <param name="VolumeMonth">归档卷月份 <c>yyyy-MM</c>（仅 <c>Archive</c> 段有值）。</param>
public sealed record ReportDetailSegment(
    string Kind,
    DateOnly From,
    DateOnly To,
    string? VolumeMonth = null);

/// <summary>
/// 按日区间规划明细查询段（设计 <c>docs/Design/reporting.md</c> §9 唯一分段逻辑，Summary/Details 共用）。
/// <para>
/// 全在主库（<c>from &gt;= retentionStart</c>）→ <c>[Main(from..to)]</c>；
/// <c>from &lt; retentionStart</c> → 归档段 <c>[from..min(to, retentionStart−1)]</c> 按自然月切卷 + 主库段 <c>[retentionStart..to]</c>（若落在请求区间内）。
/// </para>
/// </summary>
public static class ReportDetailPlanner
{
    /// <summary>数据源种类：主库。</summary>
    public const string KindMain = "Main";

    /// <summary>数据源种类：归档卷。</summary>
    public const string KindArchive = "Archive";

    /// <summary>
    /// 规划查询段（升序：归档段在前、主库段在后）。
    /// </summary>
    /// <param name="from">请求首日（含）。</param>
    /// <param name="to">请求尾日（含）。</param>
    /// <param name="retentionStart"><c>today − StoreConfig.OrderRetentionDays</c>（主库明细最早保留日）。</param>
    /// <returns>按序排列的查询段；<paramref name="from"/> &gt; <paramref name="to"/> 返回空列表。</returns>
    public static IReadOnlyList<ReportDetailSegment> Plan(DateOnly from, DateOnly to, DateOnly retentionStart)
    {
        if (from > to)
        {
            return [];
        }

        if (from >= retentionStart)
        {
            return [new ReportDetailSegment(KindMain, from, to)];
        }

        var segments = new List<ReportDetailSegment>();
        var archiveEnd = retentionStart.AddDays(-1);
        var clampEnd = to < archiveEnd ? to : archiveEnd;
        var cursor = from;
        while (cursor <= clampEnd)
        {
            var monthEnd = new DateOnly(cursor.Year, cursor.Month, DateTime.DaysInMonth(cursor.Year, cursor.Month));
            var segmentTo = monthEnd < clampEnd ? monthEnd : clampEnd;
            segments.Add(new ReportDetailSegment(
                KindArchive,
                cursor,
                segmentTo,
                cursor.ToString("yyyy-MM", CultureInfo.InvariantCulture)));
            cursor = segmentTo.AddDays(1);
        }

        if (retentionStart <= to)
        {
            segments.Add(new ReportDetailSegment(KindMain, retentionStart, to));
        }

        return segments;
    }
}

/// <summary>
/// 明细查询入参（设计 §9；不含 <c>export</c>，<c>StreamAsync</c> 不做 <c>ORDER BY</c> 变更）。
/// </summary>
/// <param name="Type">归一化后的类型：<c>Cancel|Remind|Timeout|Void|All</c>。</param>
/// <param name="From">查询段首日（含）。</param>
/// <param name="To">查询段尾日（含）。</param>
/// <param name="MealPeriod">餐别枚举名（<see langword="null"/> = 全部）。</param>
/// <param name="Keyword">已 Trim 的关键字（<see langword="null"/> / 空 = 不过滤）。</param>
/// <param name="Page">页码（夹取后，≥1）。</param>
/// <param name="PageSize">每页条数（夹取后，1..200）。</param>
/// <param name="Skip">跳过的行数 <c>(Page − 1) × PageSize</c>。</param>
public sealed record ReportDetailQuery(
    string Type,
    DateOnly From,
    DateOnly To,
    string? MealPeriod,
    string? Keyword,
    int Page,
    int PageSize,
    int Skip);

/// <summary>明细 <c>Summary</c> 行（§7.4：全量筛选的 COUNT/SUM，不随页变）。</summary>
/// <param name="Count">全量筛选行数。</param>
/// <param name="Qty">全量筛选份数合计（按 type 口径）。</param>
/// <param name="Amount">全量筛选金额合计（无金额样本 → <see langword="null"/>，缺失 ≠ 0）。</param>
/// <param name="AmountCount">金额样本行数。</param>
public sealed record ReportDetailSummaryRow(int Count, decimal Qty, decimal? Amount, int AmountCount);

/// <summary>
/// 一行明细（数据源产出的领域行；<c>Seq</c> / <c>Source</c> 由服务层按页 / 段补）。
/// </summary>
public sealed record ReportDetailRow(
    Guid DetailId,
    Guid OrderId,
    string PosOrderNo,
    int LineNo,
    DateOnly BusinessDate,
    string? TableNo,
    string? WaiterName,
    string DishName,
    bool IsGift,
    decimal Qty,
    decimal? UnitPrice,
    decimal? Amount,
    DateTimeOffset? OrderCreateTime,
    string? MealPeriod,
    string? Stage,
    DateTimeOffset? ProducedAt,
    int? ProducedSeconds,
    int TotalTimeoutSeconds,
    bool IsTimeout,
    int? TimeoutSeconds,
    decimal CancelledQty,
    DateTimeOffset? CancelAt,
    string? CancelBy,
    string? CancelReason,
    int RemindCount,
    DateTimeOffset? RemindAt,
    string? RemindBy,
    decimal VoidQty,
    int? VoidReasonCode,
    string? VoidRemark,
    DateTimeOffset? VoidAt,
    string? VoidBy,
    int? ElapsedSeconds,
    string? Source = null);

/// <summary>明细数据源抽象：主库（Main）+ 归档卷（Archive，见 <see cref="IArchiveReportDetailSource"/>）。</summary>
public interface IReportDetailDataSource
{
    /// <summary>数据源种类：<c>Main</c> | <c>Archive</c>。</summary>
    string Kind { get; }

    /// <summary>是否可用（Main = <see langword="true"/>；Archive = StoreConfig.ArchiveEnabled，每次调用读、不缓存）。</summary>
    bool IsAvailable { get; }

    /// <summary>全量筛选行数（<c>COUNT(*)</c>）。</summary>
    Task<int> CountAsync(ReportDetailQuery q, CancellationToken ct);

    /// <summary>全量筛选 COUNT/SUM（不随页变，§7.4）。</summary>
    Task<ReportDetailSummaryRow> SumAsync(ReportDetailQuery q, CancellationToken ct);

    /// <summary>当前页（已含 SQL 排序与分页）。</summary>
    Task<IReadOnlyList<ReportDetailRow>> PageAsync(ReportDetailQuery q, CancellationToken ct);

    /// <summary>CSV 全量（排序与过滤与 JSON 一致，不分页）。</summary>
    IAsyncEnumerable<ReportDetailRow> StreamAsync(ReportDetailQuery q, CancellationToken ct);
}

/// <summary>归档段卷状态（设计 <c>docs/Design/archive-businessday-logs.md</c> §7.1 步骤③）。</summary>
public enum ReportArchiveSegmentState
{
    /// <summary>卷可读（<c>Writing|Sealed|Uploaded</c>，文件存在且能打开、<c>SchemaVersion</c> 兼容）。</summary>
    Ok,

    /// <summary>卷缺失（卷行不存在 / <c>Deleted</c> / 文件丢失）。</summary>
    Missing,

    /// <summary>卷损坏（<c>Corrupted</c> / 文件打不开 / <c>SchemaTooNew</c> / <c>ArchiveMeta</c> 缺失）。</summary>
    Corrupted,
}

/// <summary>单个归档段的卷状态判定结果（月份 → 状态）。</summary>
/// <param name="VolumeMonth">卷月份 <c>yyyy-MM</c>。</param>
/// <param name="State">段状态。</param>
public sealed record ReportArchiveSegmentInspection(string VolumeMonth, ReportArchiveSegmentState State);

/// <summary>
/// 归档明细数据源扩展（设计 §7.1）：在 <see cref="IReportDetailDataSource"/> 之上提供归档段卷状态判定
/// （一次查询取全请求涉及月份的 <c>ArchiveVolume</c> 行，禁 N+1）。
/// </summary>
public interface IArchiveReportDetailSource : IReportDetailDataSource
{
    /// <summary>判定各归档段（卷月）的可查状态（<c>Ok</c> / <c>Missing</c> / <c>Corrupted</c>）。</summary>
    /// <param name="volumeMonths">请求涉及的卷月份（<c>yyyy-MM</c>；去重后逐个判定）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>与输入月份对应的状态列表（输入顺序）。</returns>
    Task<IReadOnlyList<ReportArchiveSegmentInspection>> InspectSegmentsAsync(
        IReadOnlyList<string> volumeMonths,
        CancellationToken ct);
}

/// <summary>
/// 主库明细数据源（设计 <c>docs/Design/reporting.md</c> §7.3 / §7.4 / §9；<c>Kind="Main"</c>）。
/// </summary>
/// <remarks>
/// <para>
/// <b>读路径</b>：Dapper 原文 SQL；<c>WHERE d.BusinessDate BETWEEN @FromDate AND @ToDate</c> 必带 → 命中
/// <c>IX_OrderDetail_Biz*</c> 索引；<c>COUNT</c> 与 <c>SUM</c>/分页为固定条数 SQL（**禁 N+1**）。
/// </para>
/// <para>
/// <b>SQLite decimal 陷阱</b>：<c>decimal</c> 列在 SQLite 是 TEXT → 数值比较 / <c>SUM</c> 一律
/// <c>CAST(... AS REAL)</c>（SQL Server 走原列，decimal 精确）；Dapper 读出的 decimal / Guid / 时间
/// 一律先按字符串读再解析（同 <c>SoldOutAdminService</c> 口径）。汇总 REAL 结果按 <c>Round6</c> 去掉双精度浮点尾噪。
/// </para>
/// <para>
/// <b>禁 <c>OrderBy(DateTimeOffset)</c></b>：排序键只用 <c>BusinessDate</c>（TEXT <c>yyyy-MM-dd</c>）、
/// ISO 文本时间列（秒级统一）、int 与 string（§7.3；<c>All</c> 用推荐排序
/// <c>BusinessDate DESC, PosOrderNo ASC, LineNo ASC, DetailId ASC</c>）。
/// </para>
/// </remarks>
/// <param name="db">库上下文（Dapper 连接来源）。</param>
public sealed class MainReportDetailSource(KdsDbContext db) : IReportDetailDataSource
{
    private const string FromClause = "FROM OrderDetail d INNER JOIN OrderHeader o ON o.OrderId = d.OrderId";

    private const string SelectColumns = """
        d.DetailId AS DetailId, d.OrderId AS OrderId, o.PosOrderNo AS PosOrderNo, d.LineNo AS LineNo,
        d.BusinessDate AS BusinessDate, d.TableNo AS TableNo, d.WaiterName AS WaiterName, d.DishName AS DishName,
        d.IsGift AS IsGift, d.Qty AS Qty, d.UnitPrice AS UnitPrice, d.Amount AS Amount,
        o.OrderCreateTime AS OrderCreateTime, d.MealPeriod AS MealPeriod, d.WorkflowStage AS Stage,
        d.ProducedAt AS ProducedAt, d.ProducedSeconds AS ProducedSeconds, d.TotalTimeoutSeconds AS TotalTimeoutSeconds,
        d.IsTimeout AS IsTimeout, d.TimeoutSeconds AS TimeoutSeconds, d.CancelledQty AS CancelledQty,
        d.CancelAt AS CancelAt, d.CancelBy AS CancelBy, d.CancelReason AS CancelReason,
        d.RemindCount AS RemindCount, d.RemindAt AS RemindAt, d.RemindBy AS RemindBy,
        d.VoidQty AS VoidQty, d.VoidReasonCode AS VoidReasonCode, d.VoidRemark AS VoidRemark,
        d.VoidAt AS VoidAt, d.VoidBy AS VoidBy
        """;

    /// <inheritdoc />
    public string Kind => ReportDetailPlanner.KindMain;

    /// <inheritdoc />
    public bool IsAvailable => true;

    /// <inheritdoc />
    public async Task<int> CountAsync(ReportDetailQuery q, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(q);
        var (whereSql, parameters) = BuildFilter(q);
        var connection = db.Database.GetDbConnection();
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                $"SELECT COUNT(*) {FromClause} {whereSql}",
                parameters,
                cancellationToken: ct))
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<ReportDetailSummaryRow> SumAsync(ReportDetailQuery q, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(q);
        var (whereSql, parameters) = BuildFilter(q);
        var isSqlite = db.Database.IsSqlite();
        string Num(string column) => isSqlite ? $"CAST({column} AS REAL)" : column;

        var qtyExpr = q.Type switch
        {
            "Cancel" => Num("d.CancelledQty"),
            "Timeout" => $"{Num("d.Qty")} - {Num("d.CancelledQty")}",
            "Void" => Num("d.VoidQty"),
            _ => Num("d.Qty"),
        };

        var sql = $"SELECT COUNT(*) AS RowCount, COALESCE(SUM({qtyExpr}), 0) AS Qty, "
            + $"SUM({Num("d.Amount")}) AS Amount, COUNT(d.Amount) AS AmountCount "
            + $"{FromClause} {whereSql}";
        var connection = db.Database.GetDbConnection();
        var records = await connection.QueryAsync<SummaryRowRecord>(new CommandDefinition(
                sql,
                parameters,
                cancellationToken: ct))
            .ConfigureAwait(false);

        var record = records.Single();
        var count = ParseInt(record.RowCount);
        var qty = Round6(ParseDecimal(record.Qty));
        var amountCount = ParseInt(record.AmountCount);
        decimal? amount = amountCount > 0 ? Round6(ParseDecimal(record.Amount)) : null;
        return new ReportDetailSummaryRow(count, qty, amount, amountCount);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ReportDetailRow>> PageAsync(ReportDetailQuery q, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(q);
        var (whereSql, parameters) = BuildFilter(q);
        var paging = db.Database.IsSqlite()
            ? " LIMIT @PageSize OFFSET @Skip"
            : " OFFSET @Skip ROWS FETCH NEXT @PageSize ROWS ONLY";
        parameters.Add("PageSize", q.PageSize);
        parameters.Add("Skip", q.Skip);

        var sql = $"SELECT {SelectColumns} {FromClause} {whereSql}{OrderByClause(q.Type)}{paging}";
        var connection = db.Database.GetDbConnection();
        var records = await connection.QueryAsync<DetailRowRecord>(new CommandDefinition(
                sql,
                parameters,
                cancellationToken: ct))
            .ConfigureAwait(false);

        var rows = new List<ReportDetailRow>(records.Count());
        foreach (var record in records)
        {
            rows.Add(Map(record, q.Type));
        }

        return rows;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ReportDetailRow> StreamAsync(
        ReportDetailQuery q,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(q);
        var (whereSql, parameters) = BuildFilter(q);
        var sql = $"SELECT {SelectColumns} {FromClause} {whereSql}{OrderByClause(q.Type)}";
        var connection = db.Database.GetDbConnection();
        var records = connection.QueryUnbufferedAsync<DetailRowRecord>(sql, parameters, commandType: CommandType.Text);
        await foreach (var record in records.WithCancellation(ct).ConfigureAwait(false))
        {
            yield return Map(record, q.Type);
        }
    }

    private (string WhereSql, DynamicParameters Parameters) BuildFilter(ReportDetailQuery q)
    {
        var parameters = new DynamicParameters();
        parameters.Add("FromDate", FormatDate(q.From));
        parameters.Add("ToDate", FormatDate(q.To));

        var isSqlite = db.Database.IsSqlite();
        string Num(string column) => isSqlite ? $"CAST({column} AS REAL)" : column;

        var where = new StringBuilder("WHERE d.IsDeleted = 0 AND d.BusinessDate >= @FromDate AND d.BusinessDate <= @ToDate");
        switch (q.Type)
        {
            case "Cancel":
                where.Append($" AND {Num("d.CancelledQty")} > 0 AND d.CancelAt IS NOT NULL");
                break;
            case "Remind":
                where.Append(" AND d.RemindAt IS NOT NULL AND d.RemindCount > 0");
                break;
            case "Timeout":
                where.Append(" AND d.TimeoutSeconds IS NOT NULL AND d.IsTimeout = 1");
                break;
            case "Void":
                where.Append($" AND {Num("d.VoidQty")} > 0 AND d.VoidAt IS NOT NULL");
                break;
            default:
                break;
        }

        if (!string.IsNullOrWhiteSpace(q.MealPeriod))
        {
            where.Append(" AND d.MealPeriod = @MealPeriod");
            parameters.Add("MealPeriod", q.MealPeriod);
        }

        if (!string.IsNullOrWhiteSpace(q.Keyword))
        {
            where.Append(
                " AND (d.DishName LIKE @Keyword ESCAPE '\\'"
                + " OR d.TableNo LIKE @Keyword ESCAPE '\\'"
                + " OR d.WaiterName LIKE @Keyword ESCAPE '\\')");
            parameters.Add("Keyword", "%" + EscapeLike(q.Keyword) + "%");
        }

        return (where.ToString(), parameters);
    }

    private static string OrderByClause(string type) => type switch
    {
        "Cancel" => " ORDER BY d.BusinessDate DESC, d.CancelAt DESC, d.DetailId ASC",
        "Remind" => " ORDER BY d.BusinessDate DESC, d.RemindAt DESC, d.DetailId ASC",
        "Timeout" => " ORDER BY d.BusinessDate DESC, d.TimeoutSeconds DESC, d.DetailId ASC",
        "Void" => " ORDER BY d.BusinessDate DESC, d.VoidAt DESC, d.DetailId ASC",
        _ => " ORDER BY d.BusinessDate DESC, o.PosOrderNo ASC, d.LineNo ASC, d.DetailId ASC",
    };

    private static string EscapeLike(string value) => value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal);

    private static string FormatDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static ReportDetailRow Map(DetailRowRecord r, string type)
    {
        var orderCreateTime = ParseTimestamp(r.OrderCreateTime);
        var cancelAt = ParseTimestamp(r.CancelAt);
        var remindAt = ParseTimestamp(r.RemindAt);
        var timeoutSeconds = ParseNullableInt(r.TimeoutSeconds);
        var producedSeconds = ParseNullableInt(r.ProducedSeconds);

        var elapsedSeconds = type switch
        {
            "Cancel" => DiffSeconds(cancelAt, orderCreateTime),
            "Remind" => DiffSeconds(remindAt, orderCreateTime),
            "Timeout" => timeoutSeconds,
            "Void" => producedSeconds,
            _ => producedSeconds,
        };

        return new ReportDetailRow(
            Guid.Parse(r.DetailId!),
            Guid.Parse(r.OrderId!),
            r.PosOrderNo ?? string.Empty,
            ParseInt(r.LineNo),
            ParseDateOnly(r.BusinessDate),
            NullIfWhiteSpace(r.TableNo),
            NullIfWhiteSpace(r.WaiterName),
            r.DishName ?? string.Empty,
            ParseBool(r.IsGift),
            Round6(ParseDecimal(r.Qty)),
            NullableDecimal(r.UnitPrice),
            NullableDecimal(r.Amount),
            orderCreateTime,
            NullIfWhiteSpace(r.MealPeriod),
            NullIfWhiteSpace(r.Stage),
            ParseTimestamp(r.ProducedAt),
            producedSeconds,
            ParseInt(r.TotalTimeoutSeconds),
            ParseBool(r.IsTimeout),
            timeoutSeconds,
            Round6(ParseDecimal(r.CancelledQty)),
            cancelAt,
            NullIfWhiteSpace(r.CancelBy),
            NullIfWhiteSpace(r.CancelReason),
            ParseInt(r.RemindCount),
            remindAt,
            NullIfWhiteSpace(r.RemindBy),
            Round6(ParseDecimal(r.VoidQty)),
            ParseNullableInt(r.VoidReasonCode),
            NullIfWhiteSpace(r.VoidRemark),
            ParseTimestamp(r.VoidAt),
            NullIfWhiteSpace(r.VoidBy),
            elapsedSeconds);
    }

    private static int? DiffSeconds(DateTimeOffset? at, DateTimeOffset? from)
    {
        if (at is null || from is null)
        {
            return null;
        }

        var seconds = (at.Value - from.Value).TotalSeconds;
        var rounded = (int)Math.Round(seconds, 0, MidpointRounding.AwayFromZero);
        return rounded < 0 ? 0 : rounded;
    }

    private static string? NullIfWhiteSpace(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value;

    private static bool ParseBool(string? raw)
        => !string.IsNullOrWhiteSpace(raw)
            && (string.Equals(raw.Trim(), "1", StringComparison.Ordinal)
                || string.Equals(raw.Trim(), "true", StringComparison.OrdinalIgnoreCase));

    private static int ParseInt(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? 0 : int.Parse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture);

    private static int? ParseNullableInt(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? null : int.Parse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture);

    private static decimal ParseDecimal(string? raw)
        => string.IsNullOrWhiteSpace(raw)
            ? 0m
            : decimal.Parse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture);

    private static decimal? NullableDecimal(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? null : decimal.Parse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture);

    private static decimal Round6(decimal value) => Math.Round(value, 6, MidpointRounding.AwayFromZero);

    private static DateOnly ParseDateOnly(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return default;
        }

        var text = raw.Trim();
        return DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact)
            ? exact
            : DateOnly.FromDateTime(DateTime.Parse(text, CultureInfo.InvariantCulture));
    }

    private static DateTimeOffset? ParseTimestamp(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var text = raw.Trim();
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var invariant))
        {
            return invariant;
        }

        return DateTimeOffset.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.RoundtripKind, out var current)
            ? current
            : null;
    }

    /// <summary>Dapper 汇总行（全按字符串读：SQLite 把 decimal / 聚合结果存 TEXT / REAL）。</summary>
    private sealed class SummaryRowRecord
    {
        public string? RowCount { get; set; }

        public string? Qty { get; set; }

        public string? Amount { get; set; }

        public string? AmountCount { get; set; }
    }

    /// <summary>Dapper 明细行（全按字符串读：SQLite 把 decimal / Guid / DateTimeOffset 存 TEXT）。</summary>
    private sealed class DetailRowRecord
    {
        public string? DetailId { get; set; }

        public string? OrderId { get; set; }

        public string? PosOrderNo { get; set; }

        public string? LineNo { get; set; }

        public string? BusinessDate { get; set; }

        public string? TableNo { get; set; }

        public string? WaiterName { get; set; }

        public string? DishName { get; set; }

        public string? IsGift { get; set; }

        public string? Qty { get; set; }

        public string? UnitPrice { get; set; }

        public string? Amount { get; set; }

        public string? OrderCreateTime { get; set; }

        public string? MealPeriod { get; set; }

        public string? Stage { get; set; }

        public string? ProducedAt { get; set; }

        public string? ProducedSeconds { get; set; }

        public string? TotalTimeoutSeconds { get; set; }

        public string? IsTimeout { get; set; }

        public string? TimeoutSeconds { get; set; }

        public string? CancelledQty { get; set; }

        public string? CancelAt { get; set; }

        public string? CancelBy { get; set; }

        public string? CancelReason { get; set; }

        public string? RemindCount { get; set; }

        public string? RemindAt { get; set; }

        public string? RemindBy { get; set; }

        public string? VoidQty { get; set; }

        public string? VoidReasonCode { get; set; }

        public string? VoidRemark { get; set; }

        public string? VoidAt { get; set; }

        public string? VoidBy { get; set; }
    }
}
