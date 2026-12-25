using Kds.Printing.Templates;
using Xunit;

namespace Kds.Printing.Tests;

/// <summary>
/// 模板树解析器（设计 §4.2 / §4.4-1~3）：11 种节点各 1 正 + Props 缺省值 + 拒绝校验负例。
/// </summary>
public sealed class TemplateParserTests
{
    private static TemplateParseResult Parse(string bodyJson, string? kind = "OrderSummary")
        => TemplateParser.Parse(bodyJson, kind, TemplateTestData.ZhCnKeys);

    private static string Describe(TemplateParseResult result) =>
        string.Join("; ", result.Errors.Select(e => e.Reason));

    private static string[] ReasonList(TemplateParseResult result) =>
        result.Errors.Select(e => e.Reason).ToArray();

    // ── 11 种节点：各 1 正 ───────────────────────────────────────────────────

    [Fact]
    public void Parse_Column_WithGapDotsAndChildren()
    {
        var result = Parse(TemplateTestData.Tree(
            """{ "Type": "Column", "Props": { "GapDots": 4 }, "Children": [ { "Type": "Divider" } ] }"""));

        Assert.True(result.IsValid, Describe(result));
        var root = result.Tree!.Root;
        Assert.Equal(TemplateNodeType.Column, root.Type);
        Assert.Equal(4, root.GapDots);
        Assert.Single(root.Children);
        Assert.Equal(TemplateNodeType.Divider, root.Children[0].Type);
    }

    [Fact]
    public void Parse_Row_WithInlineChildren()
    {
        var result = Parse(TemplateTestData.Tree(
            """
            { "Type": "Row", "Children": [
                { "Type": "Text", "Props": { "Key": "print.title.orderSummary" } },
                { "Type": "Var", "Props": { "Name": "Qty" } }
            ] }
            """));

        Assert.True(result.IsValid, Describe(result));
        var root = result.Tree!.Root;
        Assert.Equal(TemplateNodeType.Row, root.Type);
        Assert.Equal(2, root.Children.Count);
        Assert.Equal(TemplateNodeType.Text, root.Children[0].Type);
        Assert.Equal(TemplateNodeType.Var, root.Children[1].Type);
    }

    [Fact]
    public void Parse_Text_WithKeyAndArgs_ScansArgVariablesInOrder()
    {
        var result = Parse(TemplateTestData.Tree(
            """{ "Type": "Text", "Props": { "Key": "print.label.table", "Args": { "table": "TableNo" } } }"""));

        Assert.True(result.IsValid, Describe(result));
        var root = result.Tree!.Root;
        Assert.Equal(TemplateNodeType.Text, root.Type);
        Assert.Equal("print.label.table", root.Key);
        Assert.Equal("TableNo", root.Args["table"]);
        Assert.Equal(["TableNo"], result.Variables);
    }

    [Fact]
    public void Parse_Var_UsesGivenFormatOrDefault()
    {
        var withFormat = Parse(TemplateTestData.Tree(
            """{ "Type": "Var", "Props": { "Name": "PrintTime", "Format": "HH:mm" } }"""));
        Assert.True(withFormat.IsValid, Describe(withFormat));
        Assert.Equal("PrintTime", withFormat.Tree!.Root.Name);
        Assert.Equal("HH:mm", withFormat.Tree.Root.Format);

        var withDefault = Parse(TemplateTestData.Tree(
            """{ "Type": "Var", "Props": { "Name": "PrintTime" } }"""));
        Assert.True(withDefault.IsValid, Describe(withDefault));
        Assert.Equal("yyyy-MM-dd HH:mm:ss", withDefault.Tree!.Root.Format);
    }

    [Fact]
    public void Parse_Divider_HasDefaultCharAndAllowsOverride()
    {
        var withDefault = Parse(TemplateTestData.Tree("""{ "Type": "Divider", "Props": {} }"""));
        Assert.True(withDefault.IsValid, Describe(withDefault));
        Assert.Equal("- ", withDefault.Tree!.Root.Char);

        var withChar = Parse(TemplateTestData.Tree("""{ "Type": "Divider", "Props": { "Char": "=" } }"""));
        Assert.True(withChar.IsValid, Describe(withChar));
        Assert.Equal("=", withChar.Tree!.Root.Char);
    }

