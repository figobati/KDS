using Kds.Core.Voice;
using Xunit;

namespace Kds.Core.Tests.Voice;

/// <summary>
/// <see cref="VoiceTemplateValidator"/>：保存校验（设计 §4.4；边界用例 B33–B36）+ 场景矩阵联动 + 诊断定位。
/// </summary>
public sealed class VoiceTemplateValidatorTests
{
    // ===== B33 未知变量 =====

    [Fact]
    public void B33_UnknownVariable_IsErrorWithReasonCodeAtIndex()
    {
        var result = VoiceTemplateValidator.Validate("Call", "zh-CN", "{TableNumber}桌已好");

        Assert.False(result.IsValid);
        var error = Assert.Single(result.Errors);
        Assert.Equal(VoiceTemplateIssueCodes.UnknownVariable, error.Code);
        Assert.Equal("TemplateUnknownVariable", error.Code);
        Assert.Equal(0, error.Index);
        Assert.Equal(13, error.Length);
        Assert.Equal("TemplateUnknownVariable@0", result.FirstReason);
        // Message 附可用变量清单（设计 §4.4 / B33）
        Assert.Contains("{TableNumber}", error.Message);
        Assert.Contains("{TableNo}", error.Message);
        Assert.Contains("{StoreName}", error.Message);
    }

    [Fact]
    public void UnknownVariable_AtOffset_ReportsOffsetIntoOriginalBody()
    {
        var result = VoiceTemplateValidator.Validate("Call", "zh-CN", "A05桌{TableNumber}已好");

        var error = Assert.Single(result.Errors);
        Assert.Equal(4, error.Index);
        Assert.Equal(13, error.Length);
        Assert.Equal("TemplateUnknownVariable@4", result.FirstReason);
    }

    [Fact]
    public void UnknownVariable_WithWhitespaceInsideBraces_IsReportedAsUnknown()
    {
        // 设计 §4.4：占位符内含空白（"{ TableNo }"）视为未知变量
        var result = VoiceTemplateValidator.Validate("Call", "zh-CN", "{ TableNo }桌已好");

        var error = Assert.Single(result.Errors);
        Assert.Equal(VoiceTemplateIssueCodes.UnknownVariable, error.Code);
        Assert.Equal(0, error.Index);
        Assert.Equal(11, error.Length);
    }

    [Fact]
    public void UnknownVariable_TwoOccurrences_ReportsEachOccurrence()
    {
        var result = VoiceTemplateValidator.Validate("Call", "zh-CN", "{Foo}桌{Bar}");

        Assert.Equal(2, result.Errors.Count);
        Assert.Equal(0, result.Errors[0].Index);
        Assert.Equal(6, result.Errors[1].Index);
    }

    // ===== B34 场景不匹配 =====

    [Fact]
    public void B34_VariableNotAllowedInCall_IsErrorWithReasonCodeAtIndex()
    {
        var result = VoiceTemplateValidator.Validate("Call", "zh-CN", "{DishName}已好");

        Assert.False(result.IsValid);
        var error = Assert.Single(result.Errors);
        Assert.Equal(VoiceTemplateIssueCodes.VariableNotAllowedInScene, error.Code);
        Assert.Equal(0, error.Index);
        Assert.Equal(10, error.Length);
        Assert.Equal("TemplateVariableNotAllowedInScene@0", result.FirstReason);
        Assert.Contains("Call", error.Message);
        Assert.Contains("{DishName}", error.Message);
    }

    [Fact]
    public void SceneMatrix_EveryCell_MatchesValidatorOutcome()
    {
        foreach (var scene in VoiceVariables.Scenes)
        {
            foreach (var variable in VoiceVariables.All)
            {
                var token = VoiceVariables.Token(variable);
                var result = VoiceTemplateValidator.Validate(scene, "zh-CN", token);

                if (VoiceVariables.IsAllowed(scene, variable))
                {
                    Assert.Empty(result.Errors);
                }
                else
                {
                    var error = Assert.Single(result.Errors);
                    Assert.Equal(VoiceTemplateIssueCodes.VariableNotAllowedInScene, error.Code);
                    Assert.Equal(0, error.Index);
                    Assert.Equal(token.Length, error.Length);
                }
            }
        }
    }

    [Fact]
    public void UnknownScene_TreatsEveryVariableAsNotAllowed()
    {
        var result = VoiceTemplateValidator.Validate("Nope", "zh-CN", "{TableNo}桌");

        var error = Assert.Single(result.Errors);
        Assert.Equal(VoiceTemplateIssueCodes.VariableNotAllowedInScene, error.Code);
    }

    // ===== B35 花括号未配 =====

