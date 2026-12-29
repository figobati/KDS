namespace Kds.Api.Services;

using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;
using Kds.Api.Contracts;
using Kds.Api.Realtime;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Printing;
using Kds.Printing.Fonts;
using Kds.Printing.Queue;
using Kds.Printing.Rendering;
using Kds.Printing.Rules;
using Kds.Printing.Snapshot;
using Kds.Printing.Templates;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// 管理端打印配置服务（设计 §9.6 A1–A7）：打印机 CRUD + 测试页 + 清空队列 + 规则 CRUD + 模板 CRUD + 字体目录。
/// <para>
/// 失败一律返回 <see cref="ApiError"/> 信封（错误码 + <c>Reason</c>），不抛业务异常；写端点权限点由端点元数据门禁。
/// </para>
/// </summary>
public sealed class PrintConfigService(
    KdsDbContext db,
    PrintPrinterHealth health,
    TerminalPresenceService presence,
    FontResolver fontResolver,
    PrintSampleSnapshots samples,
    TimeProvider clock)
{
    private const string OperatorName = "Admin";
    private const int PrinterNameMaxLength = 200;
    private const int PrinterModelMaxLength = 100;
    private const int TemplateNameMaxLength = 200;

    private DateTimeOffset Now() => PrintWire.Truncate(clock.GetLocalNow());

    // ───────────────────────── A1 打印机列表 ─────────────────────────

    /// <summary>A1 <c>GET /api/Admin/Print/Printers</c>：列表（<c>IsOnline</c> / <c>PendingCount</c>）。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<PrintListResponse<PrintPrinterDto>>> ListPrintersAsync(CancellationToken cancellationToken = default)
    {
        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.GetLocalNow();
        var printers = await db.PrinterConfigs
            .Where(x => x.StoreId == storeId && !x.IsDeleted)
            .OrderBy(x => x.Uid)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        // EF Core SQLite 不支持 DateTimeOffset 在 SQL 里 ORDER BY → 内存排序（配置表行数小）
        printers = printers.OrderBy(p => p.CreatedAt).ThenBy(p => p.Uid).ToList();

        var pendingRows = await db.PrintJobs
            .Where(j => j.StoreId == storeId && j.Status == PrintJobStatuses.Pending)
            .GroupBy(j => j.PrinterId)
            .Select(g => new { PrinterId = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var pendingByPrinter = pendingRows.ToDictionary(x => x.PrinterId, x => x.Count);

        var items = printers
            .Select(p => ToPrinterDto(p, now, pendingByPrinter.GetValueOrDefault(p.Uid)))
            .ToList();
        return PrintOutcome.Ok(new PrintListResponse<PrintPrinterDto>(ErrorCode.Ok.ToWireName(), items.Count, items));
    }

    // ───────────────────────── A2 打印机 CRUD ─────────────────────────

    /// <summary>A2 <c>POST /api/Admin/Print/Printers</c>：新建打印机。</summary>
    /// <param name="request">写入请求。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<PrintPrinterDto>>> CreatePrinterAsync(
        PrintPrinterRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var parsed = await ParsePrinterAsync(request, excludeUid: null, storeId, cancellationToken).ConfigureAwait(false);
        if (parsed.Error is not null)
            return PrintOutcome.Fail<AdminWriteResponse<PrintPrinterDto>>(ErrorCode.ValidationFailed, parsed.Error);

        var fields = parsed.Value!;
        var now = Now();
        var printer = new PrinterConfig
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            CreatedAt = now,
            CreatedBy = OperatorName,
            UpdatedAt = now,
            UpdatedBy = OperatorName,
            IsDeleted = false,
        };
        ApplyPrinter(printer, fields);
        db.PrinterConfigs.Add(printer);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return OkPrinter(printer, now, pendingCount: 0);
    }

    /// <summary>A2 <c>PUT /api/Admin/Print/Printers/{uid}</c>：更新打印机。</summary>
    /// <param name="uid">打印机主键。</param>
    /// <param name="request">写入请求。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<PrintPrinterDto>>> UpdatePrinterAsync(
        Guid uid,
        PrintPrinterRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var printer = await db.PrinterConfigs
            .FirstOrDefaultAsync(x => x.Uid == uid && x.StoreId == storeId && !x.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (printer is null)
            return PrintOutcome.Fail<AdminWriteResponse<PrintPrinterDto>>(ErrorCode.ValidationFailed, $"PrinterNotFound:{PrintWire.FormatGuid(uid)}");

        var parsed = await ParsePrinterAsync(request, excludeUid: uid, storeId, cancellationToken).ConfigureAwait(false);
        if (parsed.Error is not null)
            return PrintOutcome.Fail<AdminWriteResponse<PrintPrinterDto>>(ErrorCode.ValidationFailed, parsed.Error);

        var now = Now();
        ApplyPrinter(printer, parsed.Value!);
        printer.UpdatedAt = now;
        printer.UpdatedBy = OperatorName;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var pending = await db.PrintJobs.CountAsync(
            j => j.StoreId == storeId && j.PrinterId == uid && j.Status == PrintJobStatuses.Pending,
            cancellationToken).ConfigureAwait(false);
        return OkPrinter(printer, now, pending);
    }

    /// <summary>A2 <c>DELETE /api/Admin/Print/Printers/{uid}</c>：软删（引用 / 在途 409 <c>PRINT_CONFIG_IN_USE</c>）。</summary>
    /// <param name="uid">打印机主键。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<PrintPrinterDto>>> DeletePrinterAsync(
        Guid uid,
        CancellationToken cancellationToken = default)
    {
        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var printer = await db.PrinterConfigs
            .FirstOrDefaultAsync(x => x.Uid == uid && x.StoreId == storeId && !x.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (printer is null)
            return PrintOutcome.Fail<AdminWriteResponse<PrintPrinterDto>>(ErrorCode.ValidationFailed, $"PrinterNotFound:{PrintWire.FormatGuid(uid)}");

        var ruleUid = await db.PrintRules
            .Where(r => r.StoreId == storeId && r.IsEnabled && !r.IsDeleted && r.PrinterId == uid)
            .OrderBy(r => r.Uid)
            .Select(r => (Guid?)r.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (ruleUid is not null)
        {
            return PrintOutcome.Fail<AdminWriteResponse<PrintPrinterDto>>(
                ErrorCode.PrintConfigInUse,
                $"PrinterInUse:{PrintWire.FormatGuid(ruleUid.Value)}");
        }

        var fallbackOf = await db.PrinterConfigs
            .Where(p => p.StoreId == storeId && !p.IsDeleted && p.Uid != uid && p.FallbackPrinterId == uid)
            .Select(p => (Guid?)p.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (fallbackOf is not null)
        {
            return PrintOutcome.Fail<AdminWriteResponse<PrintPrinterDto>>(
                ErrorCode.PrintConfigInUse,
                $"PrinterIsFallbackOf:{PrintWire.FormatGuid(fallbackOf.Value)}");
        }

        var hasActiveJobs = await db.PrintJobs.AnyAsync(
            j => j.StoreId == storeId
                && j.PrinterId == uid
                && (j.Status == PrintJobStatuses.Pending || j.Status == PrintJobStatuses.Printing),
            cancellationToken).ConfigureAwait(false);
        if (hasActiveJobs)
        {
            return PrintOutcome.Fail<AdminWriteResponse<PrintPrinterDto>>(
                ErrorCode.PrintConfigInUse,
                "PrinterHasActiveJobs");
        }

        var now = Now();
        printer.IsDeleted = true;
        printer.IsEnabled = false;
        printer.UpdatedAt = now;
        printer.UpdatedBy = OperatorName;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return OkPrinter(printer, now, pendingCount: 0);
    }

    // ───────────────────────── A3 测试页 ─────────────────────────

    /// <summary>A3 <c>POST /api/Admin/Print/Printers/{uid}/Test</c>：连通性探测 + 测试任务（<c>Trigger=Test</c>）。</summary>
    /// <param name="uid">打印机主键。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<PrintPrinterTestResponse>> TestPrinterAsync(
        Guid uid,
        CancellationToken cancellationToken = default)
    {
        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var printer = await db.PrinterConfigs
            .FirstOrDefaultAsync(x => x.Uid == uid && x.StoreId == storeId && !x.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (printer is null)
            return PrintOutcome.Fail<PrintPrinterTestResponse>(ErrorCode.ValidationFailed, $"PrinterNotFound:{PrintWire.FormatGuid(uid)}");
        if (!printer.IsEnabled)
            return PrintOutcome.Fail<PrintPrinterTestResponse>(ErrorCode.ValidationFailed, "PrinterDisabled");

        var isNetwork = string.Equals(printer.ConnectionType, "Network", StringComparison.Ordinal);
        var now = Now();

        if (isNetwork)
        {
            var reachable = await PrintTcpProbe
                .CanConnectAsync(printer.PrinterHost, printer.PrinterPort ?? 9100, PrintTcpProbe.DefaultTimeout, cancellationToken)
                .ConfigureAwait(false);
            if (!reachable)
            {
                health.RecordFailure(printer.Uid);
                return PrintOutcome.Fail<PrintPrinterTestResponse>(ErrorCode.PrinterUnreachable, "TcpConnectFailed");
            }

            health.RecordSuccess(printer.Uid, clock.GetLocalNow());
            printer.LastSeenAt = now;
        }
        else
        {
            if (printer.ExecutorTerminalId is null)
                return PrintOutcome.Fail<PrintPrinterTestResponse>(ErrorCode.ValidationFailed, "ExecutorTerminalRequired");
        }

        var store = await LoadStoreAsync(cancellationToken).ConfigureAwait(false);
        var stationName = await ResolveStationNameAsync(printer.OwnerStationId, store?.MainLang ?? FontCatalog.LangZhCn, cancellationToken).ConfigureAwait(false);
        var snapshot = samples.BuildTestSnapshot(
            store?.StoreName ?? string.Empty,
            store?.MainLang ?? FontCatalog.LangZhCn,
            stationName,
            printer.PaperWidth,
            now,
            out var warnings);
        var decision = DecideSnapshotRenderMode(snapshot, printer.RenderMode);
        snapshot = snapshot with { RenderMode = decision.RenderModeName, RenderModeSource = decision.SourceName };

        var job = new PrintJob
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            DetailId = null,
            OrderId = null,
            StationId = printer.OwnerStationId,
            Stage = null,
            Trigger = PrintWire.TriggerTest,
            PrinterId = printer.Uid,
            ExecutorTerminalId = isNetwork ? null : printer.ExecutorTerminalId,
            TemplateId = null,
            TemplateVersion = null,
            RenderMode = decision.RenderModeName,
            RenderModeSource = decision.SourceName,
            ContentSnapshot = ContentSnapshotJson.Serialize(snapshot),
            PrintIndex = 1,
            IdempotencyKey = $"TEST:{printer.Uid:N}:{now:yyyyMMddHHmmss}",
            Status = PrintJobStatuses.Pending,
            Priority = PrintJobFactory.PriorityOf(PrintWire.TriggerTest),
            RetryCount = 0,
            TableCodeSnapshot = "测试桌",
            ItemNameSnapshot = "黑胡椒牛肉粒",
            CreatedAt = now,
            UpdatedAt = now,
        };

        db.PrintJobs.Add(job);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            // 同秒重复点测试页：幂等键冲突（TEST:{uid}:{yyyyMMddHHmmss}）→ 返回已存在的那条
            db.Entry(job).State = EntityState.Detached;
            var existing = await db.PrintJobs
                .Where(j => j.StoreId == storeId && j.IdempotencyKey == job.IdempotencyKey)
                .OrderBy(j => j.PrintIndex)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (existing is null)
                throw;
            job = existing;
        }

        var mergedWarnings = warnings.ToList();
        foreach (var warning in snapshot.Warnings)
        {
            if (!mergedWarnings.Contains(warning, StringComparer.Ordinal))
                mergedWarnings.Add(warning);
        }

        return PrintOutcome.Ok(new PrintPrinterTestResponse(
            ErrorCode.Ok.ToWireName(),
            Reachable: true,
            PrintJobId: job.Uid,
            RenderMode: job.RenderMode,
            RenderModeSource: job.RenderModeSource,
            Warnings: mergedWarnings));
    }

    // ───────────────────────── A4 清空队列 ─────────────────────────

    /// <summary>A4 <c>POST /api/Admin/Print/Printers/{uid}/ClearQueue</c>：写 <c>QueueClearedAt</c>（不删任务）。</summary>
    /// <param name="uid">打印机主键。</param>
    /// <param name="request">可空 body（<c>{ Before }</c>）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<PrintClearQueueDto>>> ClearQueueAsync(
        Guid uid,
        PrintClearQueueRequest? request,
        CancellationToken cancellationToken = default)
    {
        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var printer = await db.PrinterConfigs
            .FirstOrDefaultAsync(x => x.Uid == uid && x.StoreId == storeId && !x.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (printer is null)
            return PrintOutcome.Fail<AdminWriteResponse<PrintClearQueueDto>>(ErrorCode.ValidationFailed, $"PrinterNotFound:{PrintWire.FormatGuid(uid)}");

        var now = Now();
        var before = request?.Before is { } raw ? PrintWire.Truncate(raw) : now;
        if (before > now)
            return PrintOutcome.Fail<AdminWriteResponse<PrintClearQueueDto>>(ErrorCode.ValidationFailed, "BeforeInFuture");

        printer.QueueClearedAt = before;
        printer.UpdatedAt = now;
        printer.UpdatedBy = OperatorName;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var affectedCreated = await db.PrintJobs
            .Where(j => j.StoreId == storeId && j.PrinterId == uid && j.Status == PrintJobStatuses.Pending)
            .Select(j => j.CreatedAt)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var affected = affectedCreated.Count(createdAt => createdAt < before);

        return PrintOutcome.Ok(new AdminWriteResponse<PrintClearQueueDto>(
            ErrorCode.Ok.ToWireName(),
            new PrintClearQueueDto(uid, before, affected)));
    }

    // ───────────────────────── A5 规则 CRUD ─────────────────────────

    /// <summary>A5 <c>GET /api/Admin/Print/Rules</c>：规则列表（含展示字段）。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<PrintListResponse<PrintRuleDto>>> ListRulesAsync(CancellationToken cancellationToken = default)
    {
        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var rules = await db.PrintRules
            .Where(r => r.StoreId == storeId && !r.IsDeleted)
            .OrderBy(r => r.Uid)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        rules = rules.OrderBy(r => r.CreatedAt).ThenBy(r => r.Uid).ToList();
        var items = await ToRuleDtosAsync(rules, cancellationToken).ConfigureAwait(false);
        return PrintOutcome.Ok(new PrintListResponse<PrintRuleDto>(ErrorCode.Ok.ToWireName(), items.Count, items));
    }

    /// <summary>A5 <c>POST /api/Admin/Print/Rules</c>：新建规则。</summary>
    /// <param name="request">写入请求。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<PrintRuleDto>>> CreateRuleAsync(
        PrintRuleRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var parsed = await ParseRuleAsync(request, excludeUid: null, storeId, cancellationToken).ConfigureAwait(false);
        if (parsed.Error is not null)
            return PrintOutcome.Fail<AdminWriteResponse<PrintRuleDto>>(ErrorCode.ValidationFailed, parsed.Error);

        var fields = parsed.Value!;
        var now = Now();
        var rule = new PrintRule
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            StationId = fields.StationId,
            Stage = fields.Stage,
            Trigger = fields.Trigger,
            TemplateId = fields.TemplateId,
            PrinterId = fields.PrinterId,
            PrimaryLang = fields.PrimaryLang,
            SecondaryLang = fields.SecondaryLang,
            Copies = 1,
            IsEnabled = fields.IsEnabled,
            CreatedAt = now,
            CreatedBy = OperatorName,
            UpdatedAt = now,
            UpdatedBy = OperatorName,
            IsDeleted = false,
        };
        db.PrintRules.Add(rule);
        await SaveRuleAsync(cancellationToken).ConfigureAwait(false);
        return await OkRuleAsync(rule, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A5 <c>PUT /api/Admin/Print/Rules/{uid}</c>：更新规则。</summary>
    /// <param name="uid">规则主键。</param>
    /// <param name="request">写入请求。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<PrintRuleDto>>> UpdateRuleAsync(
        Guid uid,
        PrintRuleRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var rule = await db.PrintRules
            .FirstOrDefaultAsync(r => r.Uid == uid && r.StoreId == storeId && !r.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (rule is null)
            return PrintOutcome.Fail<AdminWriteResponse<PrintRuleDto>>(ErrorCode.ValidationFailed, $"RuleNotFound:{PrintWire.FormatGuid(uid)}");

        var parsed = await ParseRuleAsync(request, excludeUid: uid, storeId, cancellationToken).ConfigureAwait(false);
        if (parsed.Error is not null)
            return PrintOutcome.Fail<AdminWriteResponse<PrintRuleDto>>(ErrorCode.ValidationFailed, parsed.Error);

        var fields = parsed.Value!;
        rule.StationId = fields.StationId;
        rule.Stage = fields.Stage;
        rule.Trigger = fields.Trigger;
        rule.TemplateId = fields.TemplateId;
        rule.PrinterId = fields.PrinterId;
        rule.PrimaryLang = fields.PrimaryLang;
        rule.SecondaryLang = fields.SecondaryLang;
        rule.Copies = 1;
        rule.IsEnabled = fields.IsEnabled;
        rule.UpdatedAt = Now();
        rule.UpdatedBy = OperatorName;
        await SaveRuleAsync(cancellationToken).ConfigureAwait(false);
        return await OkRuleAsync(rule, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A5 <c>DELETE /api/Admin/Print/Rules/{uid}</c>：软删规则。</summary>
    /// <param name="uid">规则主键。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<PrintRuleDto>>> DeleteRuleAsync(
        Guid uid,
        CancellationToken cancellationToken = default)
    {
        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var rule = await db.PrintRules
            .FirstOrDefaultAsync(r => r.Uid == uid && r.StoreId == storeId && !r.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (rule is null)
            return PrintOutcome.Fail<AdminWriteResponse<PrintRuleDto>>(ErrorCode.ValidationFailed, $"RuleNotFound:{PrintWire.FormatGuid(uid)}");

        rule.IsDeleted = true;
        rule.IsEnabled = false;
        rule.UpdatedAt = Now();
        rule.UpdatedBy = OperatorName;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return await OkRuleAsync(rule, cancellationToken).ConfigureAwait(false);
    }

    // ───────────────────────── A6 模板 CRUD ─────────────────────────

    /// <summary>A6 <c>GET /api/Admin/Print/Templates</c>：模板列表（轻量）。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<PrintListResponse<PrintTemplateListItemDto>>> ListTemplatesAsync(CancellationToken cancellationToken = default)
    {
        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var rows = await db.PrintTemplates
            .Where(t => t.StoreId == storeId && !t.IsDeleted)
            .OrderBy(t => t.Uid)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        rows = rows.OrderBy(t => t.CreatedAt).ThenBy(t => t.Uid).ToList();
        var items = rows.Select(ToTemplateListItem).ToList();
        return PrintOutcome.Ok(new PrintListResponse<PrintTemplateListItemDto>(ErrorCode.Ok.ToWireName(), items.Count, items));
    }

    /// <summary>A6 <c>GET /api/Admin/Print/Templates/{uid}</c>：模板详情。</summary>
    /// <param name="uid">模板主键。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<PrintTemplateDetailDto>> GetTemplateAsync(Guid uid, CancellationToken cancellationToken = default)
    {
        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var template = await db.PrintTemplates
            .FirstOrDefaultAsync(t => t.Uid == uid && t.StoreId == storeId && !t.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (template is null)
            return PrintOutcome.Fail<PrintTemplateDetailDto>(ErrorCode.ValidationFailed, $"TemplateNotFound:{PrintWire.FormatGuid(uid)}");

        var detail = await ToTemplateDetailAsync(template, cancellationToken).ConfigureAwait(false);
        return PrintOutcome.Ok(detail);
    }

    /// <summary>A6 <c>POST /api/Admin/Print/Templates</c>：新建模板（§4.4 校验 + <c>Version=1</c> + 默认位互斥）。</summary>
    /// <param name="request">写入请求。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<PrintTemplateWriteResponse>> CreateTemplateAsync(
        PrintTemplateRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var nameError = ValidateTemplateName(request.TemplateName, out var templateName);
        if (nameError is not null)
            return PrintOutcome.Fail<PrintTemplateWriteResponse>(ErrorCode.ValidationFailed, nameError);

        var store = await LoadStoreAsync(cancellationToken).ConfigureAwait(false);
        var saveRequest = BuildTemplateSaveRequest(request);

        var validation = TemplateSaveValidator.Validate(saveRequest, BuildTemplateSaveContext(store));
        if (!validation.IsValid)
            return PrintOutcome.Fail<PrintTemplateWriteResponse>(ErrorCode.ValidationFailed, JoinReasons(validation.Errors));

        var now = Now();
        var template = new PrintTemplate
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            CreatedAt = now,
            CreatedBy = OperatorName,
            UpdatedAt = now,
            UpdatedBy = OperatorName,
            IsDeleted = false,
        };
        ApplyTemplate(template, templateName, saveRequest, validation, isDefault: request.IsDefault ?? false);
        template.Version = TemplateSavePolicy.NextVersion(0);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (TemplateSavePolicy.RequiresExclusiveDefaultClear(template.IsDefault))
        {
            await db.PrintTemplates
                .Where(t => t.StoreId == storeId && t.TemplateKind == template.TemplateKind && t.Uid != template.Uid && !t.IsDeleted && t.IsDefault)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.IsDefault, false), cancellationToken)
                .ConfigureAwait(false);
        }

        db.PrintTemplates.Add(template);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        var detail = await ToTemplateDetailAsync(template, cancellationToken).ConfigureAwait(false);
        return PrintOutcome.Ok(new PrintTemplateWriteResponse(ErrorCode.Ok.ToWireName(), detail, validation.Warnings));
    }

    /// <summary>A6 <c>PUT /api/Admin/Print/Templates/{uid}</c>：更新模板（§4.4 校验 + <c>Version+1</c> + 默认位互斥）。</summary>
    /// <param name="uid">模板主键。</param>
    /// <param name="request">写入请求。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<PrintTemplateWriteResponse>> UpdateTemplateAsync(
        Guid uid,
        PrintTemplateRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var template = await db.PrintTemplates
            .FirstOrDefaultAsync(t => t.Uid == uid && t.StoreId == storeId && !t.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (template is null)
            return PrintOutcome.Fail<PrintTemplateWriteResponse>(ErrorCode.ValidationFailed, $"TemplateNotFound:{PrintWire.FormatGuid(uid)}");

        var nameError = ValidateTemplateName(request.TemplateName, out var templateName);
        if (nameError is not null)
            return PrintOutcome.Fail<PrintTemplateWriteResponse>(ErrorCode.ValidationFailed, nameError);

        var store = await LoadStoreAsync(cancellationToken).ConfigureAwait(false);
        var saveRequest = BuildTemplateSaveRequest(request);

        var validation = TemplateSaveValidator.Validate(saveRequest, BuildTemplateSaveContext(store));
        if (!validation.IsValid)
            return PrintOutcome.Fail<PrintTemplateWriteResponse>(ErrorCode.ValidationFailed, JoinReasons(validation.Errors));

        ApplyTemplate(template, templateName, saveRequest, validation, isDefault: request.IsDefault ?? false);
        template.Version = TemplateSavePolicy.NextVersion(template.Version);
        template.UpdatedAt = Now();
        template.UpdatedBy = OperatorName;

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (TemplateSavePolicy.RequiresExclusiveDefaultClear(template.IsDefault))
        {
            await db.PrintTemplates
                .Where(t => t.StoreId == storeId && t.TemplateKind == template.TemplateKind && t.Uid != template.Uid && !t.IsDeleted && t.IsDefault)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.IsDefault, false), cancellationToken)
                .ConfigureAwait(false);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        var detail = await ToTemplateDetailAsync(template, cancellationToken).ConfigureAwait(false);
        return PrintOutcome.Ok(new PrintTemplateWriteResponse(ErrorCode.Ok.ToWireName(), detail, validation.Warnings));
    }

    /// <summary>A6 <c>DELETE /api/Admin/Print/Templates/{uid}</c>：软删（被启用规则引用 → 409 <c>PRINT_CONFIG_IN_USE</c>）。</summary>
    /// <param name="uid">模板主键。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<PrintTemplateDetailDto>>> DeleteTemplateAsync(
        Guid uid,
        CancellationToken cancellationToken = default)
    {
        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var template = await db.PrintTemplates
            .FirstOrDefaultAsync(t => t.Uid == uid && t.StoreId == storeId && !t.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (template is null)
            return PrintOutcome.Fail<AdminWriteResponse<PrintTemplateDetailDto>>(ErrorCode.ValidationFailed, $"TemplateNotFound:{PrintWire.FormatGuid(uid)}");

        var ruleUid = await db.PrintRules
            .Where(r => r.StoreId == storeId && r.IsEnabled && !r.IsDeleted && r.TemplateId == uid)
            .OrderBy(r => r.Uid)
            .Select(r => (Guid?)r.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (ruleUid is not null)
        {
            return PrintOutcome.Fail<AdminWriteResponse<PrintTemplateDetailDto>>(
                ErrorCode.PrintConfigInUse,
                $"TemplateInUse:{PrintWire.FormatGuid(ruleUid.Value)}");
        }

        template.IsDeleted = true;
        template.UpdatedAt = Now();
        template.UpdatedBy = OperatorName;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var detail = await ToTemplateDetailAsync(template, cancellationToken).ConfigureAwait(false);
        return PrintOutcome.Ok(new AdminWriteResponse<PrintTemplateDetailDto>(ErrorCode.Ok.ToWireName(), detail));
    }

    // ───────────────────────── A7 字体目录 ─────────────────────────

    /// <summary>A7 <c>GET /api/Admin/Print/Fonts</c>：<c>FontCatalog</c> 全表（<c>Available=false</c> 也列出灰显）。</summary>
    public ApiOutcome<PrintListResponse<PrintFontDto>> ListFonts()
    {
        var items = new List<PrintFontDto>(FontCatalog.All.Count);
        foreach (var descriptor in FontCatalog.All)
        {
            var resolved = fontResolver.Resolve(descriptor.Id);
            var isDevice = descriptor.Source == FontSource.Device;
            var strSource = ResolveFontSource(descriptor, resolved, isDevice);
            var available = isDevice || resolved.IsAvailable;
            var defaultForLangs = FontCatalog.Langs
                .Where(lang => string.Equals(FontCatalog.DefaultForLang(lang), descriptor.Id, StringComparison.Ordinal))
                .ToList();

            items.Add(new PrintFontDto(
                descriptor.Id,
                descriptor.DisplayName,
                descriptor.Langs,
                strSource,
                available,
                available && !isDevice ? resolved.FilePath : null,
                defaultForLangs,
                descriptor.IsBundledFallback,
                FontLicense(descriptor, strSource)));
        }

        return PrintOutcome.Ok(new PrintListResponse<PrintFontDto>(ErrorCode.Ok.ToWireName(), items.Count, items));
    }

    private static string ResolveFontSource(FontDescriptor descriptor, ResolvedFont resolved, bool isDevice)
    {
        if (isDevice)
            return "Device";
        if (descriptor.Source == FontSource.Bundled)
            return resolved.IsAvailable ? "Bundled" : "Missing";
        if (!resolved.IsAvailable || resolved.FilePath is null)
            return "Missing";

        var storeFonts = FontResolver.DefaultProgramDataFontsDirectory;
        return resolved.FilePath.StartsWith(storeFonts, StringComparison.OrdinalIgnoreCase) ? "StoreFonts" : "System";
    }

    private static string FontLicense(FontDescriptor descriptor, string source) => source switch
    {
        "Device" => "打印机固件",
        "Bundled" => "SIL OFL 1.1（随安装包分发）",
        "StoreFonts" => "门店自备字体（授权由门店自备）",
        "System" => "Windows 系统字体（不随安装包分发，门店自备授权）",
        _ => "未安装",
    };

    // ───────────────────────── 打印机解析（A2 校验表） ─────────────────────────

    private async Task<(ParsedPrinter? Value, string? Error)> ParsePrinterAsync(
        PrintPrinterRequest request,
        Guid? excludeUid,
        string storeId,
        CancellationToken cancellationToken)
    {
        // ① PrinterName 空/超 200 → PrinterNameRequired
        var printerName = request.PrinterName?.Trim();
        if (string.IsNullOrEmpty(printerName) || printerName.Length > PrinterNameMaxLength)
            return (null, "PrinterNameRequired");

        // ② ConnectionType ∉ 3 值 → ConnectionTypeInvalid
        var connectionType = PrintWire.ConnectionTypes.FirstOrDefault(
            c => string.Equals(c, request.ConnectionType?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (connectionType is null)
            return (null, "ConnectionTypeInvalid");

        // ③ PrinterPort 越界（1–65535）→ PrinterPortInvalid（缺省 9100）
        int? printerPort = null;
        if (request.PrinterPort is { } requestedPort)
        {
            if (requestedPort is < 1 or > 65535)
                return (null, "PrinterPortInvalid");
            printerPort = requestedPort;
        }

        string? printerHost;
        Guid? executorTerminalId;
        if (connectionType == "Network")
        {
            printerHost = request.PrinterHost?.Trim();
            if (string.IsNullOrEmpty(printerHost))
                return (null, "PrinterHostRequired");
            if (printerHost.Length > 64 || !IsValidHost(printerHost))
                return (null, "PrinterHostInvalid");
            if (request.ExecutorTerminalId is not null)
                return (null, "ExecutorTerminalMustBeNull");
            executorTerminalId = null;
            printerPort ??= 9100;
        }
        else
        {
            if (request.ExecutorTerminalId is not { } terminalId || terminalId == Guid.Empty)
                return (null, "ExecutorTerminalRequired");
            var terminal = await db.TerminalConfigs
                .FirstOrDefaultAsync(t => t.Uid == terminalId && !t.IsDeleted, cancellationToken)
                .ConfigureAwait(false);
            if (terminal is null || !terminal.IsEnabled)
                return (null, $"TerminalNotFound:{PrintWire.FormatGuid(terminalId)}");
            executorTerminalId = terminalId;
            printerHost = null;
        }

        // ④ PaperWidth ∉ Mm58/Mm76/Mm80 → PaperWidthInvalid
        var paperWidth = string.IsNullOrWhiteSpace(request.PaperWidth) ? PrintPaperWidth.Mm58 : request.PaperWidth!.Trim();
        if (!PrintPaperWidth.IsAllowed(paperWidth))
            return (null, "PaperWidthInvalid");

        // ⑤ RenderMode ∉ Image/EscPos → RenderModeInvalid
        var renderMode = string.IsNullOrWhiteSpace(request.RenderMode) ? "Image" : request.RenderMode!.Trim();
        if (!PrintWire.RenderModes.Contains(renderMode, StringComparer.Ordinal))
            return (null, "RenderModeInvalid");

        // ⑥ Encoding 若传且 ≠ GB18030 → EncodingNotSupported（服务端恒写 GB18030）
        if (!string.IsNullOrWhiteSpace(request.Encoding)
            && !string.Equals(request.Encoding!.Trim(), "GB18030", StringComparison.Ordinal))
        {
            return (null, "EncodingNotSupported");
        }

        // ⑦ FallbackPrinterId：自身 / 不存在 / 成环 / 目标 ConnectionType ≠ 本机（D15）
        Guid? fallbackPrinterId = null;
        if (request.FallbackPrinterId is { } fallbackUid && fallbackUid != Guid.Empty)
        {
            if (excludeUid is not null && fallbackUid == excludeUid.Value)
                return (null, "FallbackPrinterInvalid");

            var allPrinters = await db.PrinterConfigs
                .Where(p => p.StoreId == storeId && !p.IsDeleted)
                .Select(p => new { p.Uid, p.FallbackPrinterId, p.ConnectionType })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            var target = allPrinters.FirstOrDefault(p => p.Uid == fallbackUid);
            if (target is null)
                return (null, $"PrinterNotFound:{PrintWire.FormatGuid(fallbackUid)}");

            var cycleError = DetectFallbackCycle(
                fallbackUid,
                excludeUid,
                allPrinters.ToDictionary(p => p.Uid, p => p.FallbackPrinterId));
            if (cycleError is not null)
                return (null, cycleError);

            // D15：V1 备打需与主打印机同连接类型（本地↔本地 / 网络↔网络）
            if (!string.Equals(target.ConnectionType, connectionType, StringComparison.Ordinal))
                return (null, "FallbackConnectionTypeMismatch");

            fallbackPrinterId = fallbackUid;
        }

        // ⑧ OwnerStationId 非空且档口不存在 → StationNotFound:{uid}
        Guid? ownerStationId = null;
        if (request.OwnerStationId is { } stationId && stationId != Guid.Empty)
        {
            var stationExists = await db.Stations
                .AnyAsync(s => s.Uid == stationId && !s.IsDeleted, cancellationToken)
                .ConfigureAwait(false);
            if (!stationExists)
                return (null, $"StationNotFound:{PrintWire.FormatGuid(stationId)}");
            ownerStationId = stationId;
        }

        var model = request.Model?.Trim();
        if (!string.IsNullOrEmpty(model) && model.Length > PrinterModelMaxLength)
            return (null, $"ModelTooLong:{PrinterModelMaxLength}");

        return (new ParsedPrinter(
            printerName,
            string.IsNullOrEmpty(model) ? null : model,
            connectionType,
            printerHost,
            printerPort,
            executorTerminalId,
            ownerStationId,
            paperWidth,
            "GB18030",
            renderMode,
            fallbackPrinterId,
            request.IsEnabled), null);
    }

    private static string? DetectFallbackCycle(
        Guid fallbackUid,
        Guid? excludeUid,
        IReadOnlyDictionary<Guid, Guid?> fallbackByPrinter)
    {
        var visited = new HashSet<Guid>();
        Guid? current = fallbackUid;
        while (current is not null)
        {
            if (excludeUid is not null && current.Value == excludeUid.Value)
                return "FallbackCycle";
            if (!visited.Add(current.Value))
                return "FallbackCycle";
            current = fallbackByPrinter.TryGetValue(current.Value, out var next) ? next : null;
        }

        return null;
    }

    private static void ApplyPrinter(PrinterConfig printer, ParsedPrinter fields)
    {
        printer.PrinterName = fields.PrinterName;
        printer.Model = fields.Model;
        printer.ConnectionType = fields.ConnectionType;
        printer.PrinterHost = fields.PrinterHost;
        printer.PrinterPort = fields.PrinterPort;
        printer.ExecutorTerminalId = fields.ExecutorTerminalId;
        printer.OwnerStationId = fields.OwnerStationId;
        printer.PaperWidth = fields.PaperWidth;
        printer.Encoding = fields.Encoding;
        printer.RenderMode = fields.RenderMode;
        printer.FallbackPrinterId = fields.FallbackPrinterId;
        printer.IsEnabled = fields.IsEnabled;
    }

    private ApiOutcome<AdminWriteResponse<PrintPrinterDto>> OkPrinter(PrinterConfig printer, DateTimeOffset now, int pendingCount)
        => PrintOutcome.Ok(new AdminWriteResponse<PrintPrinterDto>(
            ErrorCode.Ok.ToWireName(),
            ToPrinterDto(printer, now, pendingCount)));

    private PrintPrinterDto ToPrinterDto(PrinterConfig p, DateTimeOffset now, int pendingCount) => new(
        p.Uid,
        p.PrinterName,
        p.Model,
        p.ConnectionType,
        p.PrinterHost,
        p.PrinterPort,
        p.ExecutorTerminalId,
        p.OwnerStationId,
        p.PaperWidth,
        p.Encoding,
        p.RenderMode,
        p.FallbackPrinterId,
        p.IsEnabled,
        IsOnline(p, now),
        p.QueueClearedAt,
        p.LastSeenAt,
        pendingCount,
        p.CreatedAt,
        p.UpdatedAt);

    private bool IsOnline(PrinterConfig p, DateTimeOffset now)
    {
        if (!string.Equals(p.ConnectionType, "Network", StringComparison.Ordinal))
            return p.ExecutorTerminalId is { } terminalId && presence.IsOnline(terminalId);
        return p.IsEnabled && health.IsOnline(p.Uid, now);
    }

    private static bool IsValidHost(string host)
    {
        if (host.Length is 0 or > 64)
            return false;

        if (System.Net.IPAddress.TryParse(host, out var ip))
            return ip.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6;

        foreach (var label in host.Split('.'))
        {
            if (label.Length is 0 or > 63)
                return false;
            if (label[0] == '-' || label[^1] == '-')
                return false;
            foreach (var ch in label)
            {
                if (!char.IsAsciiLetterOrDigit(ch) && ch != '-')
                    return false;
            }
        }

        return true;
    }

    // ───────────────────────── 规则解析（A5 校验） ─────────────────────────

    private async Task<(ParsedRule? Value, string? Error)> ParseRuleAsync(
        PrintRuleRequest request,
        Guid? excludeUid,
        string storeId,
        CancellationToken cancellationToken)
    {
        // ① Stage 值域 + 门店流转模式
        if (!PrintRuleStage.TryNormalize(request.Stage, out var stage, out var stageError))
            return (null, stageError);

        var store = await LoadStoreAsync(cancellationToken).ConfigureAwait(false);
        var enableWorkflow = store?.EnableWorkflowState ?? true;
        if (!PrintRuleStage.IsStageModeCompatible(stage, enableWorkflow))
            return (null, "StageModeMismatch");

        // ② Trigger ∈ 6 值
        var trigger = PrintWire.RuleTriggers.FirstOrDefault(
            t => string.Equals(t, request.Trigger?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (trigger is null)
            return (null, "TriggerInvalid");

        // ③ Copies 仅接受 1
        if (request.Copies is { } copies && copies != 1)
            return (null, "CopiesNotSupported");

        Guid? templateId = request.TemplateId is { } t && t != Guid.Empty ? t : null;
        Guid? printerId = request.PrinterId is { } p && p != Guid.Empty ? p : null;
        string? templateLangMode = null;

        if (trigger == PrintWire.TriggerNone)
        {
            if (templateId is not null || printerId is not null)
                return (null, "TriggerNoneMustBeEmpty");
        }
        else if (request.IsEnabled)
        {
            if (templateId is null)
                return (null, "TemplateRequired");
            var template = await db.PrintTemplates
                .Where(x => x.Uid == templateId.Value && x.StoreId == storeId && !x.IsDeleted)
                .Select(x => new { x.LangMode })
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (template is null)
                return (null, $"TemplateNotFound:{PrintWire.FormatGuid(templateId.Value)}");
            templateLangMode = template.LangMode;

            if (printerId is null)
                return (null, "PrinterRequired");
            var printerOk = await db.PrinterConfigs.AnyAsync(
                x => x.Uid == printerId.Value && x.StoreId == storeId && !x.IsDeleted && x.IsEnabled,
                cancellationToken).ConfigureAwait(false);
            if (!printerOk)
                return (null, $"PrinterNotFound:{PrintWire.FormatGuid(printerId.Value)}");
        }

        // ④ 档口必填且存在
        if (request.StationId is not { } stationId || stationId == Guid.Empty)
            return (null, "StationRequired");
        var stationOk = await db.Stations.AnyAsync(s => s.Uid == stationId && !s.IsDeleted, cancellationToken).ConfigureAwait(false);
        if (!stationOk)
            return (null, $"StationNotFound:{PrintWire.FormatGuid(stationId)}");

        // ⑤ 语言校验（设计 D5 / §6.1：模板语言无关，语言在绑定层选；B23）
        var langValidation = PrintRuleSaveValidator.Validate(
            new PrintRuleSaveRequest { PrimaryLang = request.PrimaryLang, SecondaryLang = request.SecondaryLang },
            new PrintRuleSaveContext { TemplateLangMode = templateLangMode, StoreMainLang = store?.MainLang });
        if (!langValidation.IsValid)
            return (null, langValidation.Reason);

        var primaryLang = string.IsNullOrWhiteSpace(request.PrimaryLang) ? null : request.PrimaryLang!.Trim();
        var isDualTemplate = string.Equals(
            string.IsNullOrWhiteSpace(templateLangMode) ? TemplateVocabulary.DefaultLangMode : templateLangMode,
            nameof(TemplateLangMode.Dual),
            StringComparison.Ordinal);
        var secondaryLang = isDualTemplate && !string.IsNullOrWhiteSpace(request.SecondaryLang)
            ? request.SecondaryLang!.Trim()
            : null;

        // ⑥ 唯一键 (StationId, Stage)：软删行仍占唯一索引（设计 B25）
        var existing = await db.PrintRules
            .Where(r => r.StationId == stationId && r.Stage == stage && (excludeUid == null || r.Uid != excludeUid))
            .Select(r => new { r.Uid, r.IsDeleted })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (existing is not null)
        {
            return (null, existing.IsDeleted
                ? $"RuleAlreadyExistsSoftDeleted:{PrintWire.FormatGuid(existing.Uid)}"
                : "RuleAlreadyExists");
        }

        return (new ParsedRule(stationId, stage!, trigger, templateId, printerId, request.IsEnabled, primaryLang, secondaryLang), null);
    }

    private async Task SaveRuleAsync(CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            throw new InvalidOperationException("打印规则唯一键冲突（(StationId, Stage) 已存在）。");
        }
    }

    private async Task<ApiOutcome<AdminWriteResponse<PrintRuleDto>>> OkRuleAsync(PrintRule rule, CancellationToken cancellationToken)
    {
        var dto = (await ToRuleDtosAsync([rule], cancellationToken).ConfigureAwait(false))[0];
        return PrintOutcome.Ok(new AdminWriteResponse<PrintRuleDto>(ErrorCode.Ok.ToWireName(), dto));
    }

    private async Task<IReadOnlyList<PrintRuleDto>> ToRuleDtosAsync(IReadOnlyList<PrintRule> rules, CancellationToken cancellationToken)
    {
        var stationIds = rules.Select(r => r.StationId).Distinct().ToList();
        var templateIds = rules.Where(r => r.TemplateId is not null).Select(r => r.TemplateId!.Value).Distinct().ToList();
        var printerIds = rules.Where(r => r.PrinterId is not null).Select(r => r.PrinterId!.Value).Distinct().ToList();

        var stations = await db.Stations
            .Where(s => stationIds.Contains(s.Uid))
            .Select(s => new { s.Uid, s.Name })
            .ToDictionaryAsync(s => s.Uid, s => s.Name, cancellationToken)
            .ConfigureAwait(false);
        var templates = await db.PrintTemplates
            .Where(t => templateIds.Contains(t.Uid))
            .Select(t => new { t.Uid, t.TemplateName })
            .ToDictionaryAsync(t => t.Uid, t => t.TemplateName, cancellationToken)
            .ConfigureAwait(false);
        var printers = await db.PrinterConfigs
            .Where(p => printerIds.Contains(p.Uid))
            .Select(p => new { p.Uid, p.PrinterName })
            .ToDictionaryAsync(p => p.Uid, p => p.PrinterName, cancellationToken)
            .ConfigureAwait(false);

        return rules.Select(r => new PrintRuleDto(
            r.Uid,
            r.StationId,
            stations.TryGetValue(r.StationId, out var stationName) ? ResolveLocalized(stationName, null) : string.Empty,
            r.Stage,
            r.Trigger,
            r.TemplateId,
            r.TemplateId is { } tid && templates.TryGetValue(tid, out var templateName) ? templateName : null,
            r.PrinterId,
            r.PrinterId is { } pid && printers.TryGetValue(pid, out var printerName) ? printerName : null,
            r.PrimaryLang,
            r.SecondaryLang,
            r.Copies,
            r.IsEnabled,
            r.CreatedAt,
            r.UpdatedAt)).ToList();
    }

    // ───────────────────────── 模板解析（A6） ─────────────────────────

    private static string? ValidateTemplateName(string? raw, out string name)
    {
        name = raw?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(name) || name.Length > TemplateNameMaxLength)
            return "TemplateNameRequired";
        return null;
    }

    private static TemplateSaveRequest BuildTemplateSaveRequest(PrintTemplateRequest request)
    {
        string? fontBindingsRaw = null;
        if (request.FontBindingsJson is { } bindings && bindings.ValueKind != JsonValueKind.Undefined && bindings.ValueKind != JsonValueKind.Null)
        {
            fontBindingsRaw = bindings.ValueKind == JsonValueKind.String ? bindings.GetString() : bindings.GetRawText();
        }

        string? bodyRaw = null;
        if (request.BodyJson is { } body && body.ValueKind != JsonValueKind.Undefined && body.ValueKind != JsonValueKind.Null)
        {
            bodyRaw = body.ValueKind == JsonValueKind.String ? body.GetString() : body.GetRawText();
        }

        return new TemplateSaveRequest
        {
            TemplateKind = request.TemplateKind?.Trim(),
            TasteLayout = request.TasteLayout?.Trim(),
            LangMode = string.IsNullOrWhiteSpace(request.LangMode) ? null : request.LangMode!.Trim(),
            DualLayout = string.IsNullOrWhiteSpace(request.DualLayout) ? null : request.DualLayout!.Trim(),
            FontBindingsJson = fontBindingsRaw,
            BodyJson = bodyRaw,
            IsDefault = request.IsDefault ?? false,
        };
    }

    private TemplateSaveContext BuildTemplateSaveContext(StoreConfig? store) => new()
    {
        ZhCnLanguageKeys = PrintTemplateKeys.ZhCn,
        FontCatalog = new PrintTemplateFontCatalogAdapter(fontResolver),
        StoreMainLang = store?.MainLang,
    };

    private static void ApplyTemplate(
        PrintTemplate template,
        string templateName,
        TemplateSaveRequest request,
        TemplateSaveValidationResult validation,
        bool isDefault)
    {
        template.TemplateName = templateName;
        template.TemplateKind = request.TemplateKind ?? template.TemplateKind;
        template.TasteLayout = request.TasteLayout ?? template.TasteLayout;
        template.BodyJson = request.BodyJson ?? template.BodyJson;
        template.LangMode = string.IsNullOrWhiteSpace(request.LangMode) ? TemplateVocabulary.DefaultLangMode : request.LangMode!;
        template.DualLayout = string.IsNullOrWhiteSpace(request.DualLayout) ? TemplateVocabulary.DefaultDualLayout : request.DualLayout!;
        template.FontBindingsJson = string.IsNullOrWhiteSpace(request.FontBindingsJson)
            ? TemplateVocabulary.DefaultFontBindingsJson
            : request.FontBindingsJson!;
        template.Variables = validation.VariablesJson;
        template.IsDefault = isDefault;
    }

    private static string JoinReasons(IReadOnlyList<TemplateValidationError> errors)
        => string.Join(";", errors.Select(static e => e.Reason).Distinct(StringComparer.Ordinal));

    private static PrintTemplateListItemDto ToTemplateListItem(PrintTemplate t) => new(
        t.Uid,
        t.TemplateName,
        t.TemplateKind,
        t.TasteLayout,
        t.LangMode,
        t.DualLayout,
        ParseJsonOrEmptyObject(t.FontBindingsJson),
        t.Version,
        t.IsDefault,
        t.UpdatedAt);

    private async Task<PrintTemplateDetailDto> ToTemplateDetailAsync(PrintTemplate template, CancellationToken cancellationToken)
    {
        var store = await LoadStoreAsync(cancellationToken).ConfigureAwait(false);
        var validation = TemplateSaveValidator.Validate(
            new TemplateSaveRequest
            {
                TemplateKind = template.TemplateKind,
                TasteLayout = template.TasteLayout,
                LangMode = template.LangMode,
                DualLayout = template.DualLayout,
                FontBindingsJson = template.FontBindingsJson,
                BodyJson = template.BodyJson,
                IsDefault = template.IsDefault,
            },
            BuildTemplateSaveContext(store));

        return new PrintTemplateDetailDto(
            template.Uid,
            template.TemplateName,
            template.TemplateKind,
            template.TasteLayout,
            template.LangMode,
            template.DualLayout,
            ParseJsonOrEmptyObject(template.FontBindingsJson),
            ParseJsonOrRawText(template.BodyJson),
            ParseStringArray(template.Variables),
            validation.Warnings,
            template.Version,
            template.IsDefault,
            template.CreatedAt,
            template.UpdatedAt);
    }

    private static JsonElement ParseJsonOrEmptyObject(string? raw)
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
            return JsonSerializer.SerializeToElement(raw.Trim('"'));
        }
    }

    private static JsonElement ParseJsonOrRawText(string? raw)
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

    private static IReadOnlyList<string> ParseStringArray(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];
        try
        {
            var values = JsonSerializer.Deserialize<List<string>>(raw);
            return values ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    // ───────────────────────── 公共小工具 ─────────────────────────

    private async Task<string> ResolveStoreIdAsync(CancellationToken cancellationToken)
    {
        var storeId = await db.StoreConfigs
            .OrderBy(x => x.Uid)
            .Select(x => x.StoreId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        return storeId ?? string.Empty;
    }

    private Task<StoreConfig?> LoadStoreAsync(CancellationToken cancellationToken)
        => db.StoreConfigs.OrderBy(x => x.Uid).FirstOrDefaultAsync(cancellationToken);

    private async Task<string?> ResolveStationNameAsync(Guid? stationId, string mainLang, CancellationToken cancellationToken)
    {
        if (stationId is null)
            return null;
        var raw = await db.Stations
            .Where(s => s.Uid == stationId.Value)
            .Select(s => s.Name)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        return raw is null ? null : ResolveLocalized(raw, mainLang);
    }

    private static string ResolveLocalized(string? raw, string? lang)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.ValueKind == JsonValueKind.String)
                return document.RootElement.GetString() ?? string.Empty;
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return raw;
            if (lang is not null && document.RootElement.TryGetProperty(lang, out var exact) && exact.ValueKind == JsonValueKind.String)
                return exact.GetString() ?? string.Empty;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String)
                    return property.Value.GetString() ?? string.Empty;
            }

            return raw;
        }
        catch (JsonException)
        {
            return raw;
        }
    }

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
            FontBindings = PrintSnapshotBuilder.ParseFontBindings(
                snapshot.Template.FontBindingsJson.ValueKind == JsonValueKind.Object
                    ? snapshot.Template.FontBindingsJson.GetRawText()
                    : TemplateVocabulary.DefaultFontBindingsJson),
            HasGraphicsNode = PrintJobFactory.HasGraphicsNode(snapshot.Template.BodyJson),
            SnapshotTexts = snapshot.AllLiteralTexts(),
        };
        return RenderModeDecider.Decide(request);
    }

    // ───────────────────────── 内部记录 ─────────────────────────

    private sealed record ParsedPrinter(
        string PrinterName,
        string? Model,
        string ConnectionType,
        string? PrinterHost,
        int? PrinterPort,
        Guid? ExecutorTerminalId,
        Guid? OwnerStationId,
        string PaperWidth,
        string Encoding,
        string RenderMode,
        Guid? FallbackPrinterId,
        bool IsEnabled);

    private sealed record ParsedRule(
        Guid StationId,
        string Stage,
        string Trigger,
        Guid? TemplateId,
        Guid? PrinterId,
        bool IsEnabled,
        string? PrimaryLang,
        string? SecondaryLang);
}