    [Fact]
    public void Parse_Spacer_HasDefaultLinesAndAllowsOverride()
    {
        var withDefault = Parse(TemplateTestData.Tree("""{ "Type": "Spacer", "Props": {} }"""));
        Assert.True(withDefault.IsValid, Describe(withDefault));
        Assert.Equal(1, withDefault.Tree!.Root.Lines);

        var withLines = Parse(TemplateTestData.Tree("""{ "Type": "Spacer", "Props": { "Lines": 3 } }"""));
        Assert.True(withLines.IsValid, Describe(withLines));
        Assert.Equal(3, withLines.Tree!.Root.Lines);
    }

    [Fact]
    public void Parse_Repeat_WithCollectionAndChild()
    {
        var result = Parse(TemplateTestData.Tree(
            """
            { "Type": "Repeat", "Props": { "Collection": "Items" }, "Child":
                { "Type": "Text", "Props": { "Key": "print.title.itemSlip" } } }
            """));

        Assert.True(result.IsValid, Describe(result));
        var root = result.Tree!.Root;
        Assert.Equal(TemplateNodeType.Repeat, root.Type);
        Assert.Equal(TemplateRepeatCollection.Items, root.Collection);
        Assert.NotNull(root.Child);
        Assert.Equal("print.title.itemSlip", root.Child!.Key);
    }

    [Fact]
    public void Parse_TableHeader_WithAllowedColumns()
    {
        var result = Parse(TemplateTestData.Tree(
            """{ "Type": "TableHeader", "Props": { "Columns": ["Dish", "Unit", "Qty"] } }"""));

        Assert.True(result.IsValid, Describe(result));
        Assert.Equal(
            [TemplateColumn.Dish, TemplateColumn.Unit, TemplateColumn.Qty],
            result.Tree!.Root.Columns);
    }

    [Fact]
    public void Parse_TableRow_WithColumnsAndWrapRule()
    {
        var withDefault = Parse(TemplateTestData.Tree(
            """{ "Type": "TableRow", "Props": { "Columns": ["Dish", "Unit", "Qty"] } }"""));
        Assert.True(withDefault.IsValid, Describe(withDefault));
        Assert.Equal(TemplateWrapRule.Auto, withDefault.Tree!.Root.WrapRule);

        var never = Parse(TemplateTestData.Tree(
            """{ "Type": "TableRow", "Props": { "Columns": ["Dish", "Unit", "Qty"], "WrapRule": "Never" } }"""));
        Assert.True(never.IsValid, Describe(never));
        Assert.Equal(TemplateWrapRule.Never, never.Tree!.Root.WrapRule);
    }

    [Fact]
    public void Parse_TasteLine_HasDefaultIndentCols2AndPrefixDash()
    {
        var withDefault = Parse(TemplateTestData.Tree("""{ "Type": "TasteLine", "Props": {} }"""));
        Assert.True(withDefault.IsValid, Describe(withDefault));
        Assert.Equal(2, withDefault.Tree!.Root.IndentCols);
        Assert.Equal("-", withDefault.Tree.Root.Prefix);

        var overridden = Parse(TemplateTestData.Tree(
            """{ "Type": "TasteLine", "Props": { "IndentCols": 4, "Prefix": "*" } }"""));
        Assert.True(overridden.IsValid, Describe(overridden));
        Assert.Equal(4, overridden.Tree!.Root.IndentCols);
        Assert.Equal("*", overridden.Tree.Root.Prefix);
    }

    [Fact]
    public void Parse_ItemNameBlock_TasteInlineDefaultsByVariant()
    {
        var dishWithTaste = Parse(TemplateTestData.Tree(
            """{ "Type": "ItemNameBlock", "Props": { "Variant": "DishWithTaste" } }"""));
        Assert.True(dishWithTaste.IsValid, Describe(dishWithTaste));
        Assert.Equal(TemplateItemNameVariant.DishWithTaste, dishWithTaste.Tree!.Root.Variant);
        Assert.True(dishWithTaste.Tree.Root.TasteInline);

        var table = Parse(TemplateTestData.Tree(
            """{ "Type": "ItemNameBlock", "Props": { "Variant": "Table" } }"""));
        Assert.True(table.IsValid, Describe(table));
        Assert.False(table.Tree!.Root.TasteInline);

        var explicitFalse = Parse(TemplateTestData.Tree(
            """{ "Type": "ItemNameBlock", "Props": { "Variant": "DishWithTaste", "TasteInline": false } }"""));
        Assert.True(explicitFalse.IsValid, Describe(explicitFalse));
        Assert.False(explicitFalse.Tree!.Root.TasteInline);
    }

