namespace Kds.Api.Routing;

using System.Globalization;
using System.Text;
using Kds.Api.Contracts;
using Kds.Api.Realtime;
using Kds.Core.Domain.Enums;
using Kds.Core.Engine;
using Kds.Core.Reference;
using Kds.Core.Routing;

/// <summary>
/// 路由矩阵 / 导出查询入参（<c>GET /api/Admin/Routing/Matrix</c> 与 <c>Matrix/Export</c> 的原始查询串字段；
/// 校验与归一在 <see cref="RoutingQueryService"/> 内做）。
/// </summary>
/// <param name="Keyword">关键字（Trim 后 ≤ 64；对 <c>ItemName</c> / <c>ItemCode</c> 不区分大小写包含）。</param>
/// <param name="TypeIds">逗号分隔品类 Uid（≤ 50 个；精确匹配不展开子品类）。</param>
/// <param name="StationIds">逗号分隔档口 Uid（≤ 50 个；只筛列，不改四态）。</param>
/// <param name="Role">工序名（<c>Prep|Cook|Expo</c>，大小写不敏感；只筛列）。</param>
/// <param name="OnlyAbnormal">只保留异常行（§5.2 六口径，任一命中即保留）。</param>
/// <param name="IncludeDisabled">含停用品项（异常追加 <c>ITEM_DISABLED</c>）。</param>
/// <param name="Sort">排序：<c>default</c>（默认）| <c>code</c>。</param>
/// <param name="Page">页码（1 起；缺省 1）。</param>
/// <param name="PageSize">每页条数（1..200，超 200 夹到 200；缺省 50）。</param>
public sealed record RoutingMatrixQuery(
    string? Keyword = null,
    string? TypeIds = null,
    string? StationIds = null,
    string? Role = null,
    bool OnlyAbnormal = false,
    bool IncludeDisabled = false,
    string? Sort = null,
    string? Page = null,
    string? PageSize = null);

/// <summary>矩阵 CSV 的列（档口）。</summary>
/// <param name="StationId">档口 Uid。</param>
/// <param name="StationName">档口名（表头列名）。</param>
public sealed record RoutingMatrixCsvColumn(Guid StationId, string StationName);

/// <summary>矩阵 CSV 的一行（§5.4 列口径；不含档口列，档口列由 <see cref="CellSymbols"/> 按列序给出）。</summary>
/// <param name="ItemCode">品项编码。</param>
/// <param name="ItemName">品项名称。</param>
/// <param name="DishTypeName">品类。</param>
/// <param name="StagePathText">工序路径（<c>Prep&gt;Cook&gt;Expo</c>）。</param>
/// <param name="IsSoldOut">是否沽清（导出为「是」/「否」）。</param>
/// <param name="AbnormalText">异常说明中文短语（多条 <c> ; </c> 连接；无异常留空）。</param>
/// <param name="CellSymbols">每档口列的符号（<c>●</c> / <c>◐</c> / <c>○</c> / <c>●!</c>，与列同序）。</param>
public sealed record RoutingMatrixCsvRow(
    string ItemCode,
    string ItemName,
    string DishTypeName,
    string StagePathText,
    bool IsSoldOut,
    string AbnormalText,
    IReadOnlyList<string> CellSymbols);

/// <summary>矩阵 CSV 导出数据（已排序、已筛选；流式写出直接吃这份数据）。</summary>
/// <param name="Stations">列（档口）。</param>
/// <param name="Rows">行（按 <c>sort</c> 排好序）。</param>
/// <param name="ExportedAt">导出时刻（本地时间带时区，秒级）。</param>
public sealed record RoutingMatrixCsvData(
    IReadOnlyList<RoutingMatrixCsvColumn> Stations,
    IReadOnlyList<RoutingMatrixCsvRow> Rows,
    DateTimeOffset ExportedAt);

/// <summary>
/// 路由查询服务（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §4.1–§4.4 / §5.1–§5.4）：
/// 基于 <see cref="RoutingCache"/> 快照提供「品项可见性追溯」与「路由矩阵（含 CSV 导出）」。
/// </summary>
/// <remarks>
/// <para>
/// <b>不另写判定逻辑</b>（§3.6 同源）：命中 / 排除 / 工序路径 / 四态 / 阶段告警全部来自
/// <see cref="RouteResolver"/>（<c>ResolveItemTrace</c> / <c>MatchStations</c> / <c>BuildMatrixCell</c>）；
/// 本类只做参数校验、筛选排序分页与 DTO / CSV 映射。查询路径只读内存快照（缓存命中 0 查库）。
/// </para>
/// <para>
/// 矩阵行级异常（<c>Abnormal[]</c>）六码来源：<c>NO_STATION</c> = <c>Matched(i)==∅</c>（<see cref="RouteResolver.MatchStations"/>）；
/// <c>MULTI_STATION_SAME_STAGE</c> = Trace 阶段告警（C4 同源）；<c>ACTIVE_NO_SCREEN</c> / <c>SKIPPED_STAGE</c> = 行内矩阵四态；
/// <c>SOLD_OUT</c> / <c>ITEM_DISABLED</c> = 品项标志。
/// </para>
/// </remarks>
public sealed class RoutingQueryService
{
    /// <summary>关键字长度上限（§5.2）。</summary>
    public const int MaxKeywordLength = 64;

