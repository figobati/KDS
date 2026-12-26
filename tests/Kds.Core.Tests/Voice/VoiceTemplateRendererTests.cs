using Kds.Core.Voice;
using Xunit;

namespace Kds.Core.Tests.Voice;

/// <summary>
/// <see cref="VoiceTemplateRenderer"/>：单遍渲染（防注入）+ 未知变量 + 缺失值口径 + 换行折叠 + 500 字截断
/// （设计 §4.3 五步；边界用例 B11–B13、B16–B19）。
/// </summary>
public sealed class VoiceTemplateRendererTests
{
    private static VoiceRenderContext Ctx() => new()
    {
        Lang = "zh-CN",
        TableNo = "A05",
        TableNos = "A05+A06",
        TableName = "鸟语花香桌",
        DishNames = ["宫保鸡丁", "米饭", "例汤", "青菜", "红烧肉"],
        DishName = "宫保鸡丁",
        GuestCount = 4,
        StoreName = "思乐餐厅",
    };

    // ===== B11 未知变量脏数据 =====

    [Fact]
    public void B11_UnknownPlaceholder_IsReplacedWithEmptyAndWarns_NeverOutputsBraces()
    {
        var result = VoiceTemplateRenderer.Render("{TableNumber}桌已好", Ctx());

        Assert.Equal("桌已好", result.Text);
        Assert.DoesNotContain('{', result.Text);
        Assert.DoesNotContain('}', result.Text);

        var warning = Assert.Single(result.Warnings);
        Assert.Equal(VoiceTemplateIssueCodes.UnknownVariable, warning.Code);
        Assert.Equal("TemplateUnknownVariable@0:{TableNumber}", warning.Message);
        Assert.Equal(0, warning.Index);
        Assert.Equal(13, warning.Length);
    }

    [Fact]
    public void UnknownPlaceholder_InMiddleOfText_ReportsIndexAndKeepsSurroundingText()
    {
        var result = VoiceTemplateRenderer.Render("A05桌{TableNumber}已好", Ctx());

        Assert.Equal("A05桌已好", result.Text);
        var warning = Assert.Single(result.Warnings);
        Assert.Equal(4, warning.Index);
        Assert.Equal(13, warning.Length);
        Assert.DoesNotContain('{', result.Text);
    }

    [Fact]
    public void UnknownPlaceholder_TwoOccurrences_WarnEachWithOwnIndex()
    {
        var result = VoiceTemplateRenderer.Render("{Foo}桌{Bar}", Ctx());

        Assert.Equal("桌", result.Text);
        Assert.Equal(2, result.Warnings.Count);
        Assert.Equal("TemplateUnknownVariable@0:{Foo}", result.Warnings[0].Message);
        Assert.Equal("TemplateUnknownVariable@6:{Bar}", result.Warnings[1].Message);
    }

    [Fact]
    public void EmptyPlaceholder_FromDirtyData_RendersEmptyWithWarning()
    {
        var result = VoiceTemplateRenderer.Render("A{}B", Ctx());

        Assert.Equal("AB", result.Text);
        var warning = Assert.Single(result.Warnings);
        Assert.Equal(VoiceTemplateIssueCodes.UnknownVariable, warning.Code);
        Assert.Equal(1, warning.Index);
        Assert.Equal(2, warning.Length);
    }

    [Fact]
    public void WhitespaceInsideBraces_IsUnknown_AndRendersEmpty()
    {
        // "{ TableNo }" 校验期就是未知变量（设计 §4.4）；渲染也不替换
        var result = VoiceTemplateRenderer.Render("A{ TableNo }B", Ctx());

        Assert.Equal("AB", result.Text);
        Assert.Single(result.Warnings);
    }

    // ===== B12 单遍扫描：替换结果绝不再扫描（防变量注入） =====

