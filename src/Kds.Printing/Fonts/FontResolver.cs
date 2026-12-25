namespace Kds.Printing.Fonts;

using System.Collections.Concurrent;
using System.Text;
using SkiaSharp;

/// <summary>一次字体探测/加载的结果（进程级只读缓存）。</summary>
public sealed class ResolvedFont
{
    internal ResolvedFont(string fontId, bool isAvailable, string? filePath, SKTypeface? typeface)
    {
        FontId = fontId;
        IsAvailable = isAvailable;
        FilePath = filePath;
        Typeface = typeface;
    }

    /// <summary>FontId（或 <see cref="FontCatalog.SystemDefaultId"/>）。</summary>
    public string FontId { get; }

    /// <summary>是否拿到可用的 <see cref="SKTypeface"/>（文件缺失/加载失败/<c>Builtin</c> 均为 <see langword="false"/>）。</summary>
    public bool IsAvailable { get; }

    /// <summary>命中的字体文件绝对路径；不可用时为 <see langword="null"/>。</summary>
    public string? FilePath { get; }

    /// <summary>加载的字体对象（进程级只读缓存，调用方不要 Dispose）。</summary>
    public SKTypeface? Typeface { get; }

    /// <summary>全链不可用时的最后兜底（Skia <c>SKTypeface.Default</c>）。</summary>
    internal static ResolvedFont SystemDefault { get; } =
        new(FontCatalog.SystemDefaultId, isAvailable: false, filePath: null, typeface: SKTypeface.Default);
}

/// <summary>逐字回退切分后的一段同字体文本（设计 §5.3）。</summary>
/// <param name="FontId">该段使用的 FontId。</param>
/// <param name="Text">该段文本（全链无字形的码位已替换为 U+FFFD）。</param>
/// <param name="Typeface">该段字体对象（进程级只读缓存，调用方不要 Dispose）。</param>
public sealed record FontRun(string FontId, string Text, SKTypeface Typeface);

/// <summary>
/// 字体解析器（设计 §3.2 / §5.1 / §5.3）：
/// 探测顺序 <c>%ProgramData%\Kds\fonts</c> → <c>%WINDIR%\Fonts</c> → 随包 <c>&lt;AppDir&gt;/Resources/Fonts</c>；
/// <c>SKTypeface</c> 进程级只读缓存（<see cref="ConcurrentDictionary{TKey, TValue}"/>，线程安全）；
/// 回退链 <see cref="ResolveChain"/> 与逐字回退 <see cref="SplitRuns"/>。
/// <para>
/// 字体文件缺失或加载失败<b>不抛异常</b>：该字体 <see cref="ResolvedFont.IsAvailable"/> = <see langword="false"/>，
/// 渲染走回退链并记 <c>FontUnavailable:{FontId}</c>（设计 §5.4 <c>FONT_MISSING</c>）。
/// </para>
/// </summary>
public sealed class FontResolver
{
    private readonly ConcurrentDictionary<string, Lazy<ResolvedFont>> _cache = new(StringComparer.Ordinal);
    private readonly string[] _probeDirectories;

    /// <summary>
    /// 构造解析器（三处探测目录显式传入，便于测试隔离）。
    /// </summary>
    /// <param name="programDataFontsDirectory">门店自备字体目录（<c>%ProgramData%\Kds\fonts</c>）。</param>
    /// <param name="windowsFontsDirectory">Windows 系统字体目录（<c>%WINDIR%\Fonts</c>）。</param>
    /// <param name="bundledFontsDirectory">随包字体目录（<c>&lt;AppDir&gt;/Resources/Fonts</c>）。</param>
    public FontResolver(
        string programDataFontsDirectory,
        string windowsFontsDirectory,
        string bundledFontsDirectory)
    {
        _probeDirectories =
        [
            programDataFontsDirectory ?? string.Empty,
            windowsFontsDirectory ?? string.Empty,
            bundledFontsDirectory ?? string.Empty,
        ];
    }

    /// <summary>进程级默认解析器（按约定目录探测；首次需要时解析并缓存，进程内只读）。</summary>
    public static FontResolver Default { get; } = new(
        DefaultProgramDataFontsDirectory,
        DefaultWindowsFontsDirectory,
        DefaultBundledFontsDirectory);

    /// <summary>默认门店字体目录：<c>%ProgramData%\Kds\fonts</c>。</summary>
    public static string DefaultProgramDataFontsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Kds", "fonts");

