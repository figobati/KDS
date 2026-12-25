namespace Kds.Printing.Tests;

using Kds.Printing.Fonts;
using Xunit;

/// <summary>
/// 字体目录（设计 §5.1）：编译期常量表全表 + 默认绑定 + 语言覆盖声明。
/// </summary>
public sealed class FontCatalogTests
{
    [Fact]
    public void All_DeclaresElevenFonts_PerDesignTable()
    {
        Assert.Equal(11, FontCatalog.All.Count);
        Assert.Equal(
            [
                "Builtin", "SimSun", "SimHei", "MicrosoftYaHei", "LiSu", "KaiTi",
                "Arial", "TimesNewRoman", "NotoSansSC", "NotoSansTC", "NotoSansLatin",
            ],
            FontCatalog.All.Select(d => d.Id).ToArray());

        // 文件映射 / TTC 索引 / 来源（设计与 §5.1 表逐项）
        Assert.Null(Get(FontCatalog.Builtin).FileName);
        Assert.Equal(FontSource.Device, Get(FontCatalog.Builtin).Source);

        Assert.Equal("simsun.ttc", Get(FontCatalog.SimSun).FileName);
        Assert.Equal(0, Get(FontCatalog.SimSun).TtcIndex);
        Assert.Equal("simhei.ttf", Get(FontCatalog.SimHei).FileName);
        Assert.Equal("msyh.ttc", Get(FontCatalog.MicrosoftYaHei).FileName);
        Assert.Equal(0, Get(FontCatalog.MicrosoftYaHei).TtcIndex);
        Assert.Equal("SIMLI.TTF", Get(FontCatalog.LiSu).FileName);
        Assert.Equal("simkai.ttf", Get(FontCatalog.KaiTi).FileName);
        Assert.Equal("arial.ttf", Get(FontCatalog.Arial).FileName);
        Assert.Equal("times.ttf", Get(FontCatalog.TimesNewRoman).FileName);

        Assert.Equal("NotoSansSC-Regular.otf", Get(FontCatalog.NotoSansSC).FileName);
        Assert.Equal("NotoSansTC-Regular.otf", Get(FontCatalog.NotoSansTC).FileName);
        Assert.Equal("NotoSans-Regular.ttf", Get(FontCatalog.NotoSansLatin).FileName);

        // 来源：系统字体 6 个（SimSun..TimesNewRoman），随包 3 个（Noto 系列），设备 1 个（Builtin）
        Assert.Equal(FontSource.WindowsSystem, Get(FontCatalog.SimHei).Source);
        Assert.Equal(FontSource.WindowsSystem, Get(FontCatalog.Arial).Source);
        Assert.Equal(FontSource.Bundled, Get(FontCatalog.NotoSansSC).Source);
        Assert.Equal(FontSource.Bundled, Get(FontCatalog.NotoSansTC).Source);
        Assert.Equal(FontSource.Bundled, Get(FontCatalog.NotoSansLatin).Source);
        Assert.True(Get(FontCatalog.NotoSansSC).IsBundledFallback);
        Assert.False(Get(FontCatalog.SimHei).IsBundledFallback);

        // 语言覆盖声明
        Assert.Equal([FontCatalog.LangZhCn], Get(FontCatalog.SimHei).Langs);
        Assert.Equal([FontCatalog.LangEnUs], Get(FontCatalog.Arial).Langs);
        Assert.Equal([FontCatalog.LangZhTw], Get(FontCatalog.NotoSansTC).Langs);
    }

    [Fact]
    public void Langs_DeclaresThreeV1Languages()
    {
        Assert.Equal(["zh-CN", "zh-TW", "en-US"], FontCatalog.Langs);
        Assert.Equal(["NotoSansSC", "NotoSansLatin"], FontCatalog.ImageFallbackTail);
    }

    [Theory]
    [InlineData("zh-CN", "SimHei")]
    [InlineData("zh-TW", "NotoSansTC")]
    [InlineData("en-US", "Arial")]
    [InlineData("ja-JP", "NotoSansLatin")]
    [InlineData("", "NotoSansLatin")]
    [InlineData(null, "NotoSansLatin")]
    public void DefaultForLang_MapsPerDesign_AndFallsBackToNotoLatin(string? lang, string expected)
    {
        Assert.Equal(expected, FontCatalog.DefaultForLang(lang));
    }

    [Theory]
    [InlineData("zh-CN", "NotoSansSC")]
    [InlineData("zh-TW", "NotoSansTC")]
    [InlineData("en-US", "NotoSansLatin")]
    [InlineData("fr-FR", "NotoSansLatin")]
    [InlineData(null, "NotoSansLatin")]
    public void NotoForLang_MapsPerDesign(string? lang, string expected)
    {
        Assert.Equal(expected, FontCatalog.NotoForLang(lang));
    }

    [Fact]
    public void TryGet_IsCaseSensitiveOrdinal_AndRejectsUnknown()
    {
        Assert.True(FontCatalog.TryGet("SimHei", out var d));
        Assert.Equal("黑体", d.DisplayName);
        Assert.True(FontCatalog.TryGet("Builtin", out _));

        Assert.False(FontCatalog.TryGet("simhei", out _));
        Assert.False(FontCatalog.TryGet("NoSuchFont", out _));
        Assert.False(FontCatalog.TryGet(null, out _));
        Assert.False(FontCatalog.TryGet("", out _));
    }

    [Fact]
    public void IsImageFont_ExcludesBuiltin_AndUnknown()
    {
        Assert.False(FontCatalog.IsImageFont(FontCatalog.Builtin));
        Assert.False(FontCatalog.IsImageFont("NoSuchFont"));
        Assert.False(FontCatalog.IsImageFont(null));

        foreach (var descriptor in FontCatalog.All.Where(d => d.Id != FontCatalog.Builtin))
            Assert.True(FontCatalog.IsImageFont(descriptor.Id));
    }

    private static FontDescriptor Get(string fontId)
    {
        Assert.True(FontCatalog.TryGet(fontId, out var descriptor), $"目录里应有 {fontId}");
        return descriptor;
    }
}
