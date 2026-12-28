namespace Kds.Api.Archive;

using System.Globalization;
using Kds.Api.Contracts;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports;
using Kds.Infrastructure.Archive;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// 归档只读查询（设计 <c>docs/Design/archive-businessday-logs.md</c> §7.2 / §7.3 / §4.5 / §7.5）：
/// <c>GET /api/Admin/Archive/List</c> 与 <c>GET /api/Admin/Archive/Query</c> 的业务实现。
/// <para>
/// Query 定位顺序（§7.3）：① 先查主库（<c>OrderHeader.PosOrderNo = @no</c> 且 <c>OrderStatus != Archived</c>，命中即 <c>Source=Main</c>，不查卷）
/// ② 未命中且 <c>ArchiveEnabled=false</c> → 404 <c>ORDER_NOT_FOUND Reason=ArchiveDisabled</c>
/// ③ 候选卷月 = 显式 <c>month</c> / <c>from..to</c> 覆盖月份 / 最近 3 个 <c>Writing|Sealed|Uploaded</c> 卷（<c>VolumeMonth DESC</c>）；候选 &gt; 3 → 400 <c>ArchiveVolumesExceeded</c>
/// ④ 逐卷只读会话（<c>Mode=ReadOnly</c>，每会话 1 卷、用完即关，不在主库 EF 连接上 ATTACH）查 <c>OrderHeader WHERE PosOrderNo=@no</c>（走 <c>IX_Archive_Order_No</c>）再取该单 <c>OrderDetail</c>（走 <c>IX_Archive_Detail_Order</c>）。
/// </para>
/// <para>卷缺失 / 损坏 / 版本过高 → 409 对应错误码（不返 200 空）；`SearchedVolumes` 显式回显查过的卷。</para>
/// </summary>
public sealed class ArchiveQueryService
{
    /// <summary>默认页码。</summary>
    public const int DefaultPage = 1;

    /// <summary>默认页大小。</summary>
    public const int DefaultPageSize = 50;

    /// <summary>页大小上限（&gt;200 夹 200）。</summary>
    public const int MaxPageSize = 200;

    /// <summary>一次请求最多挂载的卷月数（D12）。</summary>
    public const int MaxVolumesPerRequest = 3;

    /// <summary><c>posOrderNo</c> 最大长度（§7.3）。</summary>
    public const int PosOrderNoMaxLength = 64;

    /// <summary>最近卷默认候选数（= 跨卷上限，D12）。</summary>
    public const int DefaultRecentVolumes = 3;

    private readonly KdsDbContext _db;
    private readonly IArchiveStore _store;
    private readonly ArchivePaths _paths;
    private readonly ILogger<ArchiveQueryService> _logger;