    /// <summary>默认系统字体目录：<c>%WINDIR%\Fonts</c>。</summary>
    public static string DefaultWindowsFontsDirectory
    {
        get
        {
            var windir = Environment.GetEnvironmentVariable("WINDIR")
                ?? Environment.GetEnvironmentVariable("SystemRoot")
                ?? @"C:\Windows";
            return Path.Combine(windir, "Fonts");
        }
    }

    /// <summary>默认随包字体目录：<c>&lt;AppDir&gt;/Resources/Fonts</c>。</summary>
    public static string DefaultBundledFontsDirectory =>
        Path.Combine(AppContext.BaseDirectory, "Resources", "Fonts");

    /// <summary>探测目录（按优先级：门店 → 系统 → 随包）。</summary>
    public IReadOnlyList<string> ProbeDirectories => _probeDirectories;

    /// <summary>
    /// 解析并缓存单个 FontId（未知 FontId / <c>Builtin</c> 返回不可用记录，不抛异常）。
    /// </summary>
    /// <param name="fontId">FontId（PascalCase）。</param>
    /// <returns>进程级共享的解析结果（只读，勿 Dispose）。</returns>
    public ResolvedFont Resolve(string? fontId)
    {
        var key = fontId ?? string.Empty;
        return _cache.GetOrAdd(key, id => new Lazy<ResolvedFont>(
            () => Probe(id),
            LazyThreadSafetyMode.ExecutionAndPublication)).Value;
    }

    /// <summary>该 FontId 本机是否可用（能加载出 <see cref="SKTypeface"/>）。</summary>
    /// <param name="fontId">FontId。</param>
    /// <returns>可用为 <see langword="true"/>。</returns>
    public bool IsAvailable(string? fontId) => Resolve(fontId).IsAvailable;

    /// <summary>
    /// 解析字体回退链（设计 §5.1 末）：
    /// <c>[ binding[lang] ?? binding["*"] ?? DefaultForLang(lang) ] → [ NotoFor(lang) ] → [ NotoSansSC, NotoSansLatin ]</c>，
    /// 去重保序；<c>Builtin</c> 不进 Image 模式链（被过滤）；未知 FontId 视为未提供绑定。
    /// 注意：本方法只算「声明链」，不过滤本机不可用字体（可用性在 <see cref="SplitRuns"/> 里过滤并记 Warnings）。
    /// </summary>
    /// <param name="lang">当前语言码。</param>
    /// <param name="binding">模板字体绑定（<c>FontBindingsJson</c> 反序列化结果）；为 <see langword="null"/> 等价于空。</param>
    /// <returns>FontId 链（去重保序，不含 Builtin）。</returns>
    public IReadOnlyList<string> ResolveChain(string? lang, IReadOnlyDictionary<string, string>? binding)
    {
        var chain = new List<string>(capacity: 4);

        void Add(string? id)
        {
            if (string.IsNullOrEmpty(id))
                return;
            if (!FontCatalog.IsImageFont(id))
                return;
            if (!chain.Contains(id, StringComparer.Ordinal))
                chain.Add(id);
        }

        string? bound = null;
        if (binding is not null)
        {
            if (lang is not null
                && binding.TryGetValue(lang, out var exact)
                && FontCatalog.TryGet(exact, out _))
            {
                bound = exact;
            }

            if (bound is null
                && binding.TryGetValue(FontCatalog.WildcardLang, out var wildcard)
                && FontCatalog.TryGet(wildcard, out _))
            {
                bound = wildcard;
            }
        }

        Add(bound ?? FontCatalog.DefaultForLang(lang));
        Add(FontCatalog.NotoForLang(lang));
        foreach (var tail in FontCatalog.ImageFallbackTail)
            Add(tail);

        return chain;
    }

