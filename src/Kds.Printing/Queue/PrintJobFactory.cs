namespace Kds.Printing.Queue;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kds.Core.Domain.Enums;
using Kds.Core.Engine;
using Kds.Core.Ports;
using Kds.Printing.Fonts;
using Kds.Printing.Layout;
using Kds.Printing.Rendering;
using Kds.Printing.Rules;
using Kds.Printing.Snapshot;
using Kds.Printing.Templates;

/// <summary>
/// <c>PrintJob.Status</c> 值（设计 §8.1 状态机：<c>Pending → Printing → Success | Failed →(退避到期) Pending | DeadLetter</c>；
/// <c>Undo/Void/清空队列 → Cancelled</c>）。
/// </summary>
public static class PrintJobStatuses
{
    /// <summary>待执行（入队初始态；退避到期 / 备打切换后回到该态）。</summary>
    public const string Pending = "Pending";

    /// <summary>已领取执行中（<c>LeaseUntil = now + 120s</c>；租约过期由 sweep 回收）。</summary>
    public const string Printing = "Printing";

    /// <summary>执行失败（可退避重试 / 备打切换；作废口径里与 <c>Pending</c> 同视为「未打印」）。</summary>
    public const string Failed = "Failed";

    /// <summary>已作废（撤销划单 / 退菜 / 清空队列）。</summary>
    public const string Cancelled = "Cancelled";

    /// <summary>已成功（作废口径下不再动）。</summary>
    public const string Success = "Success";

    /// <summary>死信（<c>RetryCount</c> 达到上限 5，不再重试；人工处置，不自动清理）。</summary>
    public const string DeadLetter = "DeadLetter";
}

/// <summary>任务级 <c>PrintJob.ErrorCode</c>（§9.8 独立域，只增不改）。</summary>
public static class PrintJobErrorCodes
{
    /// <summary>源动作撤销（<c>StageUndo</c> / <c>Item.Void</c> 使未打印任务作废）。</summary>
    public const string SourceRevoked = "SOURCE_REVOKED";

    /// <summary>清空队列：<c>CreatedAt &lt; QueueClearedAt</c> 的 <c>Pending</c> 在 claim 时就地作废。</summary>
    public const string QueueCleared = "QUEUE_CLEARED";

    /// <summary>租约过期（<c>Printing</c> 且 <c>LeaseUntil &lt; now</c> 被 sweep 回收）。</summary>
    public const string LeaseExpired = "LEASE_EXPIRED";

    /// <summary>打印机不可用（配置缺失 / 停用 / 软删 / MasterDirect 不支持的连接类型）。</summary>
    public const string PrinterUnavailable = "PRINTER_UNAVAILABLE";

    /// <summary>打印机离线（TCP 连接失败 / 连接超时）。</summary>
    public const string PrinterOffline = "PRINTER_OFFLINE";

    /// <summary>缺纸（终端回执白名单值）。</summary>
    public const string PaperOut = "PAPER_OUT";

    /// <summary>开盖（终端回执白名单值）。</summary>
    public const string CoverOpen = "COVER_OPEN";

    /// <summary>打印机忙（终端回执白名单值）。</summary>
    public const string Busy = "BUSY";

    /// <summary>写入超时（单块 5s / 整单 30s）。</summary>
    public const string WriteTimeout = "WRITE_TIMEOUT";

    /// <summary>IO 错误（socket / 写入异常）。</summary>
    public const string IoError = "IO_ERROR";

    /// <summary>未知错误（兜底；含渲染异常等 MasterDirect 内部失败）。</summary>
    public const string Unknown = "UNKNOWN";
}

/// <summary>聚合拆单的幂等键口径（设计 §9.2，≤160 字符）。</summary>
public static class PrintIdempotencyKeys
{
    /// <summary><c>ItemSlip</c>（单条明细）：<c>IS:{DetailId:N}:{Stage}:{Trigger}</c>。</summary>
    /// <param name="detailId">明细主键。</param>
    /// <param name="stageToken">阶段令牌（<c>Prep</c> / <c>Cook</c> / <c>Expo</c> / <c>*</c>）。</param>
    /// <param name="trigger">触发点。</param>
    public static string ForItemSlip(Guid detailId, string stageToken, string trigger)
        => $"IS:{detailId:N}:{stageToken}:{trigger}";

    /// <summary><c>ItemSummary</c>（按品项聚合）：<c>IM:{sha1hex16(MergeKey)}:{Stage}:{Trigger}</c>。</summary>
    /// <param name="mergeKey">归集键（<c>MergeKeyBuilder.Build</c> 结果）。</param>
    /// <param name="stageToken">阶段令牌。</param>
    /// <param name="trigger">触发点。</param>
    public static string ForItemSummary(string mergeKey, string stageToken, string trigger)
        => $"IM:{MergeKeyHash(mergeKey)}:{stageToken}:{trigger}";

