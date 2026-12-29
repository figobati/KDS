namespace Kds.Printing.Tests;

using Kds.Infrastructure.Seed;
using Kds.Printing.Queue;
using Xunit;

/// <summary>渲染 / 调度测试夹具：用种子模板树 + 真 PrintJobFactory 产出真实 <c>ContentSnapshot</c>（不手拼 JSON）。</summary>
internal static class PrintRenderTestData
{
    /// <summary>随包字体绑定（Image 渲染不依赖 Windows 字体，跨机器确定性）。</summary>
    public const string BundledBindingsJson = """{"zh-CN":"NotoSansSC","en-US":"NotoSansLatin","zh-TW":"NotoSansTC"}""";

    /// <summary>EscPos 兼容绑定（内置字库）。</summary>
    public const string BuiltinBindingsJson = """{"*":"Builtin"}""";

    /// <summary>种子模板树 JSON（三类默认模板，单一真源 <c>PrintTemplateSeeds</c>）。</summary>
    public static string SeedBodyJson(string templateKind)
        => PrintTemplateSeeds.All.Single(s => s.TemplateKind == templateKind).BodyJson;

    /// <summary>构造一份 ItemSlip 任务草稿（真实快照：种子模板 + 宫保鸡丁 1 份）。</summary>
    /// <param name="printerId">打印机主键（路由目标）。</param>
    /// <param name="renderMode">打印机配置 RenderMode（<c>Image</c> / <c>EscPos</c>）。</param>
    /// <param name="bindingsJson">模板字体绑定。</param>
    public static PrintJobDraft BuildItemSlipDraft(
        Guid printerId,
        string renderMode = "Image",
        string? bindingsJson = null)
    {
        var template = Guid.NewGuid();
        var station = PrintTestData.StationHot;
        var builder = new PrintRowsBuilder()
            .WithStation(station, """{"zh-CN":"热菜","en-US":"Hot Wok"}""")
            .WithTable(PrintTestData.TableA, "A05", """{"zh-CN":"鸟语花香桌"}""")
            .WithTemplate(
                template,
                kind: "ItemSlip",
                bindingsJson: bindingsJson ?? BundledBindingsJson,
                bodyJson: SeedBodyJson("ItemSlip"))
            .WithPrinter(printerId, ownerStationId: station, renderMode: renderMode)
            .WithRule(station, "Cook", "OnStageComplete", template, printerId)
            .WithOrder(PrintTestData.OrderA, orderSeq: "12")
            .WithDetail(
                PrintTestData.Detail1,
                PrintTestData.OrderA,
                PrintTestData.TableA,
                dishName: """{"zh-CN":"宫保鸡丁"}""",
                lineNo: 1,
                qty: "1",
                taste: """{"zh-CN":"少辣"}""")
            .WithTableRel(PrintTestData.OrderA, PrintTestData.TableA);

        var hint = PrintRowsBuilder.PrintHint(PrintTestData.OrderA, PrintTestData.Detail1, qty: 1m, stationId: station);
        var plan = PrintTestData.Factory().Plan(builder.Build(), [hint], PrintTestData.Now);
        return Assert.Single(plan.Jobs);
    }

    /// <summary>渲染输入（默认无备打）。</summary>
    public static PrintJobRenderInput Input(PrintJobDraft draft, Guid? lastPrinterId = null, string? actualPrinterName = null)
        => new()
        {
            ContentSnapshot = draft.ContentSnapshot,
            RenderMode = draft.RenderMode,
            PrinterId = draft.PrinterId,
            LastPrinterId = lastPrinterId,
            ActualPrinterName = actualPrinterName,
            PrintIndex = draft.PrintIndex,
            Trigger = draft.Trigger,
        };

    /// <summary>渲染器（随包字体 + 内嵌语言包）。</summary>
    public static PrintJobRenderer CreateRenderer()
        => new(PrintTestData.BundledResolver, Kds.Printing.Layout.PrintLanguagePacks.Embedded);
}