    // ── 通用 Props 缺省值与显式值 ────────────────────────────────────────────

    [Fact]
    public void Parse_CommonProps_DefaultsAreCopiedFromDesign()
    {
        var result = Parse(TemplateTestData.Tree("""{ "Type": "Divider" }"""));
        Assert.True(result.IsValid, Describe(result));
        var node = result.Tree!.Root;
        Assert.Equal(0, node.Size);
        Assert.Equal(TemplateAlign.Left, node.Align);
        Assert.Equal(0, node.IndentCols);
        Assert.True(node.SuppressWhenEmpty);
        Assert.Null(node.Dual);
    }

    [Fact]
    public void Parse_CommonProps_ExplicitValuesAreKept()
    {
        var result = Parse(TemplateTestData.Tree(
            """
            { "Type": "Text", "Props": {
                "Key": "print.title.orderSummary", "Size": 6, "Align": "Center",
                "IndentCols": 3, "SuppressWhenEmpty": false, "Dual": false } }
            """));
        Assert.True(result.IsValid, Describe(result));
        var node = result.Tree!.Root;
        Assert.Equal(6, node.Size);
        Assert.Equal(TemplateAlign.Center, node.Align);
        Assert.Equal(3, node.IndentCols);
        Assert.False(node.SuppressWhenEmpty);
        Assert.False(node.Dual);
    }

    // ── 节点类型：未知 / Barcode / Qr 拒绝 ──────────────────────────────────

    [Fact]
    public void Parse_UnknownNodeType_IsRejectedWithTemplateNodeUnknown()
    {
        var result = Parse(TemplateTestData.Tree("""{ "Type": "Banner", "Props": {} }"""));

        Assert.False(result.IsValid);
        Assert.Null(result.Tree);
        Assert.Contains("TemplateNodeUnknown:Banner", ReasonList(result));
    }

    [Fact]
    public void Parse_BarcodeNode_IsRejectedWithTemplateNodeUnsupported()
    {
        var result = Parse(TemplateTestData.Tree("""{ "Type": "Barcode", "Props": {} }"""));

        Assert.False(result.IsValid);
        Assert.Contains("TemplateNodeUnsupported:Barcode", ReasonList(result));
    }

    [Fact]
    public void Parse_QrNode_IsRejectedWithTemplateNodeUnsupported()
    {
        var result = Parse(TemplateTestData.Tree("""{ "Type": "Qr", "Props": {} }"""));

        Assert.False(result.IsValid);
        Assert.Contains("TemplateNodeUnsupported:Qr", ReasonList(result));
    }

    // ── BodyJson / SchemaVersion ────────────────────────────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    public void Parse_InvalidBodyJson_IsRejectedWithTemplateBodyInvalid(string? bodyJson)
    {
        var result = Parse(bodyJson!);

        Assert.False(result.IsValid);
        Assert.Contains(TemplateValidationReasons.BodyInvalid, ReasonList(result));
    }

    [Fact]
    public void Parse_SchemaVersionOtherThanOne_IsRejected()
    {
        var result = Parse("""{ "SchemaVersion": 2, "Root": { "Type": "Divider" } }""");

        Assert.False(result.IsValid);
        Assert.Contains("TemplateSchemaVersionUnsupported:2", ReasonList(result));
    }

    [Fact]
    public void Parse_MissingSchemaVersion_IsRejected()
    {
        var result = Parse("""{ "Root": { "Type": "Divider" } }""");

        Assert.False(result.IsValid);
        Assert.Contains("TemplatePropRequired:SchemaVersion", ReasonList(result));
    }

    // ── Props 取值拒绝 ──────────────────────────────────────────────────────

    [Theory]
    [InlineData(-1)]
    [InlineData(13)]
    public void Parse_SizeOutOfRange_IsRejected(int size)
    {
        var result = Parse(TemplateTestData.Tree(
            $$"""{ "Type": "Text", "Props": { "Key": "print.title.orderSummary", "Size": {{size}} } }"""));

        Assert.False(result.IsValid);
        Assert.Contains("TemplatePropInvalid:Size", ReasonList(result));
    }

