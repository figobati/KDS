namespace Kds.Printing.Tests;

using Kds.Infrastructure.Seed;
using Kds.Printing;
using Kds.Printing.Fonts;
using Kds.Printing.Layout;
using Kds.Printing.Templates;
using Xunit;

/// <summary>
/// 布局引擎（设计 §3.5–§3.7）：H1 底边对齐、OrderSummary「名称放不下」规则、TasteLayout 三排法、
/// ItemSummary / ItemSlip 语义、TableHeader 自动 Divider、Spacer / Column GapDots、FontUnavailable 告警。
/// </summary>
public sealed class LayoutEngineTests
{
    private static readonly LayoutEngine Engine = LayoutTestFixtures.Engine;
    private static readonly TextWidthMeasurer Measurer = LayoutTestFixtures.Measurer;

    private static LayoutPage Render(LayoutDocument doc) => Engine.Layout(doc);

    private static string[] Texts(LayoutPage page) => LayoutTestFixtures.RowTexts(page).ToArray();

    // ── H1 底边对齐（同行多字号共用 baseline） ─────────────────────────────

    [Fact]
    public void H1_RowWithMixedSizes_SharesBaseline_HeightIsMaxAscentPlusMaxDescentPlus2()
    {
        var tree = LayoutTestFixtures.Tree(
            """
            { "Type": "Row", "Children": [
                { "Type": "Var", "Props": { "Name": "Qty", "Size": 6 } },
                { "Type": "Var", "Props": { "Name": "Unit", "Size": 0 } }
            ] }
            """,
            "ItemSlip");

        var page = Render(LayoutTestFixtures.Document(tree, TemplateKind.ItemSlip));

        var row = Assert.Single(page.Rows);
        Assert.Equal(2, row.Runs.Count);
        Assert.Equal(72, row.Runs[0].FontPx); // size 6 → 24 × 3
        Assert.Equal(24, row.Runs[1].FontPx); // size 0
        Assert.True(row.Runs[0].FontPx > row.Runs[1].FontPx);

        // H1：全行唯一基线 = Top + maxAscent；反向断言不是顶对齐/底对齐
        var expectedBaseline = row.Top + row.Ascent;
        Assert.Equal(expectedBaseline, row.BaselineY);
        Assert.All(row.Runs, run => Assert.Equal(expectedBaseline, run.BaselineY));
        Assert.Equal(72, row.Runs.Max(r => r.FontPx));
        Assert.Equal(72, row.Runs[0].FontPx);
        Assert.Equal(row.Ascent + row.Descent + 2, row.Height);
        Assert.True(row.Height > 72);
        Assert.NotEqual(row.Top, row.Runs[1].BaselineY);
    }

    [Fact]
    public void H1_AllRows_KeepBaselineInvariant_AndRowsStackWithoutOverlap()
    {
        var tree = LayoutTestFixtures.Tree(
            """
            { "Type": "Column", "Children": [
                { "Type": "Text", "Props": { "Key": "print.title.itemSlip", "Args": { "station": "StationName" }, "Size": 1, "Align": "Center" } },
                { "Type": "ItemNameBlock", "Props": { "Variant": "DishWithTaste", "Size": 6, "Align": "Center" } },
                { "Type": "Text", "Props": { "Key": "print.label.qty", "Args": { "qty": "Qty", "unit": "Unit" }, "Size": 1, "Align": "Center" } }
            ] }
            """,
            "ItemSlip");
        var item = LayoutTestFixtures.Item("黑胡椒牛肉粒", tasteZh: "微辣");

        var page = Render(LayoutTestFixtures.Document(tree, TemplateKind.ItemSlip, [item]));
        var expectedTop = 0;
        foreach (var row in page.Rows)
        {
            Assert.Equal(expectedTop, row.Top);
            Assert.Equal(row.Top + row.Ascent, row.BaselineY);
            Assert.All(row.Runs, run => Assert.Equal(row.BaselineY, run.BaselineY));
            Assert.Equal(row.Ascent + row.Descent + 2, row.Height);
            expectedTop += row.Height;
        }

        Assert.Equal(expectedTop, page.HeightDots);
    }

    // ── OrderSummary「名称放不下」规则 ──────────────────────────────────

    private const string OrderSummaryRowNode = """
        { "Type": "TableRow", "Props": { "Columns": ["Dish", "Unit", "Qty"], "WrapRule": "Auto" } }
        """;

