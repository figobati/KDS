using Kds.Core.Engine;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// <see cref="MergeBaseNameResolver"/> 验收：设计文档 §3.3 / §3.5 M18–M20。
/// 关键口径：归集主名**只认 MainLang**，缺失按 key 字典序回退，全空记 Warning 且不抛异常。
/// </summary>
public sealed class MergeBaseNameResolverTests
{
    private const string MainLang = "zh-CN";

    // ---- M18：主名语言无关 ----

    [Fact]
    public void M18_Resolve_MainLangPresent_ReturnsMainLangValue()
    {
        var name = MergeBaseNameResolver.Resolve("""{"zh-CN":"宫保鸡丁"}""", MainLang);

        Assert.Equal("宫保鸡丁", name);
    }

    [Fact]
    public void M18_Resolve_ExtraLanguagesDoNotChangeMainName()
    {
        // 正例：多出来的英文名不参与归集，两行主名相同 → 后续同键
        var withoutEn = MergeBaseNameResolver.Resolve("""{"zh-CN":"宫保鸡丁"}""", MainLang);
        var withEn = MergeBaseNameResolver.Resolve("""{"zh-CN":"宫保鸡丁","en-US":"Kung Pao"}""", MainLang);

        Assert.Equal(withoutEn, withEn);
        Assert.Equal("宫保鸡丁", withEn);
    }

    [Fact]
    public void M18_Resolve_UsingScreenLanguageInsteadOfMainLang_SplitsName()
    {
        // 反例（必须写）：若按屏语言 en-US 解析，主名变成 "Kung Pao" → 与只有中文名的行分裂
        var mainLangName = MergeBaseNameResolver.Resolve("""{"zh-CN":"宫保鸡丁","en-US":"Kung Pao"}""", MainLang);
        var screenLangName = MergeBaseNameResolver.Resolve("""{"zh-CN":"宫保鸡丁","en-US":"Kung Pao"}""", "en-US");

        Assert.NotEqual(mainLangName, screenLangName);
        Assert.Equal("Kung Pao", screenLangName);
    }

    // ---- M19：主名缺失回退 ----

    [Fact]
    public void M19_Resolve_MainLangMissing_FallsBackToFirstNonEmptyByKeyOrder()
    {
        var name = MergeBaseNameResolver.Resolve("""{"en-US":"Cola"}""", MainLang);

        Assert.Equal("Cola", name);
    }

    [Fact]
    public void M19_Resolve_MultipleFallbackCandidates_UsesOrdinalFirstKey()
    {
        // 键字典序（Ordinal）："en-US" < "ja-JP" -> 取 en-US
        var name = MergeBaseNameResolver.Resolve("""{"ja-JP":"コーラ","en-US":"Cola"}""", MainLang);

        Assert.Equal("Cola", name);
    }

    [Fact]
    public void M19_Resolve_MainLangBlank_StillFallsBack()
    {
        var name = MergeBaseNameResolver.Resolve("""{"zh-CN":"  ","en-US":"Cola"}""", MainLang);

        Assert.Equal("Cola", name);
    }

    // ---- M20：主名全空 ----

    [Fact]
    public void M20_Resolve_EmptyObject_ReturnsEmptyNameAndWarns()
    {
        var result = MergeBaseNameResolver.ResolveWithWarnings("{}", MainLang);

        Assert.Equal(string.Empty, result.Name);
        Assert.Contains(result.Warnings, w => w.Code == EngineWarningCodes.MergeNameEmpty);
    }

    [Fact]
    public void M20_Resolve_WhitespaceOnlyValue_ReturnsEmptyNameAndWarns()
    {
        var result = MergeBaseNameResolver.ResolveWithWarnings("""{"zh-CN":"  "}""", MainLang);

        Assert.Equal(string.Empty, result.Name);
        Assert.Contains(result.Warnings, w => w.Code == EngineWarningCodes.MergeNameEmpty);
    }

    [Fact]
    public void M20_Resolve_BothEmptyLocalizedTexts_ProduceSameEmptyName()
    {
        // 正例：{} 与 {"zh-CN":"  "} 都归到 n= 空段 → 同键
        var left = MergeBaseNameResolver.Resolve("{}", MainLang);
        var right = MergeBaseNameResolver.Resolve("""{"zh-CN":"  "}""", MainLang);

        Assert.Equal(left, right);
    }

    // ---- 健壮性：不抛异常（E3） ----

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-json")]
    [InlineData("""{"zh-CN":123}""")]
    [InlineData("""["zh-CN"]""")]
    public void Resolve_InvalidLocalizedJson_ReturnsEmptyNameWithoutThrowing(string? localizedJson)
    {
        var result = MergeBaseNameResolver.ResolveWithWarnings(localizedJson, MainLang);

        Assert.Equal(string.Empty, result.Name);
        Assert.Contains(result.Warnings, w => w.Code == EngineWarningCodes.MergeNameEmpty);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Resolve_BlankMainLang_FallsBackInsteadOfReturningEmpty(string? mainLang)
    {
        var name = MergeBaseNameResolver.Resolve("""{"zh-CN":"可乐","en-US":"Cola"}""", mainLang);

        // 字典序最小键 "en-US"
        Assert.Equal("Cola", name);
    }

    [Fact]
    public void Resolve_ValidName_ProducesNoWarning()
    {
        var result = MergeBaseNameResolver.ResolveWithWarnings("""{"zh-CN":"可乐"}""", MainLang);

        Assert.Equal("可乐", result.Name);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Resolve_TrimsMainLangValue()
    {
        var name = MergeBaseNameResolver.Resolve("""{"zh-CN":"  可乐  "}""", MainLang);

        Assert.Equal("可乐", name);
    }
}