    /// <summary>
    /// 逐字字体回退切分（设计 §5.3）：每个 Unicode 码位沿回退链找第一个
    /// <c>SKTypeface.GetGlyph(cp) != 0</c> 的字体；组合符并入前一码位；全链无字形时用链尾字体
    /// 绘制替代字形（U+FFFD）并记 <c>GlyphMissing:U+XXXX</c>。
    /// <para>
    /// 不可用字体（文件缺失/加载失败）被跳过并记一次 <c>FontUnavailable:{FontId}</c>；
    /// 整条链都不可用时退回 <c>SKTypeface.Default</c>（<see cref="FontCatalog.SystemDefaultId"/>），绝不抛异常。
    /// </para>
    /// </summary>
    /// <param name="text">待切分文本。</param>
    /// <param name="lang">当前语言码。</param>
    /// <param name="binding">模板字体绑定；为 <see langword="null"/> 等价于空。</param>
    /// <param name="warnings">可选：收集 Warnings（去重，按出现顺序）。</param>
    /// <returns>同字体连续段（保序，文本拼接 = 输入文本，缺失字形码位替换为 U+FFFD）。</returns>
    public IReadOnlyList<FontRun> SplitRuns(
        string? text,
        string? lang,
        IReadOnlyDictionary<string, string>? binding,
        ICollection<string>? warnings = null)
    {
        if (string.IsNullOrEmpty(text))
            return [];

        var reported = new HashSet<string>(StringComparer.Ordinal);
        var available = new List<ResolvedFont>(capacity: 4);
        foreach (var id in ResolveChain(lang, binding))
        {
            var resolved = Resolve(id);
            if (resolved.IsAvailable && resolved.Typeface is not null)
            {
                available.Add(resolved);
            }
            else
            {
                AddWarning(warnings, reported, $"FontUnavailable:{id}");
            }
        }

        if (available.Count == 0)
        {
            // 极端兜底：连随包 Noto 都加载不了（安装损坏）。仍保证能出字、不抛异常。
            available.Add(ResolvedFont.SystemDefault);
        }

        var segments = new List<Segment>(capacity: 4);
        foreach (var rune in text.EnumerateRunes())
        {
            if (IsCombiningMark(rune) && segments.Count > 0)
            {
                // 组合符并入前一码位（不重新选字体、不触发缺字形）。
                segments[^1].Text.Append(rune.ToString());
                continue;
            }

            ResolvedFont? chosen = null;
            foreach (var candidate in available)
            {
                if (candidate.Typeface is not null && candidate.Typeface.GetGlyph(rune.Value) != 0)
                {
                    chosen = candidate;
                    break;
                }
            }

            if (chosen is not null)
            {
                Append(segments, chosen, rune.ToString());
                continue;
            }

            // 全链无字形：用链尾字体绘制替代字形（U+FFFD）并记 Warnings。
            chosen = available[^1];
            AddWarning(warnings, reported, $"GlyphMissing:U+{rune.Value:X4}");
            Append(segments, chosen, "\uFFFD");
        }

        var runs = new List<FontRun>(segments.Count);
        foreach (var segment in segments)
            runs.Add(new FontRun(segment.FontId, segment.Text.ToString(), segment.Typeface));

        return runs;
    }

    private static void Append(List<Segment> segments, ResolvedFont font, string text)
    {
        if (segments.Count > 0 && string.Equals(segments[^1].FontId, font.FontId, StringComparison.Ordinal))
        {
            segments[^1].Text.Append(text);
            return;
        }

        var builder = new StringBuilder();
        builder.Append(text);
        segments.Add(new Segment(font.FontId, font.Typeface!, builder));
    }

    private static bool IsCombiningMark(Rune rune) => Rune.GetUnicodeCategory(rune) is
        System.Globalization.UnicodeCategory.NonSpacingMark or
        System.Globalization.UnicodeCategory.SpacingCombiningMark or
        System.Globalization.UnicodeCategory.EnclosingMark;

    private static void AddWarning(ICollection<string>? warnings, HashSet<string> reported, string warning)
    {
        if (warnings is not null && reported.Add(warning))
            warnings.Add(warning);
    }

    private ResolvedFont Probe(string fontId)
    {
        if (!FontCatalog.TryGet(fontId, out var descriptor) || descriptor.FileName is null)
            return new ResolvedFont(fontId, isAvailable: false, filePath: null, typeface: null);

        foreach (var directory in _probeDirectories)
        {
            if (string.IsNullOrWhiteSpace(directory))
                continue;

            string path;
            try
            {
                path = Path.Combine(directory, descriptor.FileName);
                if (!File.Exists(path))
                    continue;
            }
            catch (Exception)
            {
                // 非法路径/无权限：当作该探测点未命中（字体缺失不抛异常）。
                continue;
            }

            SKTypeface? typeface;
            try
            {
                typeface = SKTypeface.FromFile(path, descriptor.TtcIndex);
            }
            catch (Exception)
            {
                typeface = null;
            }

            if (typeface is not null)
                return new ResolvedFont(fontId, isAvailable: true, filePath: path, typeface: typeface);

            // 文件存在但加载失败（损坏/非字体）：继续探下一个目录（最终落到随包 Noto）。
        }

        return new ResolvedFont(fontId, isAvailable: false, filePath: null, typeface: null);
    }

    private sealed class Segment
    {
        public Segment(string fontId, SKTypeface typeface, StringBuilder text)
        {
            FontId = fontId;
            Typeface = typeface;
            Text = text;
        }

        public string FontId { get; }

        public SKTypeface Typeface { get; }

        public StringBuilder Text { get; }
    }
}
