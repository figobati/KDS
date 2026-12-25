namespace Kds.Printing.Tests;

using System.Text.Json;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports;
using Kds.Printing.Queue;
using Kds.Printing.Snapshot;
using Xunit;

/// <summary>
/// <see cref="PrintJobFactory"/> 单测：路由 / 拆单聚合 / 幂等键（§9.2）/ RenderMode 裁决（§7.2）/
/// 触发点与优先级（§9.1 / §8.1）/ 作废（B17）。全内存，不连库。
/// </summary>
public sealed class PrintJobFactoryTests
{
    private static readonly string DishZhang = """{"zh-CN":"宫保鸡丁"}""";

    private static PrintRowsBuilder SlipScene(bool escPosPrinter = false, string? bindings = null)
    {
        return new PrintRowsBuilder()
            .WithStation(PrintTestData.StationHot, """{"zh-CN":"热菜","en-US":"Hot Wok"}""")
            .WithTable(PrintTestData.TableA, "A05", """{"zh-CN":"鸟语花香桌"}""")
            .WithTemplate(PrintTestData.TemplateSlip, kind: "ItemSlip", bindingsJson: bindings)
            .WithPrinter(PrintTestData.PrinterNet, ownerStationId: PrintTestData.StationHot, renderMode: escPosPrinter ? "EscPos" : "Image")
            .WithRule(PrintTestData.StationHot, "Cook", "OnStageComplete", PrintTestData.TemplateSlip, PrintTestData.PrinterNet)
            .WithOrder(PrintTestData.OrderA, orderSeq: "12")
            .WithDetail(PrintTestData.Detail1, PrintTestData.OrderA, PrintTestData.TableA, dishName: DishZhang, lineNo: 1, qty: "1");
    }

    [Fact]
    public void ItemSlip_single_hint_creates_one_pending_job_with_IS_key()
    {
        var rows = SlipScene().Build();
        var hint = PrintRowsBuilder.PrintHint(PrintTestData.OrderA, PrintTestData.Detail1, qty: 2m, stationId: PrintTestData.StationHot);

        var plan = PrintTestData.Factory().Plan(rows, [hint], PrintTestData.Now);

        var job = Assert.Single(plan.Jobs);
        Assert.Empty(plan.Cancels);
        Assert.Equal($"IS:{PrintTestData.Detail1:N}:Cook:OnStageComplete", job.IdempotencyKey);
        Assert.Equal(1, job.PrintIndex);
        Assert.Equal(PrintJobStatuses.Pending, job.Status);
        Assert.Equal(80, job.Priority);
        Assert.Equal(PrintTestData.PrinterNet, job.PrinterId);
        Assert.Null(job.ExecutorTerminalId);          // MasterDirect：ExecutorTerminalId 为空
        Assert.Equal(PrintTestData.TemplateSlip, job.TemplateId);
        Assert.Equal(1, job.TemplateVersion);
        Assert.Equal(Stage.Cook, job.Stage);
        Assert.Equal(PrintTestData.Detail1, job.DetailId);
        Assert.Equal(PrintTestData.TableA, job.TableId);
        Assert.Equal("鸟语花香桌", job.TableCodeSnapshot);
        Assert.Equal("宫保鸡丁", job.ItemNameSnapshot);
        Assert.Equal(PrintTestData.Now, job.CreatedAt);

        var snapshot = ContentSnapshotJson.Deserialize(job.ContentSnapshot)!;
        Assert.Equal("ItemSlip", snapshot.TemplateKind);
        Assert.Equal(PrintTestData.TemplateSlip, snapshot.Template.Uid);
        var item = Assert.Single(snapshot.Items);
        Assert.Equal(2m, item.Qty);                   // Qty 快照取触发当次 hint.Qty（§9.2）
        Assert.Equal(1, snapshot.Totals.ItemCount);
        Assert.Equal(2m, snapshot.Totals.TotalQty);
        Assert.Equal("12", snapshot.Meta.OrderSeq.ToString());
        Assert.Equal("kkn", snapshot.Meta.OperatorName);
        Assert.Equal(JsonValueKind.Object, snapshot.Template.BodyJson.ValueKind);
    }