    /// <summary><c>OrderSummary</c>（整桌聚合）：<c>OS:{OrderId:N}:{Stage}:{Trigger}</c>。</summary>
    /// <param name="orderId">订单主键。</param>
    /// <param name="stageToken">阶段令牌。</param>
    /// <param name="trigger">触发点。</param>
    public static string ForOrderSummary(Guid orderId, string stageToken, string trigger)
        => $"OS:{orderId:N}:{stageToken}:{trigger}";

    /// <summary><c>sha1hex16</c>：<c>MergeKey</c> 的 SHA-1 十六进制小写前 16 字符。</summary>
    /// <param name="mergeKey">归集键。</param>
    public static string MergeKeyHash(string mergeKey)
    {
        ArgumentNullException.ThrowIfNull(mergeKey);
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes(mergeKey));
        return Convert.ToHexStringLower(hash)[..16];
    }
}

/// <summary>待 INSERT 的 <c>PrintJob</c> 行（幂等键 + 快照 + 渲染模式裁决的落库载体）。</summary>
public sealed record PrintJobDraft
{
    /// <summary>任务主键（每次生成新值；重复键由 <c>UX_PrintJob_Idempotency</c> 拦下）。</summary>
    public required Guid Uid { get; init; }

    /// <summary>门店标识。</summary>
    public required string StoreId { get; init; }

    /// <summary>明细主键（<c>ItemSlip</c> 为该明细；聚合场景为首条明细）。</summary>
    public Guid? DetailId { get; init; }

    /// <summary>订单主键。</summary>
    public Guid? OrderId { get; init; }

    /// <summary>命中规则的档口（路由目标）。</summary>
    public Guid? StationId { get; init; }

    /// <summary>阶段（二态门店 <c>*</c> → <see langword="null"/>；幂等键里仍是 <c>*</c>）。</summary>
    public Stage? Stage { get; init; }

    /// <summary>触发点。</summary>
    public required string Trigger { get; init; }

    /// <summary>路由目标打印机。</summary>
    public required Guid PrinterId { get; init; }

    /// <summary>队列归属：打印机执行通道（空 = MasterDirect，由 <c>PrintDispatcher</c> 领取）。</summary>
    public Guid? ExecutorTerminalId { get; init; }

    /// <summary>模板主键。</summary>
    public Guid? TemplateId { get; init; }

    /// <summary>模板版本（快照溯源）。</summary>
    public int? TemplateVersion { get; init; }

    /// <summary>生效渲染模式（<c>Image</c> / <c>EscPos</c>）。</summary>
    public required string RenderMode { get; init; }

    /// <summary>裁决原因（<c>Printer</c> / <c>ForcedByFont</c> / …）。</summary>
    public required string RenderModeSource { get; init; }

    /// <summary><c>ContentSnapshot</c> JSON（§9.3）。</summary>
    public required string ContentSnapshot { get; init; }

    /// <summary>打印序号（自动任务恒 1；补打 <c>MAX+1</c> 在补打卡）。</summary>
    public int PrintIndex { get; init; } = 1;

    /// <summary>幂等键（§9.2）。</summary>
    public required string IdempotencyKey { get; init; }

    /// <summary>初始状态（恒 <c>Pending</c>）。</summary>
    public string Status { get; init; } = PrintJobStatuses.Pending;

    /// <summary>优先级（按触发点写死，§8.1）。</summary>
    public required int Priority { get; init; }

    /// <summary>桌台主键（聚合明细同台时取该台，跨台为空）。</summary>
    public Guid? TableId { get; init; }

    /// <summary>桌台号快照（打印记录按桌台查；主语言文本）。</summary>
    public string? TableCodeSnapshot { get; init; }

    /// <summary>品项名快照（打印记录按品项查；整单多品项时为空）。</summary>
    public string? ItemNameSnapshot { get; init; }

    /// <summary>任务创建时刻（秒级）。</summary>
    public required DateTimeOffset CreatedAt { get; init; }
}

/// <summary>
/// 作废筛选（<c>Kind=Cancel</c> hint → 把该明细未打印的任务置 <c>Cancelled</c> + <c>SOURCE_REVOKED</c>）。
/// <para>
/// 匹配口径：<c>StoreId</c> + <c>DetailId</c> + 状态 ∈ {<c>Pending</c>, <c>Failed</c>}；
/// <see cref="AnyStage"/> 为 <see langword="true"/>（hint.Stage=<c>*</c>）不限阶段，否则只作废 <see cref="Stage"/> 阶段。
/// 已 <c>Success</c> 的任务不动（§9.1 / B17）。
/// </para>
/// </summary>
public sealed record PrintJobCancel
{
    /// <summary>门店标识。</summary>
    public required string StoreId { get; init; }

