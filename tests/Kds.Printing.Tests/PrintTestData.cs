namespace Kds.Printing.Tests;

using Kds.Core.Domain.Enums;
using Kds.Core.Ports;
using Kds.Printing.Fonts;
using Kds.Printing.Queue;
using Kds.Printing.Snapshot;

/// <summary>打印快照 / 任务工厂测试夹具：内存构造一次批量读的行（不连库），以及 hint 构造。</summary>
internal sealed class PrintRowsBuilder
{
    public const string StoreIdValue = "123";
    public const string StoreNameValue = "测试门店";

    public string StoreId { get; set; } = StoreIdValue;

    public string StoreName { get; set; } = StoreNameValue;

    public string MainLang { get; set; } = FontCatalog.LangZhCn;

    public string DefaultLang { get; set; } = FontCatalog.LangZhCn;

    public List<SnapshotPrintRuleRow> Rules { get; } = [];

    public List<SnapshotPrintTemplateRow> Templates { get; } = [];

    public List<SnapshotPrinterConfigRow> Printers { get; } = [];

    public List<SnapshotTerminalRow> Terminals { get; } = [];

    public List<SnapshotStationRow> Stations { get; } = [];

    public List<SnapshotOrderRow> Orders { get; } = [];

    public List<SnapshotOrderDetailRow> Details { get; } = [];

    public List<SnapshotTableRow> Tables { get; } = [];

    public List<SnapshotOrderTableRelRow> TableRels { get; } = [];

    public List<SnapshotDishRow> Dishes { get; } = [];

    public static string MinimalBodyJson =>
        """{"SchemaVersion":1,"Root":{"Type":"Column","Children":[]}}""";

    public PrintRowsBuilder WithStation(Guid uid, string name = "热菜")
    {
        Stations.Add(new SnapshotStationRow { Uid = uid.ToString(), StationCode = "S", Name = name });
        return this;
    }

    public PrintRowsBuilder WithTemplate(
        Guid uid,
        string kind = "ItemSlip",
        string? bindingsJson = null,
        string? langMode = null,
        string? primaryLang = null,
        string? secondaryLang = null,
        string? dualLayout = null,
        string? bodyJson = null,
        string? tasteLayout = null,
        string? version = null)
    {
        Templates.Add(new SnapshotPrintTemplateRow
        {
            Uid = uid.ToString(),
            StoreId = StoreId,
            TemplateName = "种子模板",
            TemplateKind = kind,
            TasteLayout = tasteLayout ?? "OwnLine",
            BodyJson = bodyJson ?? MinimalBodyJson,
            FontBindingsJson = bindingsJson ?? "{}",
            LangMode = langMode ?? "Single",
            PrimaryLang = primaryLang,
            SecondaryLang = secondaryLang,
            DualLayout = dualLayout ?? "SecondLine",
            Version = version ?? "1",
            IsDeleted = "0",
        });
        return this;
    }

    public PrintRowsBuilder WithPrinter(
        Guid uid,
        Guid? ownerStationId = null,
        string? paperWidth = null,
        string? renderMode = null,
        Guid? executorTerminalId = null,
        bool isEnabled = true,
        bool isDeleted = false)
    {
        Printers.Add(new SnapshotPrinterConfigRow
        {
            Uid = uid.ToString(),
            StoreId = StoreId,
            PrinterName = "前厨打印机",
            ExecutorTerminalId = executorTerminalId?.ToString(),
            OwnerStationId = ownerStationId?.ToString(),
            PaperWidth = paperWidth ?? "Mm58",
            Encoding = "GB18030",
            RenderMode = renderMode ?? "Image",
            IsEnabled = isEnabled ? "1" : "0",
            IsDeleted = isDeleted ? "1" : "0",
        });
        return this;
    }

    public PrintRowsBuilder WithTerminal(Guid uid, int printPriority)
    {
        Terminals.Add(new SnapshotTerminalRow
        {
            Uid = uid.ToString(),
            TerminalName = "屏",
            PrintPriority = printPriority.ToString(),
            IsEnabled = "1",
            IsDeleted = "0",
        });
        return this;
    }