    [Fact]
    public void OrderSummary_ShortDishName_FitsDishColumn_SingleRowDishUnitQty()
    {
        var tree = LayoutTestFixtures.Tree(OrderSummaryRowNode, "OrderSummary");
        // 6 个汉字 × 24 = 144 ≤ 菜品列预算 20×12 = 240
        var item = LayoutTestFixtures.Item("黑胡椒牛肉粒", unit: "份", qty: 1);

        var page = Render(LayoutTestFixtures.Document(tree, TemplateKind.OrderSummary, [item]));

        var row = Assert.Single(page.Rows);
        Assert.Equal(3, row.Runs.Count);

        var dish = row.Runs[0];
        Assert.Equal("黑胡椒牛肉粒", dish.Text);
        Assert.Equal(0m, dish.X);
        Assert.Equal(144m, dish.Width);

        var unit = row.Runs[1];
        Assert.Equal("份", unit.Text);
        Assert.Equal(264m, unit.X); // 单位列内容盒 252..300 居中：(48-24)/2 = 12 → 252+12

        var qty = row.Runs[2];
        Assert.Equal("1", qty.Text);
        Assert.Equal(384m, qty.X + qty.Width); // 数量列右对齐到 384
    }

    [Fact]
    public void OrderSummary_DishNameExactlyFitsDishColumn_DoesNotOverflow()
    {
        var tree = LayoutTestFixtures.Tree(OrderSummaryRowNode, "OrderSummary");
        // 10 个汉字 × 24 = 240 == 菜品列预算（<= 判放得下）
        var item = LayoutTestFixtures.Item("黑胡椒牛肉粒一二三四");

        var page = Render(LayoutTestFixtures.Document(tree, TemplateKind.OrderSummary, [item]));

        var row = Assert.Single(page.Rows);
        Assert.Equal("黑胡椒牛肉粒一二三四", row.Runs[0].Text);
        Assert.Equal(240m, row.Runs[0].Width);
    }

    [Fact]
    public void OrderSummary_LongDishNameOverflows_NameOwnFullWidthRows_ThenUnitQtyNextRow()
    {
        var tree = LayoutTestFixtures.Tree(OrderSummaryRowNode, "OrderSummary");
        // 11 个汉字 × 24 = 264 > 240 → 菜名独占整行（整行宽 384 折行），单位/数量另起一行
        var dishName = "黑胡椒牛肉粒一二三四五";
        var item = LayoutTestFixtures.Item(dishName, unit: "份", qty: 2);

        var page = Render(LayoutTestFixtures.Document(tree, TemplateKind.OrderSummary, [item]));

        Assert.Equal(2, page.Rows.Count);

        // 第 1 行：菜名整段（11 字 = 264 ≤ 384 → 单行全宽，左对齐 X=0）
        var dishRow = page.Rows[0];
        Assert.Equal(dishName, string.Concat(dishRow.Runs.Select(r => r.Text)));
        Assert.Equal(0m, dishRow.Runs[0].X);

        // 第 2 行：单位/数量按原列盒（无菜名 run）
        var secondRow = page.Rows[1];
        Assert.Equal(2, secondRow.Runs.Count);
        Assert.Equal("份", secondRow.Runs[0].Text);
        Assert.Equal(264m, secondRow.Runs[0].X);
        Assert.Equal("2", secondRow.Runs[1].Text);
        Assert.Equal(384m, secondRow.Runs[1].X + secondRow.Runs[1].Width);
    }

    [Fact]
    public void OrderSummary_VeryLongDishName_WrapsAtFullWidth_WithContinuationIndent2Cols_NoTruncation()
    {
        var tree = LayoutTestFixtures.Tree(OrderSummaryRowNode, "OrderSummary");
        // 17 个汉字 = 408 dots > 384：第 1 行 16 字（384），第 2 行 1 字，续行缩进 2 列 = 24
        var dishName = "黑胡椒牛肉粒特别加长版超长菜名测试";
        Assert.Equal(17, dishName.Length);
        var item = LayoutTestFixtures.Item(dishName, unit: "份", qty: 1);

        var page = Render(LayoutTestFixtures.Document(tree, TemplateKind.OrderSummary, [item]));

        Assert.Equal(3, page.Rows.Count);
        var dishRow1 = page.Rows[0];
        var dishRow2 = page.Rows[1];
        var unitQtyRow = page.Rows[2];

        Assert.Equal(0m, dishRow1.Runs[0].X);
        Assert.Equal(16, string.Concat(dishRow1.Runs.Select(r => r.Text)).Length);
        Assert.Equal(24m, dishRow2.Runs[0].X); // 续行缩进 2 列
        Assert.Equal(1, string.Concat(dishRow2.Runs.Select(r => r.Text)).Length);

        // 不截断：拼接 = 原名，且无省略号
        var joined = string.Concat(dishRow1.Runs.Select(r => r.Text)) + string.Concat(dishRow2.Runs.Select(r => r.Text));
        Assert.Equal(dishName, joined);
        Assert.DoesNotContain("…", joined);

        Assert.Equal(2, unitQtyRow.Runs.Count);
        Assert.Equal("份", unitQtyRow.Runs[0].Text);
        Assert.Equal(264m, unitQtyRow.Runs[0].X);
        Assert.Equal("1", unitQtyRow.Runs[1].Text);

        // 三个物理行底边对齐各自独立，行间不重叠
        for (var i = 1; i < page.Rows.Count; i++)
            Assert.Equal(page.Rows[i - 1].Top + page.Rows[i - 1].Height, page.Rows[i].Top);
    }