    /// <summary>被撤销的明细行。</summary>
    public required Guid DetailId { get; init; }

    /// <summary>限定阶段（<see cref="AnyStage"/> 为 <see langword="false"/> 时必填；<c>*</c> 二态为 <see langword="null"/>）。</summary>
    public Stage? Stage { get; init; }

    /// <summary>不限阶段（hint.Stage=<c>*</c>：二态门店通配，或退菜整行作废）。</summary>
    public bool AnyStage { get; init; }
}

/// <summary>任务生成结果：待 INSERT 的任务 + 待作废的筛选（顺序稳定）。</summary>
/// <param name="Jobs">待 INSERT 的 <c>PrintJob</c> 行（幂等键已去重）。</param>
/// <param name="Cancels">待执行的作废筛选（<c>Pending</c>/<c>Failed</c> → <c>Cancelled</c>）。</param>
public sealed record PrintJobPlan(IReadOnlyList<PrintJobDraft> Jobs, IReadOnlyList<PrintJobCancel> Cancels);

/// <summary>
/// 打印任务工厂（设计 §9.1–§9.3 / §7.2 / §6.4）：路由 → 拆单/聚合 → 裁剪快照 → RenderMode 裁决 → 幂等键。
/// <para>
/// <b>纯内存</b>：输入是一次批量读的 <see cref="SnapshotRows"/> + hint 集合，输出是 <see cref="PrintJobPlan"/>；
/// 不查库、不渲染、不发网络（INSERT / 作废 UPDATE 由 <c>IPrintTaskSink</c> 实现在同一写事务内完成）。
/// </para>
/// </summary>
public sealed class PrintJobFactory
{
    private const string TriggerOnStageComplete = "OnStageComplete";
    private const string TriggerOnOrderDone = "OnOrderDone";
    private const string TriggerOnItemCancel = "OnItemCancel";
    private const string TriggerOnRemind = "OnRemind";
    private const string TriggerNone = "None";
    private const string TriggerOnStageEnter = "OnStageEnter";
    private const string TriggerTest = "Test";

    private const int PriorityOnItemCancel = 100;
    private const int PriorityOnStageComplete = 80;
    private const int PriorityOnRemind = 60;
    private const int PriorityOnStageEnter = 50;
    private const int PriorityOnOrderDone = 40;
    private const int PriorityTest = 10;

    private const int TableCodeMaxLength = 64;
    private const int ItemNameMaxLength = 200;

    private static readonly string[] KnownNodeTypeNames = Enum.GetNames<TemplateNodeType>();

    private readonly PrintSnapshotBuilder _snapshotBuilder;

    /// <summary>构造任务工厂。</summary>
    /// <param name="snapshotBuilder">快照裁剪器。</param>
    public PrintJobFactory(PrintSnapshotBuilder snapshotBuilder)
    {
        _snapshotBuilder = snapshotBuilder ?? throw new ArgumentNullException(nameof(snapshotBuilder));
    }

