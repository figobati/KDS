namespace Kds.Printing.Tests;

using Kds.Printing.Fonts;
using Xunit;

/// <summary>
/// 字体解析（设计 §5.1 / §5.3）：探测顺序、TTC 索引、缺失不抛异常、回退链、逐字回退切分。
/// 全部用临时目录隔离，不依赖本机系统字体，也不碰真实库。
/// </summary>
public sealed class FontResolverTests : IDisposable
{
    private readonly TempFontDirs _tmp = new();

    public void Dispose() => _tmp.Dispose();

    // ── 探测顺序 ─────────────────────────────────────────────────────────
    [Fact]
    public void ProbeOrder_ProgramData_ThenWindows_ThenBundled()
    {
        // 只在随包目录 → 命中随包
        var onlyBundled = CreateResolver(programData: _tmp.ProgramData, windows: _tmp.Windows, bundled: TestFonts.BundledDir);
        var bundled = onlyBundled.Resolve(FontCatalog.NotoSansSC);
        Assert.True(bundled.IsAvailable);
        Assert.StartsWith(TestFonts.BundledDir, bundled.FilePath, StringComparison.OrdinalIgnoreCase);

        // Windows 目录也放一份 → Windows 优先于随包
        TestFonts.CopyBundledFont("NotoSansSC-Regular.otf", _tmp.Windows);
        var windows = CreateResolver(_tmp.ProgramData, _tmp.Windows, TestFonts.BundledDir).Resolve(FontCatalog.NotoSansSC);
        Assert.True(windows.IsAvailable);
        Assert.StartsWith(_tmp.Windows, windows.FilePath, StringComparison.OrdinalIgnoreCase);

        // 门店目录再放一份 → 门店优先于 Windows
        TestFonts.CopyBundledFont("NotoSansSC-Regular.otf", _tmp.ProgramData);
        var store = CreateResolver(_tmp.ProgramData, _tmp.Windows, TestFonts.BundledDir).Resolve(FontCatalog.NotoSansSC);
        Assert.True(store.IsAvailable);
        Assert.StartsWith(_tmp.ProgramData, store.FilePath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Probe_UsesCatalogFileName_AndTtcIndexPath()
    {
        // simsun.ttc 按目录表文件名探测；这里把随包字体拷成 simsun.ttc，验证按名探测 + index 0 可加载
        TestFonts.CopyBundledFont("NotoSansSC-Regular.otf", _tmp.ProgramData, "simsun.ttc");
        var resolver = CreateResolver(_tmp.ProgramData, _tmp.Windows, TestFonts.BundledDir);

        var resolved = resolver.Resolve(FontCatalog.SimSun);

        Assert.True(resolved.IsAvailable);
        Assert.EndsWith("simsun.ttc", resolved.FilePath, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(resolved.Typeface);
        Assert.Equal("Noto Sans SC", resolved.Typeface!.FamilyName);
        Assert.Equal(0, FontCatalog.TryGet(FontCatalog.SimSun, out var d) ? d.TtcIndex : -1);
    }

    [Fact]
    public void CorruptFile_FallsThroughToNextProbeDirectory_WithoutThrowing()
    {
        // Windows 目录里放损坏文件 → 跳过，落到随包目录
        Directory.CreateDirectory(_tmp.Windows);
        File.WriteAllBytes(Path.Combine(_tmp.Windows, "NotoSansSC-Regular.otf"), [0x00, 0x01, 0x02, 0x03, 0xFF]);

        var resolver = CreateResolver(_tmp.ProgramData, _tmp.Windows, TestFonts.BundledDir);
        var resolved = resolver.Resolve(FontCatalog.NotoSansSC);

        Assert.True(resolved.IsAvailable);
        Assert.StartsWith(TestFonts.BundledDir, resolved.FilePath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MissingFontFile_IsUnavailable_WithoutThrowing()
    {
        // 三个目录都没有字体：不得抛异常，Available=false
        var resolver = CreateResolver(_tmp.ProgramData, _tmp.Windows, _tmp.EmptyBundled);
        var resolved = resolver.Resolve(FontCatalog.SimHei);

        Assert.False(resolved.IsAvailable);
        Assert.Null(resolved.FilePath);
        Assert.Null(resolved.Typeface);
        Assert.False(resolver.IsAvailable(FontCatalog.SimHei));
        Assert.False(resolver.IsAvailable(FontCatalog.Builtin));
        Assert.False(resolver.IsAvailable("NoSuchFont"));
        Assert.False(resolver.IsAvailable(null));
    }

    [Fact]
    public void BundledNotoSansSC_IsAvailable_FromDefaultProbeDirectory()
    {
        Assert.True(File.Exists(Path.Combine(TestFonts.BundledDir, "NotoSansSC-Regular.otf")), $"随包字体应拷到测试输出目录：{TestFonts.BundledDir}");

        var resolver = CreateResolver(_tmp.ProgramData, _tmp.Windows, TestFonts.BundledDir);

        Assert.True(resolver.IsAvailable(FontCatalog.NotoSansSC));
        Assert.True(resolver.IsAvailable(FontCatalog.NotoSansTC));
        Assert.True(resolver.IsAvailable(FontCatalog.NotoSansLatin));
        Assert.False(resolver.IsAvailable(FontCatalog.SimHei)); // 系统字体目录已隔离为空
    }

    // ── 回退链（§5.1 末）──────────────────────────────────────────────────
    [Fact]
    public void ResolveChain_DefaultZhCn_IsSimHei_ThenNotoSC_ThenNotoLatin()
    {
        var chain = CreateResolver().ResolveChain(FontCatalog.LangZhCn, binding: null);

        Assert.Equal(["SimHei", "NotoSansSC", "NotoSansLatin"], chain);
    }

    [Fact]
    public void ResolveChain_BindingOverridesWildcard_AndDedupesPreservingOrder()
    {
        IReadOnlyDictionary<string, string> binding = new Dictionary<string, string>
        {
            ["zh-CN"] = "LiSu",
            ["*"] = "KaiTi",
        };

        var zhCn = CreateResolver().ResolveChain("zh-CN", binding);
        Assert.Equal(["LiSu", "NotoSansSC", "NotoSansLatin"], zhCn);

        var zhTw = CreateResolver().ResolveChain("zh-TW", binding);
        Assert.Equal(["KaiTi", "NotoSansTC", "NotoSansSC", "NotoSansLatin"], zhTw);

        // 绑定本身就是 Noto 兜底字体时去重，不重复出现
        var noto = CreateResolver().ResolveChain("zh-CN", new Dictionary<string, string> { ["zh-CN"] = "NotoSansSC" });
        Assert.Equal(["NotoSansSC", "NotoSansLatin"], noto);
    }

    [Fact]
    public void ResolveChain_Builtin_NeverEntersImageChain()
    {
        var binding = new Dictionary<string, string> { ["*"] = "Builtin" };

        var zhCn = CreateResolver().ResolveChain("zh-CN", binding);
        Assert.Equal(["NotoSansSC", "NotoSansLatin"], zhCn);
        Assert.DoesNotContain(FontCatalog.Builtin, zhCn);

        var zhTw = CreateResolver().ResolveChain("zh-TW", binding);
        Assert.Equal(["NotoSansTC", "NotoSansSC", "NotoSansLatin"], zhTw);
        Assert.DoesNotContain(FontCatalog.Builtin, zhTw);
    }

    [Fact]
    public void ResolveChain_UnknownBindingId_IsTreatedAsAbsent()
    {
        var noWildcard = CreateResolver().ResolveChain("zh-CN", new Dictionary<string, string> { ["zh-CN"] = "NoSuchFont" });
        Assert.Equal(["SimHei", "NotoSansSC", "NotoSansLatin"], noWildcard);

        var withWildcard = CreateResolver().ResolveChain(
            "zh-CN",
            new Dictionary<string, string> { ["zh-CN"] = "NoSuchFont", ["*"] = "Arial" });
        Assert.Equal(["Arial", "NotoSansSC", "NotoSansLatin"], withWildcard);
    }

    // ── 逐字回退切分（§5.3）────────────────────────────────────────────────
    [Fact]
    public void SplitRuns_PerCodepointFallback_SplitsWhenFirstFontLacksGlyph()
    {
        var resolver = CreateResolver(programData: _tmp.ProgramData, windows: _tmp.Windows, bundled: TestFonts.BundledDir);
        var binding = new Dictionary<string, string> { ["en-US"] = "NotoSansLatin" };
        var warnings = new List<string>();

        var runs = resolver.SplitRuns("A中B", "en-US", binding, warnings);

        // 链 = [NotoSansLatin, NotoSansSC]：A/B 走 Latin，中 回退到 SC
        Assert.Equal(3, runs.Count);
        Assert.Equal(("NotoSansLatin", "A"), (runs[0].FontId, runs[0].Text));
        Assert.Equal(("NotoSansSC", "中"), (runs[1].FontId, runs[1].Text));
        Assert.Equal(("NotoSansLatin", "B"), (runs[2].FontId, runs[2].Text));
        Assert.Empty(warnings);
    }

    [Fact]
    public void SplitRuns_WholeTextCoveredByOneFont_StaysSingleRun()
    {
        var resolver = CreateResolver(programData: _tmp.ProgramData, windows: _tmp.Windows, bundled: TestFonts.BundledDir);
        var binding = new Dictionary<string, string> { ["zh-CN"] = "NotoSansSC" };
        var warnings = new List<string>();

        var runs = resolver.SplitRuns("黑胡椒牛肉粒 份A", "zh-CN", binding, warnings);

        Assert.Single(runs);
        Assert.Equal("NotoSansSC", runs[0].FontId);
        Assert.Equal("黑胡椒牛肉粒 份A", runs[0].Text);
        Assert.Empty(warnings);
    }

    [Fact]
    public void SplitRuns_UnavailableBoundFont_SkipsToNoto_AndRecordsFontUnavailable()
    {
        // 系统目录为空 → SimHei 不可用；链 [SimHei, NotoSansSC, NotoSansLatin] 应跳过 SimHei
        var resolver = CreateResolver(programData: _tmp.ProgramData, windows: _tmp.Windows, bundled: TestFonts.BundledDir);
        var warnings = new List<string>();

        var runs = resolver.SplitRuns("黑胡椒", "zh-CN", binding: null, warnings);

        Assert.Single(runs);
        Assert.Equal("NotoSansSC", runs[0].FontId);
        Assert.Equal("黑胡椒", runs[0].Text);
        Assert.Contains("FontUnavailable:SimHei", warnings);
        Assert.DoesNotContain("FontUnavailable:NotoSansSC", warnings);
    }

    [Fact]
    public void SplitRuns_AllChainFontsMissing_FallsBackToSystemDefault_WithoutThrowing()
    {
        var resolver = CreateResolver(programData: _tmp.ProgramData, windows: _tmp.Windows, bundled: _tmp.EmptyBundled);
        var warnings = new List<string>();

        var runs = resolver.SplitRuns("黑A", "zh-CN", binding: null, warnings);

        Assert.NotEmpty(runs);
        Assert.Equal(FontCatalog.SystemDefaultId, Assert.Single(runs).FontId);
        Assert.Contains("FontUnavailable:SimHei", warnings);
        Assert.Contains("FontUnavailable:NotoSansSC", warnings);
        Assert.Contains("FontUnavailable:NotoSansLatin", warnings);
    }

    [Fact]
    public void SplitRuns_GlyphMissingInWholeChain_UsesChainTailFont_ReplacementChar_AndWarning()
    {
        var resolver = CreateResolver(programData: _tmp.ProgramData, windows: _tmp.Windows, bundled: TestFonts.BundledDir);
        var binding = new Dictionary<string, string> { ["zh-CN"] = "NotoSansSC" };
        var warnings = new List<string>();

        // 😀 (U+1F600) 不在 NotoSansSC / NotoSansLatin 任何字形表里
        var runs = resolver.SplitRuns("黑😀😀", "zh-CN", binding, warnings);

        Assert.Equal(2, runs.Count);
        Assert.Equal(("NotoSansSC", "黑"), (runs[0].FontId, runs[0].Text));
        Assert.Equal("NotoSansLatin", runs[1].FontId); // 链尾字体
        Assert.Equal("\uFFFD\uFFFD", runs[1].Text);     // 替代字形
        Assert.Equal(["GlyphMissing:U+1F600"], warnings); // 同一码位只记一次
    }

    [Fact]
    public void SplitRuns_CombiningMark_JoinsPreviousCodepoint_WithoutGlyphWarning()
    {
        var resolver = CreateResolver(programData: _tmp.ProgramData, windows: _tmp.Windows, bundled: TestFonts.BundledDir);
        var binding = new Dictionary<string, string> { ["zh-CN"] = "NotoSansSC" };
        var warnings = new List<string>();

        var runs = resolver.SplitRuns("黑\uFE0F", "zh-CN", binding, warnings);

        Assert.Single(runs);
        Assert.Equal("NotoSansSC", runs[0].FontId);
        Assert.Equal("黑\uFE0F", runs[0].Text);
        Assert.Empty(warnings);
    }

    [Fact]
    public void SplitRuns_EmptyText_ReturnsEmpty()
    {
        var resolver = CreateResolver();
        Assert.Empty(resolver.SplitRuns(string.Empty, "zh-CN", binding: null));
        Assert.Empty(resolver.SplitRuns(null, "zh-CN", binding: null));
    }

    private FontResolver CreateResolver(
        string? programData = null,
        string? windows = null,
        string? bundled = null)
        => new(
            programData ?? _tmp.ProgramData,
            windows ?? _tmp.Windows,
            bundled ?? TestFonts.BundledDir);

    /// <summary>测试用隔离目录（位于测试输出目录下，Dispose 时清理）。</summary>
    private sealed class TempFontDirs : IDisposable
    {
        private readonly string _root;

        public TempFontDirs()
        {
            _root = Path.Combine(AppContext.BaseDirectory, "tmp-fonts", Guid.NewGuid().ToString("N"));
            ProgramData = Path.Combine(_root, "ProgramDataFonts");
            Windows = Path.Combine(_root, "WindowsFonts");
            EmptyBundled = Path.Combine(_root, "EmptyBundled");
            Directory.CreateDirectory(_root);
        }

        public string ProgramData { get; }

        public string Windows { get; }

        public string EmptyBundled { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_root))
                    Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
                // 清理失败不影响断言结果
            }
        }
    }
}

/// <summary>测试公共路径：随包字体目录（由 Kds.Printing.csproj 的 Content 拷到输出目录 Resources/Fonts）。</summary>
internal static class TestFonts
{
    public static string BundledDir => Path.Combine(AppContext.BaseDirectory, "Resources", "Fonts");

    public static void CopyBundledFont(string fileName, string targetDirectory, string? targetFileName = null)
    {
        Directory.CreateDirectory(targetDirectory);
        File.Copy(
            Path.Combine(BundledDir, fileName),
            Path.Combine(targetDirectory, targetFileName ?? fileName),
            overwrite: true);
    }
}