    /// <summary>以主库上下文 + 卷存储 + 卷路径 + 日志构造（scoped）。</summary>
    /// <param name="db">主库上下文（只读查询 <c>StoreConfig</c> / <c>ArchiveVolume</c> / 主库单；不在此连接上 ATTACH）。</param>
    /// <param name="store">归档卷存储（只读会话 <see cref="IArchiveStore.OpenReadSessionAsync"/>）。</param>
    /// <param name="paths">卷路径解析（<c>List</c> 判 <c>FileExists</c>）。</param>
    /// <param name="logger">日志。</param>
    public ArchiveQueryService(
        KdsDbContext db,
        IArchiveStore store,
        ArchivePaths paths,
        ILogger<ArchiveQueryService> logger)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(logger);
        _db = db;
        _store = store;
        _paths = paths;
        _logger = logger;
    }

    // ── GET /api/Admin/Archive/List（§7.2）───────────────────────────────────────────────

    /// <summary>归档卷列表（<c>VolumeMonth DESC</c>；<c>ArchiveEnabled=false</c> → <c>200 {ArchiveEnabled:false, Items:[], Total:0}</c>）。</summary>
    /// <param name="year">年份过滤 <c>yyyy</c>（可空；非法 → <c>InvalidYear</c>）。</param>
    /// <param name="status">状态过滤（可空；非法 → <c>InvalidStatus</c>）。</param>
    /// <param name="page">页码（默认 1；&lt;1 → <c>InvalidPage</c>）。</param>
    /// <param name="pageSize">页大小（默认 50；&lt;1 → <c>InvalidPageSize</c>；&gt;200 夹 200）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>成功载荷或错误信封。</returns>
    public async Task<ApiOutcome<ArchiveListResponse>> GetListAsync(
        string? year,
        string? status,
        int? page,
        int? pageSize,
        CancellationToken cancellationToken = default)
    {
        string? yearFilter = null;
        if (!string.IsNullOrWhiteSpace(year))
        {
            yearFilter = year.Trim();
            if (yearFilter.Length != 4
                || !int.TryParse(yearFilter, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedYear)
                || parsedYear is < 1000 or > 9999)
            {
                return Invalid<ArchiveListResponse>("InvalidYear");
            }
        }

        string? statusFilter = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            statusFilter = ArchiveVolumeStatuses.All.FirstOrDefault(
                known => string.Equals(known, status.Trim(), StringComparison.OrdinalIgnoreCase));
            if (statusFilter is null)
            {
                return Invalid<ArchiveListResponse>("InvalidStatus");
            }
        }

        var pageValue = page ?? DefaultPage;
        if (pageValue < 1)
        {
            return Invalid<ArchiveListResponse>("InvalidPage");
        }

        var pageSizeValue = pageSize ?? DefaultPageSize;
        if (pageSizeValue < 1)
        {
            return Invalid<ArchiveListResponse>("InvalidPageSize");
        }

        if (pageSizeValue > MaxPageSize)
        {
            pageSizeValue = MaxPageSize;
        }

        var config = await LoadConfigAsync(cancellationToken).ConfigureAwait(false);
        if (config is null || !config.ArchiveEnabled)
        {
            // §4.5 / B17：关闭归档 → 200 + 空列表（不报错）。
            return ApiOutcome<ArchiveListResponse>.Ok(
                new ArchiveListResponse("OK", ArchiveEnabled: false, 0, pageValue, pageSizeValue, []));
        }

        var query = _db.ArchiveVolumes.AsNoTracking().Where(volume => volume.StoreId == config.StoreId);
        if (yearFilter is not null)
        {
            query = query.Where(volume => volume.VolumeMonth.StartsWith(yearFilter));
        }

        if (statusFilter is not null)
        {
            query = query.Where(volume => volume.Status == statusFilter);
        }

        var total = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var rows = await query
            .OrderByDescending(volume => volume.VolumeMonth)
            .Skip((pageValue - 1) * pageSizeValue)
            .Take(pageSizeValue)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var items = rows.Select(ToVolumeItem).ToList();
        return ApiOutcome<ArchiveListResponse>.Ok(
            new ArchiveListResponse("OK", ArchiveEnabled: true, total, pageValue, pageSizeValue, items));
    }

    // ── GET /api/Admin/Archive/Query（§7.3）──────────────────────────────────────────────

    /// <summary>按 POS 单号查归档单（先主库、再候选卷；卷缺失/损坏/版本过高 → 409，不返 200 空）。</summary>
    /// <param name="posOrderNo">POS 单号（必填，trim ≤ 64；空 → <c>PosOrderNoRequired</c>；超长 → <c>PosOrderNoTooLong</c>）。</param>
    /// <param name="month">卷月份 <c>yyyy-MM</c>（可空；非法 → <c>InvalidMonth</c>）。</param>
    /// <param name="from">营业日起 <c>yyyy-MM-dd</c>（与 <paramref name="to"/> 成对）。</param>
    /// <param name="to">营业日止 <c>yyyy-MM-dd</c>（与 <paramref name="from"/> 成对）。</param>
    /// <param name="lineNo">行号过滤（可空）。</param>
    /// <param name="page">页码（作用于 <c>Lines</c>；默认 1）。</param>
    /// <param name="pageSize">页大小（作用于 <c>Lines</c>；默认 50，1..200）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>成功载荷或错误信封。</returns>
    public async Task<ApiOutcome<ArchiveQueryResponse>> QueryAsync(
        string? posOrderNo,
        string? month,
        string? from,
        string? to,
        int? lineNo,
        int? page,
        int? pageSize,
        CancellationToken cancellationToken = default)
    {
        // ① 参数校验（§7.3 / B23：缺 posOrderNo 直接拒绝，禁止全卷扫描）。
        var normalizedNo = posOrderNo?.Trim();
        if (string.IsNullOrEmpty(normalizedNo))
        {
            return Invalid<ArchiveQueryResponse>("PosOrderNoRequired");
        }

        if (normalizedNo.Length > PosOrderNoMaxLength)
        {
            return Invalid<ArchiveQueryResponse>("PosOrderNoTooLong");
        }

        string? monthFilter = null;
        if (!string.IsNullOrWhiteSpace(month))
        {
            monthFilter = month.Trim();
            if (!ArchiveVolumeLayout.IsValidMonth(monthFilter))
            {
                return Invalid<ArchiveQueryResponse>("InvalidMonth");
            }
        }

        DateOnly? fromDate = null;
        DateOnly? toDate = null;
        if (!string.IsNullOrWhiteSpace(from))
        {
            if (!TryParseDate(from, out var parsedFrom))
            {
                return Invalid<ArchiveQueryResponse>("InvalidFrom");
            }

            fromDate = parsedFrom;
        }

        if (!string.IsNullOrWhiteSpace(to))
        {
            if (!TryParseDate(to, out var parsedTo))
            {
                return Invalid<ArchiveQueryResponse>("InvalidTo");
            }

            toDate = parsedTo;
        }

        if (fromDate is not null || toDate is not null)
        {
            if (fromDate is null || toDate is null || fromDate > toDate)
            {
                return Invalid<ArchiveQueryResponse>("InvalidDateRange");
            }
        }

        var pageValue = page ?? DefaultPage;
        if (pageValue < 1)
        {
            return Invalid<ArchiveQueryResponse>("InvalidPage");
        }

        var pageSizeValue = pageSize ?? DefaultPageSize;
        if (pageSizeValue < 1)
        {
            return Invalid<ArchiveQueryResponse>("InvalidPageSize");
        }

        if (pageSizeValue > MaxPageSize)
        {
            pageSizeValue = MaxPageSize;
        }

        var config = await LoadConfigAsync(cancellationToken).ConfigureAwait(false);
        var storeId = config?.StoreId ?? string.Empty;
        var archiveEnabled = config?.ArchiveEnabled ?? false;

        // ② 先查主库（OrderStatus != Archived；任何业务日；命中即 Main，不查卷）。
        if (config is not null)
        {
            var mainHeader = await _db.OrderHeaders
                .AsNoTracking()
                .Where(header => header.StoreId == storeId
                    && header.PosOrderNo == normalizedNo
                    && header.OrderStatus != OrderStatus.Archived)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (mainHeader is not null)
            {
                var mainDetails = await _db.OrderDetails
                    .AsNoTracking()
                    .Where(detail => detail.OrderId == mainHeader.OrderId)
                    .OrderBy(detail => detail.LineNo)
                    .ThenBy(detail => detail.DetailId)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                var mainOrder = ToMainOrderDto(mainHeader, mainDetails);
                var (mainOrders, mainTotal) = PageLines([mainOrder], lineNo, pageValue, pageSizeValue);
                return ApiOutcome<ArchiveQueryResponse>.Ok(new ArchiveQueryResponse(
                    "OK",
                    "Main",
                    VolumeMonth: null,
                    SearchedVolumes: [],
                    mainHeader.BusinessDate,
                    mainOrders,
                    mainTotal,
                    pageValue,
                    pageSizeValue));
            }
        }

        // ③ 未命中且 ArchiveEnabled=false → 404 ORDER_NOT_FOUND Reason=ArchiveDisabled。
        if (!archiveEnabled)
        {
            return ApiOutcome<ArchiveQueryResponse>.Fail(ErrorCode.OrderNotFound, "ArchiveDisabled");
        }

        // ④ 候选卷月：显式 month → from..to 覆盖月份 → 最近 3 个可读卷（DESC）。
        List<string> candidates;
        if (monthFilter is not null)
        {
            candidates = [monthFilter];
        }
        else if (fromDate is not null && toDate is not null)
        {
            if (!TryBuildMonths(fromDate.Value, toDate.Value, MaxVolumesPerRequest, out candidates))
            {
                return Invalid<ArchiveQueryResponse>("ArchiveVolumesExceeded");
            }
        }
        else
        {
            var readableStatuses = ReadableStatuses;
            candidates = await _db.ArchiveVolumes
                .AsNoTracking()
                .Where(volume => volume.StoreId == storeId && readableStatuses.Contains(volume.Status))
                .OrderByDescending(volume => volume.VolumeMonth)
                .Select(volume => volume.VolumeMonth)
                .Take(DefaultRecentVolumes)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        // 一次查询取全候选卷行（禁 N+1；§7.1 ③ 同口径）。
        var volumeRows = candidates.Count == 0
            ? []
            : await _db.ArchiveVolumes
                .AsNoTracking()
                .Where(volume => volume.StoreId == storeId && candidates.Contains(volume.VolumeMonth))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        var volumeByMonth = volumeRows
            .GroupBy(volume => volume.VolumeMonth, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.OrderBy(volume => volume.CreatedAt).First(), StringComparer.Ordinal);

        var searched = new List<string>(candidates.Count);
        foreach (var candidate in candidates)
        {
            if (!volumeByMonth.TryGetValue(candidate, out var volume)
                || string.Equals(volume.Status, ArchiveVolumeStatuses.Deleted, StringComparison.Ordinal))
            {
                return ApiOutcome<ArchiveQueryResponse>.Fail(ErrorCode.ArchiveVolumeMissing, $"Volume:{candidate}");
            }

            if (string.Equals(volume.Status, ArchiveVolumeStatuses.Corrupted, StringComparison.Ordinal))
            {
                return ApiOutcome<ArchiveQueryResponse>.Fail(ErrorCode.ArchiveVolumeCorrupted, $"Volume:{candidate}");
            }

            searched.Add(candidate);
            try
            {
                // 每次挂载 1 卷、用完即关（≤3 卷；不在主库 EF 连接上 ATTACH，D13）。
                await using var session = await _store.OpenReadSessionAsync([candidate], cancellationToken).ConfigureAwait(false);
                var orders = await session.QueryOrdersAsync(
                        new ArchiveQueryRequest(
                            candidate,
                            FromBusinessDate: default,
                            ToBusinessDate: default,
                            PosOrderNo: normalizedNo,
                            LineNo: null,
                            Limit: 0),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (orders.Count == 0)
                {
                    continue;
                }

                if (session is not IArchiveReadExtras extras)
                {
                    throw new InvalidOperationException("归档只读会话未实现 IArchiveReadExtras（按单明细读取）");
                }

                var orderDtos = new List<ArchiveOrderDto>(orders.Count);
                foreach (var order in orders)
                {
                    var details = await extras.QueryDetailsByOrderIdAsync(candidate, order.OrderId, cancellationToken).ConfigureAwait(false);
                    orderDtos.Add(ToArchiveOrderDto(order, details));
                }

                var (pagedOrders, total) = PageLines(orderDtos, lineNo, pageValue, pageSizeValue);
                return ApiOutcome<ArchiveQueryResponse>.Ok(new ArchiveQueryResponse(
                    "OK",
                    "Archive",
                    candidate,
                    searched,
                    orders[0].BusinessDate,
                    pagedOrders,
                    total,
                    pageValue,
                    pageSizeValue));
            }
            catch (ArchiveStoreException exception)
            {
                _logger.LogWarning(
                    exception,
                    "归档查询卷失败 {Month}：{Code}（{Reason}）",
                    candidate,
                    exception.Code,
                    ErrorReason(candidate, exception.Code));
                return ApiOutcome<ArchiveQueryResponse>.Fail(ToStoreError(candidate, exception.Code));
            }
            catch (SqliteException exception)
            {
                _logger.LogWarning(exception, "归档查询卷损坏 {Month}", candidate);
                return ApiOutcome<ArchiveQueryResponse>.Fail(ErrorCode.ArchiveVolumeCorrupted, $"Volume:{candidate}");
            }
        }

        // 主库 + 候选卷均无 → 404 ORDER_NOT_FOUND；Reason 写 PosOrderNo:{no};Volumes:{list}（§7.3）。
        return ApiOutcome<ArchiveQueryResponse>.Fail(
            ErrorCode.OrderNotFound,
            $"PosOrderNo:{normalizedNo};Volumes:{string.Join(",", searched)}");
    }

    // ── 公共工具（Export 复用）──────────────────────────────────────────────────────────

    private static readonly string[] ReadableStatuses =
    [
        ArchiveVolumeStatuses.Writing,
        ArchiveVolumeStatuses.Sealed,
        ArchiveVolumeStatuses.Uploaded,
    ];

    /// <summary>可读卷状态（<c>Writing|Sealed|Uploaded</c>；<c>Deleted</c> 视为缺失、<c>Corrupted</c> 视为损坏）。</summary>
    public static IReadOnlyList<string> ReadableVolumeStatuses => ReadableStatuses;

    /// <summary>解析 <c>yyyy-MM-dd</c> 营业日（严格格式，InvariantCulture）。</summary>
    /// <param name="text">待解析文本。</param>
    /// <param name="date">解析结果。</param>
    /// <returns>成功返回 <see langword="true"/>。</returns>
    public static bool TryParseDate(string? text, out DateOnly date)
        => DateOnly.TryParseExact(text?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    /// <summary>计算 <paramref name="from"/>..<paramref name="to"/> 覆盖的自然月（<c>yyyy-MM</c> 升序；超过 <paramref name="maxMonths"/> 返回 false）。</summary>
    /// <param name="from">起营业日。</param>
    /// <param name="to">止营业日。</param>
    /// <param name="maxMonths">最多允许的自然月数（跨卷上限 3）。</param>
    /// <param name="months">月份列表（升序；超限时为空）。</param>
    /// <returns>不超过上限返回 <see langword="true"/>。</returns>
    public static bool TryBuildMonths(DateOnly from, DateOnly to, int maxMonths, out List<string> months)
    {
        months = [];
        if (from > to)
        {
            return false;
        }

        var first = new DateOnly(from.Year, from.Month, 1);
        var last = new DateOnly(to.Year, to.Month, 1);
        var total = ((last.Year - first.Year) * 12) + last.Month - first.Month + 1;
        if (total > maxMonths)
        {
            return false;
        }

        months = new List<string>(total);
        for (var index = 0; index < total; index++)
        {
            months.Add(first.AddMonths(index).ToString("yyyy-MM", CultureInfo.InvariantCulture));
        }

        return true;
    }

    /// <summary>自然月起止营业日（<c>yyyy-MM</c> → 首日 / 末日；非法返回 false）。</summary>
    /// <param name="month">卷月份 <c>yyyy-MM</c>。</param>
    /// <param name="start">月首日。</param>
    /// <param name="end">月末日。</param>
    /// <returns>合法返回 <see langword="true"/>。</returns>
    public static bool TryMonthRange(string month, out DateOnly start, out DateOnly end)
    {
        start = default;
        end = default;
        if (!ArchiveVolumeLayout.IsValidMonth(month))
        {
            return false;
        }

        var year = int.Parse(month[..4], CultureInfo.InvariantCulture);
        var monthNumber = int.Parse(month[5..], CultureInfo.InvariantCulture);
        start = new DateOnly(year, monthNumber, 1);
        end = new DateOnly(year, monthNumber, DateTime.DaysInMonth(year, monthNumber));
        return true;
    }

    /// <summary>把卷存储异常码映射为对外错误信封（409 三码；<c>Reason=Volume:{month}</c>）。</summary>
    /// <param name="month">卷月份。</param>
    /// <param name="storeCode"><see cref="ArchiveStoreErrorCodes"/> 闭集码。</param>
    /// <returns>错误信封。</returns>
    public static ApiError ToStoreError(string month, string storeCode) => storeCode switch
    {
        ArchiveStoreErrorCodes.VolumeMissing => ApiError.From(ErrorCode.ArchiveVolumeMissing, $"Volume:{month}"),
        ArchiveStoreErrorCodes.SchemaTooNew => ApiError.From(ErrorCode.ArchiveSchemaUnsupported, $"Volume:{month}"),
        _ => ApiError.From(ErrorCode.ArchiveVolumeCorrupted, $"Volume:{month}"),
    };

    /// <summary>错误码 → Reason 文案（日志用）。</summary>
    private static string ErrorReason(string month, string storeCode) => ToStoreError(month, storeCode).Reason ?? string.Empty;

    // ── 内部组装 ─────────────────────────────────────────────────────────────────────────

    private async Task<StoreConfig?> LoadConfigAsync(CancellationToken cancellationToken)
        => await _db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

    private static ApiOutcome<T> Invalid<T>(string reason)
        where T : class
        => ApiOutcome<T>.Fail(ErrorCode.ValidationFailed, reason);

    private ArchiveVolumeItemDto ToVolumeItem(ArchiveVolume volume)
    {
        var fileExists = ArchiveVolumeLayout.IsValidMonth(volume.VolumeMonth)
            && File.Exists(_paths.GetAbsoluteFilePath(volume.VolumeMonth));
        var queryable = fileExists && ReadableStatuses.Contains(volume.Status, StringComparer.Ordinal);
        return new ArchiveVolumeItemDto(
            volume.VolumeMonth,
            volume.BusinessDateFrom,
            volume.BusinessDateTo,
            volume.FileName,
            volume.FilePath,
            volume.Engine,
            volume.RowCount,
            volume.SizeBytes,
            volume.Checksum,
            volume.Status,
            volume.LastMovedBusinessDate,
            volume.SealedAt,
            volume.HqUploadedAt,
            volume.HqRecordCount,
            volume.DeletedAt,
            fileExists,
            queryable,
            volume.CreatedAt,
            volume.UpdatedAt);
    }

    private static ArchiveOrderDto ToArchiveOrderDto(ArchiveOrderRow row, IReadOnlyList<ArchiveDetailRow> details) => new(
        row.OrderId,
        row.PosOrderNo,
        row.OrderType,
        row.GuestCount,
        row.TableUids,
        row.OrderCreateTime,
        row.CompletedAt,
        row.BusinessDate,
        row.MealPeriod,
        row.OrderStatus,
        row.Version,
        row.Remark,
        row.NoticeName,
        row.NoticeAt,
        row.TotalLines,
        row.TotalQty,
        details.Select(ToLineDto).ToList());

    private static ArchiveOrderDto ToMainOrderDto(OrderHeader header, IReadOnlyList<OrderDetail> details) => new(
        header.OrderId,
        header.PosOrderNo,
        header.OrderType.ToString(),
        header.GuestCount,
        header.TableUids,
        header.OrderCreateTime,
        header.CompletedAt,
        header.BusinessDate,
        header.MealPeriod?.ToString(),
        header.OrderStatus.ToString(),
        header.Version,
        header.Remark,
        header.NoticeName,
        header.NoticeAt,
        details.Count,
        details.Sum(detail => detail.Qty),
        details.Select(ToLineDto).ToList());

    /// <summary>卷内明细投影 → 查询/NDJSON 共用 <see cref="ArchiveLineDto"/>（列名按设计 §7.3 JSON 契约）。</summary>
    /// <param name="row">卷内明细行。</param>
    /// <returns>明细 DTO。</returns>
    internal static ArchiveLineDto ToLineDto(ArchiveDetailRow row) => new(
        row.DetailId,
        row.LineNo,
        row.DishItemId,
        row.DishName,
        row.Spec,
        row.Taste,
        row.Method,
        row.Qty,
        row.CompletedQty,
        row.CancelledQty,
        row.VoidQty,
        row.Unit,
        row.QtyStepSnapshot,
        row.WorkflowStage,
        row.StageStatus,
        row.IsGift,
        row.GiftQty,
        row.IsRush,
        row.IsRemind,
        row.RemindCount,
        row.IsTimeout,
        row.ProducedAt,
        row.ProducedSeconds,
        row.CancelAt,
        row.CancelReason,
        row.VoidAt,
        row.VoidReasonCode,
        row.BusinessDate,
        row.MealPeriod,
        row.IsDeleted);

    private static ArchiveLineDto ToLineDto(OrderDetail detail) => new(
        detail.DetailId,
        detail.LineNo,
        detail.DishItemId,
        detail.DishName,
        detail.Spec,
        detail.Taste,
        detail.Method,
        detail.Qty,
        detail.CompletedQty,
        detail.CancelledQty,
        detail.VoidQty,
        detail.Unit,
        detail.QtyStepSnapshot,
        detail.WorkflowStage.ToString(),
        detail.StageStatus.ToString(),
        detail.IsGift,
        detail.GiftQty,
        detail.IsRush,
        detail.IsRemind,
        detail.RemindCount,
        detail.IsTimeout,
        detail.ProducedAt,
        detail.ProducedSeconds,
        detail.CancelAt,
        detail.CancelReason,
        detail.VoidAt,
        detail.VoidReasonCode,
        detail.BusinessDate,
        detail.MealPeriod?.ToString(),
        detail.IsDeleted);

    /// <summary>
    /// <c>lineNo</c> 过滤 + 跨订单明细分页（§7.3：<c>page/pageSize</c> 作用于 <c>Lines</c>；<c>Total</c> = 命中订单的全部明细数）。
    /// </summary>
    private static (IReadOnlyList<ArchiveOrderDto> Orders, int Total) PageLines(
        IReadOnlyList<ArchiveOrderDto> orders,
        int? lineNo,
        int page,
        int pageSize)
    {
        var filtered = new List<ArchiveOrderDto>(orders.Count);
        var total = 0;
        foreach (var order in orders)
        {
            var lines = lineNo is { } number
                ? order.Lines.Where(line => line.LineNo == number).ToList()
                : order.Lines.ToList();
            total += lines.Count;
            filtered.Add(order with { Lines = lines });
        }

        if (total == 0)
        {
            return ([], 0);
        }

        var skip = (long)(page - 1) * pageSize;
        var take = pageSize;
        var paged = new List<ArchiveOrderDto>();
        foreach (var order in filtered)
        {
            if (take <= 0)
            {
                break;
            }

            if (skip >= order.Lines.Count)
            {
                skip -= order.Lines.Count;
                continue;
            }

            var start = (int)skip;
            skip = 0;
            var count = Math.Min(order.Lines.Count - start, take);
            var pageLines = order.Lines.Skip(start).Take(count).ToList();
            take -= count;
            paged.Add(order with { Lines = pageLines });
        }

        return (paged, total);
    }
}
