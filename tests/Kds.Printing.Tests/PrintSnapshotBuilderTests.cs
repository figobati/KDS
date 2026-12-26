namespace Kds.Printing.Tests;

using Kds.Core.Ports;
using Kds.Printing.Fonts;
using Kds.Printing.Queue;
using Kds.Printing.Snapshot;
using Xunit;

/// <summary>
/// 快照裁剪 / 双语冻结单测（设计 §9.3 / §6.2 / §6.4 / §5.1 / §5.2 / §7.2）：
/// 双语冻结正反例、副语言缺失抑制与告警、字体回退链与 <c>FontUnavailable</c> 告警、联台桌名、套餐标注、确定性。
/// </summary>
public sealed class PrintSnapshotBuilderTests
{
    private static PrintRowsBuilder Base(string? bindings = null, string? langMode = null, string? primaryLang = null, string? secondaryLang = null)
    {
        return new PrintRowsBuilder()
            .WithStation(PrintTestData.StationHot, """{"zh-CN":"热菜","en-US":"Hot Wok"}""")
            .WithTable(PrintTestData.TableA, "A05", """{"zh-CN":"鸟语花香桌","en-US":"Bird Table"}""")
            .WithTemplate(
                PrintTestData.TemplateSlip,
                kind: "ItemSlip",
                bindingsJson: bindings,
                langMode: langMode)
            .WithPrinter(PrintTestData.PrinterNet, ownerStationId: PrintTestData.StationHot)
            .WithRule(
                PrintTestData.StationHot,
                "Cook",
                "OnStageComplete",
                PrintTestData.TemplateSlip,
                PrintTestData.PrinterNet,
                primaryLang: primaryLang,
                secondaryLang: secondaryLang)
            .WithOrder(PrintTestData.OrderA);
    }

    private static PrintJobDraft SingleJob(PrintRowsBuilder builder, FontResolver? resolver = null, IReadOnlyList<PrintTaskHint>? hints = null)
    {
        var plan = PrintTestData.Factory(resolver).Plan(
            builder.Build(),
            hints ?? [PrintRowsBuilder.PrintHint(PrintTestData.OrderA, PrintTestData.Detail1, stationId: PrintTestData.StationHot)],
            PrintTestData.Now);
        return Assert.Single(plan.Jobs);
    }

    [Fact]
    public void Dual_language_freezes_both_language_values_and_fonts()
    {
        var builder = Base(langMode: "Dual", secondaryLang: "en-US")
            .WithDetail(
                PrintTestData.Detail1,
                PrintTestData.OrderA,
                PrintTestData.TableA,
                dishName: """{"zh-CN":"宫保鸡丁","en-US":"Kung Pao Chicken"}""",
                taste: """{"zh-CN":"微辣","en-US":"Mild"}""",
                comboNo: "C01",
                comboName: """{"zh-CN":"双人商务餐","en-US":"Combo for Two"}""",
                comboSeq: "2",
                comboItemTotal: "4");

        var job = PrintJobDraftOf(builder);
        var snapshot = ContentSnapshotJson.Deserialize(job.ContentSnapshot)!;

        Assert.Equal("Dual", snapshot.Lang.Mode);
        Assert.Equal("zh-CN", snapshot.Lang.Primary);
        Assert.Equal("en-US", snapshot.Lang.Secondary);
        Assert.Equal("SecondLine", snapshot.Lang.DualLayout);
        Assert.False(snapshot.Lang.QuietSecondary);

        Assert.Equal(FontCatalog.SimHei, snapshot.Fonts.Primary);          // zh-CN 默认 SimHei
        Assert.Equal(FontCatalog.Arial, snapshot.Fonts.Secondary);         // en-US 默认 Arial
        Assert.Equal(FontCatalog.SimHei, snapshot.Fonts.PrimaryChain[0]);
        Assert.Equal(FontCatalog.Arial, snapshot.Fonts.SecondaryChain[0]);

        var item = Assert.Single(snapshot.Items);
        Assert.Equal("宫保鸡丁", item.DishName["zh-CN"]);
        Assert.Equal("Kung Pao Chicken", item.DishName["en-US"]);
        Assert.Equal("微辣", item.Taste!["zh-CN"]);
        Assert.Equal("Mild", item.Taste!["en-US"]);
        Assert.Equal("双人商务餐 2/4", item.ComboLabel!["zh-CN"]);
        Assert.Equal("Combo for Two 2/4", item.ComboLabel!["en-US"]);
        Assert.Equal("热菜", snapshot.Meta.StationName["zh-CN"]);
        Assert.Equal("Hot Wok", snapshot.Meta.StationName["en-US"]);
        Assert.Equal("鸟语花香桌", snapshot.Meta.TableNo["zh-CN"]);
        Assert.Equal("Bird Table", snapshot.Meta.TableNo["en-US"]);

        Assert.DoesNotContain(snapshot.Warnings, w => w.StartsWith("SecondaryMissing:", StringComparison.Ordinal));
        Assert.Contains("Kung Pao Chicken", job.ContentSnapshot, StringComparison.Ordinal);   // 副语言原样进快照 JSON
    }