    /// <summary><c>typeIds</c> / <c>stationIds</c> 过滤个数上限（§5.2）。</summary>
    public const int MaxIdFilterCount = 50;

    /// <summary><c>itemCode</c> 长度上限（§4.1）。</summary>
    public const int MaxItemCodeLength = 64;

    /// <summary>默认每页条数（§5.2）。</summary>
    public const int DefaultPageSize = 50;

    /// <summary>每页条数上限（§5.2；超 200 夹到 200）。</summary>
    public const int MaxPageSize = 200;

    /// <summary>导出行数上限（§5.4；筛选后品项数 &gt; 2000 → <c>ExportTooLarge</c>）。</summary>
    public const int MaxExportRows = 2000;

    /// <summary>导出档口列数上限（§5.4；&gt; 50 → <c>StationCountExceeded</c>）。</summary>
    public const int MaxExportStations = 50;

    /// <summary>CSV 写出时每多少行强制 <c>FlushAsync</c> 一次（§5.4）。</summary>
    public const int CsvFlushEveryRows = 100;

    // 矩阵异常码闭集（§5.3 / 附录 B）
    private const string AbnormalNoStation = "NO_STATION";
    private const string AbnormalMultiStation = "MULTI_STATION_SAME_STAGE";
    private const string AbnormalActiveNoScreen = "ACTIVE_NO_SCREEN";
    private const string AbnormalSkippedStage = "SKIPPED_STAGE";
    private const string AbnormalSoldOut = "SOLD_OUT";
    private const string AbnormalItemDisabled = "ITEM_DISABLED";

    // 严重度（§5.2 排序键：Error=3, Warn=2, Info=1, None=0）
    private const int SeverityNone = 0;
    private const int SeverityInfo = 1;
    private const int SeverityWarn = 2;
    private const int SeverityError = 3;

    // CSV 四态符号（§5.4）
    private const string SymbolActive = "●";
    private const string SymbolSkipped = "◐";
    private const string SymbolNone = "○";
    private const string SymbolActiveNoScreen = "●!";

    private readonly RoutingCache _cache;
    private readonly TerminalPresenceService _presence;
    private readonly TimeProvider _clock;

    /// <summary>构造查询服务（scoped；只读内存快照，不持 DbContext）。</summary>
    /// <param name="cache">路由快照缓存（单例）。</param>
    /// <param name="presence">终端在线状态（Trace 的 <c>Online</c> 字段）。</param>
    /// <param name="clock">Master 时钟（<c>CheckedAt</c> / <c>CalculatedAt</c> / 导出时间）。</param>
    public RoutingQueryService(RoutingCache cache, TerminalPresenceService presence, TimeProvider clock)
    {
        _cache = cache;
        _presence = presence;
        _clock = clock;
    }

    // ═══════════════════════════ §4 品项可见性追溯 ═══════════════════════════

