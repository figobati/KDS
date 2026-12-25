using System.Text;
using Kds.Infrastructure.Seed;
using Kds.Printing;
using Kds.Printing.Layout;
using Kds.Printing.Rendering;
using Kds.Printing.Templates;
using Xunit;

namespace Kds.Printing.Tests;

/// <summary>
/// EscPos 指令渲染测试（设计 §7.3 语义子集）：<c>ESC @</c> 初始化、<c>ESC a 0/1/2</c> 对齐、
/// <c>GS ! n</c> 13 档字号映射、GB18030 编码（禁 UTF-8）、折行同 §3.6（1 列=12 dots）、
/// <c>Divider</c> 字面 <c>"- "</c>×<c>Columns/2</c> 且不占 <c>GS !</c>、末尾 <c>ESC d 4</c>（不带切刀）。
/// </summary>
public sealed class EscPosRendererTests
{
    private static readonly EscPosRenderer Renderer = new(LayoutTestFixtures.Measurer);

    private static readonly Encoding Gb18030 = CreateGb18030();

    private static Encoding CreateGb18030()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding("GB18030");
    }

    private static LayoutDocument Doc(
        string rootNodeJson,
        string kind,
        IReadOnlyList<LayoutItem>? items = null,
        TemplateTasteLayout tasteLayout = TemplateTasteLayout.OwnLine,
        string paperWidth = "Mm58",
        TemplateLangMode langMode = TemplateLangMode.Single,
        string? secondaryLang = null,
        string primaryLang = "zh-CN",
        TemplateKind? templateKind = null)
    {
        var tree = LayoutTestFixtures.Tree(rootNodeJson, kind);
        return LayoutTestFixtures.Document(
            tree,
            templateKind ?? Enum.Parse<TemplateKind>(kind),
            items: items,
            paperWidth: paperWidth,
            tasteLayout: tasteLayout,
            langMode: langMode,
            secondaryLang: secondaryLang,
            renderMode: PrintRenderMode.EscPos,
            primaryLang: primaryLang);
    }

    // ── 解析工具：按 LF 切行并去掉指令字节 ──────────────────────────────────

    private static List<string> DecodeLines(byte[] bytes)
    {
        var lines = new List<string>();
        var buffer = new List<byte>();
        var i = 0;
        while (i < bytes.Length)
        {
            var b = bytes[i];
            if (b == EscPosRenderer.Esc)
            {
                if (i + 1 < bytes.Length && bytes[i + 1] == 0x40)
                {
                    i += 2; // ESC @
                    continue;
                }

                i += 3; // ESC a n / ESC d n
                continue;
            }

            if (b == EscPosRenderer.Gs)
            {
                i += 3; // GS ! n
                continue;
            }

            if (b == EscPosRenderer.Lf)
            {
                lines.Add(Gb18030.GetString(buffer.ToArray()));
                buffer.Clear();
                i++;
                continue;
            }

            buffer.Add(b);
            i++;
        }

        if (buffer.Count > 0)
            lines.Add(Gb18030.GetString(buffer.ToArray()));
        return lines;
    }

    private static List<byte> GsBangValues(byte[] bytes)
    {
        var values = new List<byte>();
        for (var i = 0; i + 2 < bytes.Length; i++)
        {
            if (bytes[i] == 0x1D && bytes[i + 1] == 0x21)
            {
                values.Add(bytes[i + 2]);
                i += 2;
            }
        }

        return values;
    }

    private static List<byte> AlignValues(byte[] bytes)
    {
        var values = new List<byte>();
        for (var i = 0; i + 2 < bytes.Length; i++)
        {
            if (bytes[i] == 0x1B && bytes[i + 1] == 0x61)
            {
                values.Add(bytes[i + 2]);
                i += 2;
            }
        }

        return values;
    }

    private static List<int> IndexOf(byte[] bytes, byte[] pattern)
    {
        var list = new List<int>();
        for (var i = 0; i + pattern.Length <= bytes.Length; i++)
        {
            var ok = true;
            for (var j = 0; j < pattern.Length; j++)
            {
                if (bytes[i + j] != pattern[j])
                {
                    ok = false;
                    break;
                }
            }

            if (ok)
                list.Add(i);
        }

        return list;
    }

    // ── 初始化 / 结尾 / GB18030 ──────────────────────────────────────────────

    [Fact]
    public void Render_MinimalText_InitAlignSizeGb18030AndEscD4()
    {
        var doc = Doc(
            """{ "Type": "Text", "Props": { "Key": "print.title.orderSummary", "Size": 1, "Align": "Center" } }""",
            "OrderSummary");

        var bytes = Renderer.Render(doc);

        var title = "整桌划菜汇总单";
        var gb = Gb18030.GetBytes(title);
        var utf8 = Encoding.UTF8.GetBytes(title);
        var expected = new List<byte> { 0x1B, 0x40, 0x1B, 0x61, 0x01, 0x1D, 0x21, 0x01 };
        expected.AddRange(gb);
        expected.Add(0x0A);
        expected.AddRange([0x1B, 0x64, 0x04]);

        Assert.Equal(expected.ToArray(), bytes);
        Assert.NotEqual(utf8, gb);
        Assert.Empty(IndexOf(bytes, utf8));
    }

    [Fact]
    public void Render_AllThirteenSizes_EmitsGsBangNMapping()
    {
        var nodes = string.Join(
            ",",
            Enumerable.Range(0, 13).Select(i =>
                $$"""{ "Type": "Text", "Props": { "Key": "print.header.dish", "Size": {{i}}, "Align": "Left" } }"""));
        var doc = Doc($$"""{ "Type": "Column", "Children": [{{nodes}}] }""", "OrderSummary");

        var bytes = Renderer.Render(doc);

        var expected = new byte[] { 0x00, 0x01, 0x10, 0x11, 0x02, 0x20, 0x22, 0x03, 0x30, 0x33, 0x04, 0x40, 0x44 };
        Assert.Equal(expected, GsBangValues(bytes).ToArray());
        Assert.Equal(expected, Enumerable.Range(0, 13).Select(i => FontSizeTable.EscPosGsBangNFor(i)).ToArray());
    }

    [Fact]
    public void Render_Alignments_MapToEscA012()
    {
        var doc = Doc(
            """
            { "Type": "Column", "Children": [
              { "Type": "Text", "Props": { "Key": "print.header.dish", "Align": "Left" } },
              { "Type": "Text", "Props": { "Key": "print.header.unit", "Align": "Center" } },
              { "Type": "Text", "Props": { "Key": "print.header.qty", "Align": "Right" } }
            ] }
            """,
            "OrderSummary");

        var bytes = Renderer.Render(doc);

        Assert.Equal(new byte[] { 0, 1, 2 }, AlignValues(bytes).ToArray());
        Assert.Equal((byte)0, EscPosRenderer.AlignCode(TemplateAlign.Left));
        Assert.Equal((byte)1, EscPosRenderer.AlignCode(TemplateAlign.Center));
        Assert.Equal((byte)2, EscPosRenderer.AlignCode(TemplateAlign.Right));
    }

    [Fact]
    public void Render_EndsWithEscD4_AndHasNoCutCommand()
    {
        var doc = Doc(
            """{ "Type": "Text", "Props": { "Key": "print.header.dish" } }""",
            "OrderSummary");

        var bytes = Renderer.Render(doc);

        Assert.Equal(new byte[] { 0x1B, 0x64, 0x04 }, bytes[^3..]);
        Assert.DoesNotContain((byte)0x1C, bytes); // 无 FS 切刀指令
    }

    // ── Divider（字面 "- " × Columns/2，不占 GS !）───────────────────────────

    [Theory]
    [InlineData("Mm58", 16)]
    [InlineData("Mm76", 20)]
    [InlineData("Mm80", 24)]
    public void Render_Divider_RepeatsDashSpaceColumnsOver2_WithoutGsBang(string paperWidth, int repeats)
    {
        var doc = Doc("""{ "Type": "Divider", "Props": {} }""", "OrderSummary", paperWidth: paperWidth);
        var text = string.Concat(Enumerable.Repeat("- ", repeats));
        var expected = new List<byte> { 0x1B, 0x40, 0x1B, 0x61, 0x00 };
        expected.AddRange(Gb18030.GetBytes(text));
        expected.Add(0x0A);
        expected.AddRange([0x1B, 0x64, 0x04]);
        Assert.Equal(repeats * 2, Kds.Printing.Rules.PrintPaperWidth.ColumnsOf(paperWidth));

        var bytes = Renderer.Render(doc);

        Assert.Equal(expected.ToArray(), bytes);
        Assert.Empty(GsBangValues(bytes)); // Divider 不占 GS !
    }

    [Fact]
    public void Render_DividerCustomChar_RepeatsToFillColumns()
    {
        var doc = Doc("""{ "Type": "Divider", "Props": { "Char": "=" } }""", "OrderSummary", paperWidth: "Mm58");

        var bytes = Renderer.Render(doc);
        var lines = DecodeLines(bytes);

        Assert.Single(lines);
        Assert.Equal(new string('=', 32), lines[0]);
        Assert.Empty(GsBangValues(bytes));
    }

    // ── 折行同 §3.6（1 列=12 dots，宽字符 2 列）────────────────────────────

    [Fact]
    public void Render_LongText_WrapsByGbkColumns_WithContinuationIndent_AndNoTruncation()
    {
        var longDish = new string('菜', 40); // 40 CJK = 80 列 → 32 列/行 → 16 字/行，续行缩进 2 列
        var doc = Doc(
            """{ "Type": "Var", "Props": { "Name": "DishName", "Align": "Left" } }""",
            "ItemSlip",
            items: [LayoutTestFixtures.Item(longDish)]);

        var bytes = Renderer.Render(doc);
        var lines = DecodeLines(bytes);

        Assert.Equal(3, lines.Count);
        Assert.Equal(new string('菜', 16), lines[0]);
        Assert.Equal("  " + new string('菜', 16), lines[1]);
        Assert.Equal("  " + new string('菜', 8), lines[2]);
        var joined = string.Concat(lines.Select(l => l.TrimStart(' ')));
        Assert.Equal(longDish, joined);
    }

    [Fact]
    public void Render_CenterAlignedWrap_EmitsEscA1PerLine_NoContinuationSpace()
    {
        var longDish = new string('菜', 20); // 40 列 → 32 列/行 → 16 + 4
        var doc = Doc(
            """{ "Type": "Var", "Props": { "Name": "DishName", "Align": "Center" } }""",
            "ItemSlip",
            items: [LayoutTestFixtures.Item(longDish)]);

        var bytes = Renderer.Render(doc);
        var lines = DecodeLines(bytes);

        Assert.Equal(2, lines.Count);
        Assert.Equal(new string('菜', 16), lines[0]);
        Assert.Equal(new string('菜', 4), lines[1]);
        Assert.All(AlignValues(bytes), v => Assert.Equal((byte)1, v));
    }

    // ── 表格（表头自动 Divider / 列盒对齐 / A 规则）─────────────────────────

    [Fact]
    public void Render_TableHeader_AlignsCellsToColumnBoxes_AndAppendsDividerWithoutGsBang()
    {
        var doc = Doc(
            """{ "Type": "TableHeader", "Props": { "Columns": ["Dish", "Unit", "Qty"] } }""",
            "OrderSummary");

        var bytes = Renderer.Render(doc);
        var lines = DecodeLines(bytes);

        Assert.Equal(2, lines.Count);
        // Mm58：Dish 0..20 / gap 1 / Unit 21..25（居中）/ gap 1 / Qty 26..32（右对齐）
        var expectedHeader = "菜品" + new string(' ', 17) + "单位" + new string(' ', 3) + "数量";
        Assert.Equal(expectedHeader, lines[0]);
        Assert.Equal(32, TextWidthMeasurer.CountColumns(lines[0]));
        Assert.Equal(string.Concat(Enumerable.Repeat("- ", 16)), lines[1]);

        // 表头行有 GS ! 0；Divider 行（第二个 ESC a 00 之后）不得紧跟 GS !。
        Assert.Equal(new byte[] { 0x00 }, GsBangValues(bytes).ToArray());
        var dividerStart = IndexOf(bytes, [0x1B, 0x61, 0x00, 0x2D, 0x20]).Single();
        Assert.NotEqual(0x1D, bytes[dividerStart + 5]);
    }

    [Fact]
    public void Render_TableRow_FittingDish_SingleLineWithUnitCenteredAndQtyRight()
    {
        var item = LayoutTestFixtures.Item("宫保鸡丁", qty: 1m, unit: "份");
        var doc = Doc(
            """{ "Type": "Repeat", "Props": { "Collection": "Items" }, "Child": { "Type": "TableRow", "Props": { "Columns": ["Dish", "Unit", "Qty"], "WrapRule": "Auto" } } }""",
            "OrderSummary",
            items: [item]);

        var bytes = Renderer.Render(doc);
        var lines = DecodeLines(bytes);

        Assert.Single(lines);
        // Dish "宫保鸡丁" 8 列 @0；Unit "份" 2 列 → 内容盒 21..25 居中 → 起点 22；Qty "1" → 盒 26..32 右对齐 → 起点 31
        var expected = "宫保鸡丁" + new string(' ', 14) + "份" + new string(' ', 7) + "1";
        Assert.Equal(expected, lines[0]);
    }

    [Fact]
    public void Render_TableRow_OrderSummaryAutoRule_DishOverflowTakesFullWidth_ThenUnitQtyLine()
    {
        var longDish = new string('菜', 25); // 50 列 > Dish 列 20 列 → A 规则
        var doc = Doc(
            """{ "Type": "Repeat", "Props": { "Collection": "Items" }, "Child": { "Type": "TableRow", "Props": { "Columns": ["Dish", "Unit", "Qty"], "WrapRule": "Auto" } } }""",
            "OrderSummary",
            items: [LayoutTestFixtures.Item(longDish, qty: 1m, unit: "份")]);

        var bytes = Renderer.Render(doc);
        var lines = DecodeLines(bytes);

        // 菜名整行宽折行：32 列 → 16 字/行 → 16 + (缩进 2 空格 + 9)；再一行单位/数量按列盒对齐。
        Assert.Equal(3, lines.Count);
        Assert.Equal(new string('菜', 16), lines[0]);
        Assert.Equal("  " + new string('菜', 9), lines[1]);
        var others = new string(' ', 22) + "份" + new string(' ', 7) + "1";
        Assert.Equal(others, lines[2]);
    }

    [Fact]
    public void Render_TableRow_WrapRuleNever_DoesNotApplyFullWidthRule()
    {
        var longDish = new string('菜', 25);
        var doc = Doc(
            """{ "Type": "Repeat", "Props": { "Collection": "Items" }, "Child": { "Type": "TableRow", "Props": { "Columns": ["Dish", "Unit", "Qty"], "WrapRule": "Never" } } }""",
            "OrderSummary",
            items: [LayoutTestFixtures.Item(longDish, qty: 1m, unit: "份")]);

        var bytes = Renderer.Render(doc);
        var lines = DecodeLines(bytes);

        // 不走 A 规则：菜名在 Dish 列（20 列 → 10 字/行）内折行；首行不是整行宽（16 字），单位/数量仍在首行原列盒。
        Assert.Equal(3, lines.Count);
        Assert.StartsWith(new string('菜', 10), lines[0], StringComparison.Ordinal);
        Assert.NotEqual(new string('菜', 16), lines[0]);
        Assert.Contains("份", lines[0]);
        Assert.Equal(new string('菜', 10), lines[1]);
        Assert.Equal(new string('菜', 5), lines[2]);
    }

    [Fact]
    public void Render_TableRow_TasteLayoutOwnLine_EmitsTasteLineIndented()
    {
        var item = LayoutTestFixtures.Item("宫保鸡丁", tasteZh: "少辣", qty: 2m, unit: "份");
        var doc = Doc(
            """
            { "Type": "Column", "Children": [
              { "Type": "Repeat", "Props": { "Collection": "Items" }, "Child": { "Type": "Column", "Children": [
                { "Type": "TableRow", "Props": { "Columns": ["Dish", "Unit", "Qty"] } },
                { "Type": "TasteLine", "Props": { "IndentCols": 2, "Prefix": "-" } }
              ] } }
            ] }
            """,
            "OrderSummary",
            items: [item],
            tasteLayout: TemplateTasteLayout.OwnLine);

        var lines = DecodeLines(Renderer.Render(doc));

        Assert.Equal(2, lines.Count);
        Assert.Equal("  -少辣", lines[1]);
    }

    [Fact]
    public void Render_TableRow_TasteLayoutColumn_TasteCellAppearsInTasteColumn()
    {
        var item = LayoutTestFixtures.Item("宫保鸡丁", tasteZh: "少辣", qty: 2m, unit: "份");
        var doc = Doc(
            """{ "Type": "Repeat", "Props": { "Collection": "Items" }, "Child": { "Type": "TableRow", "Props": { "Columns": ["Dish", "Unit", "Qty"] } } }""",
            "OrderSummary",
            items: [item],
            tasteLayout: TemplateTasteLayout.Column);

        var lines = DecodeLines(Renderer.Render(doc));

        // OrderSummary 列集不含 Taste 列 → 做法不入行（由 TasteLine 的测试覆盖 Column 的 ItemSummary 场景）。
        Assert.Single(lines);
        Assert.DoesNotContain("少辣", lines[0]);
    }

    [Fact]
    public void Render_ItemSummary_TasteColumn_PlacesTableTasteUnitQtyInBoxes()
    {
        // ItemSummary + TasteLayout=Column：Table 8 / gap 1 / Taste 10 / gap 1 / Unit 4 / gap 2 / Qty 6（58mm）
        var item = LayoutTestFixtures.Item("宫保鸡丁", tasteZh: "少辣", qty: 2m, unit: "份", tableZh: "A05");
        var doc = Doc(
            """{ "Type": "Repeat", "Props": { "Collection": "TableRows" }, "Child": { "Type": "TableRow", "Props": { "Columns": ["Table", "Taste", "Unit", "Qty"] } } }""",
            "ItemSummary",
            items: [item],
            tasteLayout: TemplateTasteLayout.Column,
            templateKind: TemplateKind.ItemSummary);

        var lines = DecodeLines(Renderer.Render(doc));

        Assert.Single(lines);
        // Table "A05" 3 列 @0；Taste "少辣" 4 列 @ content 9；Unit "份" 2 列 → content 20..24 居中 @21；Qty "2" @ content 26..32 right → 31
        var expected = "A05"
            + new string(' ', 6) + "少辣"
            + new string(' ', 8) + "份"
            + new string(' ', 8) + "2";
        Assert.Equal(expected, lines[0]);
        Assert.Equal(32, TextWidthMeasurer.CountColumns(lines[0]));
    }

    // ── 其它节点 ────────────────────────────────────────────────────────────

    [Fact]
    public void Render_Spacer_EmitsBlankLines()
    {
        var doc = Doc("""{ "Type": "Spacer", "Props": { "Lines": 2 } }""", "OrderSummary");

        var bytes = Renderer.Render(doc);

        Assert.Equal(new byte[] { 0x1B, 0x40, 0x0A, 0x0A, 0x1B, 0x64, 0x04 }, bytes);
    }

    [Fact]
    public void Render_Row_EmitsInlineChildrenOnOneLine()
    {
        var doc = Doc(
            """
            { "Type": "Row", "Props": { "Align": "Center" }, "Children": [
              { "Type": "Text", "Props": { "Key": "print.label.qty", "Args": { "qty": "Qty", "unit": "Unit" } } }
            ] }
            """,
            "ItemSlip",
            items: [LayoutTestFixtures.Item("宫保鸡丁", qty: 2m, unit: "份")]);

        var bytes = Renderer.Render(doc);
        var lines = DecodeLines(bytes);

        Assert.Single(lines);
        Assert.Equal("数量：2份", lines[0]);
        Assert.Equal(new byte[] { 1 }, AlignValues(bytes).ToArray());
    }

    [Fact]
    public void Render_Repeat_EmitsOneLinePerItem()
    {
        var doc = Doc(
            """{ "Type": "Repeat", "Props": { "Collection": "Items" }, "Child": { "Type": "Var", "Props": { "Name": "DishName" } } }""",
            "OrderSummary",
            items: [LayoutTestFixtures.Item("宫保鸡丁"), LayoutTestFixtures.Item("黑胡椒牛肉粒")]);

        var lines = DecodeLines(Renderer.Render(doc));

        Assert.Equal(["宫保鸡丁", "黑胡椒牛肉粒"], lines);
    }

    // ── 种子模板端到端 ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("OrderSummary")]
    [InlineData("ItemSummary")]
    [InlineData("ItemSlip")]
    public void Render_SeedTemplates_ValidEscPosStreamWithinColumns_Deterministic(string kind)
    {
        var seed = PrintTemplateSeeds.All.Single(s => s.TemplateKind == kind);
        var tree = TemplateParser.Parse(seed.BodyJson, kind, TemplateTestData.ZhCnKeys).Tree!;
        var items = new[]
        {
            LayoutTestFixtures.Item("黑胡椒牛肉粒", tasteZh: "加一点辣椒炒", qty: 1m, unit: "份", tableZh: "A05"),
        };
        var doc = new LayoutDocument
        {
            Template = tree,
            TemplateKind = Enum.Parse<TemplateKind>(kind),
            TasteLayout = TemplateTasteLayout.OwnLine,
            LangMode = TemplateLangMode.Single,
            EffectivePrimaryLang = "zh-CN",
            FontBindings = new Dictionary<string, string>(StringComparer.Ordinal) { ["*"] = "Builtin" },
            PaperWidth = "Mm58",
            RenderMode = PrintRenderMode.EscPos,
            StoreMainLang = "zh-CN",
            StoreDefaultLang = "zh-CN",
            LanguagePacks = LayoutTestFixtures.Packs,
            Meta = LayoutTestFixtures.Meta(),
            Items = items,
            Totals = new LayoutTotals(ItemCount: 1, TotalQty: 1m),
        };

        var bytes = Renderer.Render(doc);
        var again = Renderer.Render(doc);

        Assert.Equal(bytes, again);
        Assert.Equal(new byte[] { 0x1B, 0x40 }, bytes[..2]);
        Assert.Equal(new byte[] { 0x1B, 0x64, 0x04 }, bytes[^3..]);

        var lines = DecodeLines(bytes);
        Assert.NotEmpty(lines);
        foreach (var line in lines)
            Assert.True(
                TextWidthMeasurer.CountColumns(line) <= 32,
                $"{kind} 行超出 32 列：\"{line}\"（{TextWidthMeasurer.CountColumns(line)} 列）");

        var allText = string.Concat(lines);
        switch (kind)
        {
            case "OrderSummary":
                Assert.Contains("整桌划菜汇总单", allText);
                Assert.Contains("订单号：20261226001", allText);
                Assert.Contains("菜品", allText);
                Assert.Contains("黑胡椒牛肉粒", allText);
                Assert.Contains("-加一点辣椒炒", allText);
                Assert.Contains("合计品项：1 个", allText);
                Assert.Contains("打印时间：2026-12-26 11:14:42", allText);
                break;
            case "ItemSummary":
                Assert.Contains("划菜汇总单", allText);
                Assert.Contains("品项：黑胡椒牛肉粒（1）", allText);
                Assert.Contains("A05", allText);
                Assert.Contains("-加一点辣椒炒", allText);
                break;
            case "ItemSlip":
                Assert.Contains("划菜单（热菜）", allText);
                Assert.Contains("A05", allText);
                Assert.Contains("黑胡椒牛肉粒（加一点辣椒炒）", allText);
                Assert.Contains("数量：1份", allText);
                // 大字块：Table Size 3 → GS ! 0x11；DishWithTaste Size 6 → GS ! 0x22
                var gs = GsBangValues(bytes);
                Assert.Contains((byte)0x11, gs);
                Assert.Contains((byte)0x22, gs);
                break;
        }
    }

    // ── 不支持场景（由 §7.2 裁决拦截，渲染器显式拒绝）───────────────────────

    [Fact]
    public void Render_Dual_ThrowsInvalidOperation()
    {
        var doc = Doc(
            """{ "Type": "Text", "Props": { "Key": "print.header.dish" } }""",
            "OrderSummary",
            langMode: TemplateLangMode.Dual,
            secondaryLang: "en-US");

        var ex = Assert.Throws<InvalidOperationException>(() => Renderer.Render(doc));
        Assert.Contains("Dual", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Render_NonZhCnPrimary_ThrowsInvalidOperation()
    {
        var doc = Doc(
            """{ "Type": "Text", "Props": { "Key": "print.header.dish" } }""",
            "OrderSummary",
            primaryLang: "zh-TW");

        var ex = Assert.Throws<InvalidOperationException>(() => Renderer.Render(doc));
        Assert.Contains("zh-CN", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Render_UnencodableCharacter_ThrowsWithEncoderFallbackInner()
    {
        var doc = Doc(
            """{ "Type": "Var", "Props": { "Name": "DishName" } }""",
            "ItemSlip",
            items: [LayoutTestFixtures.Item("\uD800锅包肉")]);

        var ex = Assert.Throws<InvalidOperationException>(() => Renderer.Render(doc));
        Assert.Contains("GB18030", ex.Message, StringComparison.Ordinal);
        Assert.IsType<EncoderFallbackException>(ex.InnerException);
    }

    [Fact]
    public void Render_ChineseTextBytes_AreGb18030_NotUtf8()
    {
        var doc = Doc(
            """{ "Type": "Text", "Props": { "Key": "print.header.dish" } }""",
            "OrderSummary");

        var bytes = Renderer.Render(doc);
        var gb = Gb18030.GetBytes("菜品");
        var utf8 = Encoding.UTF8.GetBytes("菜品");

        Assert.Contains(IndexOf(bytes, gb), i => i >= 0);
        Assert.Empty(IndexOf(bytes, utf8));
        Assert.Equal(new byte[] { 0xB2, 0xCB, 0xC6, 0xB7 }, gb);
    }
}