    [Theory]
    [InlineData("\"Middle\"")]
    [InlineData("1")]
    public void Parse_AlignInvalid_IsRejected(string rawAlign)
    {
        var result = Parse(TemplateTestData.Tree(
            $$"""{ "Type": "Text", "Props": { "Key": "print.title.orderSummary", "Align": {{rawAlign}} } }"""));

        Assert.False(result.IsValid);
        Assert.Contains("TemplatePropInvalid:Align", ReasonList(result));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(11)]
    public void Parse_IndentColsOutOfRange_IsRejected(int indent)
    {
        var result = Parse(TemplateTestData.Tree(
            $$"""{ "Type": "Divider", "Props": { "IndentCols": {{indent}} } }"""));

        Assert.False(result.IsValid);
        Assert.Contains("TemplatePropInvalid:IndentCols", ReasonList(result));
    }

    [Fact]
    public void Parse_SuppressWhenEmptyNonBool_IsRejected()
    {
        var result = Parse(TemplateTestData.Tree(
            """{ "Type": "Divider", "Props": { "SuppressWhenEmpty": "yes" } }"""));

        Assert.False(result.IsValid);
        Assert.Contains("TemplatePropInvalid:SuppressWhenEmpty", ReasonList(result));
    }

    [Fact]
    public void Parse_SpacerLinesLessThanOne_IsRejected()
    {
        var result = Parse(TemplateTestData.Tree("""{ "Type": "Spacer", "Props": { "Lines": 0 } }"""));

        Assert.False(result.IsValid);
        Assert.Contains("TemplatePropInvalid:Lines", ReasonList(result));
    }

    [Fact]
    public void Parse_ColumnGapDotsNegative_IsRejected()
    {
        var result = Parse(TemplateTestData.Tree("""{ "Type": "Column", "Props": { "GapDots": -2 } }"""));

        Assert.False(result.IsValid);
        Assert.Contains("TemplatePropInvalid:GapDots", ReasonList(result));
    }

    [Fact]
    public void Parse_RepeatMissingChild_IsRejected()
    {
        var result = Parse(TemplateTestData.Tree("""{ "Type": "Repeat", "Props": { "Collection": "Items" } }"""));

        Assert.False(result.IsValid);
        Assert.Contains("TemplatePropRequired:Child", ReasonList(result));
    }

    [Fact]
    public void Parse_RepeatMissingCollection_IsRejected()
    {
        var result = Parse(TemplateTestData.Tree(
            """{ "Type": "Repeat", "Child": { "Type": "Divider" } }"""));

        Assert.False(result.IsValid);
        Assert.Contains("TemplatePropRequired:Collection", ReasonList(result));
    }

    [Fact]
    public void Parse_RepeatCollectionInvalid_IsRejected()
    {
        var result = Parse(TemplateTestData.Tree(
            """{ "Type": "Repeat", "Props": { "Collection": "Tables" }, "Child": { "Type": "Divider" } }"""));

        Assert.False(result.IsValid);
        Assert.Contains("TemplatePropInvalid:Collection", ReasonList(result));
    }

    [Fact]
    public void Parse_ColumnsWithDishAndTableTogether_IsRejected()
    {
        var result = Parse(TemplateTestData.Tree(
            """{ "Type": "TableHeader", "Props": { "Columns": ["Dish", "Table", "Unit"] } }"""), kind: null);

        Assert.False(result.IsValid);
        Assert.Contains("TemplatePropInvalid:Columns", ReasonList(result));
    }

    [Theory]
    [InlineData("\"Unknown\"")]
    [InlineData("1")]
    public void Parse_ColumnsUnknownValue_IsRejected(string rawColumn)
    {
        var result = Parse(TemplateTestData.Tree(
            $$"""{ "Type": "TableHeader", "Props": { "Columns": [{{rawColumn}}] } }"""), kind: null);

        Assert.False(result.IsValid);
        Assert.Contains("TemplatePropInvalid:Columns", ReasonList(result));
    }

    [Fact]
    public void Parse_ColumnsMissingOrEmpty_IsRejected()
    {
        var missing = Parse(TemplateTestData.Tree("""{ "Type": "TableHeader", "Props": {} }"""), kind: null);
        Assert.Contains("TemplatePropRequired:Columns", ReasonList(missing));

        var empty = Parse(TemplateTestData.Tree("""{ "Type": "TableHeader", "Props": { "Columns": [] } }"""), kind: null);
        Assert.Contains("TemplatePropInvalid:Columns", ReasonList(empty));
    }