    [Fact]
    public void No_matching_rule_or_trigger_none_produces_no_job_silently()
    {
        var rows = SlipScene().Build();
        var hint = PrintRowsBuilder.PrintHint(PrintTestData.OrderA, PrintTestData.Detail1, stage: "Expo", stationId: PrintTestData.StationHot);

        // 阶段不匹配（规则只有 Cook）
        Assert.Empty(PrintTestData.Factory().Plan(rows, [hint], PrintTestData.Now).Jobs);

        // 规则 Trigger=None（无纸化门店）→ 无 hint 命中
        var disabled = new PrintRowsBuilder()
            .WithStation(PrintTestData.StationHot)
            .WithTable(PrintTestData.TableA, "A05")
            .WithTemplate(PrintTestData.TemplateSlip)
            .WithPrinter(PrintTestData.PrinterNet, ownerStationId: PrintTestData.StationHot)
            .WithRule(PrintTestData.StationHot, "Cook", "None", PrintTestData.TemplateSlip, PrintTestData.PrinterNet)
            .WithOrder(PrintTestData.OrderA)
            .WithDetail(PrintTestData.Detail1, PrintTestData.OrderA, PrintTestData.TableA)
            .Build();
        var printHint = PrintRowsBuilder.PrintHint(PrintTestData.OrderA, PrintTestData.Detail1, stationId: PrintTestData.StationHot);
        Assert.Empty(PrintTestData.Factory().Plan(disabled, [printHint], PrintTestData.Now).Jobs);

        // 规则停用（IsEnabled=0）→ 静默不出单（B21）
        var rule = disabled.Rules[0];
        rule.IsEnabled = "0";
        rule.RuleTrigger = "OnStageComplete";
        Assert.Empty(PrintTestData.Factory().Plan(disabled, [printHint], PrintTestData.Now).Jobs);
    }

    [Fact]
    public void Station_falls_back_to_matched_station_ids_in_ascending_order()
    {
        var rows = new PrintRowsBuilder()
            .WithStation(PrintTestData.StationCold)
            .WithStation(PrintTestData.StationHot)
            .WithTable(PrintTestData.TableA, "A05")
            .WithTemplate(PrintTestData.TemplateSlip)
            .WithPrinter(PrintTestData.PrinterNet, ownerStationId: PrintTestData.StationHot)
            .WithRule(PrintTestData.StationHot, "Cook", "OnStageComplete", PrintTestData.TemplateSlip, PrintTestData.PrinterNet)
            .WithOrder(PrintTestData.OrderA)
            .WithDetail(PrintTestData.Detail1, PrintTestData.OrderA, PrintTestData.TableA)
            .Build();

        var hint = PrintRowsBuilder.PrintHint(
            PrintTestData.OrderA,
            PrintTestData.Detail1,
            stationId: null,
            matchedStationIds: [PrintTestData.StationCold, PrintTestData.StationHot]);

        var job = Assert.Single(PrintTestData.Factory().Plan(rows, [hint], PrintTestData.Now).Jobs);
        Assert.Equal(PrintTestData.StationHot, job.StationId);   // 冷菜档无规则 → 兜底到热菜档
    }

    [Fact]
    public void Two_state_store_wildcard_stage_matches_only_star_rule_and_key_contains_star()
    {
        var rows = new PrintRowsBuilder()
            .WithStation(PrintTestData.StationHot)
            .WithTable(PrintTestData.TableA, "A05")
            .WithTemplate(PrintTestData.TemplateSlip)
            .WithPrinter(PrintTestData.PrinterNet, ownerStationId: PrintTestData.StationHot)
            .WithRule(PrintTestData.StationHot, "*", "OnStageComplete", PrintTestData.TemplateSlip, PrintTestData.PrinterNet, uid: Guid.NewGuid())
            .WithRule(PrintTestData.StationHot, "Cook", "OnOrderDone", PrintTestData.TemplateSlip, PrintTestData.PrinterNet, uid: Guid.NewGuid())
            .WithOrder(PrintTestData.OrderA)
            .WithDetail(PrintTestData.Detail1, PrintTestData.OrderA, PrintTestData.TableA)
            .Build();

        var hint = PrintRowsBuilder.PrintHint(PrintTestData.OrderA, PrintTestData.Detail1, stage: "*", stationId: PrintTestData.StationHot);
        var job = Assert.Single(PrintTestData.Factory().Plan(rows, [hint], PrintTestData.Now).Jobs);

        Assert.Equal($"IS:{PrintTestData.Detail1:N}:*:OnStageComplete", job.IdempotencyKey);
        Assert.Null(job.Stage);                                   // 二态：阶段列空、键里是 *
        var snapshot = ContentSnapshotJson.Deserialize(job.ContentSnapshot)!;
        Assert.Null(snapshot.Meta.Stage);
    }

