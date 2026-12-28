namespace Kds.Api.Diagnostics;

using System.Data.Common;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Kds.Api.Hosting;
using Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// 统一脱敏组件（设计 <c>docs/Design/archive-businessday-logs.md</c> §10.4 / C16）：
/// 供诊断包（结构化配置快照 + 日志文本逐行二次脱敏）与其它诊断输出复用。
/// </summary>
/// <remarks>
/// 规则：
/// <list type="number">
/// <item>敏感键名复用 <see cref="KdsLogFormatter.SensitiveKeyPattern"/>（<c>password|pwd|token|secret|apikey|connectionstring|devicekey|authorization</c>）；</item>
/// <item>文本：<c>Bearer …</c>、JSON 敏感键字符串值、<c>Password=… / Pwd=… / User Id=…</c>、<c>key=value</c> 敏感键 → <c>***</c>；</item>
/// <item>已知秘密值（<c>HqStoreToken</c> / <c>DeviceKey</c> / 连接串口令 / <c>HqEndpoint</c> userinfo）精确替换 → <c>***</c>（兜底保证原值不出现在诊断包任何字节中）；</item>
/// <item>结构化：敏感键整值置 <c>"***"</c>（保留键便于现场看字段存在）；<c>HqEndpoint</c> userinfo 剥成 <c>***@</c>。</item>
/// </list>
/// </remarks>
public static class DiagnosticsRedaction
{
    /// <summary>脱敏替换值。</summary>
    public const string Redacted = "***";

    private static readonly Regex UserInfoPattern = new(
        @"(?<scheme>[A-Za-z][A-Za-z0-9+.\-]*://)[^/@\s]+@",
        RegexOptions.Compiled);

    private static readonly Regex BearerPattern = new(
        @"\bBearer\s+\S+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex JsonSensitiveStringPattern = new(
        @"(?<prefix>""[A-Za-z0-9_]*(?:password|pwd|token|secret|apikey|connectionstring|devicekey|authorization)[A-Za-z0-9_]*""\s*:\s*)""(?:[^""\\]|\\.)*""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ConnectionPasswordPattern = new(
        @"(?<key>\b(?:password|pwd)\s*=\s*)[^;""'\r\n]*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ConnectionUserIdPattern = new(
        @"(?<key>\buser\s*id\s*=\s*)[^;""'\r\n]*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex KeyValuePattern = new(
        @"(?<key>\b[A-Za-z0-9_]*(?:password|pwd|token|secret|apikey|connectionstring|devicekey|authorization)[A-Za-z0-9_]*\s*=\s*)(?<value>[^\s,;""'}\]]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EndpointPasswordPattern = new(
        @"[A-Za-z][A-Za-z0-9+.\-]*://[^:@/\s]+:(?<secret>[^@/\s]+)@",
        RegexOptions.Compiled);

    /// <summary>键名是否命中敏感规则。</summary>
    /// <param name="key">字段 / 属性 / 状态键名。</param>
    public static bool IsSensitiveKey(string key)
        => !string.IsNullOrEmpty(key) && KdsLogFormatter.IsSensitiveKey(key);

    /// <summary>
    /// 文本脱敏（日志逐行 / 配置字符串值 / 任意诊断文本）。
    /// </summary>
    /// <param name="text">原文。</param>
    /// <param name="knownSecrets">已知秘密值清单（可选；命中精确替换为 <c>***</c>）。</param>
    public static string RedactText(string? text, IEnumerable<string>? knownSecrets = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        var result = UserInfoPattern.Replace(text, "${scheme}***@");
        result = BearerPattern.Replace(result, "Bearer " + Redacted);
        result = JsonSensitiveStringPattern.Replace(result, m => m.Groups["prefix"].Value + "\"" + Redacted + "\"");
        result = ConnectionPasswordPattern.Replace(result, m => m.Groups["key"].Value + Redacted);
        result = ConnectionUserIdPattern.Replace(result, m => m.Groups["key"].Value + Redacted);
        result = KeyValuePattern.Replace(result, m => m.Groups["key"].Value + Redacted);

        if (knownSecrets is not null)
        {
            foreach (var secret in knownSecrets)
            {
                if (!string.IsNullOrEmpty(secret) && secret.Length >= 3)
                {
                    result = result.Replace(secret, Redacted, StringComparison.Ordinal);
                }
            }
        }

        return result;
    }

