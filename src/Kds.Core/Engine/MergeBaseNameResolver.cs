using System.Text.Json;

namespace Kds.Core.Engine;

/// <summary>
/// <c>LocalizedText</c>（JSON）→ 归集主名（设计文档 §3.3，必须语言无关，PRD <c>02 §2.3.3</c> 注 5）。
/// </summary>
/// <remarks>
/// 取值顺序：① <c>mainLang</c> 的值（Trim 后非空）；② 按 key **字典序（Ordinal）第一个非空值**；
/// ③ 全空 / JSON 非法 → <c>""</c> 并记 <see cref="EngineWarningCodes.MergeNameEmpty"/>（不抛异常）。
/// 明确禁止用屏语言解析主名（M18 反例），否则同菜品在中英文屏会分裂成两张卡。
/// </remarks>
public static class MergeBaseNameResolver
{
    /// <summary>取归集主名；无法解析时返回 <c>""</c>（调用方如需 Warning 用 <see cref="ResolveWithWarnings"/>）。</summary>
    /// <param name="localizedJson">LocalizedText JSON，如 <c>{"zh-CN":"可乐"}</c>。</param>
    /// <param name="mainLang">门店主语言（<c>StoreConfig.MainLang</c>），如 <c>zh-CN</c>。</param>
    public static string Resolve(string? localizedJson, string? mainLang)
        => ResolveWithWarnings(localizedJson, mainLang).Name;

    /// <summary>取归集主名并返回诊断（NoThrow）。</summary>
    /// <param name="localizedJson">LocalizedText JSON。</param>
    /// <param name="mainLang">门店主语言。</param>
    public static MergeBaseName ResolveWithWarnings(string? localizedJson, string? mainLang)
    {
        var values = ParseLocalizedText(localizedJson);
        if (values is null)
        {
            return Missing();
        }

        if (!string.IsNullOrWhiteSpace(mainLang)
            && values.TryGetValue(mainLang.Trim(), out var main)
            && !string.IsNullOrWhiteSpace(main))
        {
            return new MergeBaseName(main.Trim(), Array.Empty<EngineWarning>());
        }

        foreach (var key in values.Keys.OrderBy(static k => k, StringComparer.Ordinal))
        {
            var value = values[key];
            if (!string.IsNullOrWhiteSpace(value))
            {
                return new MergeBaseName(value.Trim(), Array.Empty<EngineWarning>());
            }
        }

        return Missing();
    }

    private static MergeBaseName Missing()
        => new(string.Empty, new[] { new EngineWarning(EngineWarningCodes.MergeNameEmpty) });

    /// <summary>解析 LocalizedText；非对象 / 非字符串值 / 非法 JSON → <c>null</c>。</summary>
    private static Dictionary<string, string>? ParseLocalizedText(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                switch (property.Value.ValueKind)
                {
                    case JsonValueKind.String:
                        values[property.Name] = property.Value.GetString() ?? string.Empty;
                        break;
                    case JsonValueKind.Null:
                        values[property.Name] = string.Empty;
                        break;
                    default:
                        // 类型不符 → 整份视为非法（LocalizedText 契约就是 string→string）
                        return null;
                }
            }

            return values;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>主名解析结果（<see cref="MergeBaseNameResolver.ResolveWithWarnings"/>）。</summary>
/// <param name="Name">归集主名；无法解析时为 <c>""</c>。</param>
/// <param name="Warnings">诊断（通常是 <see cref="EngineWarningCodes.MergeNameEmpty"/>）。</param>
public readonly record struct MergeBaseName(string Name, IReadOnlyList<EngineWarning> Warnings);