    [Fact]
    public void Parse_TableRowWrapRuleInvalid_IsRejected()
    {
        var result = Parse(TemplateTestData.Tree(
            """{ "Type": "TableRow", "Props": { "Columns": ["Dish", "Unit", "Qty"], "WrapRule": "Always" } }"""));

        Assert.False(result.IsValid);
        Assert.Contains("TemplatePropInvalid:WrapRule", ReasonList(result));
    }

    [Fact]
    public void Parse_ItemNameBlockMissingVariant_IsRejected()
    {
        var result = Parse(TemplateTestData.Tree("""{ "Type": "ItemNameBlock", "Props": {} }"""));

        Assert.False(result.IsValid);
        Assert.Contains("TemplatePropRequired:Variant", ReasonList(result));
    }

    [Fact]
    public void Parse_TextMissingKey_IsRejected()
    {
        var result = Parse(TemplateTestData.Tree("""{ "Type": "Text", "Props": {} }"""));

        Assert.False(result.IsValid);
        Assert.Contains("TemplatePropRequired:Key", ReasonList(result));
    }

    [Fact]
    public void Parse_VarMissingName_IsRejected()
    {
        var result = Parse(TemplateTestData.Tree("""{ "Type": "Var", "Props": {} }"""));

        Assert.False(result.IsValid);
        Assert.Contains("TemplatePropRequired:Name", ReasonList(result));
    }

    [Fact]
    public void Parse_UnknownPropAndLeafWithChildren_AreRejected()
    {
        var unknownProp = Parse(TemplateTestData.Tree(
            """{ "Type": "Divider", "Props": { "Bogus": 1 } }"""));
        Assert.Contains("TemplatePropUnknown:Bogus", ReasonList(unknownProp));

        var leafWithChildren = Parse(TemplateTestData.Tree(
            """{ "Type": "Divider", "Children": [ { "Type": "Spacer" } ] }"""));
        Assert.Contains("TemplatePropInvalid:Children", ReasonList(leafWithChildren));
    }

    [Fact]
    public void Parse_ChildOnNonRepeat_IsRejected()
    {
        var result = Parse(TemplateTestData.Tree(
            """{ "Type": "Column", "Child": { "Type": "Divider" } }"""));

        Assert.False(result.IsValid);
        Assert.Contains("TemplatePropInvalid:Child", ReasonList(result));
    }

    // ── 变量表扫描与未知变量 ────────────────────────────────────────────────

    [Theory]
    [InlineData("UnknownVar")]
    [InlineData("dishname")]
    [InlineData("Dish Name")]
    public void Parse_VarNameNotInVariableTable_IsRejected(string name)
    {
        var result = Parse(TemplateTestData.Tree(
            $$"""{ "Type": "Var", "Props": { "Name": "{{name}}" } }"""));

        Assert.False(result.IsValid);
        Assert.Contains($"TemplateVariableUnknown:{name}", ReasonList(result));
    }

    [Fact]
    public void Parse_TextArgsValueNotInVariableTable_IsRejected()
    {
        var result = Parse(TemplateTestData.Tree(
            """{ "Type": "Text", "Props": { "Key": "print.label.table", "Args": { "table": "TableNum" } } }"""));

        Assert.False(result.IsValid);
        Assert.Contains("TemplateVariableUnknown:TableNum", ReasonList(result));
    }

    [Fact]
    public void Parse_Variables_AreScannedDepthFirstDistinctInOrder()
    {
        var result = Parse(TemplateTestData.Tree(
            """
            { "Type": "Column", "Children": [
                { "Type": "Var", "Props": { "Name": "Qty" } },
                { "Type": "Text", "Props": { "Key": "print.label.table", "Args": { "table": "TableNo" } } },
                { "Type": "Repeat", "Props": { "Collection": "Items" }, "Child":
                    { "Type": "Column", "Children": [
                        { "Type": "Var", "Props": { "Name": "Qty" } },
                        { "Type": "Var", "Props": { "Name": "DishName" } }
                    ] } }
            ] }
            """));

        Assert.True(result.IsValid, Describe(result));
        Assert.Equal(["Qty", "TableNo", "DishName"], result.Variables);
        Assert.Equal("""["Qty","TableNo","DishName"]""", result.VariablesJson);
    }

