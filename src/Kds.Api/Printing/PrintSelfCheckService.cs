namespace Kds.Api.Printing;

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kds.Api.Contracts;
using Kds.Api.Realtime;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Printing;
using Kds.Printing.Fonts;
using Kds.Printing.Layout;
using Kds.Printing.Rendering;
using Kds.Printing.Rules;
using Kds.Printing.Snapshot;
using Kds.Printing.Templates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>
/// 打印自检服务（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §6.1–§6.5 / §13 D 组 B47–B59）。
/// <para>
/// 7 项核心：<c>PRINTER_UNREACHABLE</c>(E) / <c>PRINTER_NO_EXECUTOR</c>(E) / <c>RULE_WITHOUT_PRINTER</c>(E) /
/// <c>TEMPLATE_RENDER_FAIL</c>(E) / <c>ENCODING_MISMATCH</c>(W) / <c>QUEUE_BACKLOG</c>(W, &gt;首阈值 50) /
/// <c>DEAD_LETTER</c>(W, &gt;0)。
/// </para>
/// <para>
/// 6 个扩展项（print-subsystem.md §5.4 / §9.6 已设计，Q11 默认「进」）：<c>RULE_WITHOUT_TEMPLATE</c>(E) /
/// <c>TEMPLATE_NODE_UNSUPPORTED</c>(E) / <c>FONT_MISSING</c>(E) / <c>FONT_LANG_UNSUPPORTED</c>(W) /
/// <c>RENDER_MODE_DOWNGRADED</c>(W) / <c>SECONDARY_LANG_MISSING</c>(I)。
/// </para>
/// <para>
/// 本地打印新增（<c>docs/Design/terminal-direct-printing.md</c> §6.4）：<c>EXECUTOR_WITHOUT_PRINTER</c>(I)=低，
/// 与 <c>PRINTER_NO_EXECUTOR</c> 判据补 <c>EnablePrint</c>；自检总项数 13 → 14（<see cref="CheckItemCount"/>）。
/// 全部并入同一 <c>Printing</c> 类。
/// </para>
/// <para>
/// <b>无写副作用 / 绝不打纸</b>：只读 <c>PrinterConfig / PrintRule / PrintTemplate / PrintJob / TerminalConfig / Station / StoreConfig</c>；
/// 网络探测只做 TCP connect+close（<see cref="PrinterProbeCache"/>，不发任何字节）；模板渲染纯内存（不写盘、不建 <c>PrintJob</c>）；
/// 永不调用试打端点、永不调用 <see cref="Kds.Core.Ports.IPrintTaskSink"/>。
/// </para>
/// </summary>
public sealed class PrintSelfCheckService(
    KdsDbContext db,
    PrinterProbeCache probeCache,
    TerminalPresenceService presence,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<PrintSelfCheckService> logger,
    FontResolver? fontResolver = null)
{
    /// <summary>自检类别名（设计 C6：统一 <c>Printing</c>，不是 <c>Print</c>）。</summary>
    public const string CategoryPrinting = "Printing";

    /// <summary>级别：Error。</summary>
    public const string LevelError = "Error";

    /// <summary>级别：Warn。</summary>
    public const string LevelWarn = "Warn";

    /// <summary>级别：Info。</summary>
    public const string LevelInfo = "Info";

    /// <summary>队列积压阈值配置键（默认 50）。</summary>
    public const string QueueBacklogThresholdConfigurationKey = "Kds:Printing:QueueBacklogThreshold";

    /// <summary>缺省队列积压阈值（&gt; 50 才报）。</summary>
    public const int DefaultQueueBacklogThreshold = 50;

    /// <summary>每个 Code 的逐实例条目上限（设计 §6.5：同 §3.7 截断规则）。</summary>
    public const int MaxItemsPerCode = 50;

    /// <summary>自检总项数（设计 terminal-direct-printing.md §5.4 / §6.4：13 → 14，与 <see cref="CodeOrder"/> 条数一致）。</summary>
    public const int CheckItemCount = 14;

    /// <summary>检查项 Code（7 项核心）。</summary>
    public const string CodePrinterUnreachable = "PRINTER_UNREACHABLE";

    /// <summary>检查项 Code：本地打印机没有可用执行屏幕。</summary>
    public const string CodePrinterNoExecutor = "PRINTER_NO_EXECUTOR";

    /// <summary>检查项 Code：启用的打印规则没有可用打印机。</summary>
    public const string CodeRuleWithoutPrinter = "RULE_WITHOUT_PRINTER";

    /// <summary>检查项 Code：模板样例渲染失败。</summary>
    public const string CodeTemplateRenderFail = "TEMPLATE_RENDER_FAIL";

    /// <summary>检查项 Code：EscPos 打印机编码不支持中文。</summary>
    public const string CodeEncodingMismatch = "ENCODING_MISMATCH";

    /// <summary>检查项 Code：打印机待打印任务积压。</summary>
    public const string CodeQueueBacklog = "QUEUE_BACKLOG";

    /// <summary>检查项 Code：打印任务彻底失败（DeadLetter）。</summary>
    public const string CodeDeadLetter = "DEAD_LETTER";

    /// <summary>扩展项 Code：启用的打印规则没有选择模板。</summary>
    public const string CodeRuleWithoutTemplate = "RULE_WITHOUT_TEMPLATE";

    /// <summary>扩展项 Code：模板含 V1 不支持节点/版本。</summary>
    public const string CodeTemplateNodeUnsupported = "TEMPLATE_NODE_UNSUPPORTED";

    /// <summary>扩展项 Code：模板绑定字体本机缺失。</summary>
    public const string CodeFontMissing = "FONT_MISSING";

    /// <summary>扩展项 Code：模板给某语言绑定了不支持该语言的字体。</summary>
    public const string CodeFontLangUnsupported = "FONT_LANG_UNSUPPORTED";

    /// <summary>扩展项 Code：EscPos 打印机近 24h 有任务被强制 Image。</summary>
    public const string CodeRenderModeDowngraded = "RENDER_MODE_DOWNGRADED";

    /// <summary>扩展项 Code：近 24h 有任务缺少第二语言译文。</summary>
    public const string CodeSecondaryLangMissing = "SECONDARY_LANG_MISSING";

    /// <summary>扩展项 Code：启用且 <c>EnablePrint=true</c> 的终端未绑定任何启用的本地（Usb/Bluetooth）打印机（低）。</summary>
    public const string CodeExecutorWithoutPrinter = "EXECUTOR_WITHOUT_PRINTER";

    private const string RefPrinter = "Printer";
    private const string RefTerminal = "Terminal";
    private const string RefRule = "Rule";
    private const string RefTemplate = "Template";
    private const string RefJob = "Job";
    private const string JobStatusPending = "Pending";
    private const string JobStatusDeadLetter = "DeadLetter";
    private const string TriggerNone = "None";
    private const string SecondaryMissingToken = "SecondaryMissing";

    private static readonly DateTimeOffset SampleTime = new(2026, 12, 29, 10, 0, 0, TimeSpan.FromHours(8));

    private static readonly Dictionary<string, int> CodeOrder = new(StringComparer.Ordinal)
    {
        [CodePrinterUnreachable] = 0,
        [CodePrinterNoExecutor] = 1,
        [CodeRuleWithoutPrinter] = 2,
        [CodeTemplateRenderFail] = 3,
        [CodeEncodingMismatch] = 4,
        [CodeQueueBacklog] = 5,
        [CodeDeadLetter] = 6,
        [CodeRuleWithoutTemplate] = 7,
        [CodeTemplateNodeUnsupported] = 8,
        [CodeFontMissing] = 9,
        [CodeFontLangUnsupported] = 10,
        [CodeRenderModeDowngraded] = 11,
        [CodeSecondaryLangMissing] = 12,
        [CodeExecutorWithoutPrinter] = 13,
    };

    private static readonly Dictionary<string, string> CodeLevel = new(StringComparer.Ordinal)
    {
        [CodePrinterUnreachable] = LevelError,
        [CodePrinterNoExecutor] = LevelError,
        [CodeRuleWithoutPrinter] = LevelError,
        [CodeTemplateRenderFail] = LevelError,
        [CodeEncodingMismatch] = LevelWarn,
        [CodeQueueBacklog] = LevelWarn,
        [CodeDeadLetter] = LevelWarn,
        [CodeRuleWithoutTemplate] = LevelError,
        [CodeTemplateNodeUnsupported] = LevelError,
        [CodeFontMissing] = LevelError,
        [CodeFontLangUnsupported] = LevelWarn,
        [CodeRenderModeDowngraded] = LevelWarn,
        [CodeSecondaryLangMissing] = LevelInfo,
        [CodeExecutorWithoutPrinter] = LevelInfo,
    };

    private static readonly Lazy<LayoutLanguagePacks> LanguagePacks = new(LoadLanguagePacks, LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly FontResolver _fontResolver = fontResolver ?? FontResolver.Default;
    private readonly int _queueBacklogThreshold = ResolvePositiveInt(
        configuration,
        QueueBacklogThresholdConfigurationKey,
        DefaultQueueBacklogThreshold);

    /// <summary>执行一次打印自检（只读、无副作用）。</summary>
    /// <param name="probe">是否做网络打印机 TCP 探测（端点 <c>?probe=false</c> 跳过；默认 <see langword="true"/>）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>逐实例明细 + 按 Code 汇总 + 规模计数。</returns>
    public async Task<PrintSelfCheckResponse> CheckAsync(bool probe = true, CancellationToken cancellationToken = default)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var checkedAt = TruncateToSeconds(clock.GetLocalNow());

        // ── 只读数据源（每表 1 次批量读；禁 N+1）──────────────────────────────────
        var printers = await db.PrinterConfigs
            .AsNoTracking()
            .Where(printer => !printer.IsDeleted)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var rules = await db.PrintRules
            .AsNoTracking()
            .Where(rule => !rule.IsDeleted)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var templates = await db.PrintTemplates
            .AsNoTracking()
            .Where(template => !template.IsDeleted)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var storeConfig = await db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        var pendingCounts = await db.PrintJobs
            .AsNoTracking()
            .Where(job => job.Status == JobStatusPending)
            .GroupBy(job => job.PrinterId)
            .Select(group => new { PrinterId = group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var pendingByPrinter = pendingCounts.ToDictionary(item => item.PrinterId, item => item.Count);
        var pendingTotal = pendingCounts.Sum(item => item.Count);

        var deadLetterCount = await db.PrintJobs
            .AsNoTracking()
            .CountAsync(job => job.Status == JobStatusDeadLetter, cancellationToken)
            .ConfigureAwait(false);
        IReadOnlyList<Guid> recentDeadLetterIds = [];
        if (deadLetterCount > 0)
        {
            // SQLite 不支持 DateTimeOffset 的 ORDER BY → 取列后内存排序
            var deadLetters = await db.PrintJobs
                .AsNoTracking()
                .Where(job => job.Status == JobStatusDeadLetter)
                .Select(job => new { job.Uid, job.CreatedAt })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            recentDeadLetterIds = deadLetters
                .OrderByDescending(job => job.CreatedAt)
                .ThenBy(job => job.Uid)
                .Take(20)
                .Select(job => job.Uid)
                .ToList();
        }

        var since = clock.GetUtcNow().AddHours(-24);
        // SQLite / SQL Server 双引擎：EF 不翻译 DateTimeOffset 比较 → 先按可翻译条件筛，再内存判 24h 窗口
        var downgradedCandidates = await db.PrintJobs
            .AsNoTracking()
            .Where(job => job.RenderMode == "Image"
                && job.RenderModeSource != "Printer")
            .Select(job => new { job.PrinterId, job.CreatedAt })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var downgradedPrinterIds = downgradedCandidates
            .Where(job => job.CreatedAt >= since)
            .Select(job => job.PrinterId)
            .ToHashSet();

        var secondaryCandidates = await db.PrintJobs
            .AsNoTracking()
            .Where(job => job.ContentSnapshot.Contains(SecondaryMissingToken))
            .Select(job => job.CreatedAt)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var secondaryMissingCount = secondaryCandidates.Count(createdAt => createdAt >= since);

        var terminals = (await db.TerminalConfigs
            .AsNoTracking()
            .Where(terminal => !terminal.IsDeleted)
            .Select(terminal => new { terminal.Uid, terminal.TerminalName, terminal.IsEnabled, terminal.EnablePrint })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false))
            .ToDictionary(terminal => terminal.Uid);

        var stationNames = (await db.Stations
            .AsNoTracking()
            .Where(station => !station.IsDeleted)
            .Select(station => new { station.Uid, station.Name })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false))
            .ToDictionary(station => station.Uid, station => station.Name);

        var printersById = printers.ToDictionary(printer => printer.Uid);
        var templatesById = templates.ToDictionary(template => template.Uid);
        var activeRules = rules
            .Where(rule => rule.IsEnabled && !string.Equals(rule.Trigger, TriggerNone, StringComparison.Ordinal))
            .ToList();
        var activeTemplateIds = templates.Where(template => template.IsDefault).Select(template => template.Uid).ToHashSet();
        foreach (var rule in activeRules)
        {
            if (rule.TemplateId is { } templateId)
            {
                activeTemplateIds.Add(templateId);
            }
        }

        var activeTemplates = templates.Where(template => activeTemplateIds.Contains(template.Uid)).ToList();
        var mainLang = string.IsNullOrWhiteSpace(storeConfig?.MainLang)
            ? FontCatalog.LangZhCn
            : storeConfig!.MainLang.Trim();

        var findings = new List<Finding>();

        // ── #1 PRINTER_UNREACHABLE（Network 打印机 TCP connect+close）─────────────
        var networkPrinters = printers
            .Where(printer => printer.IsEnabled && IsNetwork(printer.ConnectionType))
            .ToList();
        if (probe && networkPrinters.Count > 0)
        {
            var targets = networkPrinters
                .Select(printer => new PrinterProbeTarget(
                    printer.Uid,
                    printer.PrinterHost?.Trim() ?? string.Empty,
                    printer.PrinterPort ?? 9100))
                .ToList();
            var reachable = await probeCache.ProbeAsync(targets, cancellationToken).ConfigureAwait(false);
            foreach (var printer in networkPrinters)
            {
                if (reachable.TryGetValue(printer.Uid, out var isReachable) && isReachable)
                {
                    continue;
                }

                var endpoint = $"{printer.PrinterHost?.Trim()}:{printer.PrinterPort ?? 9100}";
                Add(
                    findings,
                    CodePrinterUnreachable,
                    $"有 1 台打印机连不上：{printer.PrinterName}({endpoint})。请检查打印机是否开机、网线和地址端口是否正确。",
                    [PrinterRef(printer)]);
            }
        }

        // ── #2 PRINTER_NO_EXECUTOR（Usb/Bluetooth 本地打印机执行屏幕判定；判据含 EnablePrint，§6.4）──
        foreach (var printer in printers.Where(printer => printer.IsEnabled && !IsNetwork(printer.ConnectionType)))
        {
            string? reason;
            if (printer.ExecutorTerminalId is not { } terminalId)
            {
                reason = "未指定执行屏幕，请给打印机指定一台开着且允许打印的屏幕。";
            }
            else if (!terminals.TryGetValue(terminalId, out var terminal) || !terminal.IsEnabled)
            {
                reason = "执行屏幕已停用，请重新指定一台开着且允许打印的屏幕。";
            }
            else if (!terminal.EnablePrint)
            {
                reason = $"执行屏幕 {ResolveTerminalName(terminal.TerminalName, mainLang)} 未开启本地打印，请在该屏幕的终端配置里允许本地打印。";
            }
            else if (!presence.IsOnline(terminalId))
            {
                reason = $"执行屏幕 {ResolveTerminalName(terminal.TerminalName, mainLang)} 离线，请检查该屏幕是否已开机并连接。";
            }
            else
            {
                reason = null;
            }

            if (reason is not null)
            {
                Add(
                    findings,
                    CodePrinterNoExecutor,
                    $"有 1 台本地打印机没有可用的执行屏幕：{printer.PrinterName}。{reason}",
                    [PrinterRef(printer)]);
            }
        }

        // ── #2b EXECUTOR_WITHOUT_PRINTER（启用且 EnablePrint 的终端未绑任何启用的本地机，低，§6.4）──
        var boundTerminalIds = printers
            .Where(printer => printer.IsEnabled && !IsNetwork(printer.ConnectionType) && printer.ExecutorTerminalId is not null)
            .Select(printer => printer.ExecutorTerminalId!.Value)
            .ToHashSet();
        foreach (var terminal in terminals.Values
                     .Where(terminal => terminal.IsEnabled && terminal.EnablePrint)
                     .OrderBy(terminal => terminal.Uid))
        {
            if (boundTerminalIds.Contains(terminal.Uid))
            {
                continue;
            }

            var terminalName = ResolveTerminalName(terminal.TerminalName, mainLang);
            Add(
                findings,
                CodeExecutorWithoutPrinter,
                $"屏幕 {terminalName} 已开启本地打印，但没有绑定本地（USB/蓝牙）打印机。请在打印机设置里给该屏幕绑定一台本地打印机，或关闭该屏幕的本地打印。",
                [new PrintSelfCheckRefDto(RefTerminal, terminal.Uid, terminalName)]);
        }

        // ── #3 RULE_WITHOUT_PRINTER（主打印机 + 其备打均不可用）──────────────────
        bool PrinterUsable(Guid? printerId)
            => printerId is { } uid && printersById.TryGetValue(uid, out var printer) && printer.IsEnabled;

        bool RuleHasUsablePrinter(PrintRule rule)
        {
            if (PrinterUsable(rule.PrinterId))
            {
                return true;
            }

            return rule.PrinterId is { } printerId
                && printersById.TryGetValue(printerId, out var primary)
                && PrinterUsable(primary.FallbackPrinterId);
        }

        foreach (var rule in activeRules)
        {
            if (RuleHasUsablePrinter(rule))
            {
                continue;
            }

            var display = RuleDisplayName(rule, stationNames);
            Add(
                findings,
                CodeRuleWithoutPrinter,
                $"有 1 条打印规则没有可用的打印机：{display}。这些规则命中时不会出单，请给规则选择一台启用的打印机。",
                [new PrintSelfCheckRefDto(RefRule, rule.Uid, display)]);
        }

        // ── #4 TEMPLATE_RENDER_FAIL + 扩展 TEMPLATE_NODE_UNSUPPORTED / FONT_* ────
        var packs = LanguagePacks.Value;
        foreach (var template in activeTemplates)
        {
            var parse = TemplateParser.Parse(template.BodyJson, template.TemplateKind, zhCnLanguageKeys: null);
            var hasUnsupportedNode = parse.Errors.Any(error =>
                error.Reason.StartsWith("TemplateNodeUnsupported", StringComparison.Ordinal)
                || error.Reason.StartsWith("TemplateSchemaVersionUnsupported", StringComparison.Ordinal));
            if (hasUnsupportedNode)
            {
                Add(
                    findings,
                    CodeTemplateNodeUnsupported,
                    $"有 1 个打印模板使用了当前版本不支持的内容：{template.TemplateName}。请改回支持的模板元素。",
                    [TemplateRef(template)]);
            }

            var bindings = PrintSnapshotBuilder.ParseFontBindings(template.FontBindingsJson);
            var renderFailed = !parse.IsValid || parse.Tree is null;
            if (!renderFailed)
            {
                renderFailed = TryRenderTemplate(template, parse.Tree!, bindings, rules, printersById, mainLang, packs) is not null;
            }

            if (renderFailed)
            {
                Add(
                    findings,
                    CodeTemplateRenderFail,
                    $"有 1 个打印模板渲染失败：{template.TemplateName}。打印这些模板会空白或报错，请检查模板内容或重新套用默认模板。",
                    [TemplateRef(template)]);
            }

            // 扩展 FONT_MISSING：显式绑定逐项判可用；无显式绑定按各语言默认绑定判
            var missingFonts = new List<string>();
            if (bindings.Count == 0)
            {
                foreach (var lang in FontCatalog.Langs)
                {
                    var defaultFontId = FontCatalog.DefaultForLang(lang);
                    if (!_fontResolver.IsAvailable(defaultFontId))
                    {
                        missingFonts.Add(defaultFontId);
                    }
                }
            }
            else
            {
                foreach (var pair in bindings)
                {
                    if (string.Equals(pair.Value, FontCatalog.Builtin, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (!_fontResolver.IsAvailable(pair.Value))
                    {
                        missingFonts.Add(pair.Value);
                    }
                }
            }

            if (missingFonts.Count > 0)
            {
                Add(
                    findings,
                    CodeFontMissing,
                    $"有 1 个打印模板使用的字体在本机找不到：{template.TemplateName}。已自动改用备用字体，建议安装字体或改选字体。",
                    [TemplateRef(template)]);
            }

            // 扩展 FONT_LANG_UNSUPPORTED：存量绑定 Langs 不含绑定语言
            var langUnsupported = bindings.Any(pair =>
                !string.Equals(pair.Key, FontCatalog.WildcardLang, StringComparison.Ordinal)
                && FontCatalog.TryGet(pair.Value, out var descriptor)
                && !descriptor.Langs.Contains(pair.Key, StringComparer.Ordinal));
            if (langUnsupported)
            {
                Add(
                    findings,
                    CodeFontLangUnsupported,
                    $"有 1 个打印模板给某种语言绑定了不支持的字体：{template.TemplateName}。该语言可能显示异常，请改选适合该语言的字体。",
                    [TemplateRef(template)]);
            }
        }

        // ── #5 ENCODING_MISMATCH（EscPos + 非 GB 编码 + 绑定规则生效中文）────────────
        var chineseLangs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "zh-CN", "zh-TW" };
        var gbEncodings = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "GB18030", "GBK", "GB2312" };
        foreach (var printer in printers.Where(printer =>
            printer.IsEnabled
            && IsEscPos(printer.RenderMode)
            && !gbEncodings.Contains(printer.Encoding ?? string.Empty)))
        {
            var boundToChineseRule = activeRules.Any(rule =>
                rule.PrinterId == printer.Uid
                && chineseLangs.Contains(EffectivePrimaryLang(rule, mainLang)));
            if (boundToChineseRule)
            {
                Add(
                    findings,
                    CodeEncodingMismatch,
                    $"有 1 台打印机设置了不支持中文的编码：{printer.PrinterName}。用该模式打印中文会乱码，请把编码改成 GB18030 或改用图片模式。",
                    [PrinterRef(printer)]);
            }
        }

        // ── #6 QUEUE_BACKLOG（启用打印机 Pending > 阈值）────────────────────────
        foreach (var printer in printers.Where(printer => printer.IsEnabled))
        {
            if (pendingByPrinter.TryGetValue(printer.Uid, out var pending) && pending > _queueBacklogThreshold)
            {
                Add(
                    findings,
                    CodeQueueBacklog,
                    $"有 1 台打印机的待打印任务积压超过 {_queueBacklogThreshold} 条：{printer.PrinterName}。单据会延迟打印，请检查打印机是否卡纸或缺纸。",
                    [PrinterRef(printer)]);
            }
        }

        // ── #7 DEAD_LETTER（>0）─────────────────────────────────────────────────
        if (deadLetterCount > 0)
        {
            var names = string.Join(", ", recentDeadLetterIds);
            Add(
                findings,
                CodeDeadLetter,
                $"有 {deadLetterCount} 条打印任务已彻底失败，需要人工处理：{names}。请在打印记录里补打或关闭它们。",
                recentDeadLetterIds.Select(jobId => new PrintSelfCheckRefDto(RefJob, jobId, null)).ToList());
        }

        // ── 扩展 RULE_WITHOUT_TEMPLATE ─────────────────────────────────────────
        foreach (var rule in activeRules)
        {
            if (rule.TemplateId is { } templateId && templatesById.ContainsKey(templateId))
            {
                continue;
            }

            var display = RuleDisplayName(rule, stationNames);
            Add(
                findings,
                CodeRuleWithoutTemplate,
                $"有 1 条打印规则没有选择模板：{display}。这些规则命中时不会出单，请给规则选择模板。",
                [new PrintSelfCheckRefDto(RefRule, rule.Uid, display)]);
        }

        // ── 扩展 RENDER_MODE_DOWNGRADED（EscPos 但近 24h 被强制 Image）────────────
        foreach (var printer in printers.Where(printer =>
            printer.IsEnabled
            && IsEscPos(printer.RenderMode)
            && downgradedPrinterIds.Contains(printer.Uid)))
        {
            Add(
                findings,
                CodeRenderModeDowngraded,
                $"有 1 台打印机的图片模式与设置不一致：{printer.PrinterName}。当前按图片模式出单，如不需要可在打印机设置里改回。",
                [PrinterRef(printer)]);
        }

        // ── 扩展 SECONDARY_LANG_MISSING（近 24h ContentSnapshot 含 SecondaryMissing）─
        if (secondaryMissingCount > 0)
        {
            Add(
                findings,
                CodeSecondaryLangMissing,
                $"近 24 小时有 {secondaryMissingCount} 张单据缺少第二语言译文。已自动不打印第二行，不影响出单。",
                []);
        }

        // ── 组装：按 Code 分桶（每个 Code 1 条 ByCode + ≤50 条 Items）────────────
        var items = new List<PrintSelfCheckItemDto>();
        var byCode = new List<PrintSelfCheckCodeCountDto>();
        var errors = 0;
        var warnings = 0;
        var infos = 0;

        foreach (var group in findings
                     .GroupBy(finding => finding.Code)
                     .OrderBy(group => CodeOrder.TryGetValue(group.Key, out var order) ? order : int.MaxValue))
        {
            var code = group.Key;
            var level = CodeLevel.TryGetValue(code, out var knownLevel) ? knownLevel : LevelError;
            var total = group.Count();
            byCode.Add(new PrintSelfCheckCodeCountDto(code, level, total));

            switch (level)
            {
                case LevelError:
                    errors += total;
                    break;
                case LevelWarn:
                    warnings += total;
                    break;
                default:
                    infos += total;
                    break;
            }

            var truncated = total > MaxItemsPerCode;
            var emitted = 0;
            foreach (var finding in group)
            {
                if (emitted >= MaxItemsPerCode)
                {
                    break;
                }

                emitted++;
                var message = truncated
                    ? $"{finding.Message}（共 {total} 条，已显示前 {MaxItemsPerCode} 条）"
                    : finding.Message;
                items.Add(new PrintSelfCheckItemDto(code, level, CategoryPrinting, message, finding.Refs, total, truncated));
            }
        }

        var durationMs = (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
        return new PrintSelfCheckResponse(
            checkedAt,
            durationMs,
            new PrintSelfCheckScaleDto(printers.Count, rules.Count, templates.Count, pendingTotal, deadLetterCount),
            new PrintSelfCheckSummaryDto(errors, warnings, infos, byCode),
            items);
    }

    /// <summary>
    /// 检查项 → 统一健康检查 <c>Action</c> 值（设计 §8.5 / 附录 A 闭集：<c>Print.Printer / Print.Rule / Print.Template / Print.Jobs</c>）。
    /// 供卡 7 的 <c>HealthSelfCheckAggregator</c> 接入时直接映射。
    /// </summary>
    /// <param name="code">检查项 Code。</param>
    /// <returns>Action 值；未知 Code 返回 <see langword="null"/>。</returns>
    public static string? ActionForCode(string code) => code switch
    {
        CodePrinterUnreachable or CodePrinterNoExecutor or CodeExecutorWithoutPrinter
            or CodeEncodingMismatch or CodeRenderModeDowngraded => "Print.Printer",
        CodeRuleWithoutPrinter or CodeRuleWithoutTemplate => "Print.Rule",
        CodeTemplateRenderFail or CodeTemplateNodeUnsupported or CodeFontMissing or CodeFontLangUnsupported => "Print.Template",
        CodeQueueBacklog or CodeDeadLetter or CodeSecondaryLangMissing => "Print.Jobs",
        _ => null,
    };

    // ── 模板样例渲染（纯内存、不写盘、不发送、不建 PrintJob）──────────────────

    /// <summary>
    /// G1 构建门禁（设计 §9.1 ②）：以「<c>Single</c> × 默认字体 × 指定纸宽」对单个模板做样例渲染（纯内存、无 DB / 无写副作用）。
    /// 供 <c>SelfCheckGateTests</c> 对 3 个种子模板 × 58/76/80 做汇总断言（0 异常 0 溢出）。
    /// </summary>
    /// <param name="template">模板（<c>BodyJson</c> / <c>TemplateKind</c> / <c>TasteLayout</c> / <c>LangMode</c> / <c>DualLayout</c> / <c>FontBindingsJson</c>）。</param>
    /// <param name="paperWidth">纸宽（<c>Mm58</c> / <c>Mm76</c> / <c>Mm80</c>）。</param>
    /// <returns><see langword="null"/> = 渲染成功且无溢出；否则返回失败原因（<c>InvalidTemplate</c> / <c>Exception</c> / <c>Overflow</c> / <c>NoRows</c> / <c>EmptyBitmap</c>）。</returns>
    public string? RenderTemplateSample(PrintTemplate template, string paperWidth)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentException.ThrowIfNullOrWhiteSpace(paperWidth);

        var parse = TemplateParser.Parse(template.BodyJson, template.TemplateKind, zhCnLanguageKeys: null);
        if (!parse.IsValid || parse.Tree is null)
        {
            return "InvalidTemplate";
        }

        var bindings = PrintSnapshotBuilder.ParseFontBindings(template.FontBindingsJson);
        return TryRenderTemplate(
            template,
            parse.Tree,
            bindings,
            [],
            new Dictionary<Guid, PrinterConfig>(),
            FontCatalog.LangZhCn,
            LanguagePacks.Value,
            paperWidth);
    }

    private string? TryRenderTemplate(
        PrintTemplate template,
        TemplateTree tree,
        IReadOnlyDictionary<string, string> bindings,
        IReadOnlyList<PrintRule> rules,
        IReadOnlyDictionary<Guid, PrinterConfig> printersById,
        string mainLang,
        LayoutLanguagePacks packs,
        string? paperWidthOverride = null)
    {
        try
        {
            var kind = TemplateVocabulary.TryParseTemplateKind(template.TemplateKind, out var parsedKind)
                ? parsedKind
                : TemplateKind.ItemSlip;
            var tasteLayout = TemplateVocabulary.TryParseTasteLayout(template.TasteLayout, out var parsedTaste)
                ? parsedTaste
                : TemplateTasteLayout.OwnLine;
            var langMode = TemplateVocabulary.TryParseLangMode(template.LangMode, out var parsedMode)
                ? parsedMode
                : TemplateLangMode.Single;
            var dualLayout = TemplateVocabulary.TryParseDualLayout(template.DualLayout, out var parsedDual)
                ? parsedDual
                : TemplateDualLayout.SecondLine;

            var primaryLang = NormalizeLang(mainLang) ?? FontCatalog.LangZhCn;
            var referencingRule = rules.FirstOrDefault(rule => rule.TemplateId == template.Uid && rule.IsEnabled);
            string? secondaryLang = null;
            if (langMode == TemplateLangMode.Dual)
            {
                secondaryLang = referencingRule?.SecondaryLang;
                if (string.IsNullOrWhiteSpace(secondaryLang)
                    || string.Equals(secondaryLang, primaryLang, StringComparison.Ordinal))
                {
                    secondaryLang = string.Equals(primaryLang, FontCatalog.LangZhCn, StringComparison.Ordinal)
                        ? FontCatalog.LangZhTw
                        : FontCatalog.LangZhCn;
                }
            }

            var paperWidth = paperWidthOverride ?? ResolvePaperWidth(referencingRule, printersById);
            var document = BuildSampleDocument(
                tree,
                kind,
                tasteLayout,
                langMode,
                dualLayout,
                primaryLang,
                secondaryLang,
                bindings,
                paperWidth,
                packs);

            var engine = new LayoutEngine(new TextWidthMeasurer(_fontResolver), _fontResolver);
            var page = engine.Layout(document);
            if (page.Rows.Count == 0 || page.HeightDots <= 0)
            {
                return "NoRows";
            }

            foreach (var row in page.Rows)
            {
                foreach (var run in row.Runs)
                {
                    if (run.X + run.Width > page.WidthDots + 1m)
                    {
                        return "Overflow";
                    }
                }
            }

            var renderer = new BitmapRenderer(_fontResolver);
            var bitmap = renderer.Render(page);
            return bitmap.Data.Length == 0 ? "EmptyBitmap" : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogDebug(exception, "打印模板自检渲染失败：{TemplateName}", template.TemplateName);
            return "Exception";
        }
    }

    private static LayoutDocument BuildSampleDocument(
        TemplateTree tree,
        TemplateKind kind,
        TemplateTasteLayout tasteLayout,
        TemplateLangMode langMode,
        TemplateDualLayout dualLayout,
        string primaryLang,
        string? secondaryLang,
        IReadOnlyDictionary<string, string> bindings,
        string paperWidth,
        LayoutLanguagePacks packs)
    {
        var tableNo = LayoutLocalizedText.Plain("思乐vip19");
        var item1 = new LayoutItem
        {
            DetailId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            LineNo = 1,
            DishName = LayoutLocalizedText.Plain("黑胡椒牛肉粒"),
            Taste = LayoutLocalizedText.Plain("加一点辣椒炒"),
            Qty = 1m,
            Unit = "份",
            TableNo = tableNo,
        };
        var item2 = new LayoutItem
        {
            DetailId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            LineNo = 2,
            DishName = LayoutLocalizedText.Plain("宫保鸡丁"),
            Taste = LayoutLocalizedText.Plain("少辣"),
            Qty = 2m,
            Unit = "份",
            TableNo = tableNo,
        };
        var item3 = new LayoutItem
        {
            DetailId = Guid.Parse("33333333-3333-3333-3333-333333333333"),
            LineNo = 3,
            DishName = LayoutLocalizedText.Plain("鲜麻青椒牛油锅底附毛肚鸭肠黄喉"),
            Qty = 1m,
            Unit = "份",
            TableNo = tableNo,
        };

        var items = kind == TemplateKind.ItemSlip ? new List<LayoutItem> { item1 } : new List<LayoutItem> { item1, item2, item3 };
        var totals = kind switch
        {
            TemplateKind.ItemSummary => new LayoutTotals(ItemCount: 1, TotalQty: 4m),
            TemplateKind.ItemSlip => new LayoutTotals(ItemCount: 1, TotalQty: 1m),
            _ => new LayoutTotals(ItemCount: 3, TotalQty: 4m),
        };

        return new LayoutDocument
        {
            Template = tree,
            TemplateKind = kind,
            TasteLayout = tasteLayout,
            LangMode = langMode,
            EffectivePrimaryLang = primaryLang,
            SecondaryLang = secondaryLang,
            DualLayout = dualLayout,
            FontBindings = bindings,
            PaperWidth = paperWidth,
            RenderMode = PrintRenderMode.Image,
            StoreMainLang = primaryLang,
            StoreDefaultLang = primaryLang,
            LanguagePacks = packs,
            Meta = new LayoutMeta
            {
                StoreName = "测试门店",
                StationName = LayoutLocalizedText.Plain("热菜"),
                Stage = "Cook",
                TableNo = tableNo,
                PosOrderNo = "20261226001",
                OrderSeq = 1,
                OperatorName = "张师傅",
                OrderCreateTime = SampleTime,
                PrintTime = SampleTime,
                PrintIndex = 1,
            },
            Items = items,
            Totals = totals,
        };
    }

    private static string ResolvePaperWidth(PrintRule? rule, IReadOnlyDictionary<Guid, PrinterConfig> printersById)
    {
        if (rule?.PrinterId is { } printerId
            && printersById.TryGetValue(printerId, out var printer)
            && PrintPaperWidth.IsAllowed(printer.PaperWidth))
        {
            return printer.PaperWidth;
        }

        return PrintPaperWidth.Mm58;
    }

    // ── 文案 / 判定小工具 ─────────────────────────────────────────────────────

    private static void Add(List<Finding> findings, string code, string message, IReadOnlyList<PrintSelfCheckRefDto> refs)
        => findings.Add(new Finding(code, message, refs));

    private static PrintSelfCheckRefDto PrinterRef(PrinterConfig printer)
        => new(RefPrinter, printer.Uid, printer.PrinterName);

    private static PrintSelfCheckRefDto TemplateRef(PrintTemplate template)
        => new(RefTemplate, template.Uid, template.TemplateName);

    private static bool IsNetwork(string? connectionType)
        => string.Equals(connectionType?.Trim(), "Network", StringComparison.OrdinalIgnoreCase);

    private static bool IsEscPos(string? renderMode)
        => string.Equals(renderMode?.Trim(), "EscPos", StringComparison.OrdinalIgnoreCase);

    private static string EffectivePrimaryLang(PrintRule rule, string storeMainLang)
    {
        var primary = string.IsNullOrWhiteSpace(rule.PrimaryLang) ? storeMainLang : rule.PrimaryLang.Trim();
        return string.IsNullOrWhiteSpace(primary) ? FontCatalog.LangZhCn : primary;
    }

    private static string? NormalizeLang(string? lang)
        => string.IsNullOrWhiteSpace(lang) ? null : lang.Trim();

    /// <summary>终端显示名：<c>TerminalName</c> 为多语 JSON 时按门店主语言 → zh-CN → 任一语言取值；纯文本原样返回。</summary>
    private static string ResolveTerminalName(string? raw, string mainLang)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var trimmed = raw.Trim();
        if (!trimmed.StartsWith('{'))
        {
            return trimmed;
        }

        try
        {
            var node = JsonNode.Parse(trimmed) as JsonObject;
            if (node is null)
            {
                return trimmed;
            }

            foreach (var lang in new[] { mainLang, FontCatalog.LangZhCn })
            {
                if (node.TryGetPropertyValue(lang, out var value) && value is JsonValue plain && plain.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }

            foreach (var pair in node)
            {
                if (pair.Value is JsonValue plain && plain.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }
        }
        catch (JsonException)
        {
            // 非合法 JSON：按原始文本展示
        }

        return trimmed;
    }

    private static string RuleDisplayName(PrintRule rule, IReadOnlyDictionary<Guid, string> stationNames)
    {
        var station = stationNames.TryGetValue(rule.StationId, out var name) && !string.IsNullOrWhiteSpace(name)
            ? name
            : rule.StationId.ToString("N");
        return $"{station}({StageDisplayName(rule.Stage)})";
    }

    private static string StageDisplayName(string? stage) => stage switch
    {
        "Prep" => "切配",
        "Cook" => "制作",
        "Expo" => "传菜",
        "*" => "全部工序",
        _ => string.IsNullOrWhiteSpace(stage) ? "未知工序" : stage!,
    };

    private static int ResolvePositiveInt(IConfiguration configuration, string key, int defaultValue)
        => int.TryParse(configuration[key], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : defaultValue;

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
        => new(value.Ticks - (value.Ticks % TimeSpan.TicksPerSecond), value.Offset);

    // ── 语言包（渲染样例文本用；缺/坏不抛，回退 key 原文）──────────────────────

    private static LayoutLanguagePacks LoadLanguagePacks()
    {
        var directory = FindLanguageDirectory();
        if (directory is null)
        {
            return LayoutLanguagePacks.Empty;
        }

        var packs = LayoutLanguagePacks.Empty;
        foreach (var lang in FontCatalog.Langs)
        {
            var path = Path.Combine(directory, lang + ".json");
            try
            {
                if (File.Exists(path))
                {
                    packs = packs.With(LayoutLanguagePacks.FromJson(lang, File.ReadAllText(path)));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
            {
                // 语言包缺失/损坏：渲染回退 key 原文，自检不因此失败
            }
        }

        return packs;
    }

    private static string? FindLanguageDirectory()
    {
        var probe = AppContext.BaseDirectory;
        for (var depth = 0; depth < 8 && !string.IsNullOrEmpty(probe); depth++)
        {
            var direct = Path.Combine(probe, "lang");
            if (File.Exists(Path.Combine(direct, "zh-CN.json")))
            {
                return direct;
            }

            var docs = Path.Combine(probe, "docs", "Design", "lang");
            if (File.Exists(Path.Combine(docs, "zh-CN.json")))
            {
                return docs;
            }

            probe = Path.GetDirectoryName(probe.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }

        return null;
    }

    private sealed record Finding(string Code, string Message, IReadOnlyList<PrintSelfCheckRefDto> Refs);
}
