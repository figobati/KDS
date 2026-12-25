namespace Kds.Printing.Fonts;

/// <summary>字体来源（设计 §5.1「来源」列）。</summary>
public enum FontSource
{
    /// <summary>设备：打印机内置字库（仅 EscPos，无文件）。</summary>
    Device = 0,

    /// <summary>Windows 系统字体（不随包分发，按路径探测；门店可在 <c>%ProgramData%\Kds\fonts</c> 自备覆盖）。</summary>
    WindowsSystem = 1,

    /// <summary>随包兜底（SIL OFL 1.1 可再分发：Noto Sans SC / TC / Latin）。</summary>
    Bundled = 2,
}

/// <summary>编译期字体常量表中的一条（设计 §5.1）。</summary>
/// <param name="Id">FontId（PascalCase，大小写敏感，模板 <c>FontBindingsJson</c> 的值即此）。</param>
/// <param name="DisplayName">显示名（管理端展示用）。</param>
/// <param name="FileName">探测文件名；<see cref="FontSource.Device"/>（Builtin）为 <see langword="null"/>。</param>
/// <param name="TtcIndex">TTC 子族索引（<c>SKTypeface.FromFile(path, ttcIndex)</c>；<c>simsun.ttc</c> / <c>msyh.ttc</c> 取 0 = SC 子族）。</param>
/// <param name="Langs">字族/语言覆盖声明（该字体能覆盖的语言码）。</param>
/// <param name="Source">来源。</param>
/// <param name="IsBundledFallback">是否为随包兜底字体（Noto 系列）。</param>
public sealed record FontDescriptor(
    string Id,
    string DisplayName,
    string? FileName,
    int TtcIndex,
    IReadOnlyList<string> Langs,
    FontSource Source,
    bool IsBundledFallback);

/// <summary>
/// 字体目录（设计 §5.1）：编译期常量表，不建表；<c>FontId</c> 是代码内建的封闭集合。
/// </summary>
public static class FontCatalog
{
    // ── FontId 常量（PascalCase，大小写敏感）────────────────────────────────
    public const string Builtin = "Builtin";
    public const string SimSun = "SimSun";
    public const string SimHei = "SimHei";
    public const string MicrosoftYaHei = "MicrosoftYaHei";
    public const string LiSu = "LiSu";
    public const string KaiTi = "KaiTi";
    public const string Arial = "Arial";
    public const string TimesNewRoman = "TimesNewRoman";
    public const string NotoSansSC = "NotoSansSC";
    public const string NotoSansTC = "NotoSansTC";
    public const string NotoSansLatin = "NotoSansLatin";

    // ── 语言码（V1 只允许这三个 BCP-47 语言码）──────────────────────────────
    public const string LangZhCn = "zh-CN";
    public const string LangZhTw = "zh-TW";
    public const string LangEnUs = "en-US";

    /// <summary><c>FontBindingsJson</c> 的通配语言键（优先级最低）。</summary>
    public const string WildcardLang = "*";

    /// <summary>
    /// 全链字体都不可用时的最后兜底标识（Skia <c>SKTypeface.Default</c>，仅在安装损坏/无系统字体时出现）。
    /// 不属于 <c>FontCatalog</c> 可绑定字体列表。
    /// </summary>
    public const string SystemDefaultId = "SystemDefault";

    /// <summary>V1 允许的语言码清单（设计 §5.1：zh-CN / zh-TW / en-US）。</summary>
    public static IReadOnlyList<string> Langs { get; } = [LangZhCn, LangZhTw, LangEnUs];

    /// <summary>回退链固定尾段：<c>[ NotoSansSC, NotoSansLatin ]</c>（设计 §5.1 末）。</summary>
    public static IReadOnlyList<string> ImageFallbackTail { get; } = [NotoSansSC, NotoSansLatin];

