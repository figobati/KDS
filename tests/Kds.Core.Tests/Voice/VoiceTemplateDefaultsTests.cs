using Kds.Core.Voice;
using Xunit;

namespace Kds.Core.Tests.Voice;

/// <summary>
/// <see cref="VoiceTemplateDefaults"/>：内置默认 5×3 字面（设计 §4.5 表）+ 回退链 L3/L4/L5。
/// </summary>
public sealed class VoiceTemplateDefaultsTests
{
    [Theory]
    [InlineData("Call", "zh-CN", "{TableNo}桌，菜品已好")]
    [InlineData("Call", "zh-TW", "{TableNo}桌，菜品已好")]
    [InlineData("Call", "en-US", "Table {TableNo}, your dishes are ready")]
    [InlineData("AllDone", "zh-CN", "{TableNo}桌，菜品已全部上齐")]
    [InlineData("AllDone", "zh-TW", "{TableNo}桌，菜品已全部上齊")]
    [InlineData("AllDone", "en-US", "Table {TableNo}, all dishes are served")]
    [InlineData("Timeout", "zh-CN", "{TableNo}桌，{DishName}已超时")]
    [InlineData("Timeout", "zh-TW", "{TableNo}桌，{DishName}已逾時")]
    [InlineData("Timeout", "en-US", "Table {TableNo}, {DishName} is overtime")]
    [InlineData("Remind", "zh-CN", "{TableNo}桌，请注意催菜")]
    [InlineData("Remind", "zh-TW", "{TableNo}桌，請注意催菜")]
    [InlineData("Remind", "en-US", "Table {TableNo}, please check the order")]
    [InlineData("SoldOut", "zh-CN", "{DishName}已售完")]
    [InlineData("SoldOut", "zh-TW", "{DishName}已售完")]
    [InlineData("SoldOut", "en-US", "{DishName} is sold out")]
    public void TryGet_ReturnsExactDesignText(string kind, string lang, string expected)
    {
        Assert.Equal(expected, VoiceTemplateDefaults.TryGet(kind, lang));
    }

    [Fact]
    public void ZhCnDefaults_MatchSeedDataVoiceTemplateBodies()
    {
        // SeedData.SeedVoiceTemplatesAsync 现有 5 条 zh-CN 种子正文（与设计 §4.5 同文；SeedDataTests 已锁 Call 一条）
        Assert.Equal("{TableNo}桌，菜品已好", VoiceTemplateDefaults.TryGet("Call", "zh-CN"));
        Assert.Equal("{TableNo}桌，菜品已全部上齐", VoiceTemplateDefaults.TryGet("AllDone", "zh-CN"));
        Assert.Equal("{TableNo}桌，{DishName}已超时", VoiceTemplateDefaults.TryGet("Timeout", "zh-CN"));
        Assert.Equal("{TableNo}桌，请注意催菜", VoiceTemplateDefaults.TryGet("Remind", "zh-CN"));
        Assert.Equal("{DishName}已售完", VoiceTemplateDefaults.TryGet("SoldOut", "zh-CN"));
    }

    [Fact]
    public void KindsAndLangs_FollowWhitelistOrder()
    {
        Assert.Equal(["Call", "AllDone", "Timeout", "Remind", "SoldOut"], VoiceTemplateDefaults.Kinds);
        Assert.Equal(["zh-CN", "en-US", "zh-TW"], VoiceTemplateDefaults.Langs);
        Assert.Equal("zh-CN", VoiceTemplateDefaults.FallbackLang);
    }

    [Fact]
    public void TryGet_UnknownKindOrLang_IsNull()
    {
        Assert.Null(VoiceTemplateDefaults.TryGet("Unknown", "zh-CN"));
        Assert.Null(VoiceTemplateDefaults.TryGet("Call", "ja-JP"));
        Assert.Null(VoiceTemplateDefaults.TryGet("call", "zh-CN"));   // 场景名区分大小写
        Assert.Null(VoiceTemplateDefaults.TryGet(null, "zh-CN"));
        Assert.Null(VoiceTemplateDefaults.TryGet("Call", null));
    }

    // ===== 回退链 L3 / L4 / L5（设计 §4.5） =====

    [Fact]
    public void ResolveBuiltin_L3_ExactLanguageHit()
    {
        var builtin = VoiceTemplateDefaults.ResolveBuiltin("Call", "zh-TW");

        Assert.NotNull(builtin);
        Assert.Equal("Call", builtin.Kind);
        Assert.Equal("zh-TW", builtin.Lang);
        Assert.Equal(VoiceTemplateDefaults.CallZhTw, builtin.Body);
    }

    [Fact]
    public void ResolveBuiltin_L4_UnknownLanguage_FallsBackToZhCn()
    {
        var builtin = VoiceTemplateDefaults.ResolveBuiltin("Call", "ja-JP");

        Assert.NotNull(builtin);
        Assert.Equal("zh-CN", builtin.Lang);
        Assert.Equal(VoiceTemplateDefaults.CallZhCn, builtin.Body);
    }

    [Fact]
    public void ResolveBuiltin_L4_AllFiveKindsFallBackToZhCn()
    {
        foreach (var kind in VoiceVariables.Scenes)
        {
            var builtin = VoiceTemplateDefaults.ResolveBuiltin(kind, "ja-JP");

            Assert.NotNull(builtin);
            Assert.Equal("zh-CN", builtin.Lang);
            Assert.Equal(VoiceTemplateDefaults.TryGet(kind, "zh-CN"), builtin.Body);
        }
    }

    [Fact]
    public void ResolveBuiltin_L5_UnknownScene_IsNull()
    {
        // 未知场景没有任何内置 → L5 空
        Assert.Null(VoiceTemplateDefaults.ResolveBuiltin("Nope", "zh-CN"));
        Assert.Null(VoiceTemplateDefaults.ResolveBuiltin("Nope", "ja-JP"));
        Assert.Null(VoiceTemplateDefaults.ResolveBuiltin(null, "zh-CN"));
    }

    [Fact]
    public void ResolveBuiltin_NullLang_FallsBackToZhCn()
    {
        var builtin = VoiceTemplateDefaults.ResolveBuiltin("Remind", null);

        Assert.NotNull(builtin);
        Assert.Equal("zh-CN", builtin.Lang);
        Assert.Equal(VoiceTemplateDefaults.RemindZhCn, builtin.Body);
    }
}
