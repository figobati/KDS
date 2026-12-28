namespace Kds.Api.Archive;

using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Kds.Api.Contracts;
using Kds.Core;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports;
using Kds.Infrastructure.Archive;
using Kds.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// 导出计划（<see cref="ArchiveExportService.PrepareAsync"/> 产出；失败在开流前判完，失败走 JSON 错误信封）。
/// </summary>
/// <param name="FileName">下载文件名 <c>archive-{From}_{To}.{csv|ndjson}</c>。</param>
/// <param name="ContentType">响应 Content-Type（<c>text/csv; charset=utf-8</c> 或 <c>application/x-ndjson; charset=utf-8</c>）。</param>
/// <param name="Format">导出格式 <c>csv</c> | <c>ndjson</c>。</param>
/// <param name="Type"><c>Details</c> | <c>Orders</c>。</param>
/// <param name="Months">导出的卷月（升序；≤3）。</param>
/// <param name="From">营业日起（含）。</param>
/// <param name="To">营业日止（含）。</param>
/// <param name="RowCount">总明细行（设计 §7.4「先 Count 一次后写头」）：<c>Type=Details</c> 为明细行数；<c>Type=Orders</c> 为订单数。</param>
public sealed record ArchiveExportPlan(
    string FileName,
    string ContentType,
    string Format,
    string Type,
    IReadOnlyList<string> Months,
    DateOnly From,
    DateOnly To,
    int RowCount);

/// <summary>
/// 归档导出（设计 <c>docs/Design/archive-businessday-logs.md</c> §7.4 / §7.5）：
/// <c>POST /api/Admin/Archive/Export</c> —— 同步流式（不落文件、不建后台任务），只导出归档卷，≤3 卷。
/// <para>
/// 校验顺序：格式 → 类型 → 日期 → <c>ArchiveEnabled</c>（false → 400 <c>ArchiveDisabled</c>）→ <c>From &gt; 今日</c>（<c>InvalidFrom</c>）
/// → 自然月数 ≤ 3（<c>ArchiveVolumesExceeded</c>）→ <c>To &lt; today − OrderRetentionDays</c>（否则 <c>RangeNotArchived</c>）
/// → 卷行存在/未删除/未损坏（409 三码对应）→ 只读会话预检并计数（<c>RowCount</c>）→ 返回 <see cref="ArchiveExportPlan"/>。
/// </para>
/// <para>写流：<see cref="WriteAsync"/> 重新打开只读会话（每卷 1 条、用完即关），CSV 带 UTF-8 BOM + <c>\r\n</c>；NDJSON UTF-8 无 BOM + <c>\n</c>。</para>
/// </summary>
public sealed class ArchiveExportService
{
    /// <summary>CSV 格式名。</summary>
    public const string FormatCsv = "csv";

    /// <summary>NDJSON 格式名。</summary>
    public const string FormatNdjson = "ndjson";

    /// <summary>导出类型：明细。</summary>
    public const string TypeDetails = "Details";

    /// <summary>导出类型：订单。</summary>
    public const string TypeOrders = "Orders";

    /// <summary>CSV 响应 Content-Type。</summary>
    public const string CsvContentType = "text/csv; charset=utf-8";

    /// <summary>NDJSON 响应 Content-Type。</summary>
    public const string NdjsonContentType = "application/x-ndjson; charset=utf-8";

    /// <summary>明细 CSV 列（§7.4）。</summary>
    public const string DetailsCsvHeader =
        "OrderId,PosOrderNo,LineNo,DetailId,DishName,Spec,Taste,Method,Qty,CompletedQty,CancelledQty,VoidQty,Unit,"
        + "WorkflowStage,StageStatus,BusinessDate,MealPeriod,OrderCreateTime,ProducedAt,CancelAt,VoidAt,TableNo";

    /// <summary>订单 CSV 列（§7.4）。</summary>
    public const string OrdersCsvHeader =
        "OrderId,PosOrderNo,OrderType,GuestCount,OrderCreateTime,CompletedAt,BusinessDate,MealPeriod,OrderStatus,Remark,LineCount,TotalQty";

    private const int DefaultOrderRetentionDays = 90;

    private static readonly JsonSerializerOptions NdjsonJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly KdsDbContext _db;
    private readonly IArchiveStore _store;
    private readonly ILogger<ArchiveExportService> _logger;

