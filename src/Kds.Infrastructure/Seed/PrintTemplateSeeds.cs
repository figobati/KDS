namespace Kds.Infrastructure.Seed;

/// <summary>
/// 打印模板默认种子的三棵模板树（设计 <c>docs/Design/print-subsystem.md</c> §4.2 原文照抄，SchemaVersion = 1，Root = Column）。
/// <para>
/// 只做「字面量原样落库」：本卡不解析模板树（解析/校验 <c>TemplateParser</c> 属后续打印卡）。
/// 落库口径：<c>IsDefault = 1</c>、<c>Version = 1</c>、<c>TasteLayout = OwnLine</c>、<c>LangMode = Single</c>、
/// <c>DualLayout = SecondLine</c>、<c>FontBindingsJson = '{}'</c>（各语言走 <c>FontCatalog</c> 默认绑定）。
/// </para>
/// </summary>
internal static class PrintTemplateSeeds
{
    /// <summary>种子模板的固定属性（三条相同）。</summary>
    public const string TasteLayout = "OwnLine";
    public const string LangModeDefault = "Single";
    public const string DualLayoutDefault = "SecondLine";
    public const string FontBindingsJsonDefault = "{}";

    /// <summary>三条默认模板（每类一条）：<c>OrderSummary</c> / <c>ItemSummary</c> / <c>ItemSlip</c>。</summary>
    public static IReadOnlyList<PrintTemplateSeed> All { get; } =
    [
        new(
            "OrderSummary",
            "整桌划菜汇总单",
            OrderSummaryBodyJson,
            """["TableNo","PosOrderNo","ItemCount","PrintTime"]"""),
        new(
            "ItemSummary",
            "划菜汇总单",
            ItemSummaryBodyJson,
            """["DishName","TotalQty","ItemCount","PrintTime"]"""),
        new(
            "ItemSlip",
            "划菜单（单条明细）",
            ItemSlipBodyJson,
            """["StationName","PrintTime","OperatorName","PosOrderNo","Qty","Unit","ComboLabel"]"""),
    ];

    /// <summary>票样①：整桌划菜汇总单。</summary>
    private const string OrderSummaryBodyJson = """
{ "SchemaVersion": 1, "Root": { "Type": "Column", "Children": [
  { "Type": "Text", "Props": { "Key": "print.title.orderSummary", "Size": 1, "Align": "Center" } },
  { "Type": "Text", "Props": { "Key": "print.label.table", "Args": { "table": "TableNo" }, "Align": "Center" } },
  { "Type": "Divider", "Props": {} },
  { "Type": "Text", "Props": { "Key": "print.label.orderNo", "Args": { "no": "PosOrderNo" }, "Align": "Left" } },
  { "Type": "TableHeader", "Props": { "Columns": ["Dish", "Unit", "Qty"] } },
  { "Type": "Repeat", "Props": { "Collection": "Items" }, "Child": { "Type": "Column", "Children": [
      { "Type": "TableRow", "Props": { "Columns": ["Dish", "Unit", "Qty"], "WrapRule": "Auto" } },
      { "Type": "TasteLine", "Props": { "IndentCols": 2, "Prefix": "-" } }
  ] } },
  { "Type": "Divider", "Props": {} },
  { "Type": "Text", "Props": { "Key": "print.label.itemCount", "Args": { "n": "ItemCount" }, "Align": "Center" } },
  { "Type": "Text", "Props": { "Key": "print.label.printTime", "Args": { "time": "PrintTime" }, "Align": "Center" } }
] } }
""";

    /// <summary>票样②：划菜汇总单（按品项，按桌台展开）。</summary>
    private const string ItemSummaryBodyJson = """
{ "SchemaVersion": 1, "Root": { "Type": "Column", "Children": [
  { "Type": "Text", "Props": { "Key": "print.title.itemSummary", "Size": 1, "Align": "Center" } },
  { "Type": "Text", "Props": { "Key": "print.label.dishTotal", "Args": { "dish": "DishName", "qty": "TotalQty" }, "Align": "Center" } },
  { "Type": "Divider", "Props": {} },
  { "Type": "TableHeader", "Props": { "Columns": ["Table", "Taste", "Unit", "Qty"] } },
  { "Type": "Repeat", "Props": { "Collection": "TableRows" }, "Child": { "Type": "Column", "Children": [
      { "Type": "TableRow", "Props": { "Columns": ["Table", "Taste", "Unit", "Qty"] } },
      { "Type": "TasteLine", "Props": { "IndentCols": 2, "Prefix": "-" } }
  ] } },
  { "Type": "Divider", "Props": {} },
  { "Type": "Text", "Props": { "Key": "print.label.itemCount", "Args": { "n": "ItemCount" }, "Align": "Center" } },
  { "Type": "Text", "Props": { "Key": "print.label.printTime", "Args": { "time": "PrintTime" }, "Align": "Center" } }
] } }
""";

    /// <summary>票样③：划菜单（单条明细，跟盘单）。</summary>
    private const string ItemSlipBodyJson = """
{ "SchemaVersion": 1, "Root": { "Type": "Column", "Children": [
  { "Type": "Text", "Props": { "Key": "print.title.itemSlip", "Args": { "station": "StationName" }, "Align": "Center" } },
  { "Type": "Text", "Props": { "Key": "print.label.printTime", "Args": { "time": "PrintTime" }, "Align": "Left" } },
  { "Type": "Text", "Props": { "Key": "print.label.operator", "Args": { "name": "OperatorName" }, "Align": "Left" } },
  { "Type": "Text", "Props": { "Key": "print.label.orderNo", "Args": { "no": "PosOrderNo" }, "Align": "Left" } },
  { "Type": "Spacer", "Props": { "Lines": 1 } },
  { "Type": "ItemNameBlock", "Props": { "Variant": "Table", "Size": 3, "Align": "Center" } },
  { "Type": "ItemNameBlock", "Props": { "Variant": "DishWithTaste", "Size": 6, "Align": "Center" } },
  { "Type": "Spacer", "Props": { "Lines": 1 } },
  { "Type": "Text", "Props": { "Key": "print.label.qty", "Args": { "qty": "Qty", "unit": "Unit" }, "Size": 1, "Align": "Center" } },
  { "Type": "Var", "Props": { "Name": "ComboLabel", "Size": 0, "Align": "Center", "SuppressWhenEmpty": true } }
] } }
""";
}

/// <summary>一条默认打印模板种子（<c>TemplateKind</c> + 显示名 + 模板树 + 变量清单）。</summary>
/// <param name="TemplateKind">模板类型：<c>OrderSummary</c> / <c>ItemSummary</c> / <c>ItemSlip</c>。</param>
/// <param name="TemplateName">模板名称。</param>
/// <param name="BodyJson">模板树 JSON（设计 §4.2 原文）。</param>
/// <param name="Variables">模板里用到的变量名 JSON 数组。</param>
internal sealed record PrintTemplateSeed(string TemplateKind, string TemplateName, string BodyJson, string Variables);
