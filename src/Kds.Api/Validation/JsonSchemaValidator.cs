namespace Kds.Api.Validation;

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

/// <summary>一条 JSON Schema 校验失败记录。</summary>
/// <param name="Path">实例内的 JSON 路径（形如 <c>$.Payload.Lines[0].Qty</c>）。</param>
/// <param name="Message">面向人的失败原因。</param>
public sealed record SchemaViolation(string Path, string Message);

/// <summary>
/// 轻量 JSON Schema 校验引擎（Draft 2020-12 子集，足够覆盖 <c>docs/Prd/schema/inbound.schema.json</c> + <c>common.schema.json</c>）。
/// </summary>
/// <remarks>
/// <para>
/// 为什么不用第三方库：离线环境无法新增 NuGet 依赖，而本契约只用到
/// <c>$ref</c> / <c>allOf</c> / <c>oneOf</c> / <c>required</c> / <c>const</c> / <c>enum</c> /
/// <c>additionalProperties</c> / <c>propertyNames</c> / 类型与长度范围这几类关键字。
/// 校验规则 **完全由契约 schema 文件驱动**，不在代码里另抄一份字段清单（改 schema 即生效，不会漂移）。
/// </para>
/// <para>
/// 严格口径：<c>additionalProperties: false</c> 必须拒收，<c>const</c> 必须精确匹配，<c>format</c> 的
/// <c>uuid</c> / <c>date-time</c> 按契约说明执行（禁止无时区偏移的本地时间）。
/// </para>
/// </remarks>
public sealed class JsonSchemaSet
{
    private readonly string _directory;
    private readonly Dictionary<string, JsonElement> _documents = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, JsonDocument> _owners = new(StringComparer.OrdinalIgnoreCase);

    private JsonSchemaSet(string directory)
    {
        _directory = directory;
    }

    /// <summary>从目录加载一组 schema 文件（按文件名互相 <c>$ref</c> 解析）。</summary>
    /// <param name="directory">含 <c>inbound.schema.json</c> / <c>common.schema.json</c> 的目录。</param>
    public static JsonSchemaSet LoadFromDirectory(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        if (!Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException($"JSON Schema 目录不存在：{directory}");
        }

        var set = new JsonSchemaSet(directory);
        set.Load("inbound.schema.json");
        set.Load("common.schema.json");
        return set;
    }