    [Fact]
    public void ItemSummary_aggregates_by_merge_key_into_one_job_and_splits_different_dishes()
    {
        var rows = new PrintRowsBuilder()
            .WithStation(PrintTestData.StationHot)
            .WithTable(PrintTestData.TableA, "A05", """{"zh-CN":"鸟语花香桌"}""")
            .WithTable(PrintTestData.TableB, "C1")
            .WithTemplate(PrintTestData.TemplateSummary, kind: "ItemSummary")
            .WithPrinter(PrintTestData.PrinterNet, ownerStationId: PrintTestData.StationHot)
            .WithRule(PrintTestData.StationHot, "Cook", "OnStageComplete", PrintTestData.TemplateSummary, PrintTestData.PrinterNet)
            .WithOrder(PrintTestData.OrderA)
            .WithDetail(PrintTestData.Detail1, PrintTestData.OrderA, PrintTestData.TableA, dishName: DishZhang, lineNo: 1, qty: "3")
            .WithDetail(PrintTestData.Detail2, PrintTestData.OrderA, PrintTestData.TableB, dishName: DishZhang, lineNo: 2, qty: "2", tableNo: "C1")
            .WithDetail(PrintTestData.Detail3, PrintTestData.OrderA, PrintTestData.TableB, dishName: """{"zh-CN":"莴苣炒蛋"}""", lineNo: 3, qty: "1", tableNo: "C1")
            .Build();

        var hints = new[]
        {
            PrintRowsBuilder.PrintHint(PrintTestData.OrderA, PrintTestData.Detail1, qty: 3m, stationId: PrintTestData.StationHot),
            PrintRowsBuilder.PrintHint(PrintTestData.OrderA, PrintTestData.Detail2, qty: 2m, stationId: PrintTestData.StationHot),
            PrintRowsBuilder.PrintHint(PrintTestData.OrderA, PrintTestData.Detail3, qty: 1m, stationId: PrintTestData.StationHot),
        };

        var plan = PrintTestData.Factory().Plan(rows, hints, PrintTestData.Now);

        Assert.Equal(2, plan.Jobs.Count);                       // 宫保鸡丁 1 张 + 莴苣炒蛋 1 张
        var chicken = plan.Jobs[0];
        Assert.StartsWith("IM:", chicken.IdempotencyKey);
        Assert.EndsWith(":Cook:OnStageComplete", chicken.IdempotencyKey);
        Assert.Equal(16, chicken.IdempotencyKey.Split(':')[1].Length);   // IM:{sha1hex16}:…
        Assert.Equal(PrintJobStatuses.Pending, chicken.Status);

        var snapshot = ContentSnapshotJson.Deserialize(chicken.ContentSnapshot)!;
        Assert.Equal("ItemSummary", snapshot.TemplateKind);
        Assert.Equal(2, snapshot.Items.Count);
        Assert.Equal(1, snapshot.Totals.ItemCount);             // ItemSummary：涉及品项数恒 1
        Assert.Equal(5m, snapshot.Totals.TotalQty);             // 该品项本次总份数
        Assert.Equal("宫保鸡丁", chicken.ItemNameSnapshot);       // 单品类单 → 品项名快照
        Assert.Null(chicken.TableId);                           // 跨桌台 → 无单桌台
        Assert.Equal("鸟语花香桌+C1", chicken.TableCodeSnapshot);

        // 同 MergeKey 重复 hint 不重复出单（同键归一组）
        var again = PrintTestData.Factory().Plan(rows, [hints[0], hints[0]], PrintTestData.Now);
        Assert.Single(again.Jobs);
        Assert.Equal(chicken.IdempotencyKey, again.Jobs[0].IdempotencyKey);
    }