    /// <summary>结构化 JSON 递归脱敏（敏感键整值置 <c>***</c>；字符串值再过文本规则）。</summary>
    /// <param name="node">JSON 节点。</param>
    /// <param name="knownSecrets">已知秘密值清单。</param>
    /// <returns>同一节点（原地修改）。</returns>
    public static JsonNode? RedactNode(JsonNode? node, IEnumerable<string>? knownSecrets = null)
    {
        var secrets = knownSecrets is null ? null : knownSecrets as IReadOnlyList<string> ?? knownSecrets.ToArray();
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(pair => pair.Key).ToList())
                {
                    if (IsSensitiveKey(key))
                    {
                        obj[key] = Redacted;
                        continue;
                    }

                    var child = obj[key];
                    if (child is JsonObject or JsonArray)
                    {
                        RedactNode(child, secrets);
                    }
                    else if (child is JsonValue value && value.TryGetValue<string>(out var stringValue))
                    {
                        var redacted = RedactText(stringValue, secrets);
                        if (!string.Equals(redacted, stringValue, StringComparison.Ordinal))
                        {
                            obj[key] = redacted;
                        }
                    }
                }

                break;
            case JsonArray array:
                for (var index = 0; index < array.Count; index++)
                {
                    var item = array[index];
                    if (item is JsonObject or JsonArray)
                    {
                        RedactNode(item, secrets);
                    }
                    else if (item is JsonValue value && value.TryGetValue<string>(out var stringValue))
                    {
                        var redacted = RedactText(stringValue, secrets);
                        if (!string.Equals(redacted, stringValue, StringComparison.Ordinal))
                        {
                            array[index] = redacted;
                        }
                    }
                }

                break;
        }

        return node;
    }

    /// <summary>
    /// 收集已知秘密值（从 <c>StoreConfig</c> / <c>TerminalConfig</c> / 连接串 / <c>HqEndpoint</c> userinfo）。
    /// </summary>
    /// <param name="storeConfig">门店配置（可为 null）。</param>
    /// <param name="terminals">终端配置清单（可为 null）。</param>
    /// <param name="connectionString">数据库连接串（可为 null）。</param>
    /// <returns>去重后的秘密值清单（长度 ≥3）。</returns>
    public static IReadOnlyList<string> CollectKnownSecrets(
        StoreConfig? storeConfig,
        IEnumerable<TerminalConfig>? terminals,
        string? connectionString)
    {
        var secrets = new HashSet<string>(StringComparer.Ordinal);
        AddSecret(secrets, storeConfig?.HqStoreToken);

        if (storeConfig?.HqEndpoint is { } endpoint)
        {
            var match = EndpointPasswordPattern.Match(endpoint);
            if (match.Success)
            {
                AddSecret(secrets, match.Groups["secret"].Value);
            }
        }

        if (terminals is not null)
        {
            foreach (var terminal in terminals)
            {
                AddSecret(secrets, terminal.DeviceKey);
            }
        }

        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            try
            {
                var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
                foreach (string key in builder.Keys)
                {
                    if (string.Equals(key, "Password", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(key, "Pwd", StringComparison.OrdinalIgnoreCase))
                    {
                        AddSecret(secrets, builder[key]?.ToString());
                    }
                }
            }
            catch (ArgumentException)
            {
                // 非标准连接串：不猜，交给文本正则兜底
            }
        }

        return secrets.ToArray();
    }

    /// <summary>按 UTF-8 字节上限截断文本（不越界；截断处可能含替换字符）。</summary>
    /// <param name="text">原文。</param>
    /// <param name="maxBytes">字节上限。</param>
    public static string TruncateUtf8Bytes(string? text, int maxBytes)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= maxBytes)
        {
            return text;
        }

        var cut = maxBytes;
        // 退回到完整 UTF-8 字符起点（continuation byte: 10xxxxxx）
        while (cut > 0 && (bytes[cut] & 0xC0) == 0x80)
        {
            cut--;
        }

        return Encoding.UTF8.GetString(bytes, 0, cut);
    }

    private static void AddSecret(HashSet<string> secrets, string? value)
    {
        var trimmed = value?.Trim();
        if (!string.IsNullOrEmpty(trimmed) && trimmed.Length >= 3)
        {
            secrets.Add(trimmed);
        }
    }
}