    [Theory]
    [InlineData("{TableNo桌已好", 0, 11)]
    [InlineData("TableNo}桌", 7, 1)]
    [InlineData("{{TableNo}}", 0, 1)]
    [InlineData("{}", 0, 2)]
    public void B35_BraceUnbalanced_IsErrorWithReasonCode(string body, int expectedIndex, int expectedLength)
    {
        var result = VoiceTemplateValidator.Validate("Call", "zh-CN", body);

        Assert.False(result.IsValid);
        var first = result.Errors[0];
        Assert.Equal(VoiceTemplateIssueCodes.BraceUnbalanced, first.Code);
        Assert.Equal(expectedIndex, first.Index);
        Assert.Equal(expectedLength, first.Length);
        Assert.Equal($"TemplateBraceUnbalanced@{expectedIndex}", result.FirstReason);
    }

    [Fact]
    public void B35_NestedBraces_ReportsOuterBraceAndTrailingStrayBrace()
    {
        var result = VoiceTemplateValidator.Validate("Call", "zh-CN", "{{TableNo}}");

        // 两条花括号 Error，且内层 {TableNo} 本身是合法变量不产生变量类 Error
        Assert.Equal(2, result.Errors.Count);
        Assert.All(result.Errors, error => Assert.Equal(VoiceTemplateIssueCodes.BraceUnbalanced, error.Code));
        Assert.Equal(0, result.Errors[0].Index);
        Assert.Equal(10, result.Errors[1].Index);
    }

    [Fact]
    public void BraceUnbalanced_BeforeUnknownVariable_FirstReasonIsLowestIndexError()
    {
        var result = VoiceTemplateValidator.Validate("Call", "zh-CN", "}{Bad}");

        Assert.Equal(2, result.Errors.Count);
        Assert.Equal(VoiceTemplateIssueCodes.BraceUnbalanced, result.Errors[0].Code);
        Assert.Equal(0, result.Errors[0].Index);
        Assert.Equal(VoiceTemplateIssueCodes.UnknownVariable, result.Errors[1].Code);
        Assert.Equal(1, result.Errors[1].Index);
        Assert.Equal("TemplateBraceUnbalanced@0", result.FirstReason);
    }

    // ===== B36 长度双阈值 =====

    [Fact]
    public void B36_SampleRendered61Chars_IsValidWithTemplateLongWarning()
    {
        var body = new string('菜', 61);

        var result = VoiceTemplateValidator.Validate("Call", "zh-CN", body);

        Assert.True(result.IsValid);
        Assert.Empty(result.Errors);
        var warning = Assert.Single(result.Warnings);
        Assert.Equal(VoiceTemplateIssueCodes.Long, warning.Code);
        Assert.Equal("TemplateLong", warning.Code);
        Assert.Equal(0, warning.Index);
        Assert.Equal(61, warning.Length);
        // Message 含预计秒数：61 / 5 = 12.2
        Assert.Equal("超过 60 字，预计播报 12.2 秒", warning.Message);
    }