    [Fact]
    public void OrderSummary_aggregates_by_order_into_one_job_and_separates_orders()
    {
        var rows = new PrintRowsBuilder()
            .WithStation(PrintTestData.StationHot)
            .WithTable(PrintTestData.TableA, "A05")
            .WithTable(PrintTestData.TableB, "C1")
            .WithTemplate(PrintTestData.TemplateOrder, kind: "OrderSummary")
            .WithPrinter(PrintTestData.PrinterNet, ownerStationId: PrintTestData.StationHot)
            .WithRule(PrintTestData.StationHot, "Cook", "OnStageComplete", PrintTestData.TemplateOrder, PrintTestData.PrinterNet)
            .WithOrder(PrintTestData.OrderA, posOrderNo: "A001")
            .WithOrder(PrintTestData.OrderB, posOrderNo: "B001")
            .WithDetail(PrintTestData.Detail1, PrintTestData.OrderA, PrintTestData.TableA, dishName: DishZhang, lineNo: 1, qty: "1")
            .WithDetail(PrintTestData.Detail2, PrintTestData.OrderA, PrintTestData.TableA, dishName: """{"zh-CN":"莴苣炒蛋"}""", lineNo: 2, qty: "2")
            .WithDetail(PrintTestData.Detail3, PrintTestData.OrderB, PrintTestData.TableB, dishName: """{"zh-CN":"鱼香肉丝"}""", lineNo: 1, qty: "1")
            .Build();

        var hintA1 = PrintRowsBuilder.PrintHint(PrintTestData.OrderA, PrintTestData.Detail1, stationId: PrintTestData.StationHot);
        var hintA2 = PrintRowsBuilder.PrintHint(PrintTestData.OrderA, PrintTestData.Detail2, qty: 2m, stationId: PrintTestData.StationHot);
        var hintB = PrintRowsBuilder.PrintHint(PrintTestData.OrderB, PrintTestData.Detail3, stationId: PrintTestData.StationHot);

        var plan = PrintTestData.Factory().Plan(rows, [hintA1, hintA2, hintB], PrintTestData.Now);

        Assert.Equal(2, plan.Jobs.Count);                        // 两个订单各 1 张
        var jobA = plan.Jobs[0];
        Assert.Equal($"OS:{PrintTestData.OrderA:N}:Cook:OnStageComplete", jobA.IdempotencyKey);
        var snapshot = ContentSnapshotJson.Deserialize(jobA.ContentSnapshot)!;
        Assert.Equal(2, snapshot.Items.Count);
        Assert.Equal(2, snapshot.Totals.ItemCount);              // 涉及明细行数（非份数之和）
        Assert.Equal(3m, snapshot.Totals.TotalQty);
        Assert.Null(jobA.ItemNameSnapshot);                      // 整单多品项 → 无品项名快照
        Assert.Null(jobA.DetailId);                              // 聚合单：首条或空
        Assert.Equal(PrintTestData.OrderB, plan.Jobs[1].OrderId);
    }

    [Fact]
    public void OrderDone_hint_without_detail_prints_whole_order()
    {
        var rows = new PrintRowsBuilder()
            .WithStation(PrintTestData.StationHot)
            .WithTable(PrintTestData.TableA, "A05")
            .WithTemplate(PrintTestData.TemplateOrder, kind: "OrderSummary")
            .WithPrinter(PrintTestData.PrinterNet, ownerStationId: PrintTestData.StationHot)
            .WithRule(PrintTestData.StationHot, "*", "OnOrderDone", PrintTestData.TemplateOrder, PrintTestData.PrinterNet)
            .WithOrder(PrintTestData.OrderA, posOrderNo: "A001")
            .WithDetail(PrintTestData.Detail1, PrintTestData.OrderA, PrintTestData.TableA, dishName: DishZhang, lineNo: 1, qty: "1")
            .WithDetail(PrintTestData.Detail2, PrintTestData.OrderA, PrintTestData.TableA, dishName: """{"zh-CN":"莴苣炒蛋"}""", lineNo: 2, qty: "2")
            .Build();

        var hint = PrintRowsBuilder.PrintHint(
            PrintTestData.OrderA,
            detailId: null,
            trigger: "OnOrderDone",
            stage: "*",
            stationId: PrintTestData.StationHot);

        var job = Assert.Single(PrintTestData.Factory().Plan(rows, [hint], PrintTestData.Now).Jobs);
        Assert.Equal($"OS:{PrintTestData.OrderA:N}:*:OnOrderDone", job.IdempotencyKey);
        Assert.Equal(40, job.Priority);
        var snapshot = ContentSnapshotJson.Deserialize(job.ContentSnapshot)!;
        Assert.Equal(2, snapshot.Items.Count);                   // 整单全部明细
        Assert.Equal(3m, snapshot.Totals.TotalQty);
    }