    [Fact]
    public void Dual_language_without_secondary_text_warns_once_and_keeps_lang_mode()
    {
        // B5：只有 zh-CN 译文 → 副语言抑制，快照记一次 SecondaryMissing:en-US（同 job 去重）
        var builder = Base(langMode: "Dual", secondaryLang: "en-US")
            .WithDetail(PrintTestData.Detail1, PrintTestData.OrderA, PrintTestData.TableA, dishName: """{"zh-CN":"宫保鸡丁"}""", taste: """{"zh-CN":"微辣"}""", lineNo: 1)
            .WithDetail(PrintTestData.Detail2, PrintTestData.OrderA, PrintTestData.TableA, dishName: """{"zh-CN":"莴苣炒蛋"}""", lineNo: 2);

        var job = PrintJobDraftOf(builder);
        var snapshot = ContentSnapshotJson.Deserialize(job.ContentSnapshot)!;

        Assert.Equal("Dual", snapshot.Lang.Mode);
        Assert.Equal(1, snapshot.Warnings.Count(w => w == "SecondaryMissing:en-US"));   // 多字段缺译文 → 同 job 只记一次
        var item = Assert.Single(snapshot.Items);                                        // ItemSlip 聚合键=单条明细：只裁剪被划的那一行
        Assert.Equal(PrintTestData.Detail1, item.DetailId);
        Assert.Single(item.DishName);
        Assert.Equal("宫保鸡丁", item.DishName["zh-CN"]);
        Assert.Equal("微辣", item.Taste!["zh-CN"]);
        Assert.Single(item.Taste!);
    }

    [Fact]
    public void Secondary_text_equal_to_primary_text_is_treated_as_missing()
    {
        // §6.2：副语言解析结果与主语言逐字符相同 → 视为缺失 → 同样告警（翻译未落地的典型）
        var builder = Base(langMode: "Dual", secondaryLang: "en-US")
            .WithDetail(PrintTestData.Detail1, PrintTestData.OrderA, PrintTestData.TableA, dishName: """{"zh-CN":"宫保鸡丁","en-US":"宫保鸡丁"}""");

        var snapshot = ContentSnapshotJson.Deserialize(PrintJobDraftOf(builder).ContentSnapshot)!;
        Assert.Contains("SecondaryMissing:en-US", snapshot.Warnings);
    }

    [Fact]
    public void Secondary_language_same_as_primary_is_suppressed_to_single_mode()
    {
        // 历史行兜底（保存期 B23 已拦截）：SecondaryLang == 生效主语言 → 抑制副语言
        var builder = Base(langMode: "Dual", primaryLang: "zh-CN", secondaryLang: "zh-CN")
            .WithDetail(PrintTestData.Detail1, PrintTestData.OrderA, PrintTestData.TableA, dishName: """{"zh-CN":"宫保鸡丁","en-US":"Kung Pao Chicken"}""");

        var snapshot = ContentSnapshotJson.Deserialize(PrintJobDraftOf(builder).ContentSnapshot)!;

        Assert.Equal("Single", snapshot.Lang.Mode);
        Assert.Null(snapshot.Lang.Secondary);
        Assert.Null(snapshot.Fonts.Secondary);
        Assert.Empty(snapshot.Fonts.SecondaryChain);
        Assert.DoesNotContain(snapshot.Warnings, w => w.StartsWith("SecondaryMissing:", StringComparison.Ordinal));
    }