    /// <summary>解析 <c>$ref</c>（支持本文件内 <c>#/$defs/...</c> 与跨文件 <c>common.schema.json#/$defs/...</c>）。</summary>
    /// <param name="documentName">当前 schema 文件名（相对 ref 的基准）。</param>
    /// <param name="reference"><c>$ref</c> 原文。</param>
    /// <returns>目标子 schema。</returns>
    public JsonElement ResolveRef(string documentName, string reference)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);

        var hash = reference.IndexOf('#', StringComparison.Ordinal);
        var documentPart = hash < 0 ? reference : reference[..hash];
        var pointer = hash < 0 || hash == reference.Length - 1 ? string.Empty : reference[(hash + 1)..];
        var targetDocument = string.IsNullOrEmpty(documentPart)
            ? documentName
            : Path.GetFileName(documentPart);

        var current = GetDocument(targetDocument);
        if (!string.IsNullOrEmpty(pointer))
        {
            foreach (var rawSegment in pointer.TrimStart('/').Split('/'))
            {
                var segment = rawSegment
                    .Replace("~1", "/", StringComparison.Ordinal)
                    .Replace("~0", "~", StringComparison.Ordinal);

                if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
                {
                    throw new InvalidOperationException($"JSON Schema $ref 解析失败：{reference}");
                }
            }
        }

        return current;
    }

    /// <summary>按 schema 校验一个 JSON 实例。</summary>
    /// <param name="instance">待校验实例。</param>
    /// <param name="schema">schema 节点。</param>
    /// <param name="documentName">schema 所在文件名（解析本文件内 <c>$ref</c> 用）。</param>
    /// <param name="path">实例根路径。</param>
    /// <returns>全部违规项（空 = 通过）。</returns>
    public IReadOnlyList<SchemaViolation> Validate(
        JsonElement instance,
        JsonElement schema,
        string documentName,
        string path = "$")
    {
        var violations = new List<SchemaViolation>();
        ValidateInto(instance, schema, documentName, path, violations);
        return violations;
    }

    private void Load(string fileName)
    {
        var path = Path.Combine(_directory, fileName);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"JSON Schema 文件不存在：{path}", path);
        }

        var document = JsonDocument.Parse(File.ReadAllText(path));
        _owners[fileName] = document;
        _documents[fileName] = document.RootElement;
    }

    private JsonElement GetDocument(string fileName)
    {
        if (!_documents.TryGetValue(fileName, out var document))
        {
            Load(fileName);
            document = _documents[fileName];
        }

        return document;
    }

    private string DocumentForRef(string currentDocument, string reference)
    {
        var hash = reference.IndexOf('#', StringComparison.Ordinal);
        var documentPart = hash < 0 ? reference : reference[..hash];
        return string.IsNullOrEmpty(documentPart) ? currentDocument : Path.GetFileName(documentPart);
    }

    private void ValidateInto(
        JsonElement instance,
        JsonElement schema,
        string documentName,
        string path,
        List<SchemaViolation> violations)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (schema.TryGetProperty("$ref", out var refElement) && refElement.ValueKind == JsonValueKind.String)
        {
            var reference = refElement.GetString()!;
            var target = ResolveRef(documentName, reference);
            ValidateInto(instance, target, DocumentForRef(documentName, reference), path, violations);
        }

        if (schema.TryGetProperty("allOf", out var allOf) && allOf.ValueKind == JsonValueKind.Array)
        {
            foreach (var subSchema in allOf.EnumerateArray())
            {
                ValidateInto(instance, subSchema, documentName, path, violations);
            }
        }

        if (schema.TryGetProperty("oneOf", out var oneOf) && oneOf.ValueKind == JsonValueKind.Array)
        {
            var matched = 0;
            var firstBranchErrors = new List<SchemaViolation>();
            foreach (var branch in oneOf.EnumerateArray())
            {
                var branchErrors = new List<SchemaViolation>();
                ValidateInto(instance, branch, documentName, path, branchErrors);
                if (branchErrors.Count == 0)
                {
                    matched++;
                }
                else if (firstBranchErrors.Count == 0)
                {
                    firstBranchErrors.AddRange(branchErrors);
                }
            }

            if (matched == 0 && firstBranchErrors.Count > 0)
            {
                violations.AddRange(firstBranchErrors);
            }
            else if (matched != 1)
            {
                violations.Add(new SchemaViolation(path, $"oneOf 命中 {matched} 个分支（必须恰好 1 个）"));
            }
        }

        if (schema.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String)
        {
            var expectedType = typeElement.GetString()!;
            if (!MatchesType(instance, expectedType))
            {
                violations.Add(new SchemaViolation(path, $"类型应为 {expectedType}，实际为 {DescribeKind(instance.ValueKind)}"));
                return;
            }
        }

        if (schema.TryGetProperty("const", out var constElement) && !JsonEquals(instance, constElement))
        {
            violations.Add(new SchemaViolation(path, $"值必须为 {constElement.GetRawText()}"));
        }

        if (schema.TryGetProperty("enum", out var enumElement) && enumElement.ValueKind == JsonValueKind.Array)
        {
            var matched = false;
            foreach (var candidate in enumElement.EnumerateArray())
            {
                if (JsonEquals(instance, candidate))
                {
                    matched = true;
                    break;
                }
            }

            if (!matched)
            {
                violations.Add(new SchemaViolation(path, $"值不在允许集合内：{enumElement.GetRawText()}"));
            }
        }

        switch (instance.ValueKind)
        {
            case JsonValueKind.String:
                ValidateString(instance, schema, path, violations);
                break;
            case JsonValueKind.Number:
                ValidateNumber(instance, schema, path, violations);
                break;
            case JsonValueKind.Object:
                ValidateObject(instance, schema, documentName, path, violations);
                break;
            case JsonValueKind.Array:
                ValidateArray(instance, schema, documentName, path, violations);
                break;
        }
    }

    private void ValidateString(JsonElement instance, JsonElement schema, string path, List<SchemaViolation> violations)
    {
        var value = instance.GetString() ?? string.Empty;

        if (schema.TryGetProperty("minLength", out var minLength) && minLength.ValueKind == JsonValueKind.Number
            && value.Length < minLength.GetInt32())
        {
            violations.Add(new SchemaViolation(path, $"字符串长度不能小于 {minLength.GetInt32()}"));
        }

        if (schema.TryGetProperty("maxLength", out var maxLength) && maxLength.ValueKind == JsonValueKind.Number
            && value.Length > maxLength.GetInt32())
        {
            violations.Add(new SchemaViolation(path, $"字符串长度不能超过 {maxLength.GetInt32()}"));
        }

        if (schema.TryGetProperty("pattern", out var patternElement) && patternElement.ValueKind == JsonValueKind.String)
        {
            var pattern = patternElement.GetString()!;
            if (!Regex.IsMatch(value, pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
            {
                violations.Add(new SchemaViolation(path, $"格式不符合 {pattern}"));
            }
        }

        if (schema.TryGetProperty("format", out var formatElement) && formatElement.ValueKind == JsonValueKind.String)
        {
            var format = formatElement.GetString();
            if (string.Equals(format, "uuid", StringComparison.OrdinalIgnoreCase))
            {
                if (value.Length != 36 || !Guid.TryParseExact(value, "D", out _))
                {
                    violations.Add(new SchemaViolation(path, "必须是标准 GUID（8-4-4-4-12）"));
                }
            }
            else if (string.Equals(format, "date-time", StringComparison.OrdinalIgnoreCase))
            {
                if (!HasTimezoneOffset(value)
                    || !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
                {
                    violations.Add(new SchemaViolation(path, "必须是带时区偏移的 ISO 8601 时间"));
                }
            }
        }
    }

    private void ValidateNumber(JsonElement instance, JsonElement schema, string path, List<SchemaViolation> violations)
    {
        if (!instance.TryGetDecimal(out var value))
        {
            violations.Add(new SchemaViolation(path, "数值超出可校验范围"));
            return;
        }

        if (schema.TryGetProperty("minimum", out var minimum) && minimum.ValueKind == JsonValueKind.Number
            && value < minimum.GetDecimal())
        {
            violations.Add(new SchemaViolation(path, $"不能小于 {minimum.GetRawText()}"));
        }

        if (schema.TryGetProperty("exclusiveMinimum", out var exclusiveMinimum) && exclusiveMinimum.ValueKind == JsonValueKind.Number
            && value <= exclusiveMinimum.GetDecimal())
        {
            violations.Add(new SchemaViolation(path, $"必须大于 {exclusiveMinimum.GetRawText()}"));
        }

        if (schema.TryGetProperty("maximum", out var maximum) && maximum.ValueKind == JsonValueKind.Number
            && value > maximum.GetDecimal())
        {
            violations.Add(new SchemaViolation(path, $"不能大于 {maximum.GetRawText()}"));
        }

        if (schema.TryGetProperty("multipleOf", out var multipleOf) && multipleOf.ValueKind == JsonValueKind.Number
            && multipleOf.GetDecimal() is var step && step > 0m && value % step != 0m)
        {
            violations.Add(new SchemaViolation(path, $"必须是 {multipleOf.GetRawText()} 的整数倍"));
        }
    }

    private void ValidateObject(
        JsonElement instance,
        JsonElement schema,
        string documentName,
        string path,
        List<SchemaViolation> violations)
    {
        if (schema.TryGetProperty("minProperties", out var minProperties) && minProperties.ValueKind == JsonValueKind.Number
            && instance.EnumerateObject().Count() < minProperties.GetInt32())
        {
            violations.Add(new SchemaViolation(path, $"对象至少需要 {minProperties.GetInt32()} 个字段"));
        }

        if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
        {
            foreach (var requiredProperty in required.EnumerateArray())
            {
                var name = requiredProperty.GetString();
                if (!string.IsNullOrEmpty(name) && !instance.TryGetProperty(name, out _))
                {
                    violations.Add(new SchemaViolation(path, $"缺少必填字段 '{name}'"));
                }
            }
        }

        var hasProperties = schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object;
        var hasAdditional = schema.TryGetProperty("additionalProperties", out var additionalProperties);
        var hasPropertyNames = schema.TryGetProperty("propertyNames", out var propertyNames) && propertyNames.ValueKind == JsonValueKind.Object;

        foreach (var property in instance.EnumerateObject())
        {
            var childPath = $"{path}.{property.Name}";

            if (hasPropertyNames)
            {
                var nameInstance = JsonSerializer.SerializeToElement(property.Name);
                ValidateInto(nameInstance, propertyNames, documentName, childPath, violations);
            }

            if (hasProperties && properties.TryGetProperty(property.Name, out var propertySchema))
            {
                ValidateInto(property.Value, propertySchema, documentName, childPath, violations);
                continue;
            }

            if (!hasAdditional)
            {
                continue;
            }

            if (additionalProperties.ValueKind == JsonValueKind.False)
            {
                violations.Add(new SchemaViolation(childPath, $"不允许多余字段 '{property.Name}'"));
            }
            else if (additionalProperties.ValueKind == JsonValueKind.Object)
            {
                ValidateInto(property.Value, additionalProperties, documentName, childPath, violations);
            }
        }
    }

    private void ValidateArray(
        JsonElement instance,
        JsonElement schema,
        string documentName,
        string path,
        List<SchemaViolation> violations)
    {
        var length = instance.GetArrayLength();

        if (schema.TryGetProperty("minItems", out var minItems) && minItems.ValueKind == JsonValueKind.Number
            && length < minItems.GetInt32())
        {
            violations.Add(new SchemaViolation(path, $"数组至少需要 {minItems.GetInt32()} 项"));
        }

        if (schema.TryGetProperty("maxItems", out var maxItems) && maxItems.ValueKind == JsonValueKind.Number
            && length > maxItems.GetInt32())
        {
            violations.Add(new SchemaViolation(path, $"数组不能超过 {maxItems.GetInt32()} 项"));
        }

        if (schema.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Object)
        {
            var index = 0;
            foreach (var item in instance.EnumerateArray())
            {
                ValidateInto(item, items, documentName, $"{path}[{index}]", violations);
                index++;
            }
        }
    }

    private static bool MatchesType(JsonElement instance, string expectedType) => expectedType switch
    {
        "object" => instance.ValueKind == JsonValueKind.Object,
        "array" => instance.ValueKind == JsonValueKind.Array,
        "string" => instance.ValueKind == JsonValueKind.String,
        "boolean" => instance.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => instance.ValueKind == JsonValueKind.Null,
        "number" => instance.ValueKind == JsonValueKind.Number,
        "integer" => instance.ValueKind == JsonValueKind.Number
            && instance.TryGetDecimal(out var value)
            && decimal.Truncate(value) == value,
        _ => true,
    };

    private static bool JsonEquals(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind)
        {
            return false;
        }

        return left.ValueKind switch
        {
            JsonValueKind.String => string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal),
            JsonValueKind.Number => left.TryGetDecimal(out var l) && right.TryGetDecimal(out var r) && l == r,
            JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null => true,
            _ => string.Equals(left.GetRawText(), right.GetRawText(), StringComparison.Ordinal),
        };
    }

    private static string DescribeKind(JsonValueKind kind) => kind switch
    {
        JsonValueKind.Object => "object",
        JsonValueKind.Array => "array",
        JsonValueKind.String => "string",
        JsonValueKind.Number => "number",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Null => "null",
        _ => kind.ToString(),
    };

    private static bool HasTimezoneOffset(string value)
    {
        if (value.EndsWith('Z') || value.EndsWith('z'))
        {
            return true;
        }

        if (value.Length < 6)
        {
            return false;
        }

        var tail = value[^6..];
        return (tail[0] == '+' || tail[0] == '-')
            && char.IsAsciiDigit(tail[1])
            && char.IsAsciiDigit(tail[2])
            && tail[3] == ':'
            && char.IsAsciiDigit(tail[4])
            && char.IsAsciiDigit(tail[5]);
    }
}
