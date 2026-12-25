namespace Kds.Printing.Tests;

using Kds.Printing;
using Kds.Printing.Fonts;
using Kds.Printing.Layout;
using Xunit;

/// <summary>
/// 文本度量（设计 §3.2 / §3.4 / §5.3）：Image 用 Skia 前进宽度、EscPos 用 GBK 列宽 × 12；
/// 13 档宽度一致性（CJK 宽 = 24 × wx）；多段各自 Round3 求和；副语言 0.75 缩放；缺字体不抛异常。
/// </summary>
public sealed class TextWidthMeasurerTests : IDisposable
{
    private readonly TempDirs _tmp = new();
    private readonly FontResolver _resolver;
    private readonly TextWidthMeasurer _measurer;

    public TextWidthMeasurerTests()
    {
        _resolver = new FontResolver(_tmp.Empty1, _tmp.Empty2, TestFonts.BundledDir);
        _measurer = new TextWidthMeasurer(_resolver);
    }

    public void Dispose() => _tmp.Dispose();

    private static readonly Dictionary<string, string> ZhCnNotoSc = new() { ["zh-CN"] = "NotoSansSC" };

    private static readonly Dictionary<string, string> EnUsNotoLatin = new() { ["en-US"] = "NotoSansLatin" };

    // 13 档 CJK 字宽（dots）= 24 × wx（设计 §3.4 末注「wx=1 时 CJK 24 dots」+ 含义列）
    public static TheoryData<int, decimal> CjkWidthsBySize => new()
    {
        { 0, 24m },   // 正常 wx=1
        { 1, 24m },   // 两倍高 wx=1（只加高不加宽）
        { 2, 48m },   // 两倍宽 wx=2
        { 3, 48m },   // 两倍大 wx=2（不是 96）
        { 4, 24m },   // 三倍高 wx=1
        { 5, 72m },   // 三倍宽 wx=3
        { 6, 72m },   // 三倍大 wx=3
        { 7, 24m },   // 四倍高 wx=1
        { 8, 96m },   // 四倍宽 wx=4
        { 9, 96m },   // 四倍大 wx=4
        { 10, 24m },  // 五倍高 wx=1
        { 11, 120m }, // 五倍宽 wx=5
        { 12, 120m }, // 五倍大 wx=5
    };

    [Theory]
    [MemberData(nameof(CjkWidthsBySize))]
    public void Image_CjkWidth_Equals24TimesWidthFactor_ForAll13Sizes(int size, decimal expectedWidth)
    {
        var style = new TextRunStyle { Size = size, Lang = "zh-CN", FontBinding = ZhCnNotoSc };

        Assert.Equal(expectedWidth, _measurer.Measure("黑", style));
    }

    [Theory]
    [MemberData(nameof(CjkWidthsBySize))]
    public void EscPos_CjkWidth_Equals24TimesWidthFactor_ForAll13Sizes_AndMatchesImage(int size, decimal expectedWidth)
    {
        // EscPos：GBK 列宽 2（CJK）× 12 dots × wx；与 Image 同档同宽
        var escPosStyle = new TextRunStyle
        {
            Size = size,
            Lang = "zh-CN",
            FontBinding = ZhCnNotoSc,
            RenderMode = PrintRenderMode.EscPos,
        };
        var imageStyle = escPosStyle with { RenderMode = PrintRenderMode.Image };

        Assert.Equal(expectedWidth, _measurer.Measure("黑", escPosStyle));
        Assert.Equal(expectedWidth, _measurer.Measure("黑", imageStyle));
    }