    /// <summary>
    /// 品项可见性追溯（<c>GET /api/Admin/Routing/Trace?itemCode=|itemUid=</c>）。
    /// </summary>
    /// <param name="itemCode">品项编码（Trim 后 1..64，按 <c>DishItem.ItemCode</c> 序数精确匹配）。</param>
    /// <param name="itemUid">品项 Uid（与 itemCode 二选一）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>成功项为追溯结果；失败为 400 <c>VALIDATION_FAILED</c> 或 404 <c>ITEM_NOT_FOUND</c>。</returns>
    public async Task<ApiOutcome<RoutingTraceDto>> GetTraceAsync(
        string? itemCode,
        string? itemUid,
        CancellationToken cancellationToken = default)
    {
        var code = itemCode?.Trim() ?? string.Empty;
        var uidText = itemUid?.Trim() ?? string.Empty;
        var hasCode = code.Length > 0;
        var hasUid = uidText.Length > 0;

        if (!hasCode && !hasUid)
        {
            return ApiOutcome<RoutingTraceDto>.Fail(ApiError.From(ErrorCode.ValidationFailed, "ItemKeyRequired"));
        }

        if (hasCode && hasUid)
        {
            return ApiOutcome<RoutingTraceDto>.Fail(ApiError.From(ErrorCode.ValidationFailed, "ItemKeyAmbiguous"));
        }

        if (hasCode && code.Length > MaxItemCodeLength)
        {
            return ApiOutcome<RoutingTraceDto>.Fail(ApiError.From(ErrorCode.ValidationFailed, "ItemCodeTooLong"));
        }

        var uid = Guid.Empty;
        if (hasUid && !Guid.TryParse(uidText, out uid))
        {
            return ApiOutcome<RoutingTraceDto>.Fail(ApiError.From(ErrorCode.ValidationFailed, "InvalidItemUid"));
        }

        var snapshot = await _cache.GetAsync(cancellationToken).ConfigureAwait(false);
        RouteItem? item = null;
        foreach (var candidate in snapshot.Model.Items)
        {
            if (candidate.IsDeleted)
            {
                continue;
            }

            var hit = hasCode
                ? string.Equals(candidate.ItemCode, code, StringComparison.Ordinal)
                : candidate.ItemId == uid;
            if (hit)
            {
                item = candidate;
                break;
            }
        }

        if (item is null)
        {
            var key = hasCode ? code : uidText;
            return ApiOutcome<RoutingTraceDto>.Fail(new ApiError(
                ErrorCode.ItemNotFound.ToWireName(),
                $"品项不存在：{key}",
                $"ItemNotFound:{key}"));
        }

        // 判定唯一真源：RouteResolver.ResolveItemTrace（本类不另写命中 / 排除 / 工序判断）
        var trace = RouteResolver.ResolveItemTrace(snapshot.Context, item) with
        {
            CheckedAt = TruncateToSeconds(_clock.GetLocalNow()),
        };

        return ApiOutcome<RoutingTraceDto>.Ok(MapTrace(trace, snapshot.ConfigRevision));
    }

    private RoutingTraceDto MapTrace(TraceResult trace, long cacheRevision)
    {
        var stages = new List<RoutingTraceStageDto>(trace.Stages.Count);
        foreach (var stage in trace.Stages)
        {
            var matched = new List<RoutingTraceStationDto>(stage.MatchedStations.Count);
            foreach (var station in stage.MatchedStations)
            {
                matched.Add(new RoutingTraceStationDto(
                    station.StationId,
                    station.StationCode,
                    station.StationName,
                    station.SortOrder,
                    station.MatchedBy));
            }

            var excluded = new List<RoutingTraceExcludedStationDto>(stage.ExcludedStations.Count);
            foreach (var station in stage.ExcludedStations)
            {
                excluded.Add(new RoutingTraceExcludedStationDto(station.StationId, station.StationName, station.Reason));
            }

            var screens = new List<RoutingTraceScreenDto>(stage.ReceivingScreens.Count);
            foreach (var screen in stage.ReceivingScreens)
            {
                screens.Add(new RoutingTraceScreenDto(
                    screen.TerminalId,
                    screen.TerminalCode,
                    screen.TerminalName,
                    screen.Role?.ToString(),
                    screen.Type.ToString(),
                    _presence.IsOnline(screen.TerminalId),
                    screen.EnableOperate,
                    screen.TableScope,
                    screen.TableScopeTables.ToList(),
                    screen.TableScopeAreas.ToList()));
            }

            stages.Add(new RoutingTraceStageDto(
                stage.Stage.ToString(),
                matched,
                excluded,
                screens,
                stage.Warnings.ToList()));
        }

        return new RoutingTraceDto(
            trace.ItemUid,
            trace.ItemCode,
            trace.DishName,
            trace.DishTypeId,
            trace.DishTypeName,
            trace.IsEnabled,
            trace.IsSoldOut,
            trace.StagePath.Select(stage => stage.ToString()).ToList(),
            trace.StagePathSource,
            trace.Warnings.ToList(),
            stages,
            trace.CheckedAt ?? TruncateToSeconds(_clock.GetLocalNow()),
            cacheRevision);
    }

    // ═══════════════════════════ §5.2 / §5.3 路由矩阵 ═══════════════════════════