    [Fact]
    public void OrderSummary_WrapRuleNever_LongDishStaysSingleRowInDishBox()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "TableRow", "Props": { "Columns": ["Dish", "Unit", "Qty"], "WrapRule": "Never" } }""",
            "OrderSummary");
        var dishName = "黑胡椒牛肉粒特别加长版超长菜名测试";
        var item = LayoutTestFixtures.Item(dishName, unit: "份", qty: 1);

        var page = Render(LayoutTestFixtures.Document(tree, TemplateKind.OrderSummary, [item]));

        var row = Assert.Single(page.Rows);
        Assert.Equal(3, row.Runs.Count);
        Assert.Equal(dishName, row.Runs[0].Text); // 不折行不截断
        Assert.Equal(0m, row.Runs[0].X);
        Assert.Equal(264m, row.Runs[1].X);
        Assert.Equal(384m, row.Runs[2].X + row.Runs[2].Width);
    }

    // ── TasteLayout 三排法 ────────────────────────────────────────────────

    private const string OrderSummaryWithTasteLine = """
        { "Type": "Column", "Children": [
            { "Type": "TableRow", "Props": { "Columns": ["Dish", "Unit", "Qty"], "WrapRule": "Auto" } },
            { "Type": "TasteLine", "Props": { "IndentCols": 2, "Prefix": "-" } }
        ] }
        """;

    [Fact]
    public void TasteLayout_OwnLine_TasteLineWithPrefixAndIndent2Cols()
    {
        var tree = LayoutTestFixtures.Tree(OrderSummaryWithTasteLine, "OrderSummary");
        var item = LayoutTestFixtures.Item("宫保鸡丁", tasteZh: "微辣");

        var page = Render(LayoutTestFixtures.Document(tree, TemplateKind.OrderSummary, [item], tasteLayout: TemplateTasteLayout.OwnLine));

        Assert.Equal(2, page.Rows.Count);
        Assert.Equal(3, page.Rows[0].Runs.Count); // Dish|Unit|Qty
        var tasteRun = page.Rows[1].Runs[0];
        Assert.Equal("-微辣", tasteRun.Text);
        Assert.Equal(24m, tasteRun.X); // IndentCols=2 → 24 dots
        Assert.False(tasteRun.IsSecondary);
        // TableRow 里没有做法
        Assert.DoesNotContain("微辣", string.Concat(page.Rows[0].Runs.Select(r => r.Text)));
    }

    [Fact]
    public void TasteLayout_OwnLine_EmptyTaste_NoTasteRowNoEmptyRow()
    {
        var tree = LayoutTestFixtures.Tree(OrderSummaryWithTasteLine, "OrderSummary");
        var item = LayoutTestFixtures.Item("宫保鸡丁");

        var page = Render(LayoutTestFixtures.Document(tree, TemplateKind.OrderSummary, [item], tasteLayout: TemplateTasteLayout.OwnLine));

        Assert.Single(page.Rows);
        Assert.DoesNotContain(Texts(page), t => t.Contains('-'));
    }

    [Fact]
    public void TasteLayout_Column_OwnLineTasteLineSkipped_ForOrderSummary()
    {
        var tree = LayoutTestFixtures.Tree(OrderSummaryWithTasteLine, "OrderSummary");
        var item = LayoutTestFixtures.Item("宫保鸡丁", tasteZh: "微辣");

        var page = Render(LayoutTestFixtures.Document(tree, TemplateKind.OrderSummary, [item], tasteLayout: TemplateTasteLayout.Column));

        // TasteLayout=Column 时 TasteLine 不生效；OrderSummary 没有 Taste 列 → 做法不出现
        Assert.Single(page.Rows);
        Assert.DoesNotContain("微辣", string.Concat(Texts(page)));
    }

    [Fact]
    public void TasteLayout_Inline_TasteInlineAfterDishName_InSameRun_AndTasteLineSkipped()
    {
        var tree = LayoutTestFixtures.Tree(OrderSummaryWithTasteLine, "OrderSummary");
        var item = LayoutTestFixtures.Item("宫保鸡丁", tasteZh: "微辣");

        var page = Render(LayoutTestFixtures.Document(tree, TemplateKind.OrderSummary, [item], tasteLayout: TemplateTasteLayout.Inline));

        var row = Assert.Single(page.Rows);
        Assert.Equal("宫保鸡丁（微辣）", row.Runs[0].Text);
        Assert.Equal(0m, row.Runs[0].X);
        // 8 个全角字符 × 24 = 192 ≤ 240 → 菜名仍在菜品列内单行
        Assert.True(row.Runs[0].Width <= 240m);
    }

    [Fact]
    public void TasteLayout_Inline_EmptyTaste_NoEmptyParentheses()
    {
        var tree = LayoutTestFixtures.Tree(OrderSummaryWithTasteLine, "OrderSummary");
        var item = LayoutTestFixtures.Item("宫保鸡丁");

        var page = Render(LayoutTestFixtures.Document(tree, TemplateKind.OrderSummary, [item], tasteLayout: TemplateTasteLayout.Inline));

        Assert.Equal("宫保鸡丁", Assert.Single(page.Rows).Runs[0].Text);
        Assert.DoesNotContain("（", string.Concat(Texts(page)));
        Assert.DoesNotContain("）", string.Concat(Texts(page)));
    }

    private const string ItemSummaryTable = """
        { "Type": "Column", "Children": [
            { "Type": "TableHeader", "Props": { "Columns": ["Table", "Taste", "Unit", "Qty"] } },
            { "Type": "TableRow", "Props": { "Columns": ["Table", "Taste", "Unit", "Qty"] } },
            { "Type": "TasteLine", "Props": { "IndentCols": 2, "Prefix": "-" } }
        ] }
        """;

    [Fact]
    public void ItemSummary_Column_TasteInTasteColumnBox_TasteLineSkipped()
    {
        var tree = LayoutTestFixtures.Tree(ItemSummaryTable, "ItemSummary");
        var item = LayoutTestFixtures.Item("宫保鸡丁", tasteZh: "微辣", tableZh: "A05");

        var page = Render(LayoutTestFixtures.Document(tree, TemplateKind.ItemSummary, [item], tasteLayout: TemplateTasteLayout.Column));

        Assert.Equal(3, page.Rows.Count); // 表头 / Divider / 明细行（TasteLine 跳过）
        var header = page.Rows[0];
        Assert.Equal(4, header.Runs.Count);
        Assert.Equal(["桌台", "做法", "单位", "数量"], header.Runs.Select(r => r.Text));
        Assert.Equal(0m, header.Runs[0].X);
        Assert.Equal(108m, header.Runs[1].X); // Table 8 + gap 1 → Taste 内容盒起点 108
        Assert.Equal(384m, header.Runs[3].X + header.Runs[3].Width);

        var divider = page.Rows[1];
        Assert.Equal(string.Concat(Enumerable.Repeat("- ", 16)), string.Concat(divider.Runs.Select(r => r.Text)));

        var row = page.Rows[2];
        Assert.Equal(4, row.Runs.Count);
        Assert.Equal("A05", row.Runs[0].Text);
        Assert.Equal(0m, row.Runs[0].X);
        Assert.Equal("微辣", row.Runs[1].Text);
        Assert.Equal(108m, row.Runs[1].X);
        Assert.Equal("份", row.Runs[2].Text);
        Assert.Equal(252m, row.Runs[2].X); // Unit 内容盒 240..288 居中
        Assert.Equal(384m, row.Runs[3].X + row.Runs[3].Width);
        Assert.DoesNotContain("-微辣", Texts(page));
    }

    [Fact]
    public void ItemSummary_OwnLine_TasteColumnMerged_TableWider_TasteOnTasteLine()
    {
        var tree = LayoutTestFixtures.Tree(ItemSummaryTable, "ItemSummary");
        var item = LayoutTestFixtures.Item("宫保鸡丁", tasteZh: "微辣", tableZh: "A05");

        var page = Render(LayoutTestFixtures.Document(tree, TemplateKind.ItemSummary, [item], tasteLayout: TemplateTasteLayout.OwnLine));

        Assert.Equal(4, page.Rows.Count); // 表头 / Divider / 明细行 / TasteLine
        var header = page.Rows[0];
        Assert.Equal(3, header.Runs.Count); // Taste 列合并进 Table 列
        Assert.Equal(["桌台", "单位", "数量"], header.Runs.Select(r => r.Text));
        Assert.DoesNotContain("做法", string.Concat(Texts(page)));

        var row = page.Rows[2];
        Assert.Equal(3, row.Runs.Count);
        Assert.Equal(["A05", "份", "1"], row.Runs.Select(r => r.Text));
        // 桌台列 18 列 = 216 dots（吃下做法列）
        Assert.Equal(252m, row.Runs[1].X); // Unit 内容盒 240..288 居中
        Assert.Equal(384m, row.Runs[2].X + row.Runs[2].Width);

        var tasteLine = page.Rows[3];
        Assert.Equal("-微辣", tasteLine.Runs[0].Text);
        Assert.Equal(24m, tasteLine.Runs[0].X);
    }

    [Fact]
    public void ItemSummary_Inline_TasteInlineAfterTableName_TasteLineSkipped()
    {
        var tree = LayoutTestFixtures.Tree(ItemSummaryTable, "ItemSummary");
        var item = LayoutTestFixtures.Item("宫保鸡丁", tasteZh: "微辣", tableZh: "A05");

        var page = Render(LayoutTestFixtures.Document(tree, TemplateKind.ItemSummary, [item], tasteLayout: TemplateTasteLayout.Inline));

        Assert.Equal(3, page.Rows.Count);
        Assert.Equal(3, page.Rows[0].Runs.Count);
        Assert.Equal("A05（微辣）", page.Rows[2].Runs[0].Text);
        Assert.Equal(0m, page.Rows[2].Runs[0].X);
    }

    // ── ItemSlip 大字号块 ────────────────────────────────────────────────

    [Fact]
    public void ItemSlip_SeedTree_LargeBlocks_CenteredWrapWithoutIndent_AndQtyRow()
    {
        var seed = PrintTemplateSeeds.All.Single(s => s.TemplateKind == "ItemSlip");
        var tree = TemplateParser.Parse(seed.BodyJson, seed.TemplateKind, TemplateTestData.ZhCnKeys).Tree!;
        var meta = LayoutTestFixtures.Meta();
        var item = LayoutTestFixtures.Item("黑胡椒牛肉粒", tasteZh: "微辣", qty: 1, unit: "份", tableZh: "A05");

        var page = Render(LayoutTestFixtures.Document(tree, TemplateKind.ItemSlip, [item], meta: meta));

        // 主语言字号：size 6 菜名 72 dots（wx=3/hy=3 → ScaleX 1）
        var dishRows = page.Rows.Where(r => r.Runs.Any(x => x.FontPx == 72)).ToList();
        Assert.Equal(2, dishRows.Count);
        Assert.Equal("黑胡椒牛肉粒（微辣）", string.Concat(dishRows.Select(r => string.Concat(r.Runs.Select(x => x.Text)))));

        // 10 个 size 6 汉字每字 72 dots（wx=3）：每行 5 字 = 360 → 逐行居中 X = (384-360)/2 = 12（续行不缩进）
        Assert.Equal(12m, dishRows[0].Runs[0].X);
        Assert.Equal(360m, dishRows[0].Runs[0].Width);
        Assert.Equal(12m, dishRows[1].Runs[0].X);
        Assert.Equal(360m, dishRows[1].Runs[0].Width);
        Assert.All(dishRows, r => Assert.All(r.Runs, x => Assert.Equal(1m, x.ScaleX)));

        // 桌台块 size 3（FontPx 48）居中
        var tableRow = page.Rows.Single(r => r.Runs.Any(x => x.FontPx == 48 && x.Text == "A05"));
        var tableRun = tableRow.Runs.Single(x => x.Text == "A05");
        Assert.Equal((384m - tableRun.Width) / 2m, tableRun.X);

        // 数量行 size 1
        var qtyRow = page.Rows.Last();
        Assert.Contains("数量：1份", string.Concat(qtyRow.Runs.Select(r => r.Text)));

        // ComboLabel 为空 → 不输出行
        Assert.DoesNotContain("ComboLabel", string.Concat(Texts(page)));

        // 总行数：title/time/operator/orderNo/spacer/table/dish×2/spacer/qty = 10
        Assert.Equal(10, page.Rows.Count);
    }

    [Fact]
    public void ItemSlip_ComboLabelPresent_RendersVarRow()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "Var", "Props": { "Name": "ComboLabel", "Size": 0, "Align": "Center", "SuppressWhenEmpty": true } }""",
            "ItemSlip");
        var item = LayoutTestFixtures.Item("黑胡椒牛肉粒") with
        {
            ComboLabel = LayoutTestFixtures.Localized(("zh-CN", "套餐A 1/2")),
        };

        var page = Render(LayoutTestFixtures.Document(tree, TemplateKind.ItemSlip, [item]));

        var line = Assert.Single(page.Rows);
        Assert.Equal("套餐A 1/2", string.Concat(line.Runs.Select(r => r.Text)));
    }

    // ── 三类种子树冒烟 ───────────────────────────────────────────────────

    [Fact]
    public void OrderSummary_SeedTree_RendersTitleHeaderDividerRowsAndFooter()
    {
        var seed = PrintTemplateSeeds.All.Single(s => s.TemplateKind == "OrderSummary");
        var tree = TemplateParser.Parse(seed.BodyJson, seed.TemplateKind, TemplateTestData.ZhCnKeys).Tree!;
        var items = new[]
        {
            LayoutTestFixtures.Item("黑胡椒牛肉粒", tasteZh: "微辣", qty: 1, unit: "份"),
            LayoutTestFixtures.Item("宫保鸡丁", qty: 2, unit: "份"),
        };

        var page = Render(LayoutTestFixtures.Document(tree, TemplateKind.OrderSummary, items));

        var texts = Texts(page);
        Assert.Equal("整桌划菜汇总单", texts[0]);
        Assert.Equal("桌台：思乐vip19", texts[1]);
        Assert.Equal(string.Concat(Enumerable.Repeat("- ", 16)), texts[2]);
        Assert.Equal("订单号：20261226001", texts[3]);
        Assert.Equal("菜品单位数量", texts[4]); // 表头：三个单元格同一物理行
        Assert.Equal("-微辣", texts[7]); // 第 1 项做法续行（IndentCols=2）
        Assert.Equal("合计品项：2 个", texts[^2]);
        Assert.Equal("打印时间：2026-12-26 11:14:42", texts[^1]);
        Assert.Contains(texts, t => t.StartsWith("黑胡椒牛肉粒", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.StartsWith("宫保鸡丁", StringComparison.Ordinal));
    }

    [Fact]
    public void ItemSummary_SeedTree_TasteLayoutColumn_HeaderHasFourColumns()
    {
        var seed = PrintTemplateSeeds.All.Single(s => s.TemplateKind == "ItemSummary");
        var tree = TemplateParser.Parse(seed.BodyJson, seed.TemplateKind, TemplateTestData.ZhCnKeys).Tree!;
        var item = LayoutTestFixtures.Item("宫保鸡丁", tasteZh: "微辣", tableZh: "A05");

        var page = Render(LayoutTestFixtures.Document(
            tree,
            TemplateKind.ItemSummary,
            [item],
            tasteLayout: TemplateTasteLayout.Column,
            totals: new LayoutTotals(ItemCount: 1, TotalQty: 1m)));

        var headerRow = page.Rows.First(r => r.Runs.Count == 4);
        Assert.Equal(["桌台", "做法", "单位", "数量"], headerRow.Runs.Select(r => r.Text));
        Assert.Equal("品项：宫保鸡丁（1）", Texts(page)[1]);
        Assert.Contains(Texts(page), t => t.StartsWith("A05", StringComparison.Ordinal) && t.Contains("微辣"));
        Assert.DoesNotContain("-微辣", Texts(page)); // Column 排法下 TasteLine 不生效
    }

    // ── TableHeader / Divider / Spacer / Column.GapDots ──────────────────

    [Fact]
    public void TableHeader_HeaderTitlesUsePrintHeaderKeys_ThenAutomaticDivider()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "TableHeader", "Props": { "Columns": ["Dish", "Unit", "Qty"] } }""",
            "OrderSummary");

        var page = Render(LayoutTestFixtures.Document(tree, TemplateKind.OrderSummary));

        Assert.Equal(2, page.Rows.Count);
        var header = page.Rows[0];
        Assert.Equal(["菜品", "单位", "数量"], header.Runs.Select(r => r.Text));
        Assert.Equal(0m, header.Runs[0].X);
        Assert.Equal(252m, header.Runs[1].X); // "单位" 2 字 = 48 宽，内容盒 252..300 宽 48 → 居中偏移 0
        Assert.Equal(
            string.Concat(Enumerable.Repeat("- ", 16)),
            string.Concat(page.Rows[1].Runs.Select(r => r.Text)));
    }

    [Fact]
    public void TableHeader_UnitHeaderExactlyFitsColumnContent_NoOffset()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "TableHeader", "Props": { "Columns": ["Dish", "Unit", "Qty"] } }""",
            "OrderSummary");

        var page = Render(LayoutTestFixtures.Document(tree, TemplateKind.OrderSummary));
        var unitHeader = page.Rows[0].Runs[1];

        Assert.Equal("单位", unitHeader.Text);
        Assert.Equal(48m, unitHeader.Width);
        Assert.Equal(252m, unitHeader.X); // 48 宽 = 内容盒 48 宽，偏移 0
    }

    [Fact]
    public void Divider_RepeatsCharToPaperColumns_OnAllPaperWidths()
    {
        var tree = LayoutTestFixtures.Tree("""{ "Type": "Divider", "Props": {} }""", "OrderSummary");

        var mm58 = Render(LayoutTestFixtures.Document(tree, TemplateKind.OrderSummary, paperWidth: "Mm58"));
        Assert.Equal(string.Concat(Enumerable.Repeat("- ", 16)), string.Concat(Assert.Single(mm58.Rows).Runs.Select(r => r.Text)));

        var mm76 = Render(LayoutTestFixtures.Document(tree, TemplateKind.OrderSummary, paperWidth: "Mm76"));
        Assert.Equal(string.Concat(Enumerable.Repeat("- ", 20)), string.Concat(Assert.Single(mm76.Rows).Runs.Select(r => r.Text)));

        var mm80 = Render(LayoutTestFixtures.Document(tree, TemplateKind.OrderSummary, paperWidth: "Mm80"));
        Assert.Equal(string.Concat(Enumerable.Repeat("- ", 24)), string.Concat(Assert.Single(mm80.Rows).Runs.Select(r => r.Text)));
    }

    [Fact]
    public void Divider_CustomWideChar_RenderedPerColumns()
    {
        var tree = LayoutTestFixtures.Tree("""{ "Type": "Divider", "Props": { "Char": "中" } }""", "OrderSummary");

        var page = Render(LayoutTestFixtures.Document(tree, TemplateKind.OrderSummary));

        var row = Assert.Single(page.Rows);
        Assert.Equal(new string('中', 16), string.Concat(row.Runs.Select(r => r.Text)));
        Assert.Equal(384m, row.Runs.Sum(r => r.Width));
    }

    [Fact]
    public void Column_GapDots_AddsVerticalGapBetweenChildren_SpacerAddsBlankRows()
    {
        var tree = LayoutTestFixtures.Tree(
            """
            { "Type": "Column", "Props": { "GapDots": 5 }, "Children": [
                { "Type": "Text", "Props": { "Key": "print.unit.default" } },
                { "Type": "Spacer", "Props": { "Lines": 2 } },
                { "Type": "Text", "Props": { "Key": "print.unit.default" } }
            ] }
            """,
            "OrderSummary");

        var page = Render(LayoutTestFixtures.Document(tree, TemplateKind.OrderSummary));

        Assert.Equal(4, page.Rows.Count);
        Assert.Equal("份", string.Concat(page.Rows[0].Runs.Select(r => r.Text)));
        Assert.Equal(" ", string.Concat(page.Rows[1].Runs.Select(r => r.Text)));
        Assert.Equal(" ", string.Concat(page.Rows[2].Runs.Select(r => r.Text)));
        Assert.Equal("份", string.Concat(page.Rows[3].Runs.Select(r => r.Text)));

        Assert.Equal(page.Rows[0].Top + page.Rows[0].Height + 5, page.Rows[1].Top);
        Assert.Equal(page.Rows[1].Top + page.Rows[1].Height, page.Rows[2].Top);
        Assert.Equal(page.Rows[2].Top + page.Rows[2].Height + 5, page.Rows[3].Top);
    }

    // ── 文本节点 / 变量 / 告警 / EscPos ──────────────────────────────────

    [Fact]
    public void TextNode_SuppressWhenEmpty_DefaultTrue_SkipsEmptyRow_AndFalseEmitsBlankRow()
    {
        var suppress = LayoutTestFixtures.Tree(
            """{ "Type": "Var", "Props": { "Name": "Flags" } }""",
            "OrderSummary");
        Assert.Empty(Render(LayoutTestFixtures.Document(suppress, TemplateKind.OrderSummary)).Rows);

        var keep = LayoutTestFixtures.Tree(
            """{ "Type": "Var", "Props": { "Name": "Flags", "SuppressWhenEmpty": false } }""",
            "OrderSummary");
        var row = Assert.Single(Render(LayoutTestFixtures.Document(keep, TemplateKind.OrderSummary)).Rows);
        Assert.Equal(" ", string.Concat(row.Runs.Select(r => r.Text)));
    }

    [Fact]
    public void VarNode_TimeAndNumberFormatting()
    {
        var tree = LayoutTestFixtures.Tree(
            """
            { "Type": "Column", "Children": [
                { "Type": "Var", "Props": { "Name": "PrintTime" } },
                { "Type": "Var", "Props": { "Name": "PrintTime", "Format": "yyyy/MM/dd HH:mm" } },
                { "Type": "Var", "Props": { "Name": "Qty" } }
            ] }
            """,
            "ItemSlip");
        var item = LayoutTestFixtures.Item("黑胡椒牛肉粒", qty: 2.5m);

        var texts = Texts(Render(LayoutTestFixtures.Document(tree, TemplateKind.ItemSlip, [item])));

        Assert.Equal(["2026-12-26 11:14:42", "2026/12/26 11:14", "2.5"], texts);
    }

    [Fact]
    public void TextNode_Args_LiteralAndVariables_Replaced()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "Text", "Props": { "Key": "print.label.qty", "Args": { "qty": "Qty", "unit": "Unit" } } }""",
            "ItemSlip");
        var item = LayoutTestFixtures.Item("黑胡椒牛肉粒", qty: 3, unit: "份");

        var text = string.Concat(Assert.Single(Render(LayoutTestFixtures.Document(tree, TemplateKind.ItemSlip, [item])).Rows).Runs.Select(r => r.Text));
        Assert.Equal("数量：3份", text);
    }

    [Fact]
    public void Unit_Empty_FallsBackToPrintUnitDefault()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "Text", "Props": { "Key": "print.label.qty", "Args": { "qty": "Qty", "unit": "Unit" } } }""",
            "ItemSlip");
        var item = LayoutTestFixtures.Item("黑胡椒牛肉粒", qty: 1, unit: string.Empty);

        var text = string.Concat(Assert.Single(Render(LayoutTestFixtures.Document(tree, TemplateKind.ItemSlip, [item])).Rows).Runs.Select(r => r.Text));
        Assert.Equal("数量：1份", text);
    }

    [Fact]
    public void FontUnavailable_WarnsWhenDefaultBindingMissing_NegativeWhenBundledBinding()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "Text", "Props": { "Key": "print.unit.default" } }""",
            "OrderSummary");

        // 不传绑定 → zh-CN 默认 SimHei；夹具解析器只有随包字体 → FontUnavailable:SimHei
        var withMissing = Render(LayoutTestFixtures.Document(
            tree, TemplateKind.OrderSummary, fontBindings: new Dictionary<string, string>()));
        Assert.Contains("FontUnavailable:SimHei", withMissing.Warnings);

        // 反：显式绑随包 NotoSansSC → 无 FontUnavailable 告警
        var withBundled = Render(LayoutTestFixtures.Document(tree, TemplateKind.OrderSummary));
        Assert.DoesNotContain(withBundled.Warnings, w => w.StartsWith("FontUnavailable:", StringComparison.Ordinal));
    }

    [Fact]
    public void EscPosMode_RunsUseBuiltinFontId_AndColumnWidths()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "Text", "Props": { "Key": "print.label.qty", "Args": { "qty": "Qty", "unit": "Unit" } } }""",
            "ItemSlip");
        var item = LayoutTestFixtures.Item("黑胡椒牛肉粒", qty: 1, unit: "份");

        var page = Render(LayoutTestFixtures.Document(tree, TemplateKind.ItemSlip, [item], renderMode: PrintRenderMode.EscPos));

        var run = Assert.Single(Assert.Single(page.Rows).Runs);
        Assert.Equal("数量：1份", run.Text);
        Assert.Equal(FontCatalog.Builtin, run.FontId);
        // GBK 列：数(2)量(2)：(2)1(1)份(2) = 9 列 × 12 = 108 dots
        Assert.Equal(108m, run.Width);
        Assert.Empty(page.Warnings);
    }
}
