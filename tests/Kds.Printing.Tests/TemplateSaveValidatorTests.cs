using Kds.Infrastructure.Seed;
using Kds.Printing.Templates;
using Xunit;

namespace Kds.Printing.Tests;

/// <summary>
/// 模板保存校验（设计 §4.4 全 9 条）：1–7 同步校验的 正/反 用例；8/9 为保存事务口径（<see cref="TemplateSavePolicy"/>）。
/// </summary>
public sealed class TemplateSaveValidatorTests
{
    private static readonly PrintTemplateSeed OrderSummarySeed =
        PrintTemplateSeeds.All.Single(s => s.TemplateKind == "OrderSummary");

    private static readonly PrintTemplateSeed ItemSummarySeed =
        PrintTemplateSeeds.All.Single(s => s.TemplateKind == "ItemSummary");

    private static readonly PrintTemplateSeed ItemSlipSeed =
        PrintTemplateSeeds.All.Single(s => s.TemplateKind == "ItemSlip");

    private static TemplateSaveContext Context(
        string? storeMainLang = null,
        params string[] unavailableFonts) => new()
    {
        ZhCnLanguageKeys = TemplateTestData.ZhCnKeys,
        FontCatalog = new FakeFontCatalog(unavailableFonts),
        StoreMainLang = storeMainLang,
    };

    private static TemplateSaveRequest BaseRequest(
        string? templateKind = "OrderSummary",
        string? bodyJson = null,
        string? tasteLayout = "OwnLine") => new()
    {
        TemplateKind = templateKind,
        TasteLayout = tasteLayout,
        BodyJson = bodyJson ?? OrderSummarySeed.BodyJson,
    };

    private static string[] ReasonList(TemplateSaveValidationResult result) =>
        result.Errors.Select(e => e.Reason).ToArray();

    // ── 基线：合法单语模板通过 ──────────────────────────────────────────────

    [Fact]
    public void Validate_MinimalSingleTemplate_IsValidAndScansVariables()
    {
        var result = TemplateSaveValidator.Validate(BaseRequest(), Context());

        Assert.True(result.IsValid, string.Join("; ", ReasonList(result)));
        Assert.NotNull(result.Tree);
        Assert.Empty(result.Warnings);
        Assert.Equal(OrderSummarySeed.Variables, result.VariablesJson);
    }

    [Fact]
    public void Validate_DefaultsAppliedWhenOptionalFieldsOmitted()
    {
        var result = TemplateSaveValidator.Validate(BaseRequest(), Context());

        Assert.True(result.IsValid, string.Join("; ", ReasonList(result)));
        // LangMode 缺省 Single、DualLayout 缺省 SecondLine、FontBindingsJson 缺省 {} → 全走默认绑定
        Assert.DoesNotContain(TemplateValidationReasons.SecondaryLangRequired, ReasonList(result));
    }

    [Fact]
    public void Validate_InvalidBody_ReturnsNoTree()
    {
        var result = TemplateSaveValidator.Validate(BaseRequest(bodyJson: "{ not json"), Context());

        Assert.False(result.IsValid);
        Assert.Null(result.Tree);
        Assert.Contains(TemplateValidationReasons.BodyInvalid, ReasonList(result));
    }

    [Fact]
    public void Validate_DuplicateReasons_AreReportedOnce()
    {
        var body = TemplateTestData.Tree(
            """
            { "Type": "Column", "Children": [
                { "Type": "Var", "Props": { "Name": "Bogus" } },
                { "Type": "Var", "Props": { "Name": "Bogus" } }
            ] }
            """);
        var result = TemplateSaveValidator.Validate(BaseRequest(bodyJson: body), Context());

        Assert.False(result.IsValid);
        Assert.Single(ReasonList(result), r => r == "TemplateVariableUnknown:Bogus");
    }

    // ── §4.4-4 模板字段枚举 ────────────────────────────────────────────────

    [Fact]
    public void Validate_InvalidTemplateKind_IsRejected()
    {
        var request = BaseRequest() with { TemplateKind = "KitchenTicket" };
        var result = TemplateSaveValidator.Validate(request, Context());

        Assert.False(result.IsValid);
        Assert.Contains("TemplateKindInvalid:KitchenTicket", ReasonList(result));
    }

    [Fact]
    public void Validate_MissingTemplateKind_IsRejected()
    {
        var request = BaseRequest() with { TemplateKind = null };
        var result = TemplateSaveValidator.Validate(request, Context());

        Assert.Contains("TemplateKindInvalid:", ReasonList(result));
    }

