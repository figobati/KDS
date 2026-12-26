namespace Kds.Printing.Tests;

using Kds.Printing.Rules;
using Kds.Printing.Templates;
using Xunit;

/// <summary>
/// 规则保存语言校验（设计 D5 / §6.1 / B23）：模板语言无关，具体语言在 <c>PrintRule</c> 绑定层选；
/// 覆盖 Dual 必填/≠主语言、BCP-47 白名单、Single 忽略副语言。
/// </summary>
public sealed class PrintRuleSaveValidatorTests
{
    private static PrintRuleSaveValidationResult Validate(
        string? primaryLang,
        string? secondaryLang,
        string? templateLangMode = "Dual",
        string? storeMainLang = "zh-CN")
        => PrintRuleSaveValidator.Validate(
            new PrintRuleSaveRequest { PrimaryLang = primaryLang, SecondaryLang = secondaryLang },
            new PrintRuleSaveContext { TemplateLangMode = templateLangMode, StoreMainLang = storeMainLang });

    [Fact]
    public void DualRule_ZhCnEnUs_IsValid()
    {
        var result = Validate("zh-CN", "en-US");

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        Assert.Null(result.Reason);
    }

    [Fact]
    public void DualRule_ZhCnZhTw_IsValid()
    {
        var result = Validate("zh-CN", "zh-TW");

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
    }

    [Fact]
    public void DualRuleWithoutSecondaryLang_IsRejectedWithSecondaryLangRequired()
    {
        var result = Validate("zh-CN", null);

        Assert.False(result.IsValid);
        Assert.Contains(TemplateValidationReasons.SecondaryLangRequired, result.Errors);
    }

    [Fact]
    public void DualRuleSecondarySameAsExplicitPrimary_IsRejected()
    {
        var result = Validate("zh-CN", "zh-CN");

        Assert.False(result.IsValid);
        Assert.Contains(TemplateValidationReasons.SecondaryLangSameAsPrimary, result.Errors);
    }

    [Fact]
    public void DualRuleSecondarySameAsEffectiveStoreMainLang_IsRejected()
    {
        // PrimaryLang 空 ⇒ 生效主语言 = StoreConfig.MainLang
        var result = Validate(null, "zh-CN", storeMainLang: "zh-CN");

        Assert.False(result.IsValid);
        Assert.Contains(TemplateValidationReasons.SecondaryLangSameAsPrimary, result.Errors);
    }

    [Fact]
    public void DualRuleSecondarySameAsEffectiveStoreMainLang_IsValidWhenPrimaryOverridden()
    {
        // 规则显式把主语言改成 en-US → 副语言 zh-CN 与之不同 → 合法
        var result = Validate("en-US", "zh-CN", storeMainLang: "zh-CN");

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
    }

    [Theory]
    [InlineData("ja-JP")]
    [InlineData("zh-cn")]
    [InlineData("en")]
    public void UnsupportedSecondaryLangCode_IsRejected(string lang)
    {
        var result = Validate("zh-CN", lang);

        Assert.False(result.IsValid);
        Assert.Contains($"LangNotSupported:{lang}", result.Errors);
    }

    [Fact]
    public void UnsupportedPrimaryLangCode_IsRejected()
    {
        var result = Validate("fr-FR", "en-US");

        Assert.False(result.IsValid);
        Assert.Contains("LangNotSupported:fr-FR", result.Errors);
    }

    [Fact]
    public void SingleRule_IgnoresSecondaryLang()
    {
        // §6.1：单语时 SecondaryLang 忽略（不校验语言码、不要求 ≠ PrimaryLang）
        var result = Validate("zh-CN", "ja-JP", templateLangMode: "Single");

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
    }

    [Fact]
    public void SingleRule_PrimaryLangStillMustBeSupported()
    {
        var result = Validate("fr-FR", null, templateLangMode: "Single");

        Assert.False(result.IsValid);
        Assert.Contains("LangNotSupported:fr-FR", result.Errors);
    }

    [Fact]
    public void SingleRule_ExplicitPrimaryLang_IsValid()
    {
        var result = Validate("en-US", null, templateLangMode: "Single");

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
    }

    [Fact]
    public void NullTemplateLangMode_DefaultsToSingle()
    {
        var result = Validate("zh-CN", "ja-JP", templateLangMode: null);

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
    }
}