    [Fact]
    public void Remind_trigger_routes_with_priority_60()
    {
        var rows = new PrintRowsBuilder()
            .WithStation(PrintTestData.StationHot)
            .WithTable(PrintTestData.TableA, "A05")
            .WithTemplate(PrintTestData.TemplateSlip)
            .WithPrinter(PrintTestData.PrinterNet, ownerStationId: PrintTestData.StationHot)
            .WithRule(PrintTestData.StationHot, "Cook", "OnRemind", PrintTestData.TemplateSlip, PrintTestData.PrinterNet)
            .WithOrder(PrintTestData.OrderA)
            .WithDetail(PrintTestData.Detail1, PrintTestData.OrderA, PrintTestData.TableA, isRush: true)
            .Build();

        var hint = PrintRowsBuilder.PrintHint(PrintTestData.OrderA, PrintTestData.Detail1, trigger: "OnRemind", stationId: PrintTestData.StationHot);
        var job = Assert.Single(PrintTestData.Factory().Plan(rows, [hint], PrintTestData.Now).Jobs);
        Assert.Equal(60, job.Priority);
        Assert.Equal($"IS:{PrintTestData.Detail1:N}:Cook:OnRemind", job.IdempotencyKey);
        var snapshot = ContentSnapshotJson.Deserialize(job.ContentSnapshot)!;
        Assert.Equal("加急", snapshot.Meta.Flags);
    }

    [Fact]
    public void Image_printer_never_forced()
    {
        var rows = SlipScene(escPosPrinter: false).Build();
        var hint = PrintRowsBuilder.PrintHint(PrintTestData.OrderA, PrintTestData.Detail1, stationId: PrintTestData.StationHot);
        var job = Assert.Single(PrintTestData.Factory().Plan(rows, [hint], PrintTestData.Now).Jobs);

        Assert.Equal("Image", job.RenderMode);
        Assert.Equal("Printer", job.RenderModeSource);
    }

    [Fact]
    public void EscPos_printer_with_default_bindings_is_forced_to_image_by_font()
    {
        // B4：默认模板 FontBindingsJson={} → DefaultForLang(zh-CN)=SimHei ≠ Builtin → ForcedByFont
        var rows = SlipScene(escPosPrinter: true).Build();
        var hint = PrintRowsBuilder.PrintHint(PrintTestData.OrderA, PrintTestData.Detail1, stationId: PrintTestData.StationHot);
        var job = Assert.Single(PrintTestData.Factory().Plan(rows, [hint], PrintTestData.Now).Jobs);

        Assert.Equal("Image", job.RenderMode);
        Assert.Equal("ForcedByFont", job.RenderModeSource);
        var snapshot = ContentSnapshotJson.Deserialize(job.ContentSnapshot)!;
        Assert.Equal("Image", snapshot.RenderMode);
        Assert.Equal("ForcedByFont", snapshot.RenderModeSource);
    }

    [Fact]
    public void EscPos_printer_with_builtin_binding_stays_escpos()
    {
        var rows = SlipScene(escPosPrinter: true, bindings: """{"*":"Builtin"}""").Build();
        var hint = PrintRowsBuilder.PrintHint(PrintTestData.OrderA, PrintTestData.Detail1, stationId: PrintTestData.StationHot);
        var job = Assert.Single(PrintTestData.Factory().Plan(rows, [hint], PrintTestData.Now).Jobs);

        Assert.Equal("EscPos", job.RenderMode);
        Assert.Equal("Printer", job.RenderModeSource);
        var snapshot = ContentSnapshotJson.Deserialize(job.ContentSnapshot)!;
        Assert.Equal("Builtin", snapshot.Fonts.Primary);
        Assert.Equal(new[] { "NotoSansSC", "NotoSansLatin" }, snapshot.Fonts.PrimaryChain);   // Builtin 不进 Image 链
    }