    /// <summary>
    /// 由 hint 集合生成任务计划（设计 §9.1 触发点表）：
    /// <list type="bullet">
    /// <item><c>Kind=Print</c>：<c>(档口, 阶段, 触发点)</c> 命中启用的 <c>PrintRule</c> → 模板按类型拆单/聚合 → 快照 → 裁决 → 草稿。</item>
    /// <item><c>Kind=Cancel</c>：产出作废筛选（不作废已 <c>Success</c> 的任务）。</item>
    /// <item>无规则 / <c>Trigger=None</c> / 规则或模板或打印机缺失 / 明细缺失：静默跳过（B21 / C10）。</item>
    /// </list>
    /// </summary>
    /// <param name="rows">一次批量读的库行。</param>
    /// <param name="hints">本批 hint（顺序敏感：同一聚合键按首条 hint 的规则路由）。</param>
    /// <param name="now">Master 时钟当前时刻（快照 <c>PrintTime</c> / 行 <c>CreatedAt</c>，截断到秒）。</param>
    public PrintJobPlan Plan(SnapshotRows rows, IReadOnlyList<PrintTaskHint> hints, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(hints);

        var store = rows.Store;
        if (store is null || string.IsNullOrWhiteSpace(store.StoreId))
            return new PrintJobPlan([], []);

        var storeId = store.StoreId;
        var mainLang = string.IsNullOrWhiteSpace(store.MainLang) ? FontCatalog.LangZhCn : store.MainLang!.Trim();

        var cancels = new List<PrintJobCancel>();
        var cancelSeen = new HashSet<string>(StringComparer.Ordinal);
        var groups = new List<SeedGroup>();
        var groupByKey = new Dictionary<string, SeedGroup>(StringComparer.Ordinal);

        foreach (var hint in hints)
        {
            if (hint is null)
                continue;

            if (hint.Kind == PrintHintKind.Cancel)
            {
                AddCancel(cancels, cancelSeen, hint, storeId);
                continue;
            }

            if (hint.OrderId == Guid.Empty || string.IsNullOrWhiteSpace(hint.Trigger))
                continue;

            if (!TryParseStageToken(hint.Stage, out var stage, out var stageToken))
                continue;

            var rule = MatchRule(rows, hint, stage);
            if (rule is null)
                continue;

            var template = rows.Templates.FirstOrDefault(t =>
                !SnapshotRowValues.BoolOrFalse(t.IsDeleted)
                && SnapshotRowValues.GuidOrNull(t.Uid) == SnapshotRowValues.GuidOrNull(rule.TemplateId));
            if (template is null)
                continue;

            if (!TemplateVocabulary.TryParseTemplateKind(template.TemplateKind, out var kind))
                continue;

            var printer = ResolvePrinter(rows, rule);
            if (printer is null)
                continue;

            // 聚合种子：三类模板都需要明细行（OrderSummary 的 OnOrderDone 例外：取整单全部明细）。
            SnapshotOrderDetailRow? detail = null;
            if (hint.DetailId is not null && hint.DetailId != Guid.Empty)
            {
                detail = rows.Details.FirstOrDefault(d =>
                    !SnapshotRowValues.BoolOrFalse(d.IsDeleted)
                    && SnapshotRowValues.GuidOrNull(d.DetailId) == hint.DetailId);
                if (detail is null)
                    continue;
            }
            else if (!(kind == TemplateKind.OrderSummary && IsWholeOrder(trigger: hint.Trigger)))
            {
                continue;
            }

            var key = kind switch
            {
                TemplateKind.ItemSlip => PrintIdempotencyKeys.ForItemSlip(hint.DetailId!.Value, stageToken, hint.Trigger),
                TemplateKind.ItemSummary => PrintIdempotencyKeys.ForItemSummary(BuildMergeKey(rows, detail!, hint, mainLang).Value, stageToken, hint.Trigger),
                _ => PrintIdempotencyKeys.ForOrderSummary(hint.OrderId, stageToken, hint.Trigger),
            };

            if (!groupByKey.TryGetValue(key, out var group))
            {
                group = new SeedGroup
                {
                    Key = key,
                    Kind = kind,
                    Rule = rule,
                    Template = template,
                    Printer = printer,
                    Stage = stage,
                    StageToken = stageToken,
                    Trigger = hint.Trigger,
                    FirstHint = hint,
                };
                groupByKey[key] = group;
                groups.Add(group);
            }

            group.Hints.Add(hint);
        }

        var jobs = new List<PrintJobDraft>(groups.Count);
        foreach (var group in groups)
        {
            var draft = BuildDraft(rows, store, mainLang, group, now);
            if (draft is not null)
                jobs.Add(draft);
        }

        return new PrintJobPlan(jobs, cancels);
    }

    private static void AddCancel(
        List<PrintJobCancel> cancels,
        HashSet<string> seen,
        PrintTaskHint hint,
        string storeId)
    {
        if (hint.DetailId is null || hint.DetailId == Guid.Empty)
            return;

        var anyStage = string.Equals(hint.Stage, PrintRuleStage.All, StringComparison.Ordinal);
        Stage? stage = null;
        if (!anyStage)
        {
            if (!TryParseStageToken(hint.Stage, out var parsed, out _) || parsed is null)
                return;
            stage = parsed;
        }

        var dedupe = $"{hint.DetailId.Value:N}|{(anyStage ? "*" : stage?.ToString() ?? string.Empty)}";
        if (!seen.Add(dedupe))
            return;

        cancels.Add(new PrintJobCancel
        {
            StoreId = storeId,
            DetailId = hint.DetailId.Value,
            Stage = stage,
            AnyStage = anyStage,
        });
    }