    [Fact]
    public void Validate_InvalidTasteLayout_IsRejected()
    {
        var request = BaseRequest(tasteLayout: "Diagonal");
        var result = TemplateSaveValidator.Validate(request, Context());

        Assert.False(result.IsValid);
        Assert.Contains("TasteLayoutInvalid:Diagonal", ReasonList(result));
    }

    [Fact]
    public void Validate_InvalidLangModeAndDualLayout_AreRejected()
    {
        var request = BaseRequest() with { LangMode = "Triple", DualLayout = "Inline" };
        var result = TemplateSaveValidator.Validate(request, Context());

        Assert.False(result.IsValid);
        Assert.Contains("LangModeInvalid:Triple", ReasonList(result));
        Assert.Contains("DualLayoutInvalid:Inline", ReasonList(result));
    }

    // ── §4.4-5 LangMode=Dual 三反 + 正 ──────────────────────────────────────

    [Fact]
    public void Validate_DualWithoutSecondaryLang_IsRejectedWithSecondaryLangRequired()
    {
        var request = BaseRequest() with { LangMode = "Dual", PrimaryLang = "zh-CN" };
        var result = TemplateSaveValidator.Validate(request, Context());

        Assert.False(result.IsValid);
        Assert.Contains(TemplateValidationReasons.SecondaryLangRequired, ReasonList(result));
    }

    [Fact]
    public void Validate_DualSecondarySameAsExplicitPrimary_IsRejected()
    {
        var request = BaseRequest() with { LangMode = "Dual", PrimaryLang = "zh-CN", SecondaryLang = "zh-CN" };
        var result = TemplateSaveValidator.Validate(request, Context());

        Assert.False(result.IsValid);
        Assert.Contains(TemplateValidationReasons.SecondaryLangSameAsPrimary, ReasonList(result));
    }

    [Fact]
    public void Validate_DualSecondarySameAsEffectiveStoreMainLang_IsRejected()
    {
        var request = BaseRequest() with { LangMode = "Dual", PrimaryLang = null, SecondaryLang = "zh-CN" };
        var result = TemplateSaveValidator.Validate(request, Context(storeMainLang: "zh-CN"));

        Assert.False(result.IsValid);
        Assert.Contains(TemplateValidationReasons.SecondaryLangSameAsPrimary, ReasonList(result));
    }

    [Theory]
    [InlineData("ja-JP")]
    [InlineData("zh-cn")]
    [InlineData("en")]
    public void Validate_UnsupportedSecondaryLangCode_IsRejected(string lang)
    {
        var request = BaseRequest() with { LangMode = "Dual", PrimaryLang = "zh-CN", SecondaryLang = lang };
        var result = TemplateSaveValidator.Validate(request, Context());

        Assert.False(result.IsValid);
        Assert.Contains($"LangNotSupported:{lang}", ReasonList(result));
    }

    [Fact]
    public void Validate_UnsupportedPrimaryLangCode_IsRejected()
    {
        var request = BaseRequest() with { PrimaryLang = "fr-FR" };
        var result = TemplateSaveValidator.Validate(request, Context());

        Assert.False(result.IsValid);
        Assert.Contains("LangNotSupported:fr-FR", ReasonList(result));
    }

    [Fact]
    public void Validate_DualWithDistinctSupportedLangs_IsValid()
    {
        var request = BaseRequest() with
        {
            LangMode = "Dual",
            PrimaryLang = "zh-CN",
            SecondaryLang = "en-US",
            DualLayout = "Parenthesis",
            FontBindingsJson = """{ "zh-CN": "SimHei", "en-US": "Arial" }""",
        };
        var result = TemplateSaveValidator.Validate(request, Context());

        Assert.True(result.IsValid, string.Join("; ", ReasonList(result)));
    }

    [Fact]
    public void Validate_SingleMode_IgnoresSecondaryLang()
    {
        // §6.1：单语时 SecondaryLang 忽略（不校验语言码、不要求 ≠ PrimaryLang）
        var request = BaseRequest() with { LangMode = "Single", PrimaryLang = "zh-CN", SecondaryLang = "ja-JP" };
        var result = TemplateSaveValidator.Validate(request, Context());

        Assert.True(result.IsValid, string.Join("; ", ReasonList(result)));
    }

    // ── §4.4-6 FontBindingsJson 与字体语言覆盖 ─────────────────────────────