    /// <summary>以主库上下文 + 卷存储 + 日志构造（scoped）。</summary>
    /// <param name="db">主库上下文（只读 <c>StoreConfig</c> / <c>ArchiveVolume</c>）。</param>
    /// <param name="store">归档卷存储（只读会话）。</param>
    /// <param name="logger">日志。</param>
    public ArchiveExportService(KdsDbContext db, IArchiveStore store, ILogger<ArchiveExportService> logger)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(logger);
        _db = db;
        _store = store;
        _logger = logger;
    }

    /// <summary>校验请求、检查卷可读并统计总行数（失败返回错误信封；成功返回导出计划）。</summary>
    /// <param name="request">导出请求体。</param>
    /// <param name="now">Master 时钟当前时刻（算 today / cutoff）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>导出计划或错误信封。</returns>
    public async Task<ApiOutcome<ArchiveExportPlan>> PrepareAsync(
        ArchiveExportRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var format = request.Format?.Trim().ToLowerInvariant();
        if (format is not (FormatCsv or FormatNdjson))
        {
            return Invalid("InvalidFormat");
        }

        var typeText = string.IsNullOrWhiteSpace(request.Type) ? TypeDetails : request.Type.Trim();
        string type;
        if (string.Equals(typeText, TypeDetails, StringComparison.OrdinalIgnoreCase))
        {
            type = TypeDetails;
        }
        else if (string.Equals(typeText, TypeOrders, StringComparison.OrdinalIgnoreCase))
        {
            type = TypeOrders;
        }
        else
        {
            return Invalid("InvalidType");
        }

        if (!ArchiveQueryService.TryParseDate(request.From, out var from))
        {
            return Invalid("InvalidFrom");
        }

        if (!ArchiveQueryService.TryParseDate(request.To, out var to))
        {
            return Invalid("InvalidTo");
        }

        if (from > to)
        {
            return Invalid("InvalidDateRange");
        }

        var config = await _db.StoreConfigs
            .AsNoTracking()
            .OrderBy(row => row.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (config is null || !config.ArchiveEnabled)
        {
            return Invalid("ArchiveDisabled");
        }

        var today = BusinessDay.BusinessDateOf(now, config.BusinessDayStartHour);
        if (from > today)
        {
            return Invalid("InvalidFrom");
        }

        if (!ArchiveQueryService.TryBuildMonths(from, to, ArchiveQueryService.MaxVolumesPerRequest, out var months))
        {
            return Invalid("ArchiveVolumesExceeded");
        }

        var retentionDays = config.OrderRetentionDays <= 0 ? DefaultOrderRetentionDays : config.OrderRetentionDays;
        var cutoff = today.AddDays(-retentionDays);
        if (to >= cutoff)
        {
            // 只导出归档卷（区间内全部为归档段：To < today − OrderRetentionDays）；财务核对走报表 Details?export=csv。
            return Invalid("RangeNotArchived");
        }

        // 一次查询取全卷行（禁 N+1）。
        var volumeRows = await _db.ArchiveVolumes
            .AsNoTracking()
            .Where(volume => volume.StoreId == config.StoreId && months.Contains(volume.VolumeMonth))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var volumeByMonth = volumeRows
            .GroupBy(volume => volume.VolumeMonth, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.OrderBy(volume => volume.CreatedAt).First(), StringComparer.Ordinal);

        foreach (var month in months)
        {
            if (!volumeByMonth.TryGetValue(month, out var volume)
                || string.Equals(volume.Status, Kds.Core.Domain.ArchiveVolumeStatuses.Deleted, StringComparison.Ordinal))
            {
                return ApiOutcome<ArchiveExportPlan>.Fail(ApiError.From(ErrorCode.ArchiveVolumeMissing, $"Volume:{month}"));
            }

            if (string.Equals(volume.Status, Kds.Core.Domain.ArchiveVolumeStatuses.Corrupted, StringComparison.Ordinal))
            {
                return ApiOutcome<ArchiveExportPlan>.Fail(ApiError.From(ErrorCode.ArchiveVolumeCorrupted, $"Volume:{month}"));
            }
        }

        // 逐卷只读预检 + 计数（每卷 1 条连接、用完即关；失败在开流前判完）。
        var rowCount = 0;
        foreach (var month in months)
        {
            var (monthFrom, monthTo) = ClampToMonth(month, from, to);
            try
            {
                await using var session = await _store.OpenReadSessionAsync([month], cancellationToken).ConfigureAwait(false);
                if (string.Equals(type, TypeDetails, StringComparison.Ordinal))
                {
                    var counts = await session
                        .CountByBusinessDateAsync(monthFrom, monthTo, new ArchiveDetailFilter("All"), cancellationToken)
                        .ConfigureAwait(false);
                    rowCount += counts.DetailCount;
                }
                else
                {
                    var orders = await session
                        .QueryOrdersAsync(new ArchiveQueryRequest(month, monthFrom, monthTo, null, null, 0), cancellationToken)
                        .ConfigureAwait(false);
                    rowCount += orders.Count;
                }
            }
            catch (ArchiveStoreException exception)
            {
                _logger.LogWarning(exception, "归档导出预检卷失败 {Month}：{Code}", month, exception.Code);
                return ApiOutcome<ArchiveExportPlan>.Fail(ArchiveQueryService.ToStoreError(month, exception.Code));
            }
            catch (SqliteException exception)
            {
                _logger.LogWarning(exception, "归档导出预检卷损坏 {Month}", month);
                return ApiOutcome<ArchiveExportPlan>.Fail(ApiError.From(ErrorCode.ArchiveVolumeCorrupted, $"Volume:{month}"));
            }
        }

        var extension = format == FormatCsv ? FormatCsv : FormatNdjson;
        var fileName = $"archive-{from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}_{to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.{extension}";
        var contentType = format == FormatCsv ? CsvContentType : NdjsonContentType;
        return ApiOutcome<ArchiveExportPlan>.Ok(new ArchiveExportPlan(
            fileName,
            contentType,
            format,
            type,
            months,
            from,
            to,
            rowCount));
    }

    /// <summary>按计划把导出内容同步写入 <paramref name="output"/>（CSV 带 UTF-8 BOM + <c>\r\n</c>；NDJSON 无 BOM + <c>\n</c>）。</summary>
    /// <param name="plan">导出计划。</param>
    /// <param name="output">响应流。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>异步任务。</returns>
    public async Task WriteAsync(ArchiveExportPlan plan, Stream output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(output);

        if (string.Equals(plan.Format, FormatCsv, StringComparison.Ordinal))
        {
            await WriteCsvAsync(plan, output, cancellationToken).ConfigureAwait(false);
            return;
        }

        await WriteNdjsonAsync(plan, output, cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteCsvAsync(ArchiveExportPlan plan, Stream output, CancellationToken cancellationToken)
    {
        await using var writer = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), leaveOpen: true)
        {
            NewLine = "\r\n",
        };

        await writer.WriteLineAsync(plan.Type == TypeOrders ? OrdersCsvHeader : DetailsCsvHeader).ConfigureAwait(false);

        foreach (var month in plan.Months)
        {
            var (monthFrom, monthTo) = ClampToMonth(month, plan.From, plan.To);
            await using var session = await _store.OpenReadSessionAsync([month], cancellationToken).ConfigureAwait(false);
            if (plan.Type == TypeOrders)
            {
                var orders = await session
                    .QueryOrdersAsync(new ArchiveQueryRequest(month, monthFrom, monthTo, null, null, 0), cancellationToken)
                    .ConfigureAwait(false);
                foreach (var order in orders)
                {
                    await writer.WriteLineAsync(OrdersCsvLine(order)).ConfigureAwait(false);
                }
            }
            else
            {
                var extras = RequireExtras(session);
                await foreach (var row in extras.StreamDetailsAscAsync(month, monthFrom, monthTo, cancellationToken).ConfigureAwait(false))
                {
                    await writer.WriteLineAsync(DetailsCsvLine(row)).ConfigureAwait(false);
                }
            }
        }

        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteNdjsonAsync(ArchiveExportPlan plan, Stream output, CancellationToken cancellationToken)
    {
        await using var writer = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true)
        {
            NewLine = "\n",
        };

        foreach (var month in plan.Months)
        {
            var (monthFrom, monthTo) = ClampToMonth(month, plan.From, plan.To);
            await using var session = await _store.OpenReadSessionAsync([month], cancellationToken).ConfigureAwait(false);
            var extras = RequireExtras(session);

            // 头按 (BusinessDate, PosOrderNo, OrderId) 升序流式；明细按 (BusinessDate, PosOrderNo, LineNo, DetailId) 升序流式，
            // 先按 OrderId 归集（单月范围内，内存可控），再按头顺序逐单输出（避免逐单查明细的 N+1）。
            var headers = new List<IReadOnlyDictionary<string, object?>>();
            await foreach (var header in extras.StreamOrderHeadersAsync(month, monthFrom, monthTo, cancellationToken).ConfigureAwait(false))
            {
                headers.Add(header);
            }

            var linesByOrder = new Dictionary<Guid, List<ArchiveDetailRow>>();
            await foreach (var detail in extras.StreamDetailsAscAsync(month, monthFrom, monthTo, cancellationToken).ConfigureAwait(false))
            {
                if (!linesByOrder.TryGetValue(detail.OrderId, out var list))
                {
                    list = [];
                    linesByOrder[detail.OrderId] = list;
                }

                list.Add(detail);
            }

            foreach (var header in headers)
            {
                var orderId = (Guid)header["OrderId"]!;
                var payload = new Dictionary<string, object?>(2, StringComparer.Ordinal)
                {
                    ["OrderHeader"] = header,
                };
                if (string.Equals(plan.Type, TypeDetails, StringComparison.Ordinal))
                {
                    payload["Lines"] = linesByOrder.TryGetValue(orderId, out var lines)
                        ? lines.Select(ArchiveQueryService.ToLineDto).ToList()
                        : [];
                }

                await writer.WriteLineAsync(JsonSerializer.Serialize(payload, NdjsonJsonOptions)).ConfigureAwait(false);
            }
        }

        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static IArchiveReadExtras RequireExtras(ArchiveQuerySession session)
        => session as IArchiveReadExtras
            ?? throw new InvalidOperationException("归档只读会话未实现 IArchiveReadExtras（导出流式读取）");

    private static (DateOnly From, DateOnly To) ClampToMonth(string month, DateOnly from, DateOnly to)
    {
        if (!ArchiveQueryService.TryMonthRange(month, out var monthStart, out var monthEnd))
        {
            throw new ArgumentException($"卷月份非法：{month}", nameof(month));
        }

        var clampedFrom = from > monthStart ? from : monthStart;
        var clampedTo = to < monthEnd ? to : monthEnd;
        return (clampedFrom, clampedTo);
    }

    private static ApiOutcome<ArchiveExportPlan> Invalid(string reason)
        => ApiOutcome<ArchiveExportPlan>.Fail(ErrorCode.ValidationFailed, reason);

    private static string DetailsCsvLine(ArchiveDetailRow row)
    {
        string[] fields =
        [
            row.OrderId.ToString("D"),
            row.PosOrderNo,
            row.LineNo.ToString(CultureInfo.InvariantCulture),
            row.DetailId.ToString("D"),
            row.DishName,
            row.Spec ?? string.Empty,
            row.Taste ?? string.Empty,
            row.Method ?? string.Empty,
            FormatDecimal(row.Qty),
            FormatDecimal(row.CompletedQty),
            FormatDecimal(row.CancelledQty),
            FormatDecimal(row.VoidQty),
            row.Unit,
            row.WorkflowStage ?? string.Empty,
            row.StageStatus ?? string.Empty,
            FormatDate(row.BusinessDate),
            row.MealPeriod ?? string.Empty,
            FormatTimestamp(row.OrderCreateTime),
            FormatTimestamp(row.ProducedAt),
            FormatTimestamp(row.CancelAt),
            FormatTimestamp(row.VoidAt),
            row.TableNo ?? string.Empty,
        ];
        return string.Join(",", fields.Select(CsvEscape));
    }

    private static string OrdersCsvLine(ArchiveOrderRow order)
    {
        string[] fields =
        [
            order.OrderId.ToString("D"),
            order.PosOrderNo,
            order.OrderType ?? string.Empty,
            order.GuestCount?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            FormatTimestamp(order.OrderCreateTime),
            FormatTimestamp(order.CompletedAt),
            FormatDate(order.BusinessDate),
            order.MealPeriod ?? string.Empty,
            order.OrderStatus ?? string.Empty,
            order.Remark ?? string.Empty,
            order.TotalLines.ToString(CultureInfo.InvariantCulture),
            FormatDecimal(order.TotalQty),
        ];
        return string.Join(",", fields.Select(CsvEscape));
    }

    /// <summary>CSV 转义（与报表 CSV 同口径）：含 <c>,</c> / <c>"</c> / <c>\r</c> / <c>\n</c> 或首尾空白 → 双引号包裹 + 内部 <c>"</c> 双写。</summary>
    private static string CsvEscape(string field)
    {
        if (field.Length == 0)
        {
            return field;
        }

        var needsQuote = field.IndexOfAny([',', '"', '\r', '\n']) >= 0
            || char.IsWhiteSpace(field[0])
            || char.IsWhiteSpace(field[^1]);
        return needsQuote
            ? "\"" + field.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
            : field;
    }

    /// <summary>decimal 原值（InvariantCulture，去尾零：2.000→2、20.880→20.88）。</summary>
    private static string FormatDecimal(decimal value)
    {
        var text = value.ToString(CultureInfo.InvariantCulture);
        if (text.IndexOf('.') < 0)
        {
            return text;
        }

        var trimmed = text.TrimEnd('0').TrimEnd('.');
        return trimmed.Length == 0 ? "0" : trimmed;
    }

    private static string FormatDate(DateOnly value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>时间列 ISO 8601 秒级带偏移（<c>yyyy-MM-ddTHH:mm:sszzz</c>，§7.4）。</summary>
    private static string FormatTimestamp(DateTimeOffset? value)
        => value?.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture) ?? string.Empty;
}