    public PrintRowsBuilder WithRule(
        Guid stationId,
        string stage,
        string trigger,
        Guid? templateId,
        Guid? printerId,
        Guid? uid = null,
        bool isEnabled = true,
        bool isDeleted = false)
    {
        Rules.Add(new SnapshotPrintRuleRow
        {
            Uid = (uid ?? Guid.NewGuid()).ToString(),
            StoreId = StoreId,
            StationId = stationId.ToString(),
            Stage = stage,
            RuleTrigger = trigger,
            TemplateId = templateId?.ToString(),
            PrinterId = printerId?.ToString(),
            Copies = "1",
            IsEnabled = isEnabled ? "1" : "0",
            IsDeleted = isDeleted ? "1" : "0",
        });
        return this;
    }

    public PrintRowsBuilder WithTable(Guid uid, string code, string? nameJson = null)
    {
        Tables.Add(new SnapshotTableRow
        {
            Uid = uid.ToString(),
            TableCode = code,
            TableName = nameJson,
            SortOrder = "0",
            IsDeleted = "0",
        });
        return this;
    }

    public PrintRowsBuilder WithTableRel(Guid orderId, Guid tableId, string status = "Active", string? code = null, Guid? uid = null)
    {
        TableRels.Add(new SnapshotOrderTableRelRow
        {
            Uid = (uid ?? Guid.NewGuid()).ToString(),
            OrderId = orderId.ToString(),
            TableId = tableId.ToString(),
            TableCodeSnapshot = code,
            SortOrderSnapshot = "0",
            Status = status,
            IsDeleted = "0",
        });
        return this;
    }

    public PrintRowsBuilder WithDish(Guid uid, string saleMode = "ByPiece", string name = "品项")
    {
        Dishes.Add(new SnapshotDishRow { Uid = uid.ToString(), ItemName = name, SaleMode = saleMode, Unit = "份", IsDeleted = "0" });
        return this;
    }

    public PrintRowsBuilder WithOrder(
        Guid orderId,
        string posOrderNo = "20261226001",
        string orderType = "DineIn",
        string? orderCreateTime = null,
        string? orderSeq = null,
        string businessDate = "2026-12-26")
    {
        Orders.Add(new SnapshotOrderRow
        {
            OrderId = orderId.ToString(),
            PosOrderNo = posOrderNo,
            OrderType = orderType,
            OrderCreateTime = orderCreateTime ?? "2026-12-26T11:09:37+08:00",
            BusinessDate = businessDate,
            OrderStatus = "Normal",
            OrderSeq = orderSeq ?? "1",
        });
        return this;
    }

    public PrintRowsBuilder WithDetail(
        Guid detailId,
        Guid orderId,
        Guid tableId,
        string dishName = """{"zh-CN":"黑胡椒牛肉粒"}""",
        int lineNo = 1,
        string qty = "1",
        string? taste = null,
        string? method = null,
        string? spec = null,
        string unit = "份",
        string? tableNo = null,
        Guid? dishItemId = null,
        bool isGift = false,
        bool isCancel = false,
        bool isRush = false,
        bool isRemind = false,
        string voidQty = "0",
        string? comboNo = null,
        string? comboName = null,
        string? comboSeq = null,
        string? comboItemTotal = null)
    {
        Details.Add(new SnapshotOrderDetailRow
        {
            DetailId = detailId.ToString(),
            OrderId = orderId.ToString(),
            TableId = tableId.ToString(),
            LineNo = lineNo.ToString(),
            DishItemId = dishItemId?.ToString(),
            DishName = dishName,
            Spec = spec,
            Taste = taste,
            Method = method,
            Qty = qty,
            Unit = unit,
            TableNo = tableNo,
            IsGift = isGift ? "1" : "0",
            IsCancel = isCancel ? "1" : "0",
            IsRush = isRush ? "1" : "0",
            IsRemind = isRemind ? "1" : "0",
            IsHold = "0",
            VoidQty = voidQty,
            IsComboItem = comboNo is null ? "0" : "1",
            ComboNo = comboNo,
            ComboName = comboName,
            ComboSeq = comboSeq,
            ComboItemTotal = comboItemTotal,
            IsDeleted = "0",
        });
        return this;
    }