    [Fact]
    public void B36_SampleRendered60Chars_NoWarning()
    {
        var result = VoiceTemplateValidator.Validate("Call", "zh-CN", new string('菜', 60));

        Assert.True(result.IsValid);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void B36_Body501Chars_IsErrorTemplateBodyTooLong()
    {
        var body = new string('a', 501);

        var result = VoiceTemplateValidator.Validate("Call", "zh-CN", body);

        Assert.False(result.IsValid);
        var error = Assert.Single(result.Errors);
        Assert.Equal(VoiceTemplateIssueCodes.BodyTooLong, error.Code);
        Assert.Equal("TemplateBodyTooLong", error.Code);
        Assert.Equal(0, error.Index);
        Assert.Equal(501, error.Length);
        Assert.Equal("TemplateBodyTooLong@0", result.FirstReason);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void B36_Body500Chars_IsNotTooLong()
    {
        // 500 字合法（只有 TemplateLong 警告，照存）
        var result = VoiceTemplateValidator.Validate("Call", "zh-CN", new string('a', 500));

        Assert.True(result.IsValid);
        Assert.DoesNotContain(result.Errors, error => error.Code == VoiceTemplateIssueCodes.BodyTooLong);
        Assert.Single(result.Warnings);
    }

    [Fact]
    public void B36_LongWarningCountsRenderedTextElements_NotTemplateLength()
    {
        // "{TableNo}" 模板长度 9，样例渲染 "A05" 只有 3 字 → 不警告
        var result = VoiceTemplateValidator.Validate("Call", "zh-CN", "{TableNo}");

        Assert.True(result.IsValid);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void B36_LongWarning_UsesLanguageSampleForCount()
    {
        // en-US 样例的 {DishNames} 展开更长：直接写长正文，验证秒数按字数/5 算（62 字 → 12.4）
        var result = VoiceTemplateValidator.Validate("Call", "en-US", new string('a', 62));

        var warning = Assert.Single(result.Warnings);
        Assert.Equal("超过 60 字，预计播报 12.4 秒", warning.Message);
    }

    // ===== 控制字符 =====

    [Fact]
    public void ControlChar_BelowSpace_IsErrorAtItsIndex()
    {
        var result = VoiceTemplateValidator.Validate("Call", "zh-CN", "A\u0001B");

        Assert.False(result.IsValid);
        var error = Assert.Single(result.Errors);
        Assert.Equal(VoiceTemplateIssueCodes.ControlChar, error.Code);
        Assert.Equal(1, error.Index);
        Assert.Equal(1, error.Length);
        Assert.Equal("TemplateControlChar@1", result.FirstReason);
        Assert.Contains("U+0001", error.Message);
    }

    [Fact]
    public void ControlChar_CarriageReturnNewlineTab_AreAllowed()
    {
        var result = VoiceTemplateValidator.Validate("Call", "zh-CN", "第一行\r\n第二行\tA05");

        Assert.True(result.IsValid);
        Assert.DoesNotContain(result.Errors, error => error.Code == VoiceTemplateIssueCodes.ControlChar);
    }

    [Fact]
    public void ControlChar_MultipleOccurrences_ReportedEach()
    {
        var result = VoiceTemplateValidator.Validate("Call", "zh-CN", "\u0002A\u0003");

        Assert.Equal(2, result.Errors.Count);
        Assert.Equal(0, result.Errors[0].Index);
        Assert.Equal(2, result.Errors[1].Index);
    }

    // ===== 空正文（Info，非错） =====

    [Fact]
    public void EmptyBody_IsValidWithInfoOnly()
    {
        var result = VoiceTemplateValidator.Validate("Call", "zh-CN", string.Empty);

        Assert.True(result.IsValid);
        Assert.Empty(result.Errors);
        Assert.Empty(result.Warnings);
        var info = Assert.Single(result.Infos);
        Assert.Equal(VoiceTemplateIssueCodes.Empty, info.Code);
        Assert.Equal("TemplateEmpty", info.Code);
        Assert.Equal(0, info.Index);
        Assert.Equal(0, info.Length);
        Assert.Null(result.FirstReason);
    }

    [Fact]
    public void NullBody_IsTreatedAsEmpty()
    {
        var result = VoiceTemplateValidator.Validate("Call", "zh-CN", null);

        Assert.True(result.IsValid);
        Assert.Single(result.Infos);
    }

    [Fact]
    public void NonEmptyBody_HasNoTemplateEmptyInfo()
    {
        var result = VoiceTemplateValidator.Validate("Call", "zh-CN", "{TableNo}桌");

        Assert.Empty(result.Infos);
    }

    // ===== 重复变量允许（设计 §4.4：同一变量可出现多次，逐处替换） =====

    [Fact]
    public void RepeatedVariable_IsAllowed_NoErrorNoWarning()
    {
        var result = VoiceTemplateValidator.Validate("Call", "zh-CN", "{TableNo}桌，{TableNo}请取餐，{TableNo}");

        Assert.True(result.IsValid);
        Assert.Empty(result.Errors);
        Assert.Empty(result.Warnings);
        Assert.Empty(result.Infos);
    }

    // ===== 内置默认 5×3 全部通过保存校验 =====

    [Fact]
    public void BuiltinDefaults_AllFiveByThree_ValidateClean()
    {
        foreach (var kind in VoiceVariables.Scenes)
        {
            foreach (var lang in VoiceVariables.Langs)
            {
                var body = VoiceTemplateDefaults.TryGet(kind, lang);
                Assert.NotNull(body);

                var result = VoiceTemplateValidator.Validate(kind, lang, body);

                Assert.True(result.IsValid, $"{kind}/{lang} 应有 0 Error");
                Assert.Empty(result.Errors);
                Assert.Empty(result.Warnings);
                Assert.Empty(result.Infos);
            }
        }
    }

    // ===== 可用变量清单文案 =====

    [Fact]
    public void AvailableVariableList_ContainsAllEightBracedTokens()
    {
        var list = VoiceTemplateValidator.AvailableVariableList();

        Assert.Equal(
            "{TableNo}、{TableNos}、{TableName}、{DishNames}、{DishName}、{DishCount}、{GuestCount}、{StoreName}",
            list);
    }

    [Fact]
    public void AllowedVariableList_PerScene_ListsOnlyMatrixVariables()
    {
        Assert.Equal(
            "{TableNo}、{TableNos}、{TableName}、{DishNames}、{DishCount}、{GuestCount}、{StoreName}",
            VoiceTemplateValidator.AllowedVariableList("Call"));
        Assert.Equal("{TableNo}、{TableNos}、{TableName}、{DishName}、{GuestCount}、{StoreName}", VoiceTemplateValidator.AllowedVariableList("SoldOut"));
        Assert.Equal(string.Empty, VoiceTemplateValidator.AllowedVariableList("Nope"));
    }
}