    private PrintJobDraft? BuildDraft(
        SnapshotRows rows,
        SnapshotStoreRow store,
        string mainLang,
        SeedGroup group,
        DateTimeOffset now)
    {
        var firstHint = group.FirstHint;
        var orderId = firstHint.OrderId;
        var order = rows.Orders.FirstOrDefault(o => SnapshotRowValues.GuidOrNull(o.OrderId) == orderId);
        if (order is null)
            return null;

        var details = SelectDetails(rows, group, orderId, out var qtyByDetail);
        if (details.Count == 0)
            return null;

        var crops = new List<PrintSnapshotItemCrop>(details.Count);
        foreach (var detail in details)
            crops.Add(new PrintSnapshotItemCrop { Detail = detail, Qty = QtyOf(detail, qtyByDetail) });

        var totalQty = crops.Sum(static c => c.Qty);
        var itemCount = group.Kind switch
        {
            TemplateKind.OrderSummary => crops.Count,
            _ => 1,
        };

        var stationId = SnapshotRowValues.GuidOrEmpty(group.Rule.StationId);
        var snapshot = _snapshotBuilder.Build(new PrintSnapshotCrop
        {
            Kind = group.Kind,
            Template = group.Template,
            Rule = group.Rule,
            Printer = group.Printer,
            Store = store,
            Order = order,
            StationId = stationId,
            Stage = group.StageToken,
            OperatorName = firstHint.OperatorName ?? string.Empty,
            PrintTime = now,
            PrintIndex = 1,
            Items = crops,
            ItemCount = itemCount,
            TotalQty = totalQty,
            Rows = rows,
        });

        snapshot = ApplyRenderMode(snapshot, group.Printer);

        var json = ContentSnapshotJson.Serialize(snapshot);
        var primaryLang = snapshot.Lang.Primary;
        var defaultLang = string.IsNullOrWhiteSpace(store.DefaultLang) ? mainLang : store.DefaultLang!.Trim();

        // 明细主键（PRD 07 §9.20：OrderSummary 记录首条或为空；本卡聚合单为空，单明细单落该明细）
        Guid? detailId = group.Kind == TemplateKind.OrderSummary ? null : SnapshotRowValues.GuidOrNull(crops[0].Detail.DetailId);

        var tableId = ResolveSingle(crops.Select(c => SnapshotRowValues.GuidOrNull(c.Detail.TableId)));
        var tableCode = Truncate(
            LayoutLocalizedText.From(snapshot.Meta.TableNo).ResolvePrimary(primaryLang, mainLang, defaultLang),
            TableCodeMaxLength);
        var itemName = ResolveItemNameSnapshot(crops, primaryLang, mainLang, defaultLang);

        return new PrintJobDraft
        {
            Uid = Guid.NewGuid(),
            StoreId = store.StoreId,
            DetailId = detailId,
            OrderId = orderId,
            StationId = stationId == Guid.Empty ? null : stationId,
            Stage = group.Stage,
            Trigger = group.Trigger,
            PrinterId = SnapshotRowValues.GuidOrEmpty(group.Printer.Uid),
            ExecutorTerminalId = SnapshotRowValues.GuidOrNull(group.Printer.ExecutorTerminalId),
            TemplateId = SnapshotRowValues.GuidOrNull(group.Template.Uid),
            TemplateVersion = SnapshotRowValues.IntOr(group.Template.Version, 1),
            RenderMode = snapshot.RenderMode,
            RenderModeSource = snapshot.RenderModeSource,
            ContentSnapshot = json,
            PrintIndex = 1,
            IdempotencyKey = group.Key,
            Status = PrintJobStatuses.Pending,
            Priority = PriorityOf(group.Trigger),
            TableId = tableId,
            TableCodeSnapshot = string.IsNullOrEmpty(tableCode) ? null : tableCode,
            ItemNameSnapshot = itemName,
            CreatedAt = PrintSnapshotBuilder.TruncateToSeconds(now),
        };
    }

    /// <summary>按模板类型挑本轮聚合明细（顺序：先订单创建时间，再行号，再明细主键）。</summary>
    private static List<SnapshotOrderDetailRow> SelectDetails(
        SnapshotRows rows,
        SeedGroup group,
        Guid orderId,
        out Dictionary<Guid, decimal> qtyByDetail)
    {
        qtyByDetail = new Dictionary<Guid, decimal>();
        foreach (var hint in group.Hints)
        {
            if (hint.DetailId is null || hint.DetailId == Guid.Empty)
                continue;
            if (hint.Qty <= 0m)
                continue;
            qtyByDetail[hint.DetailId.Value] = qtyByDetail.TryGetValue(hint.DetailId.Value, out var sum) ? sum + hint.Qty : hint.Qty;
        }

        IEnumerable<SnapshotOrderDetailRow> selected;
        if (group.Kind == TemplateKind.OrderSummary && IsWholeOrder(trigger: group.Trigger))
        {
            // 整单核对单（OnOrderDone）：整单全部未删明细（hint 可不带 DetailId，§9.1 表）
            selected = rows.Details
                .Where(d => SnapshotRowValues.GuidOrNull(d.OrderId) == orderId && !SnapshotRowValues.BoolOrFalse(d.IsDeleted));
        }
        else
        {
            var wanted = new List<Guid>(group.Hints.Count);
            var seen = new HashSet<Guid>();
            foreach (var hint in group.Hints)
            {
                if (hint.DetailId is null || hint.DetailId == Guid.Empty)
                    continue;
                if (seen.Add(hint.DetailId.Value))
                    wanted.Add(hint.DetailId.Value);
            }

            if (group.Kind == TemplateKind.ItemSlip)
                wanted = wanted.Count > 1 ? [wanted[0]] : wanted;

            var byId = rows.Details
                .Where(d => !SnapshotRowValues.BoolOrFalse(d.IsDeleted))
                .Select(static d => (Id: SnapshotRowValues.GuidOrNull(d.DetailId), Row: d))
                .Where(static pair => pair.Id is not null)
                .GroupBy(static pair => pair.Id!.Value)
                .ToDictionary(static g => g.Key, static g => g.First().Row);

            selected = wanted.Where(byId.ContainsKey).Select(id => byId[id]);
        }

        return selected
            .OrderBy(d => SnapshotRowValues.IntOr(d.LineNo))
            .ThenBy(d => SnapshotRowValues.GuidOrEmpty(d.DetailId))
            .ToList();
    }