    [Fact]
    public void Validate_ZhTwBoundToScFont_IsRejectedWithFontLangUnsupported()
    {
        var request = BaseRequest() with { FontBindingsJson = """{ "zh-TW": "SimHei" }""" };
        var result = TemplateSaveValidator.Validate(request, Context());

        Assert.False(result.IsValid);
        Assert.Contains("FontLangUnsupported:SimHei:zh-TW", ReasonList(result));
    }

    [Fact]
    public void Validate_EnUsBoundToChineseFont_IsRejectedWithFontLangUnsupported()
    {
        var request = BaseRequest() with { FontBindingsJson = """{ "en-US": "NotoSansSC" }""" };
        var result = TemplateSaveValidator.Validate(request, Context());

        Assert.False(result.IsValid);
        Assert.Contains("FontLangUnsupported:NotoSansSC:en-US", ReasonList(result));
    }

    [Fact]
    public void Validate_UnknownFontId_IsRejectedWithFontUnknown()
    {
        var request = BaseRequest() with { FontBindingsJson = """{ "zh-CN": "ComicSans" }""" };
        var result = TemplateSaveValidator.Validate(request, Context());

        Assert.False(result.IsValid);
        Assert.Contains("FontUnknown:ComicSans", ReasonList(result));
    }

    [Fact]
    public void Validate_UnknownLangKeyInFontBindings_IsRejectedWithLangNotSupported()
    {
        var request = BaseRequest() with { FontBindingsJson = """{ "ja-JP": "NotoSansLatin" }""" };
        var result = TemplateSaveValidator.Validate(request, Context());

        Assert.False(result.IsValid);
        Assert.Contains("LangNotSupported:ja-JP", ReasonList(result));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("[]")]
    [InlineData("\"SimHei\"")]
    [InlineData("""{ "zh-CN": 1 }""")]
    public void Validate_MalformedFontBindingsJson_IsRejected(string fontBindingsJson)
    {
        var request = BaseRequest() with { FontBindingsJson = fontBindingsJson };
        var result = TemplateSaveValidator.Validate(request, Context());

        Assert.False(result.IsValid);
        Assert.Contains("TemplatePropInvalid:FontBindingsJson", ReasonList(result));
    }

    [Theory]
    [InlineData("""{ "zh-CN": "SimHei", "zh-TW": "NotoSansTC", "en-US": "Arial" }""")]
    [InlineData("""{ "*": "Arial" }""")]
    [InlineData("""{ "*": "NotoSansSC", "zh-TW": "NotoSansTC" }""")]
    [InlineData("""{ "zh-CN": "Builtin" }""")]
    public void Validate_ValidFontBindings_AreAccepted(string fontBindingsJson)
    {
        var request = BaseRequest() with { FontBindingsJson = fontBindingsJson };
        var result = TemplateSaveValidator.Validate(request, Context());

        Assert.True(result.IsValid, string.Join("; ", ReasonList(result)));
    }

    // ── §4.4-7 字体不可用只告警不拒绝 ───────────────────────────────────────

    [Fact]
    public void Validate_BoundFontUnavailable_IsAcceptedWithWarning()
    {
        var request = BaseRequest() with { FontBindingsJson = """{ "zh-CN": "LiSu" }""" };
        var result = TemplateSaveValidator.Validate(request, Context(unavailableFonts: ["LiSu"]));

        Assert.True(result.IsValid, string.Join("; ", ReasonList(result)));
        Assert.Equal(["FontUnavailable:LiSu"], result.Warnings);
    }

    [Fact]
    public void Validate_DefaultBoundFontUnavailable_ProducesWarning()
    {
        // FontBindingsJson 缺省 {} → zh-CN 生效字体 DefaultForLang = SimHei
        var result = TemplateSaveValidator.Validate(BaseRequest(), Context(unavailableFonts: ["SimHei"]));

        Assert.True(result.IsValid, string.Join("; ", ReasonList(result)));
        Assert.Equal(["FontUnavailable:SimHei"], result.Warnings);
    }