    [Fact]
    public void Primary_language_defaults_to_store_main_language_when_rule_primary_is_null()
    {
        var builder = Base()
            .WithDetail(PrintTestData.Detail1, PrintTestData.OrderA, PrintTestData.TableA, dishName: """{"zh-CN":"宫保鸡丁","en-US":"Kung Pao Chicken"}""");

        var snapshot = ContentSnapshotJson.Deserialize(PrintJobDraftOf(builder).ContentSnapshot)!;

        Assert.Equal("Single", snapshot.Lang.Mode);
        Assert.Equal("zh-CN", snapshot.Lang.Primary);
        Assert.Equal(FontCatalog.SimHei, snapshot.Fonts.Primary);
        // 单语也把全部已有语言键原样冻结（补打不重读库，§9.3）
        Assert.Equal("Kung Pao Chicken", Assert.Single(snapshot.Items).DishName["en-US"]);
    }

    [Fact]
    public void Primary_language_comes_from_rule_when_template_lang_mode_is_single()
    {
        // 模板只定 Single 类型；规则显式选 en-US → 生效主语言 = en-US（模板无需改）
        var builder = Base(primaryLang: "en-US")
            .WithDetail(PrintTestData.Detail1, PrintTestData.OrderA, PrintTestData.TableA, dishName: """{"zh-CN":"宫保鸡丁","en-US":"Kung Pao Chicken"}""");

        var snapshot = ContentSnapshotJson.Deserialize(PrintJobDraftOf(builder).ContentSnapshot)!;

        Assert.Equal("Single", snapshot.Lang.Mode);
        Assert.Equal("en-US", snapshot.Lang.Primary);
        Assert.Equal(FontCatalog.Arial, snapshot.Fonts.Primary);
        Assert.Equal("Kung Pao Chicken", Assert.Single(snapshot.Items).DishName["en-US"]);
    }

    [Fact]
    public void Same_dual_template_bound_to_two_rule_lang_combos_yields_both_without_touching_template()
    {
        // 新口径验收：同一双语模板（模板行完全不动）绑两套语言组合（中英 / 中繁）
        var builder = new PrintRowsBuilder()
            .WithStation(PrintTestData.StationHot, """{"zh-CN":"热菜"}""")
            .WithTable(PrintTestData.TableA, "A05", """{"zh-CN":"A05桌"}""")
            .WithTemplate(PrintTestData.TemplateSlip, kind: "ItemSlip", langMode: "Dual")
            .WithPrinter(PrintTestData.PrinterNet, ownerStationId: PrintTestData.StationHot)
            .WithRule(
                PrintTestData.StationHot,
                "Cook",
                "OnStageComplete",
                PrintTestData.TemplateSlip,
                PrintTestData.PrinterNet,
                primaryLang: "zh-CN",
                secondaryLang: "en-US")
            .WithRule(
                PrintTestData.StationCold,
                "Expo",
                "OnStageComplete",
                PrintTestData.TemplateSlip,
                PrintTestData.PrinterNet,
                primaryLang: "zh-CN",
                secondaryLang: "zh-TW")
            .WithOrder(PrintTestData.OrderA)
            .WithDetail(PrintTestData.Detail1, PrintTestData.OrderA, PrintTestData.TableA, dishName: """{"zh-CN":"宫保鸡丁","en-US":"Kung Pao Chicken","zh-TW":"宮保雞丁"}""");

        var rows = builder.Build();

        var englishHint = PrintRowsBuilder.PrintHint(PrintTestData.OrderA, PrintTestData.Detail1, stage: "Cook", stationId: PrintTestData.StationHot);
        var english = ContentSnapshotJson.Deserialize(
            Assert.Single(PrintTestData.Factory().Plan(rows, [englishHint], PrintTestData.Now).Jobs).ContentSnapshot)!;
        Assert.Equal("Dual", english.Lang.Mode);
        Assert.Equal("zh-CN", english.Lang.Primary);
        Assert.Equal("en-US", english.Lang.Secondary);
        Assert.Equal(FontCatalog.SimHei, english.Fonts.Primary);
        Assert.Equal(FontCatalog.Arial, english.Fonts.Secondary);

        var chineseHint = PrintRowsBuilder.PrintHint(PrintTestData.OrderA, PrintTestData.Detail1, stage: "Expo", stationId: PrintTestData.StationCold);
        var traditional = ContentSnapshotJson.Deserialize(
            Assert.Single(PrintTestData.Factory().Plan(rows, [chineseHint], PrintTestData.Now).Jobs).ContentSnapshot)!;
        Assert.Equal("Dual", traditional.Lang.Mode);
        Assert.Equal("zh-CN", traditional.Lang.Primary);
        Assert.Equal("zh-TW", traditional.Lang.Secondary);
        Assert.Equal(FontCatalog.NotoSansTC, traditional.Fonts.Secondary);
        Assert.Equal(PrintTestData.TemplateSlip, traditional.Template.Uid);
    }

