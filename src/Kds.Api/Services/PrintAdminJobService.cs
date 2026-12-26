namespace Kds.Api.Services;

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Kds.Api.Contracts;
using Kds.Api.Realtime;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Printing;
using Kds.Printing.Fonts;
using Kds.Printing.Layout;
using Kds.Printing.Queue;
using Kds.Printing.Rendering;
using Kds.Printing.Rules;
using Kds.Printing.Snapshot;
using Kds.Printing.Templates;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

/// <summary>
/// 管理端打印任务服务（设计 §9.6 A8–A12）：预览 / 记录查询 / 记录详情 + 补打链 / 补打 / 自检。
/// <para>
/// 读路径（A9 列表）走 Dapper（<c>CreatedAt DESC, Uid</c>）；详情补打链一次查询（同 <c>IdempotencyKey</c> 家族）；
/// 预览不写 <c>PrintJob</c>；补打 PrintIndex = MAX+1（唯一索引兜底并发）。
/// </para>
/// </summary>
public sealed class PrintAdminJobService
{
    /// <summary>补打任务优先级（设计 §9.6 A11：高于自动单、低于作废单）。</summary>
    public const int ReprintPriority = 90;

    /// <summary>A9 缺省每页条数。</summary>
    public const int DefaultPageSize = 50;

    /// <summary>A9 每页上限。</summary>
    public const int MaxPageSize = 200;

    private const string OperatorName = "Admin";

    private readonly KdsDbContext _db;
    private readonly PrintJobRenderer _renderer;
    private readonly FontResolver _resolver;
    private readonly PrintSampleSnapshots _samples;
    private readonly PrintJobFactory _factory;
    private readonly TimeProvider _clock;
    private readonly IPrintQueueConnectionFactory _connections;
    private readonly PrintPrinterHealth _health;
    private readonly TerminalPresenceService _presence;
    private readonly LayoutEngine _layout;
    private readonly BitmapRenderer _bitmap;

    /// <summary>构造管理端打印任务服务。</summary>
    /// <param name="db">数据库上下文。</param>
    /// <param name="renderer">打印渲染器（快照 → 布局文档）。</param>
    /// <param name="resolver">字体解析器。</param>
    /// <param name="samples">样例快照构建器。</param>
    /// <param name="factory">打印任务工厂（<c>ReRender=true</c> 重建快照）。</param>
    /// <param name="clock">Master 时钟。</param>
    /// <param name="connections">队列连接工厂（A9 Dapper 读路径）。</param>
    /// <param name="health">打印机在线探针内存态（A12）。</param>
    /// <param name="presence">终端在线态（A12 <c>PRINTER_NO_EXECUTOR</c>）。</param>
    public PrintAdminJobService(
        KdsDbContext db,
        PrintJobRenderer renderer,
        FontResolver resolver,
        PrintSampleSnapshots samples,
        PrintJobFactory factory,
        TimeProvider clock,
        IPrintQueueConnectionFactory connections,
        PrintPrinterHealth health,
        TerminalPresenceService presence)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _samples = samples ?? throw new ArgumentNullException(nameof(samples));
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
        _health = health ?? throw new ArgumentNullException(nameof(health));
        _presence = presence ?? throw new ArgumentNullException(nameof(presence));