    [Fact]
    public void Validate_ExplicitBindingOverridesDefault_NoWarningForUnusedDefaultFont()
    {
        var request = BaseRequest() with { FontBindingsJson = """{ "zh-CN": "LiSu" }""" };
        var result = TemplateSaveValidator.Validate(request, Context(unavailableFonts: ["SimHei"]));

        // 生效字体 = binding["zh-CN"] = LiSu（可用）→ 不因默认 SimHei 缺失告警
        Assert.True(result.IsValid, string.Join("; ", ReasonList(result)));
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Validate_DualMode_TracksSecondaryDefaultFontAvailability()
    {
        var request = BaseRequest() with
        {
            LangMode = "Dual",
            PrimaryLang = "zh-CN",
            SecondaryLang = "en-US",
            FontBindingsJson = """{ "zh-CN": "SimHei", "en-US": "Arial" }""",
        };
        var result = TemplateSaveValidator.Validate(request, Context(unavailableFonts: ["Arial"]));

        Assert.True(result.IsValid, string.Join("; ", ReasonList(result)));
        Assert.Equal(["FontUnavailable:Arial"], result.Warnings);
    }

    // ── §4.4-1 / 2 / 3 经由保存校验 ─────────────────────────────────────────

    [Fact]
    public void Validate_TextKeyUnknown_IsRejected()
    {
        var body = TemplateTestData.Tree("""{ "Type": "Text", "Props": { "Key": "print.nope" } }""");
        var result = TemplateSaveValidator.Validate(BaseRequest(bodyJson: body), Context());

        Assert.False(result.IsValid);
        Assert.Contains("TemplateKeyUnknown:print.nope", ReasonList(result));
    }

    [Fact]
    public void Validate_ColumnNotAllowedForKind_IsRejected()
    {
        // ItemSummary 允许 Table/Taste/Unit/Qty；这里放 Dish → 不允许
        var body = TemplateTestData.Tree(
            """{ "Type": "TableRow", "Props": { "Columns": ["Dish", "Unit", "Qty"] } }""");
        var request = BaseRequest(templateKind: "ItemSummary", bodyJson: body);
        var result = TemplateSaveValidator.Validate(request, Context());

        Assert.False(result.IsValid);
        Assert.Contains("TemplateColumnNotAllowed:Dish", ReasonList(result));
    }

    [Fact]
    public void Validate_ItemSlipTableNode_IsRejected()
    {
        var body = TemplateTestData.Tree(
            """{ "Type": "TableHeader", "Props": { "Columns": ["Table", "Unit", "Qty"] } }""");
        var request = BaseRequest(templateKind: "ItemSlip", bodyJson: body);
        var result = TemplateSaveValidator.Validate(request, Context());

        Assert.False(result.IsValid);
        Assert.Contains("TemplateColumnNotAllowed:Table", ReasonList(result));
    }

    [Fact]
    public void Validate_InvalidTemplateKind_SkipsKindColumnCheck()
    {
        var body = TemplateTestData.Tree(
            """{ "Type": "TableFooter", "Props": {} }""");
        var request = BaseRequest(templateKind: "Bogus", bodyJson: body);
        var result = TemplateSaveValidator.Validate(request, Context());

        Assert.Contains("TemplateKindInvalid:Bogus", ReasonList(result));
        Assert.Contains("TemplateNodeUnknown:TableFooter", ReasonList(result));
        Assert.DoesNotContain(ReasonList(result), r => r.StartsWith("TemplateColumnNotAllowed:", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_SeedBodies_ScanVariablesForAllThreeKinds()
    {
        var expectations = new (PrintTemplateSeed Seed, string Kind, string TasteLayout)[]
        {
            (OrderSummarySeed, "OrderSummary", "OwnLine"),
            (ItemSummarySeed, "ItemSummary", "OwnLine"),
            (ItemSlipSeed, "ItemSlip", "OwnLine"),
        };

        foreach (var (seed, kind, tasteLayout) in expectations)
        {
            var request = BaseRequest(templateKind: kind, bodyJson: seed.BodyJson, tasteLayout: tasteLayout);
            var result = TemplateSaveValidator.Validate(request, Context());

            Assert.True(result.IsValid, $"{kind}: {string.Join("; ", ReasonList(result))}");
            Assert.Equal(seed.Variables, result.VariablesJson);
        }
    }

    // ── §4.4-8 / §4.4-9 保存事务口径（纯函数） ─────────────────────────────

    [Fact]
    public void SavePolicy_ExclusiveDefaultClear_OnlyWhenIsDefaultTrue()
    {
        Assert.True(TemplateSavePolicy.RequiresExclusiveDefaultClear(isDefault: true));
        Assert.False(TemplateSavePolicy.RequiresExclusiveDefaultClear(isDefault: false));
    }

    [Fact]
    public void SavePolicy_NextVersion_IncrementsByOne()
    {
        Assert.Equal(2, TemplateSavePolicy.NextVersion(1));
        Assert.Equal(1, TemplateSavePolicy.NextVersion(0));
        Assert.Equal(10, TemplateSavePolicy.NextVersion(9));
    }
}