    [Fact]
    public void Unavailable_font_in_chain_records_font_unavailable_warning()
    {
        // B1：模板绑 LiSu 但本机没有该字体文件（探测目录空）→ 仍裁剪成功 + Warnings 含 FontUnavailable:LiSu
        var builder = Base(bindings: """{"zh-CN":"LiSu"}""")
            .WithDetail(PrintTestData.Detail1, PrintTestData.OrderA, PrintTestData.TableA);

        var job = SingleJob(builder, PrintTestData.MissingResolver);
        var snapshot = ContentSnapshotJson.Deserialize(job.ContentSnapshot)!;

        Assert.Equal(FontCatalog.LiSu, snapshot.Fonts.Primary);
        Assert.Equal(FontCatalog.LiSu, snapshot.Fonts.PrimaryChain[0]);
        Assert.Contains("FontUnavailable:LiSu", snapshot.Warnings);
    }

    [Fact]
    public void Available_bundled_font_records_no_font_warning()
    {
        var builder = Base(bindings: """{"zh-CN":"NotoSansSC"}""")
            .WithDetail(PrintTestData.Detail1, PrintTestData.OrderA, PrintTestData.TableA);

        var job = SingleJob(builder, PrintTestData.BundledResolver);
        var snapshot = ContentSnapshotJson.Deserialize(job.ContentSnapshot)!;

        Assert.Equal(FontCatalog.NotoSansSC, snapshot.Fonts.Primary);
        Assert.DoesNotContain(snapshot.Warnings, w => w.StartsWith("FontUnavailable:", StringComparison.Ordinal));
    }

    [Fact]
    public void Plain_text_fields_are_frozen_as_single_language_object_under_store_main_language()
    {
        var builder = Base()
            .WithDetail(PrintTestData.Detail1, PrintTestData.OrderA, PrintTestData.TableA, dishName: "宫保鸡丁", tableNo: "A05");

        var snapshot = ContentSnapshotJson.Deserialize(PrintJobDraftOf(builder).ContentSnapshot)!;

        var item = Assert.Single(snapshot.Items);
        Assert.Equal(new[] { "zh-CN" }, item.DishName.Keys.ToArray());
        Assert.Equal("宫保鸡丁", item.DishName["zh-CN"]);
        Assert.Equal("鸟语花香桌", item.TableNo["zh-CN"]);        // 桌台名优先于 POS 桌台号
    }

    [Fact]
    public void Multiple_tables_are_joined_with_plus_and_linked_tables_fill_table_nos()
    {
        var builder = Base()
            .WithTable(PrintTestData.TableB, "C1", """{"zh-CN":"二楼包间","en-US":"Room 2"}""")
            .WithTableRel(PrintTestData.OrderA, PrintTestData.TableA, code: "A05")
            .WithTableRel(PrintTestData.OrderA, PrintTestData.TableB, code: "C1")
            .WithDetail(PrintTestData.Detail1, PrintTestData.OrderA, PrintTestData.TableA, lineNo: 1)
            .WithDetail(PrintTestData.Detail2, PrintTestData.OrderA, PrintTestData.TableB, lineNo: 2, tableNo: "C1");

        // 联台单据：整单两张桌按关联序用 '+' 连接（与裁剪了哪条明细无关）
        var snapshot = ContentSnapshotJson.Deserialize(PrintJobDraftOf(builder).ContentSnapshot)!;

        Assert.Equal("鸟语花香桌+二楼包间", snapshot.Meta.TableNo["zh-CN"]);
        Assert.Equal("Bird Table+Room 2", snapshot.Meta.TableNo["en-US"]);
        Assert.NotNull(snapshot.Meta.TableNos);
        Assert.Equal("鸟语花香桌+二楼包间", snapshot.Meta.TableNos!["zh-CN"]);
        Assert.Equal("鸟语花香桌", Assert.Single(snapshot.Items).TableNo["zh-CN"]);

        // 第二张桌的明细各自带自己的桌名（对联台第二台明细再出一张，行桌名=二楼包间）
        var second = PrintTestData.Factory().Plan(
            builder.Build(),
            [PrintRowsBuilder.PrintHint(PrintTestData.OrderA, PrintTestData.Detail2, stationId: PrintTestData.StationHot)],
            PrintTestData.Now);
        var secondSnapshot = ContentSnapshotJson.Deserialize(Assert.Single(second.Jobs).ContentSnapshot)!;
        Assert.Equal("二楼包间", Assert.Single(secondSnapshot.Items).TableNo["zh-CN"]);
    }