    [Fact]
    public void Image_WidthFactorScalesWidth_HeightDoesNot()
    {
        var normal = new TextRunStyle { Size = 0, FontBinding = ZhCnNotoSc };
        var doubleHeight = normal with { Size = 1 };  // wx=1, hy=2
        var doubleWidth = normal with { Size = 2 };   // wx=2, hy=1
        var doubleSize = normal with { Size = 3 };    // wx=2, hy=2

        // 正：两倍大 = 正常宽 × 2
        Assert.Equal(24m, _measurer.Measure("黑", normal));
        Assert.Equal(48m, _measurer.Measure("黑", doubleWidth));
        Assert.Equal(48m, _measurer.Measure("黑", doubleSize));

        // 反：两倍高只加高，宽度不变（≠ 48）；两倍大不是 4 倍宽（≠ 96）
        Assert.Equal(48, doubleHeight.FontPx);
        Assert.Equal(24m, _measurer.Measure("黑", doubleHeight));
        Assert.NotEqual(48m, _measurer.Measure("黑", doubleHeight));
        Assert.NotEqual(96m, _measurer.Measure("黑", doubleSize));
    }

    [Fact]
    public void EscPos_UsesGbkColumns_Ascii1Cjk2()
    {
        var style = new TextRunStyle { RenderMode = PrintRenderMode.EscPos };

        Assert.Equal(24m, _measurer.Measure("黑", style));      // 2 列 × 12
        Assert.Equal(12m, _measurer.Measure("A", style));       // 1 列 × 12
        Assert.Equal(24m, _measurer.Measure("AB", style));      // 2 列 × 12
        Assert.Equal(48m, _measurer.Measure("AB黑", style));    // 4 列 × 12
        Assert.Equal(72m, _measurer.Measure("黑胡椒", style));  // 6 列 × 12
        Assert.Equal(0m, _measurer.Measure(string.Empty, style));

        // 反：两倍高（wx=1,hy=2）的 EscPos 宽度不变
        var doubleHeight = style with { Size = 1 };
        Assert.Equal(24m, _measurer.Measure("黑", doubleHeight));
        Assert.NotEqual(48m, _measurer.Measure("黑", doubleHeight));
    }

    [Fact]
    public void CountColumns_CountsAsciiAs1_AndOthersAs2()
    {
        Assert.Equal(0, TextWidthMeasurer.CountColumns(string.Empty));
        Assert.Equal(3, TextWidthMeasurer.CountColumns("ABC"));
        Assert.Equal(4, TextWidthMeasurer.CountColumns("AB黑"));
        Assert.Equal(6, TextWidthMeasurer.CountColumns("黑胡椒"));
        Assert.Equal(7, TextWidthMeasurer.CountColumns("（，）A")); // 3 个全角=6 列 + A=1 列
    }

    [Fact]
    public void Image_MultiFontRuns_SumsPerRunRound3()
    {
        var style = new TextRunStyle { Size = 0, Lang = "en-US", FontBinding = EnUsNotoLatin };

        var runs = _resolver.SplitRuns("A黑", "en-US", EnUsNotoLatin);
        Assert.Equal(2, runs.Count);

        var latinALatin = _measurer.MeasureRun(runs[0], style);
        var cjkSc = _measurer.MeasureRun(runs[1], style);

        Assert.Equal(15.336m, latinALatin); // NotoSansLatin@24 'A' 前进宽度
        Assert.Equal(24m, cjkSc);           // NotoSansSC@24 CJK 全宽

        // 多段：先各自 Round3 求和，再 Round3
        Assert.Equal(DotMath.SumRound3([latinALatin, cjkSc]), _measurer.Measure("A黑", style));
        Assert.Equal(39.336m, _measurer.Measure("A黑", style));
    }

    [Fact]
    public void Measure_ReturnsAlreadyRound3Decimal()
    {
        var style = new TextRunStyle { Size = 6, FontBinding = ZhCnNotoSc };

        var values = new[]
        {
            _measurer.Measure("黑胡椒牛肉粒", style),
            _measurer.Measure("A", style),
            _measurer.Measure("AB", style),
            _measurer.Measure("黑A", style),
        };

        foreach (var value in values)
        {
            Assert.Equal(decimal.Round(value, 3, MidpointRounding.AwayFromZero), value);
            Assert.InRange(value, 0m, 1000m);
        }
    }

