using Kds.Printing.Templates;

namespace Kds.Printing.Tests;

/// <summary>模板测试公共数据：真实语言包 key（zh-CN）与 FontCatalog（§5.1）替身。</summary>
internal static class TemplateTestData
{
    private static readonly Lazy<IReadOnlySet<string>> ZhCnKeysLazy = new(() =>
        TemplateLanguagePack.LoadKeys(Path.Combine(RepoRoot, "docs", "Design", "lang", "zh-CN.json")));

    /// <summary>基准语言包（<c>docs/Design/lang/zh-CN.json</c>）key 集合。</summary>
    public static IReadOnlySet<string> ZhCnKeys => ZhCnKeysLazy.Value;

    private static string RepoRoot
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "docs", "Design", "lang", "zh-CN.json")))
                {
                    return directory.FullName;
                }

                directory = directory.Parent;
            }

            throw new FileNotFoundException("找不到 docs/Design/lang/zh-CN.json（测试需在仓库内运行）");
        }
    }

    /// <summary>把单个节点 JSON 包成 SchemaVersion=1 的模板树。</summary>
    /// <param name="nodeJson">节点 JSON 原文。</param>
    public static string Tree(string nodeJson) =>
        $$"""{ "SchemaVersion": 1, "Root": {{nodeJson}} }""";
}

/// <summary>
/// <c>FontCatalog</c>（设计 §5.1）的确定性替身：字表 / Langs 声明逐项照抄 §5.1 表，可用性由测试指定。
/// </summary>
internal sealed class FakeFontCatalog : ITemplateFontCatalog
{
    private static readonly Dictionary<string, string[]> LangsByFont = new(StringComparer.Ordinal)
    {
        ["Builtin"] = ["zh-CN"],
        ["SimSun"] = ["zh-CN"],
        ["SimHei"] = ["zh-CN"],
        ["MicrosoftYaHei"] = ["zh-CN"],
        ["LiSu"] = ["zh-CN"],
        ["KaiTi"] = ["zh-CN"],
        ["Arial"] = ["en-US"],
        ["TimesNewRoman"] = ["en-US"],
        ["NotoSansSC"] = ["zh-CN"],
        ["NotoSansTC"] = ["zh-TW"],
        ["NotoSansLatin"] = ["en-US"],
    };

    private readonly HashSet<string> _unavailable;

    /// <summary>构造替身。</summary>
    /// <param name="unavailableFonts">本机不可用的 FontId（其余全部可用）。</param>
    public FakeFontCatalog(params string[] unavailableFonts)
    {
        _unavailable = new HashSet<string>(unavailableFonts, StringComparer.Ordinal);
    }

    /// <summary>§5.1 全部 FontId。</summary>
    public static IReadOnlyCollection<string> AllFontIds => LangsByFont.Keys;

    public bool IsKnownFont(string fontId) => LangsByFont.ContainsKey(fontId);

    public IReadOnlyCollection<string> LangsOf(string fontId) =>
        LangsByFont.TryGetValue(fontId, out var langs) ? langs : [];

    public bool IsAvailable(string fontId) => !_unavailable.Contains(fontId);

    public string DefaultForLang(string lang) => lang switch
    {
        "zh-CN" => "SimHei",
        "zh-TW" => "NotoSansTC",
        "en-US" => "Arial",
        _ => "NotoSansLatin",
    };
}