    private static decimal QtyOf(SnapshotOrderDetailRow detail, IReadOnlyDictionary<Guid, decimal> qtyByDetail)
    {
        var id = SnapshotRowValues.GuidOrNull(detail.DetailId);
        if (id is not null && qtyByDetail.TryGetValue(id.Value, out var qty) && qty > 0m)
            return qty;
        return SnapshotRowValues.DecimalOr(detail.Qty);
    }

    /// <summary>RenderMode 裁决（§7.2）：由快照事实 + 打印机 RenderMode 单点裁决并回填快照。</summary>
    private static ContentSnapshot ApplyRenderMode(ContentSnapshot snapshot, SnapshotPrinterConfigRow printer)
    {
        var printerMode = string.Equals(printer.RenderMode, nameof(PrintRenderMode.EscPos), StringComparison.Ordinal)
            ? PrintRenderMode.EscPos
            : PrintRenderMode.Image;

        var request = new RenderModeRequest
        {
            PrinterRenderMode = printerMode,
            LangMode = string.Equals(snapshot.Lang.Mode, nameof(TemplateLangMode.Dual), StringComparison.Ordinal)
                ? TemplateLangMode.Dual
                : TemplateLangMode.Single,
            EffectivePrimaryLang = snapshot.Lang.Primary,
            SecondaryLang = snapshot.Lang.Secondary,
            FontBindings = PrintSnapshotBuilder.ParseFontBindings(
                snapshot.Template.FontBindingsJson.ValueKind == JsonValueKind.Object
                    ? snapshot.Template.FontBindingsJson.GetRawText()
                    : TemplateVocabulary.DefaultFontBindingsJson),
            HasGraphicsNode = HasGraphicsNode(snapshot.Template.BodyJson),
            SnapshotTexts = snapshot.AllLiteralTexts(),
        };

        var decision = RenderModeDecider.Decide(request);
        return snapshot with
        {
            RenderMode = decision.RenderModeName,
            RenderModeSource = decision.SourceName,
        };
    }