    [Fact]
    public void Single_table_order_has_null_table_nos()
    {
        var builder = Base()
            .WithTableRel(PrintTestData.OrderA, PrintTestData.TableA, code: "A05")
            .WithDetail(PrintTestData.Detail1, PrintTestData.OrderA, PrintTestData.TableA);

        var snapshot = ContentSnapshotJson.Deserialize(PrintJobDraftOf(builder).ContentSnapshot)!;
        Assert.Null(snapshot.Meta.TableNos);
        Assert.Equal("鸟语花香桌", snapshot.Meta.TableNo["zh-CN"]);
    }

    [Fact]
    public void Page_baseline_follows_printer_paper_width()
    {
        var rows = new PrintRowsBuilder()
            .WithStation(PrintTestData.StationHot)
            .WithTable(PrintTestData.TableA, "A05")
            .WithTemplate(PrintTestData.TemplateSlip)
            .WithPrinter(PrintTestData.PrinterNet, ownerStationId: PrintTestData.StationHot, paperWidth: "Mm80")
            .WithRule(PrintTestData.StationHot, "Cook", "OnStageComplete", PrintTestData.TemplateSlip, PrintTestData.PrinterNet)
            .WithOrder(PrintTestData.OrderA)
            .WithDetail(PrintTestData.Detail1, PrintTestData.OrderA, PrintTestData.TableA);

        var job = SingleJob(rows);
        var snapshot = ContentSnapshotJson.Deserialize(job.ContentSnapshot)!;

        Assert.Equal("Mm80", snapshot.PaperWidth);
        Assert.Equal(48, snapshot.Page.Columns);
        Assert.Equal(576, snapshot.Page.WidthDots);
        Assert.Equal(12, snapshot.Page.ColDot);
    }

    [Fact]
    public void Same_input_builds_byte_identical_snapshot_json()
    {
        var builder = Base(langMode: "Dual", secondaryLang: "en-US")
            .WithDetail(PrintTestData.Detail1, PrintTestData.OrderA, PrintTestData.TableA, dishName: """{"zh-CN":"宫保鸡丁","en-US":"Kung Pao Chicken"}""", taste: """{"zh-CN":"微辣"}""");

        var first = PrintJobDraftOf(builder);
        var second = PrintJobDraftOf(builder);

        Assert.NotEqual(first.Uid, second.Uid);
        Assert.Equal(first.IdempotencyKey, second.IdempotencyKey);
        Assert.Equal(first.ContentSnapshot, second.ContentSnapshot);
    }

    [Fact]
    public void Snapshot_query_dedupes_order_ids_from_hints()
    {
        var hints = new[]
        {
            PrintRowsBuilder.PrintHint(PrintTestData.OrderA, PrintTestData.Detail1),
            PrintRowsBuilder.PrintHint(PrintTestData.OrderB, PrintTestData.Detail2),
            PrintRowsBuilder.PrintHint(PrintTestData.OrderA, PrintTestData.Detail3),
        };

        var query = SnapshotQuery.FromHints(hints);

        Assert.Equal(new[] { PrintTestData.OrderA, PrintTestData.OrderB }, query.OrderIds);
    }

    private static PrintJobDraft PrintJobDraftOf(PrintRowsBuilder builder)
    {
        var plan = PrintTestData.Factory().Plan(
            builder.Build(),
            [PrintRowsBuilder.PrintHint(PrintTestData.OrderA, PrintTestData.Detail1, stationId: PrintTestData.StationHot)],
            PrintTestData.Now);
        return Assert.Single(plan.Jobs);
    }
}