    /// <summary>路由矩阵查询（筛选 / 排序 / 分页）。</summary>
    /// <param name="query">原始查询入参。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>成功项为矩阵结果；失败为 400 <c>VALIDATION_FAILED</c> + Reason。</returns>
    public async Task<ApiOutcome<RoutingMatrixDto>> GetMatrixAsync(
        RoutingMatrixQuery query,
        CancellationToken cancellationToken = default)
    {
        var parsed = ParseMatrixQuery(query, includePaging: true);
        if (parsed.Error is not null)
        {
            return ApiOutcome<RoutingMatrixDto>.Fail(parsed.Error);
        }

        var options = parsed.Value!;
        var snapshot = await _cache.GetAsync(cancellationToken).ConfigureAwait(false);
        var stations = SelectStations(snapshot, options);
        var items = FilterItems(snapshot, options);
        var rows = ComputeRows(snapshot, stations, items);
        if (options.OnlyAbnormal)
        {
            rows.RemoveAll(row => row.Abnormal.Count == 0);
        }

        SortRows(snapshot, rows, options.SortByCode);
        var total = rows.Count;
        var pageRows = rows
            .Skip((options.Page - 1) * options.PageSize)
            .Take(options.PageSize)
            .ToList();

        var dto = new RoutingMatrixDto(
            total,
            options.Page,
            options.PageSize,
            TruncateToSeconds(_clock.GetLocalNow()),
            snapshot.ConfigRevision,
            stations.Select(station => new RoutingMatrixStationDto(
                station.StationId,
                station.StationCode,
                station.StationName,
                station.SortOrder)).ToList(),
            pageRows.Select(MapMatrixRow).ToList());
        return ApiOutcome<RoutingMatrixDto>.Ok(dto);
    }

    /// <summary>
    /// 准备矩阵 CSV 导出（§5.4）：在写响应头**之前**完成全部校验
    /// （参数 / 行数上限 2000 → <c>ExportTooLarge</c> / 档口列数上限 50 → <c>StationCountExceeded</c>）。
    /// </summary>
    /// <param name="query">原始查询入参（<c>page</c>/<c>pageSize</c> 忽略；<c>sort</c> 仍生效）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>成功项为已排序的 CSV 数据；失败为 400 <c>VALIDATION_FAILED</c> + Reason。</returns>
    public async Task<ApiOutcome<RoutingMatrixCsvData>> PrepareExportAsync(
        RoutingMatrixQuery query,
        CancellationToken cancellationToken = default)
    {
        var parsed = ParseMatrixQuery(query, includePaging: false);
        if (parsed.Error is not null)
        {
            return ApiOutcome<RoutingMatrixCsvData>.Fail(parsed.Error);
        }

        var options = parsed.Value!;
        var snapshot = await _cache.GetAsync(cancellationToken).ConfigureAwait(false);
        var stations = SelectStations(snapshot, options);
        var items = FilterItems(snapshot, options);
        var rows = ComputeRows(snapshot, stations, items);
        if (options.OnlyAbnormal)
        {
            rows.RemoveAll(row => row.Abnormal.Count == 0);
        }

        // 上限校验：品项数（筛选后）→ ExportTooLarge；档口列数 → StationCountExceeded（写响应头前完成）
        if (rows.Count > MaxExportRows)
        {
            return ApiOutcome<RoutingMatrixCsvData>.Fail(ApiError.From(ErrorCode.ValidationFailed, "ExportTooLarge"));
        }

        if (stations.Count > MaxExportStations)
        {
            return ApiOutcome<RoutingMatrixCsvData>.Fail(ApiError.From(ErrorCode.ValidationFailed, "StationCountExceeded"));
        }

        SortRows(snapshot, rows, options.SortByCode);
        var columns = stations.Select(station => new RoutingMatrixCsvColumn(station.StationId, station.StationName)).ToList();
        var csvRows = new List<RoutingMatrixCsvRow>(rows.Count);
        foreach (var row in rows)
        {
            csvRows.Add(new RoutingMatrixCsvRow(
                row.Item.ItemCode,
                row.Item.ItemName,
                row.Item.DishTypeName,
                string.Join('>', row.StagePath.Select(stage => stage.ToString())),
                row.Item.IsSoldOut,
                BuildAbnormalText(row.Abnormal),
                row.Cells.Select(cell => SymbolOf(cell.State)).ToList()));
        }

        return ApiOutcome<RoutingMatrixCsvData>.Ok(new RoutingMatrixCsvData(
            columns,
            csvRows,
            TruncateToSeconds(_clock.GetLocalNow())));
    }