    [Fact]
    public void EscPos_printer_with_builtin_but_dual_language_is_forced_by_lang()
    {
        var rows = new PrintRowsBuilder()
            .WithStation(PrintTestData.StationHot)
            .WithTable(PrintTestData.TableA, "A05")
            .WithTemplate(PrintTestData.TemplateSlip, bindingsJson: """{"*":"Builtin"}""", langMode: "Dual", secondaryLang: "en-US")
            .WithPrinter(PrintTestData.PrinterNet, ownerStationId: PrintTestData.StationHot, renderMode: "EscPos")
            .WithRule(PrintTestData.StationHot, "Cook", "OnStageComplete", PrintTestData.TemplateSlip, PrintTestData.PrinterNet)
            .WithOrder(PrintTestData.OrderA)
            .WithDetail(PrintTestData.Detail1, PrintTestData.OrderA, PrintTestData.TableA, dishName: """{"zh-CN":"宫保鸡丁","en-US":"Kung Pao Chicken"}""")
            .Build();

        var hint = PrintRowsBuilder.PrintHint(PrintTestData.OrderA, PrintTestData.Detail1, stationId: PrintTestData.StationHot);
        var job = Assert.Single(PrintTestData.Factory().Plan(rows, [hint], PrintTestData.Now).Jobs);
        Assert.Equal("Image", job.RenderMode);
        Assert.Equal("ForcedByLang", job.RenderModeSource);
    }

    [Fact]
    public void EscPos_printer_with_builtin_but_unencodable_text_is_forced_by_encoding()
    {
        var rows = new PrintRowsBuilder()
            .WithStation(PrintTestData.StationHot)
            .WithTable(PrintTestData.TableA, "A05")
            .WithTemplate(PrintTestData.TemplateSlip, bindingsJson: """{"*":"Builtin"}""")
            .WithPrinter(PrintTestData.PrinterNet, ownerStationId: PrintTestData.StationHot, renderMode: "EscPos")
            .WithRule(PrintTestData.StationHot, "Cook", "OnStageComplete", PrintTestData.TemplateSlip, PrintTestData.PrinterNet)
            .WithOrder(PrintTestData.OrderA)
            .WithDetail(PrintTestData.Detail1, PrintTestData.OrderA, PrintTestData.TableA, dishName: DishZhang)
            .Build();

        // 字面文本含孤立代理项（非法 UTF-16，GB18030 严格编码不可编码）→ 裁决拦成 Image/ForcedByEncoding
        var hint = PrintRowsBuilder.PrintHint(PrintTestData.OrderA, PrintTestData.Detail1, stationId: PrintTestData.StationHot, operatorName: "kkn\uD800");
        var job = Assert.Single(PrintTestData.Factory().Plan(rows, [hint], PrintTestData.Now).Jobs);
        Assert.Equal("Image", job.RenderMode);
        Assert.Equal("ForcedByEncoding", job.RenderModeSource);
    }

    [Fact]
    public void Cancel_hints_become_cancel_filters_and_never_create_jobs()
    {
        var rows = SlipScene().Build();

        var staged = PrintRowsBuilder.CancelHint(PrintTestData.OrderA, PrintTestData.Detail1, stage: "Cook");
        var anyStage = PrintRowsBuilder.CancelHint(PrintTestData.OrderA, PrintTestData.Detail1, stage: "*");
        var dud = PrintRowsBuilder.CancelHint(PrintTestData.OrderA, detailId: null);

        var plan = PrintTestData.Factory().Plan(rows, [staged, anyStage, dud, staged], PrintTestData.Now);

        Assert.Empty(plan.Jobs);
        Assert.Equal(2, plan.Cancels.Count);                    // 重复去重；无 DetailId 静默忽略
        Assert.Equal(PrintRowsBuilder.StoreIdValue, plan.Cancels[0].StoreId);
        Assert.Equal(PrintTestData.Detail1, plan.Cancels[0].DetailId);
        Assert.False(plan.Cancels[0].AnyStage);
        Assert.Equal(Stage.Cook, plan.Cancels[0].Stage);
        Assert.True(plan.Cancels[1].AnyStage);
        Assert.Null(plan.Cancels[1].Stage);
    }

