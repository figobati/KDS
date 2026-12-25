using System.Text.Json;

namespace Kds.Printing.Templates;

/// <summary>
/// 语言包 key 集合读取（只取 key，忽略译文）：供 <see cref="TemplateParser"/> 校验
/// <c>Text.Key</c> 在基准语言包（zh-CN）存在（设计 §4.4-2）。
/// </summary>
public static class TemplateLanguagePack
{
    /// <summary>从语言包 JSON 文本解析 key 集合（顶层对象属性名）。</summary>
    /// <param name="json">语言包 JSON（如 <c>docs/Design/lang/zh-CN.json</c>）。</param>
    /// <exception cref="InvalidOperationException">不是 JSON 对象。</exception>
    public static IReadOnlySet<string> ParseKeys(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("语言包文件顶层必须是 JSON 对象。");
        }

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            keys.Add(property.Name);
        }

        return keys;
    }

    /// <summary>从语言包文件读取 key 集合。</summary>
    /// <param name="path">语言包 JSON 文件路径。</param>
    public static IReadOnlySet<string> LoadKeys(string path) => ParseKeys(File.ReadAllText(path));
}