        var measurer = new TextWidthMeasurer(_resolver);
        _layout = new LayoutEngine(measurer, _resolver);
        _bitmap = new BitmapRenderer(_resolver);
    }

    private DateTimeOffset Now() => PrintWire.Truncate(_clock.GetLocalNow());

    // ───────────────────────── A8 预览 ─────────────────────────

    /// <summary>A8 <c>POST /api/Admin/Print/Preview</c>：不写 <c>PrintJob</c>；恒出位图 PNG。</summary>
    /// <param name="request">预览请求（语言/模式/纸宽按请求覆盖模板当前值）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<PrintPreviewResponse>> PreviewAsync(
        PrintPreviewRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var store = await LoadStoreAsync(cancellationToken).ConfigureAwait(false);
        var mainLang = string.IsNullOrWhiteSpace(store?.MainLang) ? FontCatalog.LangZhCn : store!.MainLang;

        // ① 模板解析：TemplateId 空 ⇒ 取该 TemplateKind 的默认模板
        PrintTemplate? template;
        if (request.TemplateId is { } templateId && templateId != Guid.Empty)
        {
            template = await _db.PrintTemplates
                .AsNoTracking()
                .FirstOrDefaultAsync(t => t.Uid == templateId && t.StoreId == storeId && !t.IsDeleted, cancellationToken)
                .ConfigureAwait(false);
            if (template is null)
                return PrintOutcome.Fail<PrintPreviewResponse>(ErrorCode.ValidationFailed, $"TemplateNotFound:{PrintWire.FormatGuid(templateId)}");
        }
        else
        {
            var kindRaw = request.TemplateKind?.Trim();
            if (string.IsNullOrEmpty(kindRaw) || !TemplateVocabulary.TryParseTemplateKind(kindRaw, out var kind))
                return PrintOutcome.Fail<PrintPreviewResponse>(ErrorCode.ValidationFailed, $"TemplateKindInvalid:{kindRaw}");
            var kindName = kind.ToString();
            template = await _db.PrintTemplates
                .AsNoTracking()
                .Where(t => t.StoreId == storeId && t.TemplateKind == kindName && t.IsDefault && !t.IsDeleted)
                .OrderBy(t => t.Uid)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (template is null)
                return PrintOutcome.Fail<PrintPreviewResponse>(ErrorCode.ValidationFailed, "TemplateNotFoundForKind");
        }

        // ② 打印机：显式指定优先；否则取本店首台启用打印机；仍无则按 EscPos 假设跑裁决
        PrinterConfig? printer;
        if (request.PrinterId is { } printerId && printerId != Guid.Empty)
        {
            printer = await _db.PrinterConfigs
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.Uid == printerId && p.StoreId == storeId && !p.IsDeleted, cancellationToken)
                .ConfigureAwait(false);
            if (printer is null)
                return PrintOutcome.Fail<PrintPreviewResponse>(ErrorCode.ValidationFailed, $"PrinterNotFound:{PrintWire.FormatGuid(printerId)}");
        }
        else
        {
            var enabledPrinters = await _db.PrinterConfigs
                .AsNoTracking()
                .Where(p => p.StoreId == storeId && !p.IsDeleted && p.IsEnabled)
                .OrderBy(p => p.Uid)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            printer = enabledPrinters.OrderBy(p => p.CreatedAt).ThenBy(p => p.Uid).FirstOrDefault();
        }

        // ③ 纸宽 / 语言 / 排法覆盖
        var paperWidth = request.PaperWidth?.Trim();
        if (!string.IsNullOrEmpty(paperWidth))
        {
            if (!PrintPaperWidth.IsAllowed(paperWidth))
                return PrintOutcome.Fail<PrintPreviewResponse>(ErrorCode.ValidationFailed, "PaperWidthInvalid");
        }
        else
        {
            paperWidth = printer is not null && PrintPaperWidth.IsAllowed(printer.PaperWidth) ? printer.PaperWidth : PrintPaperWidth.Mm58;
        }

        var langMode = string.IsNullOrWhiteSpace(request.LangMode) ? template.LangMode : request.LangMode!.Trim();
        if (!TemplateVocabulary.TryParseLangMode(langMode, out _))
            return PrintOutcome.Fail<PrintPreviewResponse>(ErrorCode.ValidationFailed, $"LangModeInvalid:{langMode}");

        var dualLayout = string.IsNullOrWhiteSpace(request.DualLayout) ? template.DualLayout : request.DualLayout!.Trim();
        if (!TemplateVocabulary.TryParseDualLayout(dualLayout, out _))
            return PrintOutcome.Fail<PrintPreviewResponse>(ErrorCode.ValidationFailed, $"DualLayoutInvalid:{dualLayout}");

        var primaryLang = !string.IsNullOrWhiteSpace(request.PrimaryLang)
            ? request.PrimaryLang!.Trim()
            : !string.IsNullOrWhiteSpace(template.PrimaryLang) ? template.PrimaryLang!.Trim() : mainLang;
        if (!TemplateVocabulary.IsSupportedLang(primaryLang))
            return PrintOutcome.Fail<PrintPreviewResponse>(ErrorCode.ValidationFailed, $"LangNotSupported:{primaryLang}");

        var secondaryLang = !string.IsNullOrWhiteSpace(request.SecondaryLang)
            ? request.SecondaryLang!.Trim()
            : string.IsNullOrWhiteSpace(template.SecondaryLang) ? null : template.SecondaryLang!.Trim();
        if (string.Equals(langMode, nameof(TemplateLangMode.Dual), StringComparison.Ordinal))
        {
            if (string.IsNullOrEmpty(secondaryLang))
                return PrintOutcome.Fail<PrintPreviewResponse>(ErrorCode.ValidationFailed, "SecondaryLangRequired");
            if (!TemplateVocabulary.IsSupportedLang(secondaryLang))
                return PrintOutcome.Fail<PrintPreviewResponse>(ErrorCode.ValidationFailed, $"LangNotSupported:{secondaryLang}");
            if (string.Equals(secondaryLang, primaryLang, StringComparison.Ordinal))
                return PrintOutcome.Fail<PrintPreviewResponse>(ErrorCode.ValidationFailed, "SecondaryLangSameAsPrimary");
        }

        var sample = string.IsNullOrWhiteSpace(request.Sample) ? "Default" : request.Sample!.Trim();
        if (!string.Equals(sample, "Default", StringComparison.Ordinal))
            return PrintOutcome.Fail<PrintPreviewResponse>(ErrorCode.ValidationFailed, $"SampleNotSupported:{sample}");

        // ④ 组装样例快照（样例时间固定，B24 确定性）
        var info = new PrintSampleTemplateInfo(
            template.Uid,
            template.Version,
            template.TemplateKind,
            template.TasteLayout,
            langMode,
            primaryLang,
            secondaryLang,
            dualLayout,
            template.FontBindingsJson,
            PrintSnapshotBuilder.ParseJsonOrRaw(template.BodyJson, JsonDocument.Parse("{}").RootElement.Clone()));
        var snapshot = _samples.BuildPreviewSnapshot(info, store?.StoreName ?? string.Empty, mainLang, paperWidth!, out var snapshotWarnings);

        // ⑤ 渲染模式裁决（按传入或默认打印机的 RenderMode；无打印机时按 EscPos 假设以暴露降级原因）
        var printerMode = printer is not null && string.Equals(printer.RenderMode, nameof(PrintRenderMode.EscPos), StringComparison.Ordinal)
            ? PrintRenderMode.EscPos
            : printer is null ? PrintRenderMode.EscPos : PrintRenderMode.Image;
        var decision = DecideSnapshotRenderMode(snapshot, printerMode == PrintRenderMode.EscPos ? "EscPos" : "Image");

        // ⑥ 恒走 Image 位图出 PNG（不写 PrintJob）
        var serialized = ContentSnapshotJson.Serialize(snapshot);
        LayoutPage page;
        try
        {
            var document = _renderer.BuildDocument(new PrintJobRenderInput
            {
                ContentSnapshot = serialized,
                RenderMode = nameof(PrintRenderMode.Image),
                PrinterId = printer?.Uid ?? Guid.Empty,
                LastPrinterId = null,
                ActualPrinterName = printer?.PrinterName,
                PrintIndex = 1,
                Trigger = null,
            });
            page = _layout.Layout(document);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            return PrintOutcome.Fail<PrintPreviewResponse>(ErrorCode.ValidationFailed, $"TemplateRenderFailed:{exception.Message}");
        }

        var png = _bitmap.RenderPng(page);
        var warnings = new List<string>();
        foreach (var warning in snapshotWarnings)
            AddUnique(warnings, warning);
        foreach (var warning in page.Warnings)
            AddUnique(warnings, warning);

        return PrintOutcome.Ok(new PrintPreviewResponse(
            ErrorCode.Ok.ToWireName(),
            Convert.ToBase64String(png),
            decision.RenderModeName,
            decision.SourceName,
            page.WidthDots,
            page.HeightDots,
            warnings));
    }

    // ───────────────────────── A9 记录列表 ─────────────────────────

    /// <summary>A9 <c>GET /api/Admin/Print/Jobs</c>：Dapper 查询（<c>CreatedAt DESC, Uid</c>）。</summary>
    /// <param name="from">开始（<c>yyyy-MM-dd</c> 或 ISO 8601；含当日 00:00）。</param>
    /// <param name="to">结束（<c>yyyy-MM-dd</c> 含当日末；ISO 8601 含该时刻）。</param>
    /// <param name="tableNo">桌台号模糊（<c>TableCodeSnapshot</c>）。</param>
    /// <param name="dish">品项名模糊（<c>ItemNameSnapshot</c>）。</param>
    /// <param name="printerId">路由打印机。</param>
    /// <param name="lastPrinterId">实际执行打印机。</param>
    /// <param name="terminalId">执行终端。</param>
    /// <param name="status">状态（6 值可多选逗号分隔）。</param>
    /// <param name="printIndex">打印序号。</param>
    /// <param name="trigger">触发点。</param>
    /// <param name="page">页码（≥1 默认 1）。</param>
    /// <param name="pageSize">每页条数（1–200 默认 50）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<PrintJobListResponse>> ListJobsAsync(
        string? from,
        string? to,
        string? tableNo,
        string? dish,
        Guid? printerId,
        Guid? lastPrinterId,
        Guid? terminalId,
        string? status,
        int? printIndex,
        string? trigger,
        int? page,
        int? pageSize,
        CancellationToken cancellationToken = default)
    {
        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var offset = _clock.GetLocalNow().Offset;

        var parameters = new DynamicParameters();
        parameters.Add("@StoreId", storeId);
        var where = new StringBuilder(" WHERE j.StoreId = @StoreId");
        var dialect = _connections.Dialect;

        if (!string.IsNullOrWhiteSpace(from))
        {
            if (!TryParseBound(from!, isEnd: false, offset, out var bound))
                return PrintOutcome.Fail<PrintJobListResponse>(ErrorCode.ValidationFailed, "FromInvalid");
            where.Append(dialect == PrintQueueDialect.Sqlite
                ? " AND datetime(j.CreatedAt) >= datetime(@From)"
                : " AND j.CreatedAt >= @From");
            parameters.Add("@From", bound.Value);
        }

        if (!string.IsNullOrWhiteSpace(to))
        {
            if (!TryParseBound(to!, isEnd: true, offset, out var bound))
                return PrintOutcome.Fail<PrintJobListResponse>(ErrorCode.ValidationFailed, "ToInvalid");
            if (bound.Exclusive)
            {
                where.Append(dialect == PrintQueueDialect.Sqlite
                    ? " AND datetime(j.CreatedAt) < datetime(@To)"
                    : " AND j.CreatedAt < @To");
            }
            else
            {
                where.Append(dialect == PrintQueueDialect.Sqlite
                    ? " AND datetime(j.CreatedAt) <= datetime(@To)"
                    : " AND j.CreatedAt <= @To");
            }

            parameters.Add("@To", bound.Value);
        }

        var tableNoTrimmed = tableNo?.Trim();
        if (!string.IsNullOrEmpty(tableNoTrimmed))
        {
            where.Append(" AND j.TableCodeSnapshot LIKE @TableNo ESCAPE '\\'");
            parameters.Add("@TableNo", "%" + EscapeLike(tableNoTrimmed) + "%");
        }

        var dishTrimmed = dish?.Trim();
        if (!string.IsNullOrEmpty(dishTrimmed))
        {
            where.Append(" AND j.ItemNameSnapshot LIKE @Dish ESCAPE '\\'");
            parameters.Add("@Dish", "%" + EscapeLike(dishTrimmed) + "%");
        }

        if (printerId is { } pid && pid != Guid.Empty)
        {
            where.Append(" AND j.PrinterId = @PrinterId");
            parameters.Add("@PrinterId", pid);
        }

        if (lastPrinterId is { } lpid && lpid != Guid.Empty)
        {
            where.Append(" AND j.LastPrinterId = @LastPrinterId");
            parameters.Add("@LastPrinterId", lpid);
        }

        if (terminalId is { } tid && tid != Guid.Empty)
        {
            where.Append(" AND j.ExecutorTerminalId = @TerminalId");
            parameters.Add("@TerminalId", tid);
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            var statuses = status!
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var invalid = statuses.FirstOrDefault(s => !PrintWire.AllStatuses.Contains(s, StringComparer.Ordinal));
            if (invalid is not null)
                return PrintOutcome.Fail<PrintJobListResponse>(ErrorCode.ValidationFailed, $"StatusInvalid:{invalid}");
            if (statuses.Count > 0)
            {
                where.Append(" AND j.Status IN @Statuses");
                parameters.Add("@Statuses", statuses);
            }
        }

        if (printIndex is { } index)
        {
            where.Append(" AND j.PrintIndex = @PrintIndex");
            parameters.Add("@PrintIndex", index);
        }

        var triggerTrimmed = trigger?.Trim();
        if (!string.IsNullOrEmpty(triggerTrimmed))
        {
            where.Append(" AND j.\"Trigger\" = @Trigger");
            parameters.Add("@Trigger", triggerTrimmed);
        }

        var resolvedPage = page is > 0 ? page.Value : 1;
        var resolvedPageSize = pageSize is > 0 ? pageSize.Value : DefaultPageSize;
        if (resolvedPageSize > MaxPageSize)
            resolvedPageSize = MaxPageSize;

        await using var connection = await _connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        var whereSql = where.ToString();

        var total = await connection
            .ExecuteScalarAsync<int>(new CommandDefinition(
                $"SELECT COUNT(*) FROM PrintJob j{whereSql}",
                parameters,
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        var items = new List<PrintJobListItemDto>();
        var rowOffset = (resolvedPage - 1) * resolvedPageSize;
        if (total > 0 && rowOffset < total)
        {
            parameters.Add("@PageSize", resolvedPageSize);
            parameters.Add("@Offset", rowOffset);
            var paging = dialect == PrintQueueDialect.Sqlite
                ? " LIMIT @PageSize OFFSET @Offset"
                : " OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY";

            var rows = (await connection
                .QueryAsync<JobListRow>(new CommandDefinition(
                    "SELECT j.Uid AS Uid, j.Status AS Status, j.\"Trigger\" AS Trigger, j.PrintIndex AS PrintIndex,"
                    + " j.StationId AS StationId, j.Stage AS Stage, j.OrderId AS OrderId, j.DetailId AS DetailId,"
                    + " j.TableCodeSnapshot AS TableCodeSnapshot, j.ItemNameSnapshot AS ItemNameSnapshot,"
                    + " j.PrinterId AS PrinterId, j.LastPrinterId AS LastPrinterId, j.ExecutorTerminalId AS ExecutorTerminalId,"
                    + " j.TemplateId AS TemplateId, j.TemplateVersion AS TemplateVersion,"
                    + " j.RenderMode AS RenderMode, j.RenderModeSource AS RenderModeSource, j.RetryCount AS RetryCount,"
                    + " j.ErrorCode AS ErrorCode, j.ErrorMessage AS ErrorMessage, j.ElapsedMs AS ElapsedMs,"
                    + " j.SourceJobId AS SourceJobId, j.CreatedAt AS CreatedAt, j.UpdatedAt AS UpdatedAt, j.CompletedAt AS CompletedAt"
                    + $" FROM PrintJob j{whereSql} ORDER BY j.CreatedAt DESC, j.Uid ASC{paging}",
                    parameters,
                    cancellationToken: cancellationToken))
                .ConfigureAwait(false))
                .AsList();

            foreach (var row in rows)
                items.Add(ToListItem(row));
        }

        return PrintOutcome.Ok(new PrintJobListResponse(
            ErrorCode.Ok.ToWireName(),
            total,
            resolvedPage,
            resolvedPageSize,
            items));
    }

    // ───────────────────────── A10 记录详情 ─────────────────────────

    /// <summary>A10 <c>GET /api/Admin/Print/Jobs/{jobId}</c>：详情 + <c>ReprintChain</c>（一次查询禁 N+1）。</summary>
    /// <param name="jobId">任务主键。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<PrintJobDetailDto>> GetJobAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var job = await _db.PrintJobs
            .AsNoTracking()
            .FirstOrDefaultAsync(j => j.Uid == jobId && j.StoreId == storeId, cancellationToken)
            .ConfigureAwait(false);
        if (job is null)
            return PrintOutcome.Fail<PrintJobDetailDto>(ErrorCode.PrintJobNotFound);

        // 补打链一次查询：补打沿用原 IdempotencyKey（设计 §9.2），同键家族即整条链（父任务 60 天被清时族里只剩存在的行）
        var family = await _db.PrintJobs
            .AsNoTracking()
            .Where(j => j.StoreId == storeId && j.IdempotencyKey == job.IdempotencyKey)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var chain = BuildReprintChain(job, family);

        var detail = new PrintJobDetailDto
        {
            Uid = job.Uid,
            Status = job.Status,
            Trigger = job.Trigger,
            PrintIndex = job.PrintIndex,
            StationId = job.StationId,
            Stage = job.Stage?.ToString(),
            OrderId = job.OrderId,
            DetailId = job.DetailId,
            TableCodeSnapshot = job.TableCodeSnapshot,
            ItemNameSnapshot = job.ItemNameSnapshot,
            PrinterId = job.PrinterId,
            LastPrinterId = job.LastPrinterId,
            ExecutorTerminalId = job.ExecutorTerminalId,
            TemplateId = job.TemplateId,
            TemplateVersion = job.TemplateVersion,
            RenderMode = job.RenderMode,
            RenderModeSource = job.RenderModeSource,
            RetryCount = job.RetryCount,
            ErrorCode = job.ErrorCode,
            ErrorMessage = job.ErrorMessage,
            ElapsedMs = job.ElapsedMs,
            SourceJobId = job.SourceJobId,
            CreatedAt = job.CreatedAt,
            UpdatedAt = job.UpdatedAt,
            CompletedAt = job.CompletedAt,
            ContentSnapshot = ParseSnapshotElement(job.ContentSnapshot),
            ReprintChain = chain,
        };
        return PrintOutcome.Ok(detail);
    }

    // ───────────────────────── A11 / E4 补打 ─────────────────────────

    /// <summary>
    /// 补打（设计 §9.6 A11 / §9.5 E4）：新任务 <c>PrintIndex = MAX+1</c>、<c>SourceJobId = 原任务</c>、
    /// <c>Priority = 90</c>、幂等键沿用；<c>ReRender=false</c> 逐字复制快照，<c>ReRender=true</c> 按当前数据/模板重建并按当前打印机重裁。
    /// </summary>
    /// <param name="jobId">被补打任务主键。</param>
    /// <param name="reRender">是否重裁快照。</param>
    /// <param name="operatorName">送单人（E4 取 <c>TerminalConfig.StaffName</c>；A11 取管理端账号）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<PrintJobDto>>> ReprintAsync(
        Guid jobId,
        bool reRender,
        string operatorName,
        CancellationToken cancellationToken = default)
    {
        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var job = await _db.PrintJobs
            .AsNoTracking()
            .FirstOrDefaultAsync(j => j.Uid == jobId && j.StoreId == storeId, cancellationToken)
            .ConfigureAwait(false);
        if (job is null)
            return PrintOutcome.Fail<AdminWriteResponse<PrintJobDto>>(ErrorCode.PrintJobNotFound);

        if (!PrintWire.PrintableStatuses.Contains(job.Status, StringComparer.Ordinal))
        {
            return PrintOutcome.Fail<AdminWriteResponse<PrintJobDto>>(
                ErrorCode.PrintJobStateInvalid,
                "StatusNotPrintable");
        }

        var targetPrinterId = job.LastPrinterId ?? job.PrinterId;
        var targetPrinter = await _db.PrinterConfigs
            .FirstOrDefaultAsync(p => p.Uid == targetPrinterId && p.StoreId == storeId && !p.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (targetPrinter is null || !targetPrinter.IsEnabled)
            return PrintOutcome.Fail<AdminWriteResponse<PrintJobDto>>(ErrorCode.ValidationFailed, "PrinterUnavailable");

        var now = Now();
        string snapshotTemplateJson;
        string renderMode;
        string renderModeSource;
        Guid? templateId;
        int? templateVersion;
        Guid? tableId;
        string? tableCodeSnapshot;
        string? itemNameSnapshot;
        var updateSnapshotIndex = false;

        if (!reRender)
        {
            // 逐字复制原快照（不读库、不重解析；B15）
            snapshotTemplateJson = job.ContentSnapshot;
            renderMode = job.RenderMode;
            renderModeSource = job.RenderModeSource;
            templateId = job.TemplateId;
            templateVersion = job.TemplateVersion;
            tableId = job.TableId;
            tableCodeSnapshot = job.TableCodeSnapshot;
            itemNameSnapshot = job.ItemNameSnapshot;
        }
        else
        {
            if (job.OrderId is null)
                return PrintOutcome.Fail<AdminWriteResponse<PrintJobDto>>(ErrorCode.ValidationFailed, "ReRenderFailed");

            var hint = new PrintTaskHint
            {
                Kind = PrintHintKind.Print,
                OrderId = job.OrderId.Value,
                DetailId = job.DetailId,
                StationId = job.StationId,
                Stage = job.Stage?.ToString() ?? PrintRuleStage.All,
                Trigger = job.Trigger,
                Qty = 0m,
                OperatorName = operatorName,
                OccurredAt = now,
            };
            var rows = await SnapshotReader
                .ReadAsync(
                    _db.Database.GetDbConnection(),
                    SnapshotQuery.FromHints([hint]),
                    _db.Database.CurrentTransaction?.GetDbTransaction(),
                    cancellationToken)
                .ConfigureAwait(false);
            var plan = _factory.Plan(rows, [hint], now);
            var draft = plan.Jobs.FirstOrDefault();
            if (draft is null)
                return PrintOutcome.Fail<AdminWriteResponse<PrintJobDto>>(ErrorCode.ValidationFailed, "ReRenderFailed");

            var rebuilt = ContentSnapshotJson.Deserialize(draft.ContentSnapshot);
            if (rebuilt is null)
                return PrintOutcome.Fail<AdminWriteResponse<PrintJobDto>>(ErrorCode.ValidationFailed, "ReRenderFailed");

            // 用目标打印机（LastPrinterId ?? PrinterId）的当前 RenderMode 重裁（设计 §7.2 末条）
            var decision = DecideSnapshotRenderMode(rebuilt, targetPrinter.RenderMode);
            rebuilt = rebuilt with { RenderMode = decision.RenderModeName, RenderModeSource = decision.SourceName };
            snapshotTemplateJson = ContentSnapshotJson.Serialize(rebuilt);
            updateSnapshotIndex = true;
            renderMode = decision.RenderModeName;
            renderModeSource = decision.SourceName;
            templateId = draft.TemplateId;
            templateVersion = draft.TemplateVersion;
            tableId = draft.TableId;
            tableCodeSnapshot = draft.TableCodeSnapshot;
            itemNameSnapshot = draft.ItemNameSnapshot;
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var maxIndex = await _db.PrintJobs
                .Where(j => j.IdempotencyKey == job.IdempotencyKey)
                .MaxAsync(j => (int?)j.PrintIndex, cancellationToken)
                .ConfigureAwait(false) ?? 0;
            var newIndex = maxIndex + 1;

            var snapshotJson = snapshotTemplateJson;
            if (updateSnapshotIndex)
            {
                var snapshot = ContentSnapshotJson.Deserialize(snapshotTemplateJson)!;
                snapshot = snapshot with { Meta = snapshot.Meta with { PrintIndex = newIndex } };
                snapshotJson = ContentSnapshotJson.Serialize(snapshot);
            }

            var entity = new PrintJob
            {
                Uid = Guid.NewGuid(),
                StoreId = storeId,
                DetailId = job.DetailId,
                OrderId = job.OrderId,
                StationId = job.StationId,
                Stage = job.Stage,
                Trigger = job.Trigger,
                PrinterId = targetPrinter.Uid,
                LastPrinterId = null,
                ExecutorTerminalId = targetPrinter.ExecutorTerminalId,
                TemplateId = templateId,
                TemplateVersion = templateVersion,
                RenderMode = renderMode,
                RenderModeSource = renderModeSource,
                ContentSnapshot = snapshotJson,
                PrintIndex = newIndex,
                IdempotencyKey = job.IdempotencyKey,
                Status = PrintJobStatuses.Pending,
                Priority = ReprintPriority,
                RetryCount = 0,
                SourceJobId = job.Uid,
                TableId = tableId,
                TableCodeSnapshot = tableCodeSnapshot,
                ItemNameSnapshot = itemNameSnapshot,
                CreatedAt = now,
                UpdatedAt = now,
            };

            _db.PrintJobs.Add(entity);
            try
            {
                await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return PrintOutcome.Ok(new AdminWriteResponse<PrintJobDto>(ErrorCode.Ok.ToWireName(), ToJobDto(entity)));
            }
            catch (DbUpdateException)
            {
                // 并发补打撞 UX_PrintJob_Idempotency(IdempotencyKey, PrintIndex) → 重算 MAX+1 再试
                _db.Entry(entity).State = EntityState.Detached;
                if (attempt == 2)
                    throw;
            }
        }

        throw new InvalidOperationException("补打失败：PrintIndex 并发冲突重试耗尽。");
    }

    private static PrintReprintChainDto BuildReprintChain(PrintJob current, IReadOnlyList<PrintJob> family)
    {
        var byUid = family.ToDictionary(j => j.Uid);

        // ① SourceJobId 追溯到根（父任务被 60 天清理时停在最早存在者）
        var root = current;
        var visited = new HashSet<Guid> { root.Uid };
        while (root.SourceJobId is { } sourceUid
               && byUid.TryGetValue(sourceUid, out var parent)
               && visited.Add(parent.Uid))
        {
            root = parent;
        }

        // ② 根的所有后代（内存 BFS：同键家族行已一次查询取全）
        var childrenByParent = family
            .Where(j => j.SourceJobId is not null)
            .GroupBy(j => j.SourceJobId!.Value)
            .ToDictionary(g => g.Key, g => g.ToList());
        var included = new List<PrintJob> { root };
        var queue = new Queue<PrintJob>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            if (!childrenByParent.TryGetValue(node.Uid, out var children))
                continue;
            foreach (var child in children)
            {
                included.Add(child);
                queue.Enqueue(child);
            }
        }

        var ordered = included
            .OrderBy(j => j.PrintIndex)
            .ThenBy(j => j.CreatedAt)
            .ThenBy(j => j.Uid)
            .ToList();

        var jobs = new List<PrintReprintChainJobDto>(ordered.Count);
        foreach (var node in ordered)
        {
            var reRender = node.SourceJobId is { } sourceUid
                && byUid.TryGetValue(sourceUid, out var parent)
                && !string.Equals(node.ContentSnapshot, parent.ContentSnapshot, StringComparison.Ordinal);
            jobs.Add(new PrintReprintChainJobDto(node.Uid, node.PrintIndex, node.Status, node.CreatedAt, reRender));
        }

        return new PrintReprintChainDto(root.Uid, jobs);
    }

    // ───────────────────────── A12 自检 ─────────────────────────

    /// <summary>A12 <c>GET /api/Admin/Print/SelfCheck</c>：检查项全表（设计 §9.6 A12 + §5.4 字体项）。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<PrintSelfCheckResponse>> SelfCheckAsync(CancellationToken cancellationToken = default)
    {
        const string category = "Print";
        const string high = "High";
        const string medium = "Medium";
        const string low = "Low";

        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var store = await LoadStoreAsync(cancellationToken).ConfigureAwait(false);
        var now = Now();
        var items = new List<PrintSelfCheckItemDto>();

        var printers = await _db.PrinterConfigs
            .AsNoTracking()
            .Where(p => p.StoreId == storeId && !p.IsDeleted)
            .OrderBy(p => p.Uid)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        printers = printers.OrderBy(p => p.CreatedAt).ThenBy(p => p.Uid).ToList();
        var rules = await _db.PrintRules
            .AsNoTracking()
            .Where(r => r.StoreId == storeId && !r.IsDeleted)
            .OrderBy(r => r.Uid)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        rules = rules.OrderBy(r => r.CreatedAt).ThenBy(r => r.Uid).ToList();
        var templates = await _db.PrintTemplates
            .AsNoTracking()
            .Where(t => t.StoreId == storeId && !t.IsDeleted)
            .OrderBy(t => t.Uid)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        templates = templates.OrderBy(t => t.CreatedAt).ThenBy(t => t.Uid).ToList();
        var terminals = await _db.TerminalConfigs
            .AsNoTracking()
            .Where(t => t.StoreId == storeId && !t.IsDeleted)
            .Select(t => new { t.Uid, t.IsEnabled, t.TerminalName })
            .ToDictionaryAsync(t => t.Uid, cancellationToken)
            .ConfigureAwait(false);

        var printerByUid = printers.ToDictionary(p => p.Uid);
        var templateByUid = templates.ToDictionary(t => t.Uid);

        // ① PRINTER_UNREACHABLE（高）：启用网络机 60s 内无成功探测
        foreach (var printer in printers)
        {
            if (!printer.IsEnabled || !string.Equals(printer.ConnectionType, "Network", StringComparison.Ordinal))
                continue;
            if (!_health.IsOnline(printer.Uid, now))
            {
                items.Add(new PrintSelfCheckItemDto(
                    "PRINTER_UNREACHABLE",
                    high,
                    category,
                    $"网络打印机 {printer.PrinterName} 不可达（{printer.PrinterHost}:{printer.PrinterPort ?? 9100}）",
                    printer.Uid));
            }
        }

        // ② PRINTER_NO_EXECUTOR（高）：本地机未指定执行终端 / 终端停用或不在线
        foreach (var printer in printers)
        {
            if (!printer.IsEnabled || string.Equals(printer.ConnectionType, "Network", StringComparison.Ordinal))
                continue;
            if (printer.ExecutorTerminalId is not { } terminalId
                || !terminals.TryGetValue(terminalId, out var terminal)
                || !terminal.IsEnabled)
            {
                items.Add(new PrintSelfCheckItemDto(
                    "PRINTER_NO_EXECUTOR",
                    high,
                    category,
                    $"打印机 {printer.PrinterName} 未绑定可用执行终端",
                    printer.Uid));
                continue;
            }

            if (!_presence.IsOnline(terminalId))
            {
                items.Add(new PrintSelfCheckItemDto(
                    "PRINTER_NO_EXECUTOR",
                    high,
                    category,
                    $"打印机 {printer.PrinterName} 的执行终端 {terminal.TerminalName} 离线",
                    printer.Uid));
            }
        }

        // ③ RULE_WITHOUT_PRINTER（高）
        foreach (var rule in rules)
        {
            if (!rule.IsEnabled || string.Equals(rule.Trigger, PrintWire.TriggerNone, StringComparison.Ordinal))
                continue;
            if (rule.PrinterId is not { } printerId
                || !printerByUid.TryGetValue(printerId, out var printer)
                || !printer.IsEnabled)
            {
                items.Add(new PrintSelfCheckItemDto(
                    "RULE_WITHOUT_PRINTER",
                    high,
                    category,
                    $"规则 {rule.Stage}/{rule.Trigger} 未绑定可用打印机",
                    rule.Uid));
            }
        }

        // ④ RULE_WITHOUT_TEMPLATE（高）
        foreach (var rule in rules)
        {
            if (!rule.IsEnabled || string.Equals(rule.Trigger, PrintWire.TriggerNone, StringComparison.Ordinal))
                continue;
            if (rule.TemplateId is not { } templateId || !templateByUid.ContainsKey(templateId))
            {
                items.Add(new PrintSelfCheckItemDto(
                    "RULE_WITHOUT_TEMPLATE",
                    high,
                    category,
                    $"规则 {rule.Stage}/{rule.Trigger} 未绑定可用模板",
                    rule.Uid));
            }
        }

        // ⑤ TEMPLATE_NODE_UNSUPPORTED / TEMPLATE_RENDER_FAIL（高）
        var renderableTemplates = new List<PrintTemplate>();
        foreach (var template in templates)
        {
            var parsed = TemplateParser.Parse(template.BodyJson);
            if (!parsed.IsValid)
            {
                items.Add(new PrintSelfCheckItemDto(
                    "TEMPLATE_NODE_UNSUPPORTED",
                    high,
                    category,
                    $"模板 {template.TemplateName} 树不合法：{string.Join(";", parsed.Errors.Select(static e => e.Reason).Distinct())}",
                    template.Uid));
                continue;
            }

            renderableTemplates.Add(template);

            try
            {
                var info = new PrintSampleTemplateInfo(
                    template.Uid,
                    template.Version,
                    template.TemplateKind,
                    template.TasteLayout,
                    template.LangMode,
                    template.PrimaryLang,
                    template.SecondaryLang,
                    template.DualLayout,
                    template.FontBindingsJson,
                    PrintSnapshotBuilder.ParseJsonOrRaw(template.BodyJson, JsonDocument.Parse("{}").RootElement.Clone()));
                var snapshot = _samples.BuildPreviewSnapshot(
                    info,
                    store?.StoreName ?? string.Empty,
                    store?.MainLang ?? FontCatalog.LangZhCn,
                    PrintPaperWidth.Mm58,
                    out _);
                var document = _renderer.BuildDocument(new PrintJobRenderInput
                {
                    ContentSnapshot = ContentSnapshotJson.Serialize(snapshot),
                    RenderMode = nameof(PrintRenderMode.Image),
                    PrinterId = Guid.Empty,
                    PrintIndex = 1,
                    Trigger = null,
                });
                var page = _layout.Layout(document);
                _bitmap.Render(page);
            }
            catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
            {
                items.Add(new PrintSelfCheckItemDto(
                    "TEMPLATE_RENDER_FAIL",
                    high,
                    category,
                    $"模板 {template.TemplateName} 渲染失败：{exception.Message}",
                    template.Uid));
            }
        }

        // ⑥ FONT_MISSING（高）/ FONT_LANG_UNSUPPORTED（中）：模板生效绑定字体
        var reportedMissing = new HashSet<string>(StringComparer.Ordinal);
        var reportedLang = new HashSet<string>(StringComparer.Ordinal);
        foreach (var template in renderableTemplates)
        {
            var bindings = ParseBindings(template.FontBindingsJson);
            var primary = string.IsNullOrWhiteSpace(template.PrimaryLang)
                ? (string.IsNullOrWhiteSpace(store?.MainLang) ? FontCatalog.LangZhCn : store!.MainLang)
                : template.PrimaryLang!;
            var dual = string.Equals(template.LangMode, nameof(TemplateLangMode.Dual), StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(template.SecondaryLang);
            var fonts = new List<string> { RenderModeDecider.EffectiveBinding(bindings, primary) };
            if (dual)
                fonts.Add(RenderModeDecider.EffectiveBinding(bindings, template.SecondaryLang));

            foreach (var fontId in fonts)
            {
                if (string.Equals(fontId, FontCatalog.Builtin, StringComparison.Ordinal))
                    continue;
                if (!FontCatalog.TryGet(fontId, out _))
                    continue;
                if (!_resolver.IsAvailable(fontId) && reportedMissing.Add(fontId))
                {
                    items.Add(new PrintSelfCheckItemDto(
                        "FONT_MISSING",
                        high,
                        category,
                        $"模板绑定字体 {fontId} 本机未安装（渲染已回退随包 Noto）",
                        template.Uid));
                }
            }

            foreach (var pair in bindings)
            {
                if (string.Equals(pair.Key, FontCatalog.WildcardLang, StringComparison.Ordinal))
                    continue;
                if (!FontCatalog.TryGet(pair.Value, out var descriptor))
                    continue;
                if (!descriptor.Langs.Contains(pair.Key, StringComparer.Ordinal))
                {
                    var key = $"{pair.Value}:{pair.Key}";
                    if (reportedLang.Add(key))
                    {
                        items.Add(new PrintSelfCheckItemDto(
                            "FONT_LANG_UNSUPPORTED",
                            medium,
                            category,
                            $"模板 {template.TemplateName} 为 {pair.Key} 绑定了不支持该语言的字体 {pair.Value}",
                            template.Uid));
                    }
                }
            }
        }

        // ⑦ RENDER_MODE_DOWNGRADED（中）：EscPos 打印机近 24h 有被强制 Image 的任务
        //    （EF Core SQLite 不支持 DateTimeOffset 比较翻译 → Dapper 原方言 SQL）
        var since = now.AddHours(-24);
        await using var connection = await _connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        var isSqlite = _connections.Dialect == PrintQueueDialect.Sqlite;
        foreach (var printer in printers)
        {
            if (!string.Equals(printer.RenderMode, nameof(PrintRenderMode.EscPos), StringComparison.Ordinal))
                continue;
            var downgraded = await connection
                .ExecuteScalarAsync<int>(new CommandDefinition(
                    isSqlite
                        ? "SELECT COUNT(*) FROM PrintJob WHERE StoreId = @StoreId AND PrinterId = @PrinterId AND RenderModeSource <> 'Printer' AND datetime(CreatedAt) >= datetime(@Since)"
                        : "SELECT COUNT(*) FROM PrintJob WHERE StoreId = @StoreId AND PrinterId = @PrinterId AND RenderModeSource <> 'Printer' AND CreatedAt >= @Since",
                    new { StoreId = storeId, PrinterId = printer.Uid, Since = since },
                    cancellationToken: cancellationToken))
                .ConfigureAwait(false) > 0;
            if (downgraded)
            {
                items.Add(new PrintSelfCheckItemDto(
                    "RENDER_MODE_DOWNGRADED",
                    medium,
                    category,
                    $"打印机 {printer.PrinterName} 配置为 EscPos，但近 24h 有任务被强制 Image",
                    printer.Uid));
            }
        }

        // ⑧ ENCODING_MISMATCH（中）：编码非 GB18030
        foreach (var printer in printers)
        {
            if (!string.Equals(printer.Encoding, "GB18030", StringComparison.Ordinal))
            {
                items.Add(new PrintSelfCheckItemDto(
                    "ENCODING_MISMATCH",
                    medium,
                    category,
                    $"打印机 {printer.PrinterName} 编码为 {printer.Encoding}（应为 GB18030）",
                    printer.Uid));
            }
        }

        // ⑨ QUEUE_BACKLOG（中）：任一打印机 Pending > 50
        var pendingRows = await _db.PrintJobs
            .AsNoTracking()
            .Where(j => j.StoreId == storeId && j.Status == PrintJobStatuses.Pending)
            .GroupBy(j => j.PrinterId)
            .Select(g => new { PrinterId = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        foreach (var row in pendingRows)
        {
            if (row.Count <= 50)
                continue;
            var name = printerByUid.TryGetValue(row.PrinterId, out var printer) ? printer.PrinterName : PrintWire.FormatGuid(row.PrinterId);
            items.Add(new PrintSelfCheckItemDto(
                "QUEUE_BACKLOG",
                medium,
                category,
                $"打印机 {name} 积压 {row.Count} 条待打印任务",
                row.PrinterId));
        }

        // ⑩ DEAD_LETTER（中）
        var deadLetters = await _db.PrintJobs
            .AsNoTracking()
            .CountAsync(j => j.StoreId == storeId && j.Status == PrintJobStatuses.DeadLetter, cancellationToken)
            .ConfigureAwait(false);
        if (deadLetters > 0)
        {
            items.Add(new PrintSelfCheckItemDto(
                "DEAD_LETTER",
                medium,
                category,
                $"存在 {deadLetters} 条死信任务（需人工处置/补打）"));
        }

        // ⑪ SECONDARY_LANG_MISSING（低）：近 24h 任务快照 Warnings 含 SecondaryMissing（Dapper 原方言 SQL）
        var secondaryMissing = await connection
            .ExecuteScalarAsync<int>(new CommandDefinition(
                isSqlite
                    ? "SELECT COUNT(*) FROM PrintJob WHERE StoreId = @StoreId AND datetime(CreatedAt) >= datetime(@Since) AND ContentSnapshot LIKE '%SecondaryMissing%'"
                    : "SELECT COUNT(*) FROM PrintJob WHERE StoreId = @StoreId AND CreatedAt >= @Since AND ContentSnapshot LIKE '%SecondaryMissing%'",
                new { StoreId = storeId, Since = since },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);
        if (secondaryMissing > 0)
        {
            items.Add(new PrintSelfCheckItemDto(
                "SECONDARY_LANG_MISSING",
                low,
                category,
                $"近 24h 有 {secondaryMissing} 条任务缺少副语言文本（已抑制副行输出）"));
        }

        return PrintOutcome.Ok(new PrintSelfCheckResponse(ErrorCode.Ok.ToWireName(), items));
    }

    // ───────────────────────── 内部映射/工具 ─────────────────────────

    private async Task<string> ResolveStoreIdAsync(CancellationToken cancellationToken)
    {
        var storeId = await _db.StoreConfigs
            .OrderBy(x => x.Uid)
            .Select(x => x.StoreId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        return storeId ?? string.Empty;
    }

    private Task<StoreConfig?> LoadStoreAsync(CancellationToken cancellationToken)
        => _db.StoreConfigs.OrderBy(x => x.Uid).FirstOrDefaultAsync(cancellationToken);

    private static RenderModeDecision DecideSnapshotRenderMode(ContentSnapshot snapshot, string printerRenderMode)
    {
        var mode = string.Equals(printerRenderMode, nameof(PrintRenderMode.EscPos), StringComparison.Ordinal)
            ? PrintRenderMode.EscPos
            : PrintRenderMode.Image;
        var request = new RenderModeRequest
        {
            PrinterRenderMode = mode,
            LangMode = string.Equals(snapshot.Lang.Mode, nameof(TemplateLangMode.Dual), StringComparison.Ordinal)
                ? TemplateLangMode.Dual
                : TemplateLangMode.Single,
            EffectivePrimaryLang = snapshot.Lang.Primary,
            SecondaryLang = snapshot.Lang.Secondary,
            FontBindings = ParseBindings(
                snapshot.Template.FontBindingsJson.ValueKind == JsonValueKind.Object
                    ? snapshot.Template.FontBindingsJson.GetRawText()
                    : TemplateVocabulary.DefaultFontBindingsJson),
            HasGraphicsNode = PrintJobFactory.HasGraphicsNode(snapshot.Template.BodyJson),
            SnapshotTexts = snapshot.AllLiteralTexts(),
        };
        return RenderModeDecider.Decide(request);
    }

    private static IReadOnlyDictionary<string, string> ParseBindings(string? json)
    {
        var bindings = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json))
            return bindings;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return bindings;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String
                    && !string.IsNullOrEmpty(property.Name)
                    && property.Value.GetString() is { Length: > 0 } value)
                {
                    bindings[property.Name] = value;
                }
            }
        }
        catch (JsonException)
        {
            // 历史坏数据：视为无绑定
        }

        return bindings;
    }

    private static JsonElement ParseSnapshotElement(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return JsonDocument.Parse("{}").RootElement.Clone();
        try
        {
            using var document = JsonDocument.Parse(raw);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(raw);
        }
    }

    private static PrintJobDto ToJobDto(PrintJob job) => new()
    {
        Uid = job.Uid,
        Status = job.Status,
        Trigger = job.Trigger,
        PrintIndex = job.PrintIndex,
        StationId = job.StationId,
        Stage = job.Stage?.ToString(),
        OrderId = job.OrderId,
        DetailId = job.DetailId,
        TableCodeSnapshot = job.TableCodeSnapshot,
        ItemNameSnapshot = job.ItemNameSnapshot,
        PrinterId = job.PrinterId,
        LastPrinterId = job.LastPrinterId,
        ExecutorTerminalId = job.ExecutorTerminalId,
        TemplateId = job.TemplateId,
        TemplateVersion = job.TemplateVersion,
        RenderMode = job.RenderMode,
        RenderModeSource = job.RenderModeSource,
        RetryCount = job.RetryCount,
        ErrorCode = job.ErrorCode,
        ErrorMessage = job.ErrorMessage,
        ElapsedMs = job.ElapsedMs,
        SourceJobId = job.SourceJobId,
        CreatedAt = job.CreatedAt,
        UpdatedAt = job.UpdatedAt,
        CompletedAt = job.CompletedAt,
        ContentSnapshot = ParseSnapshotElement(job.ContentSnapshot),
    };

    private static void AddUnique(List<string> list, string value)
    {
        if (!list.Contains(value, StringComparer.Ordinal))
            list.Add(value);
    }

    private static string EscapeLike(string value) => value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal);

    private static bool TryParseBound(string raw, bool isEnd, TimeSpan offset, out ParsedBound bound)
    {
        var trimmed = raw.Trim();
        if (DateOnly.TryParseExact(trimmed, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            var local = new DateTimeOffset(date.Year, date.Month, date.Day, 0, 0, 0, offset);
            bound = isEnd
                ? new ParsedBound(local.AddDays(1), Exclusive: true)
                : new ParsedBound(local, Exclusive: false);
            return true;
        }

        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            bound = new ParsedBound(printed(parsed), Exclusive: false);
            return true;
        }

        bound = default;
        return false;

        static DateTimeOffset printed(DateTimeOffset value) => PrintWire.Truncate(value);
    }

    private static PrintJobListItemDto ToListItem(JobListRow row) => new(
        SnapshotRowValues.GuidOrEmpty(row.Uid),
        row.Status ?? string.Empty,
        row.Trigger ?? string.Empty,
        SnapshotRowValues.IntOr(row.PrintIndex, 1),
        SnapshotRowValues.GuidOrNull(row.StationId),
        string.IsNullOrWhiteSpace(row.Stage) ? null : row.Stage,
        SnapshotRowValues.GuidOrNull(row.OrderId),
        SnapshotRowValues.GuidOrNull(row.DetailId),
        row.TableCodeSnapshot,
        row.ItemNameSnapshot,
        SnapshotRowValues.GuidOrEmpty(row.PrinterId),
        SnapshotRowValues.GuidOrNull(row.LastPrinterId),
        SnapshotRowValues.GuidOrNull(row.ExecutorTerminalId),
        SnapshotRowValues.GuidOrNull(row.TemplateId),
        string.IsNullOrWhiteSpace(row.TemplateVersion) ? null : SnapshotRowValues.IntOr(row.TemplateVersion),
        string.IsNullOrWhiteSpace(row.RenderMode) ? "Image" : row.RenderMode,
        string.IsNullOrWhiteSpace(row.RenderModeSource) ? "Printer" : row.RenderModeSource,
        SnapshotRowValues.IntOr(row.RetryCount),
        row.ErrorCode,
        row.ErrorMessage,
        string.IsNullOrWhiteSpace(row.ElapsedMs) ? null : SnapshotRowValues.IntOr(row.ElapsedMs),
        SnapshotRowValues.GuidOrNull(row.SourceJobId),
        PrintQueueRules.ParseTimestamp(row.CreatedAt) ?? DateTimeOffset.MinValue,
        PrintQueueRules.ParseTimestamp(row.UpdatedAt) ?? DateTimeOffset.MinValue,
        PrintQueueRules.ParseTimestamp(row.CompletedAt));

    private readonly record struct ParsedBound(DateTimeOffset Value, bool Exclusive);

    private sealed class JobListRow
    {
        public string? Uid { get; set; }
        public string? Status { get; set; }
        public string? Trigger { get; set; }
        public string? PrintIndex { get; set; }
        public string? StationId { get; set; }
        public string? Stage { get; set; }
        public string? OrderId { get; set; }
        public string? DetailId { get; set; }
        public string? TableCodeSnapshot { get; set; }
        public string? ItemNameSnapshot { get; set; }
        public string? PrinterId { get; set; }
        public string? LastPrinterId { get; set; }
        public string? ExecutorTerminalId { get; set; }
        public string? TemplateId { get; set; }
        public string? TemplateVersion { get; set; }
        public string? RenderMode { get; set; }
        public string? RenderModeSource { get; set; }
        public string? RetryCount { get; set; }
        public string? ErrorCode { get; set; }
        public string? ErrorMessage { get; set; }
        public string? ElapsedMs { get; set; }
        public string? SourceJobId { get; set; }
        public string? CreatedAt { get; set; }
        public string? UpdatedAt { get; set; }
        public string? CompletedAt { get; set; }
    }
}