    [Fact]
    public void Rule_without_printer_auto_selects_master_direct_then_highest_priority_terminal()
    {
        // C10 / §16.3 去重规则：MasterDirect（ExecutorTerminalId 空）优先
        var rowsMaster = new PrintRowsBuilder()
            .WithStation(PrintTestData.StationHot)
            .WithTable(PrintTestData.TableA, "A05")
            .WithTemplate(PrintTestData.TemplateSlip)
            .WithPrinter(PrintTestData.PrinterAlt, ownerStationId: PrintTestData.StationHot, executorTerminalId: PrintTestData.TerminalA)
            .WithPrinter(PrintTestData.PrinterNet, ownerStationId: PrintTestData.StationHot)
            .WithRule(PrintTestData.StationHot, "Cook", "OnStageComplete", PrintTestData.TemplateSlip, printerId: null)
            .WithOrder(PrintTestData.OrderA)
            .WithDetail(PrintTestData.Detail1, PrintTestData.OrderA, PrintTestData.TableA)
            .Build();

        var hint = PrintRowsBuilder.PrintHint(PrintTestData.OrderA, PrintTestData.Detail1, stationId: PrintTestData.StationHot);
        var job = Assert.Single(PrintTestData.Factory().Plan(rowsMaster, [hint], PrintTestData.Now).Jobs);
        Assert.Equal(PrintTestData.PrinterNet, job.PrinterId);
        Assert.Null(job.ExecutorTerminalId);

        // 无 MasterDirect → TerminalDirect 中执行终端 PrintPriority 最高者
        var rowsTerminal = new PrintRowsBuilder()
            .WithStation(PrintTestData.StationHot)
            .WithTable(PrintTestData.TableA, "A05")
            .WithTemplate(PrintTestData.TemplateSlip)
            .WithTerminal(PrintTestData.TerminalA, printPriority: 3)
            .WithTerminal(PrintTestData.TerminalB, printPriority: 9)
            .WithPrinter(PrintTestData.PrinterNet, ownerStationId: PrintTestData.StationHot, executorTerminalId: PrintTestData.TerminalA)
            .WithPrinter(PrintTestData.PrinterAlt, ownerStationId: PrintTestData.StationHot, executorTerminalId: PrintTestData.TerminalB)
            .WithRule(PrintTestData.StationHot, "Cook", "OnStageComplete", PrintTestData.TemplateSlip, printerId: null)
            .WithOrder(PrintTestData.OrderA)
            .WithDetail(PrintTestData.Detail1, PrintTestData.OrderA, PrintTestData.TableA)
            .Build();

        var terminalJob = Assert.Single(PrintTestData.Factory().Plan(rowsTerminal, [hint], PrintTestData.Now).Jobs);
        Assert.Equal(PrintTestData.PrinterAlt, terminalJob.PrinterId);
        Assert.Equal(PrintTestData.TerminalB, terminalJob.ExecutorTerminalId);

        // 无任何可用打印机 → 不生成任务（C10）
        var rowsNone = new PrintRowsBuilder()
            .WithStation(PrintTestData.StationHot)
            .WithTable(PrintTestData.TableA, "A05")
            .WithTemplate(PrintTestData.TemplateSlip)
            .WithRule(PrintTestData.StationHot, "Cook", "OnStageComplete", PrintTestData.TemplateSlip, printerId: null)
            .WithOrder(PrintTestData.OrderA)
            .WithDetail(PrintTestData.Detail1, PrintTestData.OrderA, PrintTestData.TableA)
            .Build();
        Assert.Empty(PrintTestData.Factory().Plan(rowsNone, [hint], PrintTestData.Now).Jobs);
    }

    [Fact]
    public void Rule_pointing_to_deleted_template_is_skipped_silently()
    {
        var rows = SlipScene().Build();
        rows.Templates[0].IsDeleted = "1";
        var hint = PrintRowsBuilder.PrintHint(PrintTestData.OrderA, PrintTestData.Detail1, stationId: PrintTestData.StationHot);
        Assert.Empty(PrintTestData.Factory().Plan(rows, [hint], PrintTestData.Now).Jobs);
    }
}