    public SnapshotRows Build() => new()
    {
        Store = new SnapshotStoreRow
        {
            StoreId = StoreId,
            StoreName = StoreName,
            MainLang = MainLang,
            DefaultLang = DefaultLang,
        },
        Rules = [.. Rules],
        Templates = [.. Templates],
        Printers = [.. Printers],
        Terminals = [.. Terminals],
        Stations = [.. Stations],
        Orders = [.. Orders],
        Details = [.. Details],
        Tables = [.. Tables],
        TableRels = [.. TableRels],
        Dishes = [.. Dishes],
    };

    public static PrintTaskHint PrintHint(
        Guid orderId,
        Guid? detailId,
        string trigger = "OnStageComplete",
        string stage = "Cook",
        Guid? stationId = null,
        decimal qty = 1m,
        string? operatorName = "kkn",
        IReadOnlyList<Guid>? matchedStationIds = null)
        => new()
        {
            Kind = PrintHintKind.Print,
            OrderId = orderId,
            DetailId = detailId,
            StationId = stationId,
            MatchedStationIds = matchedStationIds ?? [],
            Stage = stage,
            Trigger = trigger,
            Qty = qty,
            OperatorName = operatorName,
            OccurredAt = new DateTimeOffset(2026, 12, 26, 11, 14, 42, TimeSpan.FromHours(8)),
        };

    public static PrintTaskHint CancelHint(
        Guid orderId,
        Guid? detailId,
        string stage = "Cook",
        string trigger = "OnStageComplete")
        => new()
        {
            Kind = PrintHintKind.Cancel,
            OrderId = orderId,
            DetailId = detailId,
            Stage = stage,
            Trigger = trigger,
            OccurredAt = new DateTimeOffset(2026, 12, 26, 11, 15, 0, TimeSpan.FromHours(8)),
        };
}

/// <summary>打印测试公共常量与工厂装配。</summary>
internal static class PrintTestData
{
    public static readonly Guid StationHot = Guid.Parse("11111111-1111-1111-1111-111111111101");
    public static readonly Guid StationCold = Guid.Parse("11111111-1111-1111-1111-111111111102");
    public static readonly Guid TemplateSlip = Guid.Parse("22222222-2222-2222-2222-222222222201");
    public static readonly Guid TemplateSummary = Guid.Parse("22222222-2222-2222-2222-222222222202");
    public static readonly Guid TemplateOrder = Guid.Parse("22222222-2222-2222-2222-222222222203");
    public static readonly Guid PrinterNet = Guid.Parse("33333333-3333-3333-3333-333333333301");
    public static readonly Guid PrinterAlt = Guid.Parse("33333333-3333-3333-3333-333333333302");
    public static readonly Guid TerminalA = Guid.Parse("44444444-4444-4444-4444-444444444401");
    public static readonly Guid TerminalB = Guid.Parse("44444444-4444-4444-4444-444444444402");
    public static readonly Guid OrderA = Guid.Parse("55555555-5555-5555-5555-555555555501");
    public static readonly Guid OrderB = Guid.Parse("55555555-5555-5555-5555-555555555502");
    public static readonly Guid TableA = Guid.Parse("66666666-6666-6666-6666-666666666601");
    public static readonly Guid TableB = Guid.Parse("66666666-6666-6666-6666-666666666602");
    public static readonly Guid Detail1 = Guid.Parse("77777777-7777-7777-7777-777777777701");
    public static readonly Guid Detail2 = Guid.Parse("77777777-7777-7777-7777-777777777702");
    public static readonly Guid Detail3 = Guid.Parse("77777777-7777-7777-7777-777777777703");

    public static DateTimeOffset Now { get; } = new(2026, 12, 26, 11, 14, 42, TimeSpan.FromHours(8));

    /// <summary>只用随包字体（确定性、不依赖本机 Windows 字体）。</summary>
    public static FontResolver BundledResolver { get; } = new(string.Empty, string.Empty, TestFonts.BundledDir);

    /// <summary>三处探测目录都空 → 所有字体不可用（<c>FontUnavailable</c> 反用例）。</summary>
    public static FontResolver MissingResolver { get; } = new(string.Empty, string.Empty, string.Empty);

    public static PrintJobFactory Factory(FontResolver? resolver = null)
        => new(new PrintSnapshotBuilder(resolver ?? BundledResolver));

    public static PrintSnapshotBuilder Builder(FontResolver? resolver = null)
        => new(resolver ?? BundledResolver);
}