    /// <summary>
    /// 把矩阵 CSV 流式写入 <paramref name="output"/>（§5.4）：
    /// UTF-8 带 BOM + CRLF + RFC 4180 引号转义；逐行写出（每 <see cref="CsvFlushEveryRows"/> 行 <c>FlushAsync</c> 一次），
    /// **不拼整表字符串**、不构造全表 <see cref="StringBuilder"/>，单请求内存 = O(列数)。
    /// </summary>
    /// <param name="output">输出流（响应体 / 测试替身）。</param>
    /// <param name="data">CSV 数据（<see cref="PrepareExportAsync"/> 产出）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>异步任务。</returns>
    public static async Task WriteMatrixCsvAsync(
        Stream output,
        RoutingMatrixCsvData data,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(data);

        await using var writer = new StreamWriter(
            output,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
            bufferSize: 1024,
            leaveOpen: true)
        {
            NewLine = "\r\n",
        };

        // 表头（O(列数)）
        await WriteFieldAsync(writer, "品项编码", leadingComma: false).ConfigureAwait(false);
        await WriteFieldAsync(writer, "品项名称", leadingComma: true).ConfigureAwait(false);
        await WriteFieldAsync(writer, "品类", leadingComma: true).ConfigureAwait(false);
        await WriteFieldAsync(writer, "工序路径", leadingComma: true).ConfigureAwait(false);
        await WriteFieldAsync(writer, "是否沽清", leadingComma: true).ConfigureAwait(false);
        await WriteFieldAsync(writer, "异常说明", leadingComma: true).ConfigureAwait(false);
        foreach (var station in data.Stations)
        {
            await WriteFieldAsync(writer, station.StationName, leadingComma: true).ConfigureAwait(false);
        }

        await writer.WriteAsync("\r\n").ConfigureAwait(false);

        // 逐行流式写出（不复制整表、不拼整表字符串）
        var written = 0;
        foreach (var row in data.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await WriteFieldAsync(writer, row.ItemCode, leadingComma: false).ConfigureAwait(false);
            await WriteFieldAsync(writer, row.ItemName, leadingComma: true).ConfigureAwait(false);
            await WriteFieldAsync(writer, row.DishTypeName, leadingComma: true).ConfigureAwait(false);
            await WriteFieldAsync(writer, row.StagePathText, leadingComma: true).ConfigureAwait(false);
            await WriteFieldAsync(writer, row.IsSoldOut ? "是" : "否", leadingComma: true).ConfigureAwait(false);
            await WriteFieldAsync(writer, row.AbnormalText, leadingComma: true).ConfigureAwait(false);
            foreach (var symbol in row.CellSymbols)
            {
                await WriteFieldAsync(writer, symbol, leadingComma: true).ConfigureAwait(false);
            }

            await writer.WriteAsync("\r\n").ConfigureAwait(false);
            written++;
            if (written % CsvFlushEveryRows == 0)
            {
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        // 表尾两行（# 前缀图例）
        await WriteFieldAsync(writer, "#图例", leadingComma: false).ConfigureAwait(false);
        await WriteFieldAsync(writer, "● 命中且生效", leadingComma: true).ConfigureAwait(false);
        await WriteFieldAsync(writer, "◐ 命中但部分工序被跳过", leadingComma: true).ConfigureAwait(false);
        await WriteFieldAsync(writer, "○ 未命中", leadingComma: true).ConfigureAwait(false);
        await WriteFieldAsync(writer, "●! 命中但该档口没有任何可用屏幕", leadingComma: true).ConfigureAwait(false);
        await writer.WriteAsync("\r\n").ConfigureAwait(false);

        await WriteFieldAsync(writer, "#导出时间", leadingComma: false).ConfigureAwait(false);
        await WriteFieldAsync(
            writer,
            data.ExportedAt.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture),
            leadingComma: true).ConfigureAwait(false);
        await WriteFieldAsync(writer, "自检通过标准", leadingComma: true).ConfigureAwait(false);
        await WriteFieldAsync(writer, "Error=0", leadingComma: true).ConfigureAwait(false);
        await writer.WriteAsync("\r\n").ConfigureAwait(false);

        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    // ═══════════════════════════ 校验与计算 ═══════════════════════════

    private static ApiOutcome<ParsedMatrixQuery> ParseMatrixQuery(RoutingMatrixQuery query, bool includePaging)
    {
        var keyword = query.Keyword?.Trim();
        if (!string.IsNullOrEmpty(keyword) && keyword.Length > MaxKeywordLength)
        {
            return FailQuery("KeywordTooLong");
        }

        if (string.IsNullOrEmpty(keyword))
        {
            keyword = null;
        }

        IReadOnlySet<Guid>? typeIds = null;
        if (!string.IsNullOrWhiteSpace(query.TypeIds))
        {
            if (!TryParseGuidList(query.TypeIds, out var parsedTypeIds))
            {
                return FailQuery("InvalidTypeIds");
            }

            typeIds = parsedTypeIds;
        }

        IReadOnlySet<Guid>? stationIds = null;
        if (!string.IsNullOrWhiteSpace(query.StationIds))
        {
            if (!TryParseGuidList(query.StationIds, out var parsedStationIds))
            {
                return FailQuery("InvalidStationIds");
            }

            stationIds = parsedStationIds;
        }

        Stage? role = null;
        if (!string.IsNullOrWhiteSpace(query.Role))
        {
            var roleText = query.Role.Trim();
            if (int.TryParse(roleText, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
                || !Enum.TryParse<Stage>(roleText, ignoreCase: true, out var parsedRole)
                || !Enum.IsDefined(parsedRole))
            {
                return FailQuery("InvalidRole");
            }

            role = parsedRole;
        }

        var sortByCode = false;
        if (!string.IsNullOrWhiteSpace(query.Sort))
        {
            var sortText = query.Sort.Trim();
            if (string.Equals(sortText, "default", StringComparison.OrdinalIgnoreCase))
            {
                sortByCode = false;
            }
            else if (string.Equals(sortText, "code", StringComparison.OrdinalIgnoreCase))
            {
                sortByCode = true;
            }
            else
            {
                return FailQuery("InvalidSort");
            }
        }

        var page = 1;
        var pageSize = DefaultPageSize;
        if (includePaging)
        {
            if (!string.IsNullOrWhiteSpace(query.Page))
            {
                if (!int.TryParse(query.Page.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out page) || page < 1)
                {
                    return FailQuery("InvalidPage");
                }
            }

            if (!string.IsNullOrWhiteSpace(query.PageSize))
            {
                if (!int.TryParse(query.PageSize.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out pageSize) || pageSize < 1)
                {
                    return FailQuery("InvalidPageSize");
                }

                pageSize = Math.Min(pageSize, MaxPageSize);
            }
        }

        return ApiOutcome<ParsedMatrixQuery>.Ok(new ParsedMatrixQuery(
            keyword,
            typeIds,
            stationIds,
            role,
            query.OnlyAbnormal,
            query.IncludeDisabled,
            sortByCode,
            page,
            pageSize));
    }

    private static ApiOutcome<ParsedMatrixQuery> FailQuery(string reason) =>
        ApiOutcome<ParsedMatrixQuery>.Fail(ApiError.From(ErrorCode.ValidationFailed, reason));

    private static bool TryParseGuidList(string csv, out IReadOnlySet<Guid> ids)
    {
        var tokens = csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var set = new HashSet<Guid>();
        foreach (var token in tokens)
        {
            if (!Guid.TryParse(token, out var id))
            {
                ids = null!;
                return false;
            }

            set.Add(id);
        }

        if (set.Count == 0 || set.Count > MaxIdFilterCount)
        {
            ids = null!;
            return false;
        }

        ids = set;
        return true;
    }

    /// <summary>
    /// 列清单（§5.2）：启用档口按 <c>(SortOrder, StationId)</c>；<c>stationIds</c> 精确筛选；
    /// <c>role</c> 只保留「存在启用屏 ∧ 该屏 <c>SeesStage(role)</c> ∧ 绑定该档口」的列（不改四态）。
    /// </summary>
    private static List<RouteStation> SelectStations(RoutingSnapshot snapshot, ParsedMatrixQuery options)
    {
        var result = new List<RouteStation>();
        foreach (var station in snapshot.Model.Stations)
        {
            if (!station.IsEnabled)
            {
                continue;
            }

            if (options.StationIds is not null && !options.StationIds.Contains(station.StationId))
            {
                continue;
            }

            if (options.Role is { } role && !HasEnabledScreenSeeingRole(snapshot.Model.Screens, station.StationId, role))
            {
                continue;
            }

            result.Add(station);
        }

        return result;
    }

    private static bool HasEnabledScreenSeeingRole(IReadOnlyList<RouteScreen> screens, Guid stationId, Stage role)
    {
        foreach (var screen in screens)
        {
            if (screen.IsDeleted || !screen.IsEnabled)
            {
                continue;
            }

            // 可见工序同源：EffectiveStages.Resolve（与 RouteResolver 内 SeesStage 同一实现）
            if (!EffectiveStages.Resolve(screen.Type, screen.Role, screen.VisibleStages).Contains(role))
            {
                continue;
            }

            if (RouteResolver.ParseGuidSet(screen.StationIds).Contains(stationId))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>行筛选：默认只含启用品项（<c>includeDisabled=true</c> 才含停用）；keyword / typeIds 精确筛选。</summary>
    private static List<RouteItem> FilterItems(RoutingSnapshot snapshot, ParsedMatrixQuery options)
    {
        var result = new List<RouteItem>();
        foreach (var item in snapshot.Model.Items)
        {
            if (item.IsDeleted)
            {
                continue;
            }

            if (!options.IncludeDisabled && !item.IsEnabled)
            {
                continue;
            }

            if (options.TypeIds is not null
                && (item.DishTypeId is not { } dishTypeId || !options.TypeIds.Contains(dishTypeId)))
            {
                continue;
            }

            if (options.Keyword is { } keyword
                && !item.ItemName.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                && !item.ItemCode.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            result.Add(item);
        }

        return result;
    }

    private static List<ComputedRow> ComputeRows(
        RoutingSnapshot snapshot,
        IReadOnlyList<RouteStation> stations,
        IReadOnlyList<RouteItem> items)
    {
        var rows = new List<ComputedRow>(items.Count);
        foreach (var item in items)
        {
            // 判定唯一真源：ResolveItemTrace（工序路径 / C4 多档口同工序告警） + BuildMatrixCell（四态） + MatchStations（命中集合）
            var trace = RouteResolver.ResolveItemTrace(snapshot.Context, item);
            var cells = new List<MatrixCell>(stations.Count);
            foreach (var station in stations)
            {
                cells.Add(RouteResolver.BuildMatrixCell(snapshot.Context, item, station));
            }

            var matched = RouteResolver.MatchStations(snapshot.Model.Stations, item.Identity);

            var abnormal = new List<string>(6);
            if (matched.Count == 0)
            {
                abnormal.Add(AbnormalNoStation);
            }

            var multi = false;
            foreach (var stage in trace.Stages)
            {
                if (stage.Warnings.Contains(RouteTraceWarnings.MultiStationSameStage))
                {
                    multi = true;
                    break;
                }
            }

            if (multi)
            {
                abnormal.Add(AbnormalMultiStation);
            }

            var activeNoScreen = false;
            var skipped = false;
            foreach (var cell in cells)
            {
                if (cell.State == RouteCellState.ActiveNoScreen)
                {
                    activeNoScreen = true;
                }
                else if (cell.State == RouteCellState.Skipped)
                {
                    skipped = true;
                }
            }

            if (activeNoScreen)
            {
                abnormal.Add(AbnormalActiveNoScreen);
            }

            if (skipped)
            {
                abnormal.Add(AbnormalSkippedStage);
            }

            if (item.IsSoldOut)
            {
                abnormal.Add(AbnormalSoldOut);
            }

            if (!item.IsEnabled)
            {
                abnormal.Add(AbnormalItemDisabled);
            }

            var severity = ComputeSeverity(abnormal);
            rows.Add(new ComputedRow(
                item,
                trace.StagePath,
                cells,
                abnormal,
                severity,
                SeverityName(severity)));
        }

        return rows;
    }

    private static int ComputeSeverity(IReadOnlyList<string> abnormal)
    {
        var rank = SeverityNone;
        foreach (var code in abnormal)
        {
            var current = code switch
            {
                AbnormalNoStation or AbnormalMultiStation or AbnormalActiveNoScreen => SeverityError,
                AbnormalSkippedStage => SeverityWarn,
                AbnormalSoldOut or AbnormalItemDisabled => SeverityInfo,
                _ => SeverityNone,
            };
            if (current > rank)
            {
                rank = current;
            }
        }

        return rank;
    }

    private static string SeverityName(int rank) => rank switch
    {
        SeverityError => "Error",
        SeverityWarn => "Warn",
        SeverityInfo => "Info",
        _ => "None",
    };

    /// <summary>排序（§5.2）：默认 = 严重度降序 → 异常码个数降序 → 品类 SortOrder → 品名 → 编码；<c>code</c> = 编码升序。</summary>
    private static void SortRows(RoutingSnapshot snapshot, List<ComputedRow> rows, bool sortByCode)
    {
        if (sortByCode)
        {
            rows.Sort((left, right) =>
            {
                var byCode = string.CompareOrdinal(left.Item.ItemCode, right.Item.ItemCode);
                return byCode != 0 ? byCode : left.Item.ItemId.CompareTo(right.Item.ItemId);
            });
            return;
        }

        rows.Sort((left, right) =>
        {
            var bySeverity = right.SeverityRank.CompareTo(left.SeverityRank);
            if (bySeverity != 0)
            {
                return bySeverity;
            }

            var byCount = right.Abnormal.Count.CompareTo(left.Abnormal.Count);
            if (byCount != 0)
            {
                return byCount;
            }

            var byType = DishTypeSortOrderOf(snapshot, left.Item).CompareTo(DishTypeSortOrderOf(snapshot, right.Item));
            if (byType != 0)
            {
                return byType;
            }

            var byName = string.CompareOrdinal(left.Item.ItemName, right.Item.ItemName);
            if (byName != 0)
            {
                return byName;
            }

            var byCode = string.CompareOrdinal(left.Item.ItemCode, right.Item.ItemCode);
            return byCode != 0 ? byCode : left.Item.ItemId.CompareTo(right.Item.ItemId);
        });
    }

    private static int DishTypeSortOrderOf(RoutingSnapshot snapshot, RouteItem item) =>
        item.DishTypeId is { } dishTypeId && snapshot.DishTypeSortOrder.TryGetValue(dishTypeId, out var sortOrder)
            ? sortOrder
            : int.MaxValue;

    private static RoutingMatrixRowDto MapMatrixRow(ComputedRow row)
    {
        var cells = new List<RoutingMatrixCellDto>(row.Cells.Count);
        foreach (var cell in row.Cells)
        {
            cells.Add(new RoutingMatrixCellDto(
                cell.StationId,
                cell.State.ToString(),
                cell.MatchedBy,
                cell.ServedStages.Select(stage => stage.ToString()).ToList(),
                cell.MissingStages.Select(stage => stage.ToString()).ToList()));
        }

        return new RoutingMatrixRowDto(
            row.Item.ItemId,
            row.Item.ItemCode,
            row.Item.ItemName,
            row.Item.DishTypeId,
            row.Item.DishTypeName,
            row.Item.IsEnabled,
            row.Item.IsSoldOut,
            row.StagePath.Select(stage => stage.ToString()).ToList(),
            cells,
            row.Abnormal,
            row.MaxSeverity);
    }

    private static string SymbolOf(RouteCellState state) => state switch
    {
        RouteCellState.Active => SymbolActive,
        RouteCellState.Skipped => SymbolSkipped,
        RouteCellState.ActiveNoScreen => SymbolActiveNoScreen,
        _ => SymbolNone,
    };

    /// <summary>异常说明中文短语（§5.4 表；顺序按设计文列出的词序，多条用 <c> ; </c> 连接）。</summary>
    private static string BuildAbnormalText(IReadOnlyList<string> abnormal)
    {
        if (abnormal.Count == 0)
        {
            return string.Empty;
        }

        var phrases = new List<string>(abnormal.Count);
        AddIf(AbnormalMultiStation, "同一工序命中多个档口");
        AddIf(AbnormalNoStation, "没有匹配任何档口");
        AddIf(AbnormalActiveNoScreen, "命中但档口没有可用屏幕");
        AddIf(AbnormalSkippedStage, "部分工序没有屏幕承接");
        AddIf(AbnormalSoldOut, "已沽清");
        AddIf(AbnormalItemDisabled, "已停用");
        return string.Join(" ; ", phrases);

        void AddIf(string code, string phrase)
        {
            if (abnormal.Contains(code))
            {
                phrases.Add(phrase);
            }
        }
    }

    private static bool NeedsCsvQuoting(string value) =>
        value.IndexOfAny([',', '"', '\r', '\n']) >= 0;

    private static async Task WriteFieldAsync(StreamWriter writer, string? value, bool leadingComma)
    {
        if (leadingComma)
        {
            await writer.WriteAsync(',').ConfigureAwait(false);
        }

        var text = value ?? string.Empty;
        if (!NeedsCsvQuoting(text))
        {
            await writer.WriteAsync(text).ConfigureAwait(false);
            return;
        }

        await writer.WriteAsync('"').ConfigureAwait(false);
        await writer.WriteAsync(text.Replace("\"", "\"\"", StringComparison.Ordinal)).ConfigureAwait(false);
        await writer.WriteAsync('"').ConfigureAwait(false);
    }

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(value.Offset);
    }

    private sealed record ParsedMatrixQuery(
        string? Keyword,
        IReadOnlySet<Guid>? TypeIds,
        IReadOnlySet<Guid>? StationIds,
        Stage? Role,
        bool OnlyAbnormal,
        bool IncludeDisabled,
        bool SortByCode,
        int Page,
        int PageSize);

    private sealed record ComputedRow(
        RouteItem Item,
        IReadOnlyList<Stage> StagePath,
        IReadOnlyList<MatrixCell> Cells,
        IReadOnlyList<string> Abnormal,
        int SeverityRank,
        string MaxSeverity);
}
