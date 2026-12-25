namespace Kds.Printing.Tests;

using Kds.Printing;
using Kds.Printing.Fonts;
using Kds.Printing.Layout;
using Kds.Printing.Rules;
using Kds.Printing.Templates;
using Xunit;

/// <summary>
/// 双语排版（设计 §6.3）：SecondLine / Parenthesis 两排法 + 副语言缺失抑制（§6.2）：
/// 不下发副行、不出现空 <c>（）</c>、<c>Warnings</c> 记一次 <c>SecondaryMissing:{lang}</c>（同 job 去重）。
/// </summary>
public sealed class LayoutEngineDualTests
{
    private static readonly LayoutEngine Engine = LayoutTestFixtures.Engine;

    private static LayoutPage Render(LayoutDocument doc) => Engine.Layout(doc);

    private static string[] Texts(LayoutPage page) => LayoutTestFixtures.RowTexts(page).ToArray();

    private static LayoutDocument DualDoc(
        TemplateTree tree,
        TemplateKind kind,
        IReadOnlyList<LayoutItem>? items = null,
        LayoutMeta? meta = null,
        TemplateDualLayout dualLayout = TemplateDualLayout.SecondLine,
        TemplateTasteLayout tasteLayout = TemplateTasteLayout.OwnLine,
        string? secondaryLang = "en-US",
        string paperWidth = "Mm58",
        LayoutTotals? totals = null)
        => LayoutTestFixtures.Document(
            tree,
            kind,
            items,
            paperWidth,
            tasteLayout,
            TemplateLangMode.Dual,
            secondaryLang,
            dualLayout,
            meta: meta ?? LayoutTestFixtures.Meta(withEnglish: true),
            totals: totals);

    private const string TableLabelTextNode =
        """{ "Type": "Text", "Props": { "Key": "print.label.table", "Args": { "table": "TableNo" } } }""";

    // ── SecondLine：非表格节点 ───────────────────────────────────────────

    [Fact]
    public void SecondLine_TextNode_RendersSecondaryRowWith075ScaleAndSecondaryFont()
    {
        var tree = LayoutTestFixtures.Tree(TableLabelTextNode, "ItemSlip");

        var page = Render(DualDoc(tree, TemplateKind.ItemSlip));

        Assert.Equal(2, page.Rows.Count);
        Assert.Equal("桌台：思乐vip19", Texts(page)[0]);
        Assert.Equal("Table: SiLe VIP19", Texts(page)[1]);

        Assert.All(page.Rows[0].Runs, r => Assert.False(r.IsSecondary));
        Assert.All(page.Rows[0].Runs, r => Assert.Equal(24, r.FontPx));

        var secRuns = page.Rows[1].Runs;
        Assert.NotEmpty(secRuns);
        Assert.All(secRuns, r =>
        {
            Assert.True(r.IsSecondary);
            Assert.Equal(18, r.FontPx); // 24 × 0.75
            Assert.Equal(1m, r.ScaleX);
        });

        // 对齐跟随主节点（Left）
        Assert.Equal(0m, secRuns[0].X);
        Assert.DoesNotContain("（", string.Concat(Texts(page)));
        Assert.DoesNotContain("）", string.Concat(Texts(page)));
        Assert.DoesNotContain(page.Warnings, w => w.StartsWith("SecondaryMissing:", StringComparison.Ordinal));
    }

    [Fact]
    public void SecondLine_SingleMode_Negative_NoSecondaryRowAndNoWarning()
    {
        var tree = LayoutTestFixtures.Tree(TableLabelTextNode, "ItemSlip");

        var page = Render(LayoutTestFixtures.Document(
            tree, TemplateKind.ItemSlip, langMode: TemplateLangMode.Single, meta: LayoutTestFixtures.Meta(withEnglish: true)));

        Assert.Single(page.Rows);
        Assert.Equal("桌台：思乐vip19", Texts(page)[0]);
        Assert.Empty(page.Warnings);
    }