    [Fact]
    public void B12_DishNameContainingPlaceholder_IsOutputVerbatim()
    {
        var ctx = Ctx() with { DishNames = ["特{TableNo}套餐"] };

        var result = VoiceTemplateRenderer.Render("{TableNo}：{DishNames}", ctx);

        Assert.Equal("A05：特{TableNo}套餐", result.Text);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void B12_DishNameContainingAnotherPlaceholder_IsNotExpandedEither()
    {
        var ctx = Ctx() with { DishNames = ["A{DishNames}B"] };

        var result = VoiceTemplateRenderer.Render("{DishNames}", ctx);

        // 若二次扫描会无限展开/变成 AABC；单遍 → 原样输出
        Assert.Equal("A{DishNames}B", result.Text);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void B12_StoreNameWithBraces_IsOutputVerbatim()
    {
        var ctx = Ctx() with { StoreName = "思乐{DishCount}" };

        var result = VoiceTemplateRenderer.Render("{StoreName}欢迎您", ctx);

        Assert.Equal("思乐{DishCount}欢迎您", result.Text);
        Assert.Empty(result.Warnings);
    }

    // ===== B13 {DishNames} 截断（N = 总数） =====

    [Theory]
    [InlineData(2, "宫保鸡丁、米饭")]
    [InlineData(3, "宫保鸡丁、米饭、例汤")]
    [InlineData(4, "宫保鸡丁、米饭、例汤等 4 道")]
    [InlineData(5, "宫保鸡丁、米饭、例汤等 5 道")]
    public void B13_DishNames_TruncatesWithTotalCount(int dishCount, string expected)
    {
        string[] all = ["宫保鸡丁", "米饭", "例汤", "青菜", "红烧肉"];
        var ctx = Ctx() with { DishNames = all.Take(dishCount).ToArray() };

        var result = VoiceTemplateRenderer.Render("{DishNames}", ctx);

        Assert.Equal(expected, result.Text);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void B13_DesignExample_CallTemplateRendersAsDocumented()
    {
        // 设计 §4.2 例句："A05桌，{DishNames}已好，请取餐" + 5 道
        var result = VoiceTemplateRenderer.Render("A05桌，{DishNames}已好，请取餐", Ctx());

        Assert.Equal("A05桌，宫保鸡丁、米饭、例汤等 5 道已好，请取餐", result.Text);
    }

    [Fact]
    public void DishNames_EnglishSample_UsesCommaAndMoreSuffix()
    {
        var ctx = VoiceTemplateSample.EnUs;

        var result = VoiceTemplateRenderer.Render("Table {TableNo}, {DishNames} ready", ctx);

        Assert.Equal("Table A05, Kung Pao Chicken, Steamed Rice, Soup of the Day and 5 more ready", result.Text);
    }

    // ===== B14 同名多行去重 / B16 空行集 =====

    [Fact]
    public void B14_DuplicateDishNames_DedupeAndDishCountCountsDistinct()
    {
        var ctx = Ctx() with { DishNames = ["米饭", "米饭"] };

        var result = VoiceTemplateRenderer.Render("{DishNames}|{DishCount}", ctx);

        Assert.Equal("米饭|1", result.Text);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void B14_DuplicateRows_OrderKeepsFirstOccurrence()
    {
        var ctx = Ctx() with { DishNames = ["B", "A", "B"] };

        Assert.Equal("B、A|2", VoiceTemplateRenderer.Render("{DishNames}|{DishCount}", ctx).Text);
    }

    [Fact]
    public void B16_EmptyDishRows_DishNamesEmptyAndDishCountZero_NoException()
    {
        var ctx = Ctx() with { DishNames = [] };

        var result = VoiceTemplateRenderer.Render("[{DishNames}][{DishCount}]", ctx);

        Assert.Equal("[][0]", result.Text);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void B16_NullDishNames_DishNamesEmptyAndDishCountZero()
    {
        var ctx = Ctx() with { DishNames = null };

        Assert.Equal("[][0]", VoiceTemplateRenderer.Render("[{DishNames}][{DishCount}]", ctx).Text);
    }

    // ===== B17 联台 / B18 桌台名缺译 / B19 人数 =====

    [Fact]
    public void B17_TableNoAndTableNos_AreIndependentValues()
    {
        var ctx = Ctx() with { TableNo = "A05", TableNos = "A05+A06" };

        Assert.Equal("A05|A05+A06", VoiceTemplateRenderer.Render("{TableNo}|{TableNos}", ctx).Text);
    }

    [Fact]
    public void B18_TableNameMissing_FallsBackToTableNo()
    {
        var missing = Ctx() with { TableNo = "A05", TableName = null };
        Assert.Equal("A05", VoiceTemplateRenderer.Render("{TableName}", missing).Text);

        var blank = Ctx() with { TableNo = "A05", TableName = "   " };
        Assert.Equal("A05", VoiceTemplateRenderer.Render("{TableName}", blank).Text);

        // 桌台名存在时优先用桌台名（模板作者选择 TableName 而非 TableNo）
        var present = Ctx() with { TableNo = "A05", TableName = "鸟语花香桌" };
        Assert.Equal("鸟语花香桌", VoiceTemplateRenderer.Render("{TableName}", present).Text);
    }

    [Theory]
    [InlineData(null, "[]")]
    [InlineData(0, "[]")]
    [InlineData(-3, "[]")]
    [InlineData(1, "[1]")]
    [InlineData(4, "[4]")]
    [InlineData(12, "[12]")]
    public void B19_GuestCount_ZeroOrMissing_IsEmpty(int? guestCount, string expected)
    {
        var ctx = Ctx() with { GuestCount = guestCount };

        Assert.Equal(expected, VoiceTemplateRenderer.Render("[{GuestCount}]", ctx).Text);
    }

    // ===== 值缺失口径 =====

    [Fact]
    public void EmptyContext_AllVariablesRenderAsEmpty_DishCountZero_NoWarnings()
    {
        var result = VoiceTemplateRenderer.Render(
            "{TableNo}|{TableNos}|{TableName}|{DishNames}|{DishName}|{DishCount}|{GuestCount}|{StoreName}",
            VoiceRenderContext.Empty);

        Assert.Equal("|||||0||", result.Text);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void NullContext_IsTreatedAsEmptyContext()
    {
        var result = VoiceTemplateRenderer.Render("{TableNo}桌", null);

        Assert.Equal("桌", result.Text);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void DishName_Missing_UsesFirstDeduplicatedDish()
    {
        var ctx = Ctx() with { DishName = null, DishNames = ["米饭", "宫保鸡丁", "米饭"] };

        Assert.Equal("米饭", VoiceTemplateRenderer.Render("{DishName}", ctx).Text);
    }

    [Fact]
    public void DishName_Provided_WinsOverFirstDish()
    {
        // Timeout 场景：调用方传触发超时那行
        var ctx = Ctx() with { DishName = "例汤", DishNames = ["宫保鸡丁", "米饭", "例汤"] };

        Assert.Equal("例汤", VoiceTemplateRenderer.Render("{DishName}", ctx).Text);
    }

    [Fact]
    public void DishName_NoDishAtAll_RendersEmpty()
    {
        var ctx = Ctx() with { DishName = null, DishNames = [] };

        Assert.Equal("[]", VoiceTemplateRenderer.Render("[{DishName}]", ctx).Text);
    }

    [Fact]
    public void EmptyTemplate_RendersEmpty_NoWarnings()
    {
        var result = VoiceTemplateRenderer.Render(string.Empty, Ctx());

        Assert.Equal(string.Empty, result.Text);
        Assert.Empty(result.Warnings);

        var nullResult = VoiceTemplateRenderer.Render(null, Ctx());
        Assert.Equal(string.Empty, nullResult.Text);
        Assert.Empty(nullResult.Warnings);
    }

    [Fact]
    public void LiteralOnlyTemplate_IsReturnedTrimmed()
    {
        var result = VoiceTemplateRenderer.Render("  请取餐  ", Ctx());

        Assert.Equal("请取餐", result.Text);
        Assert.Empty(result.Warnings);
    }

    // ===== 第 4 步：折叠换行 / 制表符为单个空格 + Trim =====

    [Fact]
    public void Render_CollapsesNewlinesAndTabsIntoSingleSpace()
    {
        Assert.Equal("A B C D", VoiceTemplateRenderer.Render("A\r\nB\tC\nD", Ctx()).Text);
        Assert.Equal("A B", VoiceTemplateRenderer.Render("A\n\n\nB", Ctx()).Text);
        Assert.Equal("A B", VoiceTemplateRenderer.Render("  \n A \n\n B \t ", Ctx()).Text);
        Assert.Equal("A B", VoiceTemplateRenderer.Render("A\n   B", Ctx()).Text);
    }

    [Fact]
    public void Render_CollapsesNewlinesInsideVariableValuesToo()
    {
        var ctx = Ctx() with { StoreName = "思乐\n餐厅" };

        Assert.Equal("思乐 餐厅", VoiceTemplateRenderer.Render("{StoreName}", ctx).Text);
    }

    [Fact]
    public void Render_DoesNotCollapseOrdinarySpaces()
    {
        Assert.Equal("A  B", VoiceTemplateRenderer.Render("A  B", Ctx()).Text);
    }

    // ===== 第 5 步：> 500 字截断 + Warning =====

    [Fact]
    public void Render_Over500Chars_TruncatesTo500WithWarning()
    {
        var body = new string('a', 600);

        var result = VoiceTemplateRenderer.Render(body, Ctx());

        Assert.Equal(500, result.Text.Length);
        Assert.All(result.Text, ch => Assert.Equal('a', ch));
        var warning = Assert.Single(result.Warnings);
        Assert.Equal(VoiceTemplateIssueCodes.Truncated, warning.Code);
        Assert.Equal(0, warning.Index);
        Assert.Equal(600, warning.Length);
        Assert.Contains("600", warning.Message);
        Assert.Contains("500", warning.Message);
    }

    [Fact]
    public void Render_Exactly500Chars_IsNotTruncated()
    {
        var result = VoiceTemplateRenderer.Render(new string('a', 500), Ctx());

        Assert.Equal(500, result.Text.Length);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Render_ExpandedVariableOver500Chars_Truncates()
    {
        var ctx = Ctx() with { StoreName = new string('店', 520) };

        var result = VoiceTemplateRenderer.Render("{StoreName}欢迎", ctx);

        Assert.Equal(500, result.Text.Length);
        Assert.Single(result.Warnings);
    }

    [Fact]
    public void Render_TruncationDoesNotSplitSurrogatePair()
    {
        // 499 个 'a' + 1 个 emoji（2 个 UTF-16 码元）= 501 码元 → 截断到 499 码元（不劈开 emoji）
        var body = new string('a', 499) + "😀";

        var result = VoiceTemplateRenderer.Render(body, Ctx());

        Assert.Equal(499, result.Text.Length);
        Assert.Equal(new string('a', 499), result.Text);
        Assert.Single(result.Warnings);
    }

    // ===== 内置默认 5×3 渲染（样例数据；与设计 §4.5 例句逐字一致） =====

    [Theory]
    [InlineData("Call", "zh-CN", "A05桌，菜品已好")]
    [InlineData("Call", "zh-TW", "A05桌，菜品已好")]
    [InlineData("Call", "en-US", "Table A05, your dishes are ready")]
    [InlineData("AllDone", "zh-CN", "A05桌，菜品已全部上齐")]
    [InlineData("AllDone", "zh-TW", "A05桌，菜品已全部上齊")]
    [InlineData("AllDone", "en-US", "Table A05, all dishes are served")]
    [InlineData("Timeout", "zh-CN", "A05桌，宫保鸡丁已超时")]
    [InlineData("Timeout", "zh-TW", "A05桌，宮保雞丁已逾時")]
    [InlineData("Timeout", "en-US", "Table A05, Kung Pao Chicken is overtime")]
    [InlineData("Remind", "zh-CN", "A05桌，请注意催菜")]
    [InlineData("Remind", "zh-TW", "A05桌，請注意催菜")]
    [InlineData("Remind", "en-US", "Table A05, please check the order")]
    [InlineData("SoldOut", "zh-CN", "宫保鸡丁已售完")]
    [InlineData("SoldOut", "zh-TW", "宮保雞丁已售完")]
    [InlineData("SoldOut", "en-US", "Kung Pao Chicken is sold out")]
    public void BuiltinDefaults_RenderedWithSample_ProduceDocumentedText(string kind, string lang, string expected)
    {
        var template = VoiceTemplateDefaults.TryGet(kind, lang);
        Assert.NotNull(template);

        var result = VoiceTemplateRenderer.Render(template, VoiceTemplateSample.ForLang(lang));

        Assert.Equal(expected, result.Text);
        Assert.Empty(result.Warnings);
    }
}