    /// <summary>模板树 JSON 是否含 EscPos 语义子集不支持的节点（<c>Barcode</c> / <c>Qr</c> / 未知 Type）。</summary>
    /// <param name="bodyJson">模板树 JSON。</param>
    public static bool HasGraphicsNode(JsonElement bodyJson)
    {
        if (bodyJson.ValueKind != JsonValueKind.Object)
            return false;
        return Scan(bodyJson);

        static bool Scan(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        if (string.Equals(property.Name, "Type", StringComparison.Ordinal)
                            && property.Value.ValueKind == JsonValueKind.String)
                        {
                            var type = property.Value.GetString();
                            if (!KnownNodeTypeNames.Contains(type, StringComparer.Ordinal))
                                return true;
                        }

                        if (Scan(property.Value))
                            return true;
                    }

                    return false;

                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                    {
                        if (Scan(item))
                            return true;
                    }

                    return false;

                default:
                    return false;
            }
        }
    }

    /// <summary>档口候选（<c>StationId</c> 优先，其后 <c>MatchedStationIds</c> 按 Guid 升序兜底；去重）。</summary>
    private static IReadOnlyList<Guid> StationCandidates(PrintTaskHint hint)
    {
        var list = new List<Guid>(1 + hint.MatchedStationIds.Count);
        var seen = new HashSet<Guid>();
        if (hint.StationId is not null && hint.StationId != Guid.Empty && seen.Add(hint.StationId.Value))
            list.Add(hint.StationId.Value);
        foreach (var stationId in hint.MatchedStationIds.Where(static id => id != Guid.Empty).OrderBy(static id => id))
        {
            if (seen.Add(stationId))
                list.Add(stationId);
        }

        return list;
    }

    private static SnapshotPrintRuleRow? MatchRule(SnapshotRows rows, PrintTaskHint hint, Stage? actualStage)
    {
        foreach (var stationId in StationCandidates(hint))
        {
            foreach (var rule in rows.Rules)
            {
                if (SnapshotRowValues.BoolOrFalse(rule.IsDeleted) || !SnapshotRowValues.BoolOrFalse(rule.IsEnabled))
                    continue;
                if (string.IsNullOrWhiteSpace(rule.RuleTrigger)
                    || string.Equals(rule.RuleTrigger, TriggerNone, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!string.Equals(rule.RuleTrigger, hint.Trigger, StringComparison.Ordinal))
                    continue;
                if (SnapshotRowValues.GuidOrNull(rule.StationId) != stationId)
                    continue;
                if (!PrintRuleStage.Matches(rule.Stage, actualStage))
                    continue;
                return rule;
            }
        }

        return null;
    }

    /// <summary>
    /// 解析目标打印机：规则绑定优先；<c>PrinterId</c> 为空（或绑定行已删）时按 §16.3 去重规则自动选
    /// （同档口启用的 MasterDirect → 同档口启用 TerminalDirect 中执行终端 <c>PrintPriority</c> 最高 / 终端主键升序最先）；
    /// 仍选不到 → <see langword="null"/>（C10：不生成本次 <c>PrintJob</c>）。
    /// </summary>
    private static SnapshotPrinterConfigRow? ResolvePrinter(SnapshotRows rows, SnapshotPrintRuleRow rule)
    {
        var boundId = SnapshotRowValues.GuidOrNull(rule.PrinterId);
        if (boundId is not null)
        {
            var bound = rows.Printers.FirstOrDefault(p =>
                !SnapshotRowValues.BoolOrFalse(p.IsDeleted)
                && SnapshotRowValues.GuidOrNull(p.Uid) == boundId);
            if (bound is not null)
                return bound;
        }

        var stationId = SnapshotRowValues.GuidOrNull(rule.StationId);
        if (stationId is null)
            return null;

        var enabled = rows.Printers
            .Where(p => !SnapshotRowValues.BoolOrFalse(p.IsDeleted)
                && SnapshotRowValues.BoolOrFalse(p.IsEnabled)
                && SnapshotRowValues.GuidOrNull(p.OwnerStationId) == stationId)
            .OrderBy(p => SnapshotRowValues.GuidOrEmpty(p.Uid))
            .ToList();

        var masterDirect = enabled.FirstOrDefault(p => SnapshotRowValues.GuidOrNull(p.ExecutorTerminalId) is null);
        if (masterDirect is not null)
            return masterDirect;

        return enabled
            .Where(p => SnapshotRowValues.GuidOrNull(p.ExecutorTerminalId) is not null)
            .OrderByDescending(p => TerminalPriority(rows, SnapshotRowValues.GuidOrNull(p.ExecutorTerminalId)))
            .ThenBy(p => SnapshotRowValues.GuidOrEmpty(p.ExecutorTerminalId))
            .ThenBy(p => SnapshotRowValues.GuidOrEmpty(p.Uid))
            .FirstOrDefault();
    }

    private static int TerminalPriority(SnapshotRows rows, Guid? terminalId)
    {
        if (terminalId is null)
            return 0;
        var terminal = rows.Terminals.FirstOrDefault(t => SnapshotRowValues.GuidOrNull(t.Uid) == terminalId);
        return terminal is null ? 0 : SnapshotRowValues.IntOr(terminal.PrintPriority);
    }

    /// <summary>
    /// 归集键（§2.3.3 <c>MergeKey</c>，<c>ItemSummary</c> 聚合键）：7 项合并条件取缺省「全开」
    /// （设计 §9.2 未指定打印侧的规则来源；<c>MergeRule.AllOn</c> 是 Core 的默认口径，见完成说明）。
    /// </summary>
    private static MergeKey BuildMergeKey(
        SnapshotRows rows,
        SnapshotOrderDetailRow detail,
        PrintTaskHint hint,
        string mainLang)
    {
        var order = rows.Orders.FirstOrDefault(o => SnapshotRowValues.GuidOrNull(o.OrderId) == hint.OrderId);
        var orderType = SnapshotRowValues.EnumOrNull<OrderType>(order?.OrderType) ?? OrderType.DineIn;
        var saleMode = SaleModeOf(rows, detail);

        var input = new MergeKeyInput(
            DetailId: SnapshotRowValues.GuidOrEmpty(detail.DetailId),
            MergeBaseName: ResolveMergeBaseName(detail.DishName, mainLang),
            Spec: detail.Spec,
            Taste: detail.Taste,
            Method: detail.Method,
            OrderId: hint.OrderId,
            OrderType: orderType,
            IsComboItem: SnapshotRowValues.BoolOrFalse(detail.IsComboItem),
            IsTimeoutNow: false,
            IsRushOrRemind: SnapshotRowValues.BoolOrFalse(detail.IsRush) || SnapshotRowValues.BoolOrFalse(detail.IsRemind),
            IsHold: SnapshotRowValues.BoolOrFalse(detail.IsHold),
            SaleMode: saleMode,
            SinglePortion: false);

        return MergeKeyBuilder.Build(input, MergeRule.AllOn);
    }

    private static SaleMode SaleModeOf(SnapshotRows rows, SnapshotOrderDetailRow detail)
    {
        var dishItemId = SnapshotRowValues.GuidOrNull(detail.DishItemId);
        if (dishItemId is null)
            return SaleMode.ByPiece;
        var dish = rows.Dishes.FirstOrDefault(d => SnapshotRowValues.GuidOrNull(d.Uid) == dishItemId);
        return SnapshotRowValues.EnumOrNull<SaleMode>(dish?.SaleMode) ?? SaleMode.ByPiece;
    }

    /// <summary>归集主名：LocalizedText 走 <c>MergeBaseNameResolver</c>（语言无关），纯文本原样 Trim。</summary>
    private static string ResolveMergeBaseName(string? dishName, string mainLang)
    {
        if (string.IsNullOrWhiteSpace(dishName))
            return string.Empty;
        var trimmed = dishName.Trim();
        if (trimmed.StartsWith('{'))
        {
            var resolved = MergeBaseNameResolver.Resolve(trimmed, mainLang);
            if (!string.IsNullOrEmpty(resolved))
                return resolved;
        }

        return trimmed;
    }

    /// <summary>阶段令牌解析：<c>*</c> → (<see langword="null"/>, <c>*</c>)；<c>Prep</c>/<c>Cook</c>/<c>Expo</c> → (枚举, 名)。</summary>
    private static bool TryParseStageToken(string? raw, out Stage? stage, out string token)
    {
        stage = null;
        token = PrintRuleStage.All;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (string.Equals(trimmed, PrintRuleStage.All, StringComparison.Ordinal))
            return true;

        if (SnapshotRowValues.EnumOrNull<Stage>(trimmed) is { } parsed)
        {
            stage = parsed;
            token = parsed.ToString();
            return true;
        }

        return false;
    }

    /// <summary>整单口径触发点（<c>OnOrderDone</c>：整单核对单覆盖整单全部明细）。</summary>
    private static bool IsWholeOrder(string trigger)
        => string.Equals(trigger, TriggerOnOrderDone, StringComparison.Ordinal);

    /// <summary>优先级（§8.1 生成时写死）。</summary>
    /// <param name="trigger">触发点。</param>
    public static int PriorityOf(string trigger) => trigger switch
    {
        TriggerOnItemCancel => PriorityOnItemCancel,
        TriggerOnStageComplete => PriorityOnStageComplete,
        TriggerOnRemind => PriorityOnRemind,
        TriggerOnStageEnter => PriorityOnStageEnter,
        TriggerOnOrderDone => PriorityOnOrderDone,
        TriggerTest => PriorityTest,
        _ => 0,
    };

    private static Guid? ResolveSingle(IEnumerable<Guid?> values)
    {
        Guid? single = null;
        foreach (var value in values)
        {
            if (value is null)
                return null;
            if (single is null)
            {
                single = value;
                continue;
            }

            if (single != value)
                return null;
        }

        return single;
    }

    private static string? ResolveItemNameSnapshot(
        IReadOnlyList<PrintSnapshotItemCrop> crops,
        string primaryLang,
        string mainLang,
        string defaultLang)
    {
        string? name = null;
        foreach (var crop in crops)
        {
            var values = SnapshotLocalizedValues.Parse(crop.Detail.DishName, mainLang);
            var text = LayoutLocalizedText.From(values).ResolvePrimary(primaryLang, mainLang, defaultLang);
            if (string.IsNullOrEmpty(text))
                return null;
            if (name is null)
            {
                name = text;
                continue;
            }

            if (!string.Equals(name, text, StringComparison.Ordinal))
                return null;
        }

        return Truncate(name, ItemNameMaxLength);
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        return value.Length <= maxLength ? value : value[..maxLength];
    }

    /// <summary>一次聚组的种子（同一幂等键的 hint 归到一起）。</summary>
    private sealed class SeedGroup
    {
        public required string Key { get; init; }

        public required TemplateKind Kind { get; init; }

        public required SnapshotPrintRuleRow Rule { get; init; }

        public required SnapshotPrintTemplateRow Template { get; init; }

        public required SnapshotPrinterConfigRow Printer { get; init; }

        public Stage? Stage { get; init; }

        public required string StageToken { get; init; }

        public required string Trigger { get; init; }

        public required PrintTaskHint FirstHint { get; init; }

        public List<PrintTaskHint> Hints { get; } = [];
    }
}