    [Fact]
    public void Parse_VariableTable_HasAll24DesignVariables()
    {
        Assert.Equal(24, TemplateVocabulary.Variables.Count);
        Assert.Equal(24, TemplateVocabulary.Variables.Select(v => v.Name).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(
            [
                "StoreName", "StationName", "StageName", "TableNo", "TableNos", "PosOrderNo", "OrderSeq",
                "DishName", "Qty", "Unit", "Spec", "Remark", "Taste", "Method", "DishNameWithTaste",
                "ComboLabel", "TotalQty", "ItemCount", "OperatorName", "OrderCreateTime", "PrintTime",
                "WaitDuration", "Flags", "PrintIndex",
            ],
            TemplateVocabulary.Variables.Select(v => v.Name));
        Assert.True(TemplateVocabulary.TryGetVariable("ComboLabel", out var combo) && combo.IsLocalized);
        Assert.True(TemplateVocabulary.TryGetVariable("StoreName", out var store) && !store.IsLocalized);
    }

    // ── Text.Key 校验（§4.4-2） ─────────────────────────────────────────────

    [Theory]
    [InlineData("bad.prefix")]
    [InlineData("print.does.not.exist")]
    [InlineData("status.stage.Cook")]
    public void Parse_TextKeyWithoutPrintPrefixOrMissingInBasePack_IsRejected(string key)
    {
        var result = Parse(TemplateTestData.Tree(
            $$"""{ "Type": "Text", "Props": { "Key": "{{key}}" } }"""));

        Assert.False(result.IsValid);
        Assert.Contains($"TemplateKeyUnknown:{key}", ReasonList(result));
    }

    [Fact]
    public void Parse_StructuralOverload_SkipsLanguagePackExistenceCheck()
    {
        var bodyJson = TemplateTestData.Tree("""{ "Type": "Text", "Props": { "Key": "print.does.not.exist" } }""");

        var structural = TemplateParser.Parse(bodyJson);
        Assert.True(structural.IsValid, Describe(structural));

        var full = TemplateParser.Parse(bodyJson, "OrderSummary", TemplateTestData.ZhCnKeys);
        Assert.False(full.IsValid);
    }

    // ── 列集校验（§4.4-3） ──────────────────────────────────────────────────

    [Fact]
    public void Parse_OrderSummary_RejectsTableColumn()
    {
        var result = Parse(TemplateTestData.Tree(
            """{ "Type": "TableRow", "Props": { "Columns": ["Table", "Unit", "Qty"] } }"""), "OrderSummary");

        Assert.False(result.IsValid);
        Assert.Contains("TemplateColumnNotAllowed:Table", ReasonList(result));
        Assert.DoesNotContain("TemplateColumnNotAllowed:Unit", ReasonList(result));
    }

    [Fact]
    public void Parse_ItemSummary_RejectsDishColumn()
    {
        var result = Parse(TemplateTestData.Tree(
            """{ "Type": "TableHeader", "Props": { "Columns": ["Dish", "Unit", "Qty"] } }"""), "ItemSummary");

        Assert.False(result.IsValid);
        Assert.Contains("TemplateColumnNotAllowed:Dish", ReasonList(result));
    }

    [Fact]
    public void Parse_ItemSlip_RejectsTableNodes()
    {
        var result = Parse(TemplateTestData.Tree(
            """{ "Type": "Repeat", "Props": { "Collection": "Items" }, "Child": { "Type": "TableRow", "Props": { "Columns": ["Dish", "Unit", "Qty"] } } }"""), "ItemSlip");

        Assert.False(result.IsValid);
        Assert.Contains("TemplateColumnNotAllowed:Dish", ReasonList(result));
        Assert.Contains("TemplateColumnNotAllowed:Unit", ReasonList(result));
        Assert.Contains("TemplateColumnNotAllowed:Qty", ReasonList(result));
    }

    [Fact]
    public void Parse_InvalidTemplateKind_SkipsColumnSetCheck()
    {
        var result = Parse(TemplateTestData.Tree(
            """{ "Type": "TableRow", "Props": { "Columns": ["Table", "Taste", "Unit", "Qty"] } }"""), "UnknownKind");

        Assert.True(result.IsValid, Describe(result));
    }
}
