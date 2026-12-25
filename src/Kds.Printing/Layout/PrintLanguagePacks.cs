namespace Kds.Printing.Layout;

using System.Text;
using Kds.Printing.Fonts;

/// <summary>
/// 打印渲染用语言包（离线红线：语言包内嵌随程序集，不读外网/云；断外网照常出单）。
/// <para>
/// 三语 JSON（<c>zh-CN</c> / <c>zh-TW</c> / <c>en-US</c>）以 <c>EmbeddedResource</c> 编进 <c>Kds.Printing</c>，
/// 逻辑名 <c>Kds.Printing.Resources.Lang.{lang}.json</c>；源文件仍是仓库 <c>docs/Design/lang/*.json</c>（单一真源）。
/// </para>
/// </summary>
public static class PrintLanguagePacks
{
    private static readonly Lazy<LayoutLanguagePacks> EmbeddedLazy = new(LoadEmbeddedCore, isThreadSafe: true);

    /// <summary>内嵌语言包（进程级只读缓存；缺少某语言资源时该语言缺省，解析回退 key 原文）。</summary>
    public static LayoutLanguagePacks Embedded { get; } = EmbeddedLazy.Value;

    /// <summary>按逻辑名读取一份内嵌语言包 JSON（缺资源返回 null）。</summary>
    /// <param name="lang">语言码（<c>zh-CN</c> / <c>zh-TW</c> / <c>en-US</c>）。</param>
    public static string? ReadEmbeddedJson(string lang)
    {
        ArgumentException.ThrowIfNullOrEmpty(lang);
        var assembly = typeof(PrintLanguagePacks).Assembly;
        using var stream = assembly.GetManifestResourceStream(ResourceName(lang));
        if (stream is null)
            return null;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>语言包资源逻辑名。</summary>
    /// <param name="lang">语言码。</param>
    public static string ResourceName(string lang) => $"Kds.Printing.Resources.Lang.{lang}.json";

    private static LayoutLanguagePacks LoadEmbeddedCore()
    {
        var packs = LayoutLanguagePacks.Empty;
        foreach (var lang in FontCatalog.Langs)
        {
            var json = ReadEmbeddedJson(lang);
            if (json is not null)
                packs = packs.With(LayoutLanguagePacks.FromJson(lang, json));
        }

        return packs;
    }
}