    [Fact]
    public void Image_LatinWidth_ScalesByWidthFactor()
    {
        var style0 = new TextRunStyle { Size = 0, Lang = "en-US", FontBinding = EnUsNotoLatin };
        var style2 = style0 with { Size = 2 }; // 两倍宽：FontPx 不变(24)，wx/hy = 2

        var w0 = _measurer.Measure("AB", style0);
        var w2 = _measurer.Measure("AB", style2);

        Assert.Equal(30.936m, w0); // NotoSansLatin@24 "AB"（A=15.336 + B=15.6）
        Assert.Equal(w0 * 2m, w2); // 61.872
    }

    [Fact]
    public void SecondaryFontScale075_ScalesFontPxAndWidth()
    {
        var main = new TextRunStyle { Size = 0, FontBinding = ZhCnNotoSc };
        var secondary = main with { FontScale = 0.75m };

        Assert.Equal(24, main.FontPx);
        Assert.Equal(18, secondary.FontPx);
        Assert.Equal(24m, _measurer.Measure("黑", main));
        Assert.Equal(18m, _measurer.Measure("黑", secondary));

        var size6Main = new TextRunStyle { Size = 6, FontBinding = ZhCnNotoSc };
        var size6Secondary = size6Main with { FontScale = 0.75m };
        Assert.Equal(72, size6Main.FontPx);
        Assert.Equal(54, size6Secondary.FontPx);
        Assert.Equal(72m, _measurer.Measure("黑", size6Main));
        Assert.Equal(54m, _measurer.Measure("黑", size6Secondary));
    }

    [Fact]
    public void Measure_EmptyOrNull_ReturnsZero()
    {
        var style = new TextRunStyle { FontBinding = ZhCnNotoSc };

        Assert.Equal(0m, _measurer.Measure(string.Empty, style));
        Assert.Equal(0m, _measurer.Measure(null, style));
        Assert.Equal(0m, _measurer.Measure(string.Empty, style with { RenderMode = PrintRenderMode.EscPos }));
    }

    [Fact]
    public void Measure_MissingFonts_DoesNotThrow_AndStillProducesWidth()
    {
        // 三处探测目录全空：链上字体全不可用 → 走 SKTypeface.Default 兜底，仍返回正宽度
        var emptyResolver = new FontResolver(_tmp.Empty1, _tmp.Empty2, _tmp.Empty3);
        var measurer = new TextWidthMeasurer(emptyResolver);
        var warnings = new List<string>();

        var width = measurer.Measure("黑", new TextRunStyle { Size = 0 }, warnings);

        Assert.True(width > 0m);
        Assert.Contains("FontUnavailable:SimHei", warnings);
        Assert.Contains("FontUnavailable:NotoSansSC", warnings);
    }

    [Fact]
    public void Style_ComputedProperties_FollowFontSizeTable()
    {
        var style = new TextRunStyle { Size = 3, FontScale = 0.75m };

        Assert.Equal(2, style.WidthFactor);
        Assert.Equal(2, style.HeightFactor);
        Assert.Equal(36, style.FontPx);              // Round(24×2×0.75)
        Assert.Equal(1m, style.HorizontalScale);     // wx/hy = 2/2
        Assert.Equal("两倍大", style.SizeEntry.Meaning);
    }

    [Fact]
    public void Measure_InvalidSize_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => _measurer.Measure("黑", new TextRunStyle { Size = 13 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => _measurer.Measure("黑", new TextRunStyle { Size = -1 }));
    }

    private sealed class TempDirs : IDisposable
    {
        private readonly string _root;

        public TempDirs()
        {
            _root = Path.Combine(AppContext.BaseDirectory, "tmp-measure", Guid.NewGuid().ToString("N"));
            Empty1 = Path.Combine(_root, "Empty1");
            Empty2 = Path.Combine(_root, "Empty2");
            Empty3 = Path.Combine(_root, "Empty3");
        }

        public string Empty1 { get; }

        public string Empty2 { get; }

        public string Empty3 { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_root))
                    Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
                // ignore cleanup failures
            }
        }
    }
}