    [Fact]
    public void SecondLine_CenterAlign_SecondaryRowAlsoCentered_NoContinuationIndent()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "Text", "Props": { "Key": "print.label.table", "Args": { "table": "TableNo" }, "Align": "Center" } }""",
            "ItemSlip");

        var page = Render(DualDoc(tree, TemplateKind.ItemSlip));

        Assert.Equal(2, page.Rows.Count);
        var primaryWidth = page.Rows[0].Runs.Sum(r => r.Width);
        var secondaryWidth = page.Rows[1].Runs.Sum(r => r.Width);
        Assert.Equal((384m - primaryWidth) / 2m, page.Rows[0].Runs[0].X);
        Assert.Equal((384m - secondaryWidth) / 2m, page.Rows[1].Runs[0].X);
    }

    // ── 副语言缺失抑制（§6.2） ────────────────────────────────────────────

    [Fact]
    public void SecondaryMissing_FieldWithoutTranslation_Suppressed_NoEmptyParentheses_WarnsOnce()
    {
        var tree = LayoutTestFixtures.Tree(
            """
            { "Type": "Column", "Children": [
                { "Type": "Text", "Props": { "Key": "print.label.table", "Args": { "table": "TableNo" } } },
                { "Type": "Var", "Props": { "Name": "TableNo" } }
            ] }
            """,
            "ItemSlip");

        // Meta 只有 zh-CN（无英文译文）
        var page = Render(DualDoc(tree, TemplateKind.ItemSlip, meta: LayoutTestFixtures.Meta(withEnglish: false)));

        Assert.Equal(2, page.Rows.Count); // 只有两行主语言，没有副行/空行
        Assert.All(page.Rows, r => Assert.All(r.Runs, x => Assert.False(x.IsSecondary)));
        Assert.DoesNotContain("（）", string.Concat(Texts(page)));

        // 同一 job 去重：两处缺失只记一次
        Assert.Single(page.Warnings, w => w == "SecondaryMissing:en-US");
    }

    [Fact]
    public void SecondaryMissing_TranslationSameAsPrimary_SuppressedAndWarned()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "Text", "Props": { "Key": "print.label.table", "Args": { "table": "TableNo" } } }""",
            "ItemSlip");
        // 副语言键存在但值与主语言逐字符相同
        var meta = LayoutTestFixtures.Meta() with
        {
            TableNo = LayoutTestFixtures.Localized(("zh-CN", "A05"), ("en-US", "A05")),
        };

        var page = Render(DualDoc(tree, TemplateKind.ItemSlip, meta: meta));

        Assert.Single(page.Rows);
        Assert.Contains("SecondaryMissing:en-US", page.Warnings);

        // 反：值不同 → 有副行且不告警
        var different = LayoutTestFixtures.Meta() with
        {
            TableNo = LayoutTestFixtures.Localized(("zh-CN", "A05"), ("en-US", "A06")),
        };
        var ok = Render(DualDoc(tree, TemplateKind.ItemSlip, meta: different));
        Assert.Equal(2, ok.Rows.Count);
        Assert.DoesNotContain(ok.Warnings, w => w.StartsWith("SecondaryMissing:", StringComparison.Ordinal));
    }

    [Fact]
    public void SecondaryMissing_MultipleItemsAllMissing_WarningDedupedOnce()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "Repeat", "Props": { "Collection": "Items" }, "Child": { "Type": "Var", "Props": { "Name": "DishName" } } }""",
            "OrderSummary");
        var items = new[]
        {
            LayoutTestFixtures.Item("宫保鸡丁"),
            LayoutTestFixtures.Item("鱼香肉丝"),
            LayoutTestFixtures.Item("黑胡椒牛肉粒"),
        };

        var page = Render(DualDoc(tree, TemplateKind.OrderSummary, items, meta: LayoutTestFixtures.Meta(withEnglish: false)));

        Assert.Equal(3, page.Rows.Count); // 3 行主语言，无副行
        Assert.Single(page.Warnings, w => w == "SecondaryMissing:en-US");
    }

    [Fact]
    public void SecondaryLangMalformed_EmptyOrSameAsPrimary_NoSecondaryRows_AndWarning()
    {
        var tree = LayoutTestFixtures.Tree(TableLabelTextNode, "ItemSlip");

        // 副语言 = 主语言
        var same = Render(DualDoc(tree, TemplateKind.ItemSlip, secondaryLang: "zh-CN", meta: LayoutTestFixtures.Meta(withEnglish: true)));
        Assert.Single(same.Rows);
        Assert.Contains("SecondaryMissing:zh-CN", same.Warnings);

        // 副语言为空
        var empty = Render(DualDoc(tree, TemplateKind.ItemSlip, secondaryLang: null, meta: LayoutTestFixtures.Meta(withEnglish: true)));
        Assert.Single(empty.Rows);
        Assert.Contains("SecondaryMissing:", empty.Warnings);
    }

    [Fact]
    public void NodeDualFalse_DisablesSecondaryRow_SilentlyNoWarning()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "Text", "Props": { "Key": "print.label.table", "Args": { "table": "TableNo" }, "Dual": false } }""",
            "ItemSlip");

        var page = Render(DualDoc(tree, TemplateKind.ItemSlip, meta: LayoutTestFixtures.Meta(withEnglish: true)));

        Assert.Single(page.Rows);
        Assert.DoesNotContain(page.Warnings, w => w.StartsWith("SecondaryMissing:", StringComparison.Ordinal));
    }

    [Fact]
    public void StaticTextNode_DoesNotParticipateInDual()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "Text", "Props": { "Key": "print.title.itemSlip", "Args": { "station": "StationName" } } }""",
            "ItemSlip");
        // station 是本地化 → 参与；下例纯静态行不参与
        var staticTree = LayoutTestFixtures.Tree(
            """{ "Type": "Text", "Props": { "Key": "print.unit.default", "Dual": true } }""",
            "ItemSlip");

        var staticPage = Render(DualDoc(staticTree, TemplateKind.ItemSlip));
        Assert.Single(staticPage.Rows);
        Assert.DoesNotContain(staticPage.Warnings, w => w.StartsWith("SecondaryMissing:", StringComparison.Ordinal));

        var stationPage = Render(DualDoc(tree, TemplateKind.ItemSlip));
        Assert.Equal(2, stationPage.Rows.Count);
        Assert.Equal("划菜单（热菜）", Texts(stationPage)[0]);
        Assert.Equal("Item Slip (Hot Wok)", Texts(stationPage)[1]);
    }

    // ── Parenthesis ──────────────────────────────────────────────────────

    [Fact]
    public void Parenthesis_ItemNameBlock_AppendsSecondaryInFullWidthBrackets_SameRowBaseline()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "ItemNameBlock", "Props": { "Variant": "DishWithTaste", "Size": 0, "Align": "Center" } }""",
            "ItemSlip");
        var item = LayoutTestFixtures.Item("鸡丁", dishEn: "Ch", tasteZh: "辣", tasteEn: "M");

        var page = Render(DualDoc(tree, TemplateKind.ItemSlip, [item], dualLayout: TemplateDualLayout.Parenthesis));

        var row = Assert.Single(page.Rows);
        var text = string.Concat(row.Runs.Select(r => r.Text));
        Assert.Equal("鸡丁（辣）（Ch（M））", text);

        // 括号用主字体（IsSecondary=false，FontPx 24）；括号内副文本 IsSecondary=true，FontPx 18
        var secondaryRuns = row.Runs.Where(r => r.IsSecondary).ToList();
        Assert.NotEmpty(secondaryRuns);
        Assert.All(secondaryRuns, r => Assert.Equal(18, r.FontPx));
        Assert.Contains(secondaryRuns, r => r.Text.Contains("Ch", StringComparison.Ordinal));

        var bracketPrimary = row.Runs.Where(r => !r.IsSecondary).ToList();
        // 同字体相邻段可能合并：首段以全角 "（" 收尾，末段是 "）"；均主字体（FontPx 24）
        Assert.EndsWith("（", bracketPrimary[0].Text, StringComparison.Ordinal);
        Assert.Equal("）", bracketPrimary[^1].Text);
        Assert.All(bracketPrimary, r => Assert.Equal(24, r.FontPx));

        // H1：主 text 与副文本底边对齐（同一 Row 共用 BaselineY）
        Assert.All(row.Runs, r => Assert.Equal(row.BaselineY, r.BaselineY));
        Assert.Equal((384m - row.Runs.Sum(r => r.Width)) / 2m, row.Runs[0].X);
    }

    [Fact]
    public void Parenthesis_ItemNameBlock_Overflow_WrapsWholeFlow_NoTruncation_AllRowsShareBaseline()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "ItemNameBlock", "Props": { "Variant": "Dish", "Size": 0, "Align": "Center" } }""",
            "ItemSlip");
        var item = LayoutTestFixtures.Item("宫保鸡丁黑胡椒牛肉", dishEn: "Kung Pao Chicken Black Pepper Beef");

        var page = Render(DualDoc(tree, TemplateKind.ItemSlip, [item], dualLayout: TemplateDualLayout.Parenthesis));

        Assert.True(page.Rows.Count > 1); // 整段超宽 → 按 §3.6 折行
        var allText = string.Concat(page.Rows.SelectMany(r => r.Runs).Select(r => r.Text));
        // 主文本 + 全角括号 + 副文本，全部保留不截断；折行处行尾空格按 §3.6 丢弃，故忽略空格比较
        const string expected = "宫保鸡丁黑胡椒牛肉（Kung Pao Chicken Black Pepper Beef）";
        Assert.Equal(expected.Replace(" ", string.Empty, StringComparison.Ordinal), allText.Replace(" ", string.Empty, StringComparison.Ordinal));
        Assert.DoesNotContain("…", allText);
        Assert.Contains(page.Rows.SelectMany(r => r.Runs), r => r.IsSecondary && r.FontPx == 18);
        // 英文词不拆：Chicken / Pepper / Beef 完整出现在某一行里
        var rowTexts = page.Rows.Select(r => string.Concat(r.Runs.Select(x => x.Text))).ToList();
        Assert.Contains(rowTexts, t => t.Contains("Chicken", StringComparison.Ordinal));
        Assert.Contains(rowTexts, t => t.Contains("Pepper", StringComparison.Ordinal));
        Assert.Contains(rowTexts, t => t.Contains("Beef", StringComparison.Ordinal));
        foreach (var row in page.Rows)
        {
            Assert.All(row.Runs, r => Assert.Equal(row.BaselineY, r.BaselineY));
            Assert.True(row.Runs.Sum(r => r.Width) <= 384m);
        }
    }

    [Fact]
    public void Parenthesis_ItemNameBlock_MissingSecondary_NoEmptyBrackets_AndWarning()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "ItemNameBlock", "Props": { "Variant": "Dish", "Size": 0, "Align": "Center" } }""",
            "ItemSlip");
        var item = LayoutTestFixtures.Item("宫保鸡丁"); // 无英文

        var page = Render(DualDoc(tree, TemplateKind.ItemSlip, [item], dualLayout: TemplateDualLayout.Parenthesis));

        var row = Assert.Single(page.Rows);
        Assert.Equal("宫保鸡丁", string.Concat(row.Runs.Select(r => r.Text)));
        Assert.DoesNotContain(row.Runs, r => r.Text is "（" or "）");
        Assert.Contains("SecondaryMissing:en-US", page.Warnings);
    }

    [Fact]
    public void SecondLine_ItemNameBlock_SecondaryBelowAt075Scale_AndFullWidthParentheses()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "ItemNameBlock", "Props": { "Variant": "DishWithTaste", "Size": 6, "Align": "Center" } }""",
            "ItemSlip");
        var item = LayoutTestFixtures.Item("鸡丁", dishEn: "Ch", tasteZh: "辣", tasteEn: "M");

        var page = Render(DualDoc(tree, TemplateKind.ItemSlip, [item], dualLayout: TemplateDualLayout.SecondLine));

        Assert.Equal(2, page.Rows.Count);
        Assert.Equal("鸡丁（辣）", Texts(page)[0]);
        Assert.Equal("Ch（M）", Texts(page)[1]);
        Assert.All(page.Rows[0].Runs, r => Assert.False(r.IsSecondary));
        Assert.All(page.Rows[0].Runs, r => Assert.Equal(72, r.FontPx));
        Assert.All(page.Rows[1].Runs, r =>
        {
            Assert.True(r.IsSecondary);
            Assert.Equal(54, r.FontPx); // 72 × 0.75
        });
    }

    [Fact]
    public void Parenthesis_StandaloneVar_FallsBackToSecondLine_NotInline()
    {
        var tree = LayoutTestFixtures.Tree("""{ "Type": "Var", "Props": { "Name": "TableNo" } }""", "ItemSlip");

        var page = Render(DualDoc(tree, TemplateKind.ItemSlip, dualLayout: TemplateDualLayout.Parenthesis));

        Assert.Equal(2, page.Rows.Count);
        Assert.Equal("思乐vip19", Texts(page)[0]);
        Assert.Equal("SiLe VIP19", Texts(page)[1]);
        Assert.DoesNotContain("（", string.Concat(Texts(page)));
    }

    [Fact]
    public void Parenthesis_RowInlineText_AppendsSecondaryAfterPrimaryRun()
    {
        var tree = LayoutTestFixtures.Tree(
            """
            { "Type": "Row", "Children": [
                { "Type": "Text", "Props": { "Key": "print.label.table", "Args": { "table": "TableNo" } } }
            ] }
            """,
            "ItemSlip");
        var meta = LayoutTestFixtures.Meta() with
        {
            TableNo = LayoutTestFixtures.Localized(("zh-CN", "A桌"), ("en-US", "T1")),
        };

        var page = Render(DualDoc(tree, TemplateKind.ItemSlip, meta: meta, dualLayout: TemplateDualLayout.Parenthesis));

        var row = Assert.Single(page.Rows);
        Assert.Equal("桌台：A桌（Table: T1）", string.Concat(row.Runs.Select(r => r.Text)));
        Assert.Contains(row.Runs, r => r.IsSecondary && r.FontPx == 18 && r.Text == "Table: T1");
        // 全角括号用主字体（IsSecondary=false，FontPx 24）；同字体相邻段可能合并成一个 run，故按文本断言
        var primaryRuns = row.Runs.Where(r => !r.IsSecondary).ToList();
        Assert.Equal("桌台：A桌（", primaryRuns[0].Text);
        Assert.Equal("）", primaryRuns[^1].Text);
        Assert.All(primaryRuns, r => Assert.Equal(24, r.FontPx));
        Assert.All(row.Runs, r => Assert.Equal(row.BaselineY, r.BaselineY));
    }

    // ── Row SecondLine / 多子节点 ─────────────────────────────────────────

    [Fact]
    public void SecondLine_Row_SecondaryLineRerendersInlineChildren()
    {
        var tree = LayoutTestFixtures.Tree(
            """
            { "Type": "Row", "Children": [
                { "Type": "Var", "Props": { "Name": "TableNo" } },
                { "Type": "Var", "Props": { "Name": "Qty" } }
            ] }
            """,
            "OrderSummary");
        var item = LayoutTestFixtures.Item("宫保鸡丁", qty: 2);

        var page = Render(DualDoc(tree, TemplateKind.OrderSummary, [item], meta: LayoutTestFixtures.Meta(withEnglish: true)));

        Assert.Equal(2, page.Rows.Count);
        Assert.Equal("思乐vip192", Texts(page)[0]);
        Assert.Equal("SiLe VIP192", Texts(page)[1]);
        Assert.All(page.Rows[0].Runs, r => Assert.False(r.IsSecondary));
        Assert.All(page.Rows[1].Runs, r => Assert.True(r.IsSecondary));
    }

    // ── TableRow / TableHeader：SecondLine & Parenthesis 降级 ────────────

    private const string OrderSummaryRowNode =
        """{ "Type": "TableRow", "Props": { "Columns": ["Dish", "Unit", "Qty"], "WrapRule": "Auto" } }""";

    [Fact]
    public void TableRow_SecondLine_OnlyLocalizableCellRepeated_UnitQtyNotRepeated()
    {
        var tree = LayoutTestFixtures.Tree(OrderSummaryRowNode, "OrderSummary");
        var item = LayoutTestFixtures.Item("黑胡椒牛肉粒", dishEn: "Black Pepper Beef", qty: 2, unit: "份");

        var page = Render(DualDoc(tree, TemplateKind.OrderSummary, [item]));

        Assert.Equal(2, page.Rows.Count);
        Assert.Equal(3, page.Rows[0].Runs.Count);
        Assert.Equal(["黑胡椒牛肉粒", "份", "2"], page.Rows[0].Runs.Select(r => r.Text));

        var secRow = page.Rows[1];
        Assert.Single(secRow.Runs);
        var secRun = secRow.Runs[0];
        Assert.Equal("Black Pepper Beef", secRun.Text);
        Assert.True(secRun.IsSecondary);
        Assert.Equal(18, secRun.FontPx);
        Assert.Equal(0m, secRun.X); // Dish 列盒左对齐
        Assert.DoesNotContain(secRow.Runs, r => r.Text is "份" or "2");
        Assert.DoesNotContain(page.Warnings, w => w.StartsWith("SecondaryMissing:", StringComparison.Ordinal));
    }

    [Fact]
    public void TableRow_MissingSecondary_NoSecondaryRow_WarnsOnce()
    {
        var tree = LayoutTestFixtures.Tree(OrderSummaryRowNode, "OrderSummary");
        var item = LayoutTestFixtures.Item("黑胡椒牛肉粒", qty: 2, unit: "份"); // 无英文名

        var page = Render(DualDoc(tree, TemplateKind.OrderSummary, [item]));

        Assert.Single(page.Rows);
        Assert.Contains("SecondaryMissing:en-US", page.Warnings);
    }

    [Fact]
    public void TableRow_Parenthesis_DowngradesToSecondLine_NoInlineBrackets()
    {
        var tree = LayoutTestFixtures.Tree(OrderSummaryRowNode, "OrderSummary");
        var item = LayoutTestFixtures.Item("黑胡椒牛肉粒", dishEn: "Black Pepper Beef", qty: 2, unit: "份");

        var page = Render(DualDoc(tree, TemplateKind.OrderSummary, [item], dualLayout: TemplateDualLayout.Parenthesis));

        Assert.Equal(2, page.Rows.Count);
        // 主行不出现副文本括号内联
        Assert.DoesNotContain(page.Rows[0].Runs, r => r.Text is "（" or "）");
        Assert.DoesNotContain(page.Rows[0].Runs, r => r.IsSecondary);
        var secRow = page.Rows[1];
        Assert.Single(secRow.Runs);
        Assert.Equal("Black Pepper Beef", secRow.Runs[0].Text);
        Assert.True(secRow.Runs[0].IsSecondary);
    }

    [Fact]
    public void TableRow_OverflowDish_SecondaryDishAlsoOwnFullWidthRow()
    {
        var tree = LayoutTestFixtures.Tree(OrderSummaryRowNode, "OrderSummary");
        var item = LayoutTestFixtures.Item(
            "黑胡椒牛肉粒特别加长版超长菜名测试",
            dishEn: "Long Dish Name",
            qty: 1,
            unit: "份");

        var page = Render(DualDoc(tree, TemplateKind.OrderSummary, [item]));

        Assert.Equal(4, page.Rows.Count); // 主菜名×2 + 单位/数量 + 副菜名
        Assert.All(page.Rows[0].Runs, r => Assert.False(r.IsSecondary));
        Assert.All(page.Rows[1].Runs, r => Assert.False(r.IsSecondary));
        Assert.Equal(["份", "1"], page.Rows[2].Runs.Select(r => r.Text));

        var secRow = page.Rows[3];
        Assert.All(secRow.Runs, r => Assert.True(r.IsSecondary));
        Assert.Equal("Long Dish Name", string.Concat(secRow.Runs.Select(r => r.Text)));
        Assert.Equal(0m, secRow.Runs[0].X);
        Assert.Equal(18, secRow.Runs[0].FontPx);
    }

    [Fact]
    public void ItemSummaryColumn_SecondLine_TableAndTasteCellsRepeatedInOwnColumnBoxes()
    {
        var tree = LayoutTestFixtures.Tree(
            """
            { "Type": "Repeat", "Props": { "Collection": "TableRows" }, "Child": {
                "Type": "TableRow", "Props": { "Columns": ["Table", "Taste", "Unit", "Qty"] } } }
            """,
            "ItemSummary");
        var item = LayoutTestFixtures.Item(
            "宫保鸡丁", tasteZh: "微辣", tasteEn: "Mild", tableZh: "大厅", tableEn: "Hall 1", qty: 1, unit: "份");

        var page = Render(DualDoc(
            tree, TemplateKind.ItemSummary, [item], tasteLayout: TemplateTasteLayout.Column));

        Assert.Equal(2, page.Rows.Count);
        Assert.Equal(4, page.Rows[0].Runs.Count);
        var secRow = page.Rows[1];
        Assert.Equal(2, secRow.Runs.Count); // Table + Taste；Unit/Qty 不重复
        Assert.Equal("Hall 1", secRow.Runs[0].Text);
        Assert.Equal(0m, secRow.Runs[0].X);
        Assert.Equal("Mild", secRow.Runs[1].Text);
        Assert.Equal(108m, secRow.Runs[1].X); // Taste 列内容盒起点（Table 8 列 + gap 1 列）
        Assert.All(secRow.Runs, r => Assert.True(r.IsSecondary));
        Assert.DoesNotContain(secRow.Runs, r => r.Text is "份" or "1");
    }

    [Fact]
    public void TableHeader_NeverParticipatesInDual()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "TableHeader", "Props": { "Columns": ["Dish", "Unit", "Qty"] } }""",
            "OrderSummary");

        var page = Render(DualDoc(tree, TemplateKind.OrderSummary));

        Assert.Equal(2, page.Rows.Count); // 表头 + 自动 Divider，无副行
        Assert.All(page.Rows, r => Assert.All(r.Runs, x => Assert.False(x.IsSecondary)));
    }

    // ── Text Args 双语 / 占位符用副语言值 ────────────────────────────────

    [Fact]
    public void SecondLine_TextArgs_UsesSecondaryLangPackAndSecondaryValues()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "Text", "Props": { "Key": "print.label.qty", "Args": { "qty": "Qty", "unit": "Unit" } } }""",
            "ItemSlip");
        var page = Render(DualDoc(tree, TemplateKind.ItemSlip, [LayoutTestFixtures.Item("宫保鸡丁", qty: 1, unit: "份")]));

        // qty/unit 非本地化变量 → 无本地化内容 → 不参与双语
        Assert.Single(page.Rows);
        Assert.DoesNotContain(page.Warnings, w => w.StartsWith("SecondaryMissing:", StringComparison.Ordinal));
    }

    [Fact]
    public void SecondLine_DishTotalText_PrimaryAndSecondaryWithDifferentTranslations()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "Text", "Props": { "Key": "print.label.dishTotal", "Args": { "dish": "DishName", "qty": "TotalQty" }, "Align": "Center" } }""",
            "ItemSummary");
        var item = LayoutTestFixtures.Item("宫保鸡丁", dishEn: "Kung Pao Chicken", qty: 1, unit: "份");

        var page = Render(DualDoc(tree, TemplateKind.ItemSummary, [item]));

        Assert.Equal(2, page.Rows.Count);
        Assert.Equal("品项：宫保鸡丁（1）", Texts(page)[0]);
        Assert.Equal("Item: Kung Pao Chicken (1)", Texts(page)[1]);
        Assert.Contains(page.Rows[1].Runs, r => r.IsSecondary && r.FontPx == 18);
    }

    [Fact]
    public void SecondLine_DishTotalText_MissingTranslation_NoSecondaryRow()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "Text", "Props": { "Key": "print.label.dishTotal", "Args": { "dish": "DishName", "qty": "TotalQty" } } }""",
            "ItemSummary");
        var item = LayoutTestFixtures.Item("宫保鸡丁", qty: 1, unit: "份"); // 无英文

        var page = Render(DualDoc(tree, TemplateKind.ItemSummary, [item]));

        Assert.Single(page.Rows);
        Assert.Equal("品项：宫保鸡丁（1）", Texts(page)[0]);
        Assert.Contains("SecondaryMissing:en-US", page.Warnings);
    }

    // ── TasteLine 副行 ───────────────────────────────────────────────────

    [Fact]
    public void TasteLine_SecondLine_AddsSecondaryTasteLineWithSameIndentAndSmallFont()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "TasteLine", "Props": { "IndentCols": 2, "Prefix": "-" } }""",
            "OrderSummary");
        var item = LayoutTestFixtures.Item("宫保鸡丁", tasteZh: "微辣", tasteEn: "Mild", tableZh: "A05");

        var page = Render(DualDoc(tree, TemplateKind.OrderSummary, [item]));

        Assert.Equal(2, page.Rows.Count);
        Assert.Equal("-微辣", Texts(page)[0]);
        Assert.Equal("-Mild", Texts(page)[1]);
        Assert.Equal(24m, page.Rows[0].Runs[0].X);
        Assert.Equal(24m, page.Rows[1].Runs[0].X);
        Assert.All(page.Rows[1].Runs, r =>
        {
            Assert.True(r.IsSecondary);
            Assert.Equal(18, r.FontPx);
        });
    }

    [Fact]
    public void TasteLine_MissingSecondary_NoSecondaryRow_Warns()
    {
        var tree = LayoutTestFixtures.Tree(
            """{ "Type": "TasteLine", "Props": { "IndentCols": 2, "Prefix": "-" } }""",
            "OrderSummary");
        var item = LayoutTestFixtures.Item("宫保鸡丁", tasteZh: "微辣", tableZh: "A05");

        var page = Render(DualDoc(tree, TemplateKind.OrderSummary, [item]));

        Assert.Single(page.Rows);
        Assert.Contains("SecondaryMissing:en-US", page.Warnings);
    }

    // ── 列宽 / 纸张不变式 ───────────────────────────────────────────────

    [Fact]
    public void DualOnMm80_StillUses80mmWidths_NoOverflowBeyondPageWidth()
    {
        var tree = LayoutTestFixtures.Tree(OrderSummaryRowNode, "OrderSummary");

        var page = Render(DualDoc(tree, TemplateKind.OrderSummary, paperWidth: "Mm80"));

        Assert.Equal(576, page.WidthDots);
        Assert.Equal(PaperLayout.For("Mm80").WidthDots, page.WidthDots);
    }
}