    /// <summary>全表 11 条（顺序照设计 §5.1 表）。</summary>
    public static IReadOnlyList<FontDescriptor> All { get; } =
    [
        new(Builtin, "打印机内置字库", null, 0, [LangZhCn], FontSource.Device, IsBundledFallback: false),
        new(SimSun, "宋体", "simsun.ttc", 0, [LangZhCn], FontSource.WindowsSystem, IsBundledFallback: false),
        new(SimHei, "黑体", "simhei.ttf", 0, [LangZhCn], FontSource.WindowsSystem, IsBundledFallback: false),
        new(MicrosoftYaHei, "微软雅黑", "msyh.ttc", 0, [LangZhCn], FontSource.WindowsSystem, IsBundledFallback: false),
        new(LiSu, "隶书", "SIMLI.TTF", 0, [LangZhCn], FontSource.WindowsSystem, IsBundledFallback: false),
        new(KaiTi, "楷体", "simkai.ttf", 0, [LangZhCn], FontSource.WindowsSystem, IsBundledFallback: false),
        new(Arial, "Arial", "arial.ttf", 0, [LangEnUs], FontSource.WindowsSystem, IsBundledFallback: false),
        new(TimesNewRoman, "Times New Roman", "times.ttf", 0, [LangEnUs], FontSource.WindowsSystem, IsBundledFallback: false),
        new(NotoSansSC, "思源黑体 SC（随包）", "NotoSansSC-Regular.otf", 0, [LangZhCn], FontSource.Bundled, IsBundledFallback: true),
        new(NotoSansTC, "思源黑体 TC（随包）", "NotoSansTC-Regular.otf", 0, [LangZhTw], FontSource.Bundled, IsBundledFallback: true),
        new(NotoSansLatin, "Noto Sans（随包）", "NotoSans-Regular.ttf", 0, [LangEnUs], FontSource.Bundled, IsBundledFallback: true),
    ];

    private static readonly Dictionary<string, FontDescriptor> ById =
        All.ToDictionary(d => d.Id, StringComparer.Ordinal);

    /// <summary>按 FontId 查表（大小写敏感，Ordinal）；未知返回 <see langword="false"/>。</summary>
    /// <param name="fontId">FontId。</param>
    /// <param name="descriptor">命中时返回描述。</param>
    /// <returns>是否在目录内。</returns>
    public static bool TryGet(string? fontId, out FontDescriptor descriptor)
    {
        if (fontId is null)
        {
            descriptor = null!;
            return false;
        }

        return ById.TryGetValue(fontId, out descriptor!);
    }

    /// <summary>是否为 Image 模式可用字体（有 TTF/OTF 文件、非 <c>Builtin</c>）。</summary>
    /// <param name="fontId">FontId。</param>
    /// <returns>目录内且不是 <c>Builtin</c> 时为 <see langword="true"/>。</returns>
    public static bool IsImageFont(string? fontId)
        => TryGet(fontId, out var d) && d.Source != FontSource.Device;

    /// <summary>
    /// 语言默认绑定（设计 §5.1）：<c>zh-CN → SimHei</c>、<c>zh-TW → NotoSansTC</c>、
    /// <c>en-US → Arial</c>、其它（含 null/未知语言）→ <c>NotoSansLatin</c>。
    /// </summary>
    /// <param name="lang">BCP-47 语言码。</param>
    /// <returns>FontId。</returns>
    public static string DefaultForLang(string? lang) => lang switch
    {
        LangZhCn => SimHei,
        LangZhTw => NotoSansTC,
        LangEnUs => Arial,
        _ => NotoSansLatin,
    };

    /// <summary>
    /// 随包兜底字体（设计 §5.1）：<c>zh-CN → NotoSansSC</c>、<c>zh-TW → NotoSansTC</c>、
    /// 其它（含 en-US 与未知语言）→ <c>NotoSansLatin</c>。
    /// </summary>
    /// <param name="lang">BCP-47 语言码。</param>
    /// <returns>FontId（固定为 Noto 系列）。</returns>
    public static string NotoForLang(string? lang) => lang switch
    {
        LangZhCn => NotoSansSC,
        LangZhTw => NotoSansTC,
        _ => NotoSansLatin,
    };
}
