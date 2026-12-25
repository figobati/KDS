using System.Text.Json;

namespace Kds.Printing.Templates;

/// <summary>
/// <c>BodyJson</c> → <see cref="TemplateTree"/> 解析结果。
/// </summary>
/// <param name="Tree">解析出的模板树；有任何 <see cref="Errors"/> 时为 null。</param>
/// <param name="Errors">校验错误（按 <c>Reason</c> 去重、保持发现顺序）。</param>
/// <param name="Variables">静态扫描出的变量名（<c>Var.Name</c> + <c>Text.Args</c> 值，去重保序）。</param>
public sealed record TemplateParseResult(
    TemplateTree? Tree,
    IReadOnlyList<TemplateValidationError> Errors,
    IReadOnlyList<string> Variables)
{
    /// <summary>是否通过校验（无错误且有树）。</summary>
    public bool IsValid => Errors.Count == 0 && Tree is not null;

    /// <summary>变量清单的 JSON 数组（写 <c>PrintTemplate.Variables</c> 的取值）。</summary>
    public string VariablesJson => JsonSerializer.Serialize(Variables);
}

/// <summary>
/// 模板树解析器（设计 §4.2 / §4.4-1~3）：<c>BodyJson</c> → <see cref="TemplateTree"/>。
/// <para>
/// 职责：SchemaVersion=1、11 种封闭节点（Barcode/Qr → <c>TemplateNodeUnsupported</c>，其它 →
/// <c>TemplateNodeUnknown</c>）、通用/专有 Props 取值合法（Size 0–12 / Align 枚举 / Columns 合法且
/// Dish|Table 互斥）、变量 ∈ §4.3（<c>TemplateVariableUnknown</c>）、<c>Text.Key</c> 以 <c>print.</c>
/// 开头且存在于语言包基准 zh-CN（<c>TemplateKeyUnknown</c>）、表格列在该 TemplateKind 允许列集内
/// （<c>TemplateColumnNotAllowed</c>）。
/// </para>
/// </summary>
public static class TemplateParser
{
    private const string RootPath = "$.Root";

    private static readonly string[] DocumentKeys = ["SchemaVersion", "Root"];
    private static readonly string[] NodeKeys = ["Type", "Props", "Children", "Child"];
    private static readonly string[] CommonPropKeys = ["Size", "Align", "IndentCols", "SuppressWhenEmpty", "Dual"];

    /// <summary>
    /// 结构解析（不含语言包 key 存在性、不含按 <see cref="TemplateKind"/> 的列集校验）。
    /// <para>用于渲染期重读已保存模板；保存校验请用带 <paramref name="templateKind"/> 与
    /// <paramref name="zhCnLanguageKeys"/> 的重载。</para>
    /// </summary>
    /// <param name="bodyJson"><c>PrintTemplate.BodyJson</c> 原文。</param>
    public static TemplateParseResult Parse(string? bodyJson) => Parse(bodyJson, templateKind: null, zhCnLanguageKeys: null);

    /// <summary>
    /// 完整解析（§4.4-1 / 2 / 3）。
    /// </summary>
    /// <param name="bodyJson"><c>PrintTemplate.BodyJson</c> 原文。</param>
    /// <param name="templateKind">模板类（<c>OrderSummary</c> / <c>ItemSummary</c> / <c>ItemSlip</c>）；非法/空则跳过列集校验。</param>
    /// <param name="zhCnLanguageKeys">基准语言包（zh-CN）key 集合；null 则跳过 <c>Text.Key</c> 存在性校验。</param>
    public static TemplateParseResult Parse(
        string? bodyJson,
        string? templateKind,
        IReadOnlySet<string>? zhCnLanguageKeys)
    {
        TemplateKind? kind = TemplateVocabulary.TryParseTemplateKind(templateKind, out var parsedKind) ? parsedKind : null;
        var state = new ParseState(kind, zhCnLanguageKeys);
        var tree = state.ParseDocument(bodyJson);
        return new TemplateParseResult(state.HasErrors ? null : tree, state.Errors, state.Variables);
    }

    /// <summary>节点在树中的路径（供错误定位与测试断言），如 <c>$.Root.Children[2]</c>。</summary>
    private sealed class ParseState(TemplateKind? kind, IReadOnlySet<string>? languageKeys)
    {
        private readonly HashSet<string> _errorReasons = new(StringComparer.Ordinal);
        private readonly HashSet<string> _variableSeen = new(StringComparer.Ordinal);

        public List<TemplateValidationError> Errors { get; } = [];

        public List<string> Variables { get; } = [];

        public bool HasErrors => Errors.Count > 0;

        private IReadOnlySet<string>? LanguageKeys => languageKeys;

        public void AddError(string reason, string? path)
        {
            if (_errorReasons.Add(reason))
            {
                Errors.Add(new TemplateValidationError(reason, path));
            }
        }

        private void AddVariable(string name)
        {
            if (_variableSeen.Add(name))
            {
                Variables.Add(name);
            }
        }

        public TemplateTree? ParseDocument(string? bodyJson)
        {
            if (string.IsNullOrWhiteSpace(bodyJson))
            {
                AddError(TemplateValidationReasons.BodyInvalid, null);
                return null;
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(bodyJson);
            }
            catch (JsonException)
            {
                AddError(TemplateValidationReasons.BodyInvalid, null);
                return null;
            }

            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    AddError(TemplateValidationReasons.BodyInvalid, null);
                    return null;
                }

                foreach (var property in root.EnumerateObject())
                {
                    if (!DocumentKeys.Contains(property.Name, StringComparer.Ordinal))
                    {
                        AddError(TemplateValidationReasons.UnknownProp(property.Name), $"$.{property.Name}");
                    }
                }

                var schemaVersion = 0;
                if (!root.TryGetProperty("SchemaVersion", out var versionElement))
                {
                    AddError(TemplateValidationReasons.Required("SchemaVersion"), "$.SchemaVersion");
                }
                else if (versionElement.ValueKind == JsonValueKind.Number && versionElement.TryGetInt32(out var version))
                {
                    schemaVersion = version;
                    if (version != TemplateVocabulary.SchemaVersion)
                    {
                        AddError(TemplateValidationReasons.SchemaVersionUnsupportedFor(version), "$.SchemaVersion");
                    }
                }
                else
                {
                    AddError(TemplateValidationReasons.SchemaVersionUnsupportedFor(versionElement.GetRawText()), "$.SchemaVersion");
                }

                PrintTemplateNode? rootNode = null;
                if (!root.TryGetProperty("Root", out var rootElement))
                {
                    AddError(TemplateValidationReasons.Required("Root"), RootPath);
                }
                else
                {
                    rootNode = ParseNode(rootElement, RootPath);
                }

                return rootNode is null
                    ? null
                    : new TemplateTree(schemaVersion == 0 ? TemplateVocabulary.SchemaVersion : schemaVersion, rootNode);
            }
        }

        private PrintTemplateNode? ParseNode(JsonElement element, string path)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                AddError(TemplateValidationReasons.Invalid("Node"), path);
                return null;
            }

            foreach (var property in element.EnumerateObject())
            {
                if (!NodeKeys.Contains(property.Name, StringComparer.Ordinal))
                {
                    AddError(TemplateValidationReasons.UnknownProp(property.Name), $"{path}.{property.Name}");
                }
            }

            if (!TryGetNodeType(element, path, out var nodeType))
            {
                return null;
            }

            // ── Props ───────────────────────────────────────────────────────
            JsonElement? props = null;
            if (element.TryGetProperty("Props", out var propsElement) && propsElement.ValueKind != JsonValueKind.Null)
            {
                if (propsElement.ValueKind == JsonValueKind.Object)
                {
                    props = propsElement;
                }
                else
                {
                    AddError(TemplateValidationReasons.Invalid("Props"), $"{path}.Props");
                }
            }

            var propsPath = $"{path}.Props";
            if (props is { } propsObject)
            {
                foreach (var property in propsObject.EnumerateObject())
                {
                    if (!IsAllowedProp(nodeType, property.Name))
                    {
                        AddError(TemplateValidationReasons.UnknownProp(property.Name), $"{propsPath}.{property.Name}");
                    }
                }
            }

            // ── 通用 Props ──────────────────────────────────────────────────
            var size = ReadInt(props, "Size", propsPath, 0, 12, 0);
            var align = ReadAlign(props, propsPath);
            var indentDefault = nodeType == TemplateNodeType.TasteLine ? 2 : 0;
            var indentCols = ReadInt(props, "IndentCols", propsPath, 0, 10, indentDefault);
            var suppressWhenEmpty = ReadBool(props, "SuppressWhenEmpty", propsPath, true);
            var dual = ReadOptionalBool(props, "Dual", propsPath);

            // ── 节点专有 Props ──────────────────────────────────────────────
            var gapDots = 0;
            string? key = null;
            IReadOnlyDictionary<string, string> args = PrintTemplateNode.EmptyArgs;
            string? name = null;
            string? format = null;
            string? dividerChar = null;
            var lines = 1;
            TemplateRepeatCollection? collection = null;
            IReadOnlyList<TemplateColumn> columns = PrintTemplateNode.EmptyColumns;
            var wrapRule = TemplateWrapRule.Auto;
            string? prefix = null;
            TemplateItemNameVariant? variant = null;
            var tasteInline = false;
            PrintTemplateNode? repeatChild = null;

            switch (nodeType)
            {
                case TemplateNodeType.Column:
                    gapDots = ReadInt(props, "GapDots", propsPath, 0, int.MaxValue, 0);
                    break;

                case TemplateNodeType.Text:
                    key = ReadRequiredString(props, "Key", propsPath);
                    if (key is not null)
                    {
                        ValidateTextKey(key, $"{propsPath}.Key");
                    }

                    args = ReadArgs(props, propsPath);
                    break;

                case TemplateNodeType.Var:
                    name = ReadRequiredString(props, "Name", propsPath);
                    if (name is not null)
                    {
                        AddVariable(name);
                        if (!TemplateVocabulary.IsKnownVariable(name))
                        {
                            AddError(TemplateValidationReasons.UnknownVariable(name), $"{propsPath}.Name");
                        }
                    }

                    format = ReadOptionalString(props, "Format", propsPath, PrintTemplateNode.DefaultDateFormat, allowEmpty: false);
                    break;

                case TemplateNodeType.Divider:
                    dividerChar = ReadOptionalString(props, "Char", propsPath, PrintTemplateNode.DefaultDividerChar, allowEmpty: true);
                    break;

                case TemplateNodeType.Spacer:
                    lines = ReadInt(props, "Lines", propsPath, 1, int.MaxValue, 1);
                    break;

                case TemplateNodeType.Repeat:
                    if (TryGetProp(props, "Collection", out var collectionElement))
                    {
                        if (collectionElement.ValueKind == JsonValueKind.String
                            && TemplateVocabulary.TryParseRepeatCollection(collectionElement.GetString(), out var parsedCollection))
                        {
                            collection = parsedCollection;
                        }
                        else
                        {
                            AddError(TemplateValidationReasons.Invalid("Collection"), $"{propsPath}.Collection");
                        }
                    }
                    else
                    {
                        AddError(TemplateValidationReasons.Required("Collection"), $"{propsPath}.Collection");
                    }

                    break;

                case TemplateNodeType.TableHeader:
                    columns = ReadColumns(props, propsPath);
                    break;

                case TemplateNodeType.TableRow:
                    columns = ReadColumns(props, propsPath);
                    wrapRule = ReadEnumProp(props, "WrapRule", propsPath, TemplateVocabulary.TryParseWrapRule, TemplateWrapRule.Auto);
                    break;

                case TemplateNodeType.TasteLine:
                    prefix = ReadOptionalString(props, "Prefix", propsPath, PrintTemplateNode.DefaultTastePrefix, allowEmpty: true);
                    break;

                case TemplateNodeType.ItemNameBlock:
                    if (TryGetProp(props, "Variant", out var variantElement))
                    {
                        if (variantElement.ValueKind == JsonValueKind.String
                            && TemplateVocabulary.TryParseItemNameVariant(variantElement.GetString(), out var parsedVariant))
                        {
                            variant = parsedVariant;
                        }
                        else
                        {
                            AddError(TemplateValidationReasons.Invalid("Variant"), $"{propsPath}.Variant");
                        }
                    }
                    else
                    {
                        AddError(TemplateValidationReasons.Required("Variant"), $"{propsPath}.Variant");
                    }

                    var defaultTasteInline = variant == TemplateItemNameVariant.DishWithTaste;
                    tasteInline = ReadBool(props, "TasteInline", propsPath, defaultTasteInline);
                    break;
            }

            // ── 子节点（Children：仅 Column/Row） ───────────────────────────
            var children = new List<PrintTemplateNode>();
            if (element.TryGetProperty("Children", out var childrenElement) && childrenElement.ValueKind != JsonValueKind.Null)
            {
                if (childrenElement.ValueKind != JsonValueKind.Array)
                {
                    AddError(TemplateValidationReasons.Invalid("Children"), $"{path}.Children");
                }
                else if (nodeType is not (TemplateNodeType.Column or TemplateNodeType.Row) && childrenElement.GetArrayLength() > 0)
                {
                    AddError(TemplateValidationReasons.Invalid("Children"), $"{path}.Children");
                }
                else if (nodeType is TemplateNodeType.Column or TemplateNodeType.Row)
                {
                    var index = 0;
                    foreach (var childElement in childrenElement.EnumerateArray())
                    {
                        var child = ParseNode(childElement, $"{path}.Children[{index}]");
                        if (child is not null)
                        {
                            children.Add(child);
                        }

                        index++;
                    }
                }
            }

            // ── 子模板（Child：仅 Repeat，必填） ────────────────────────────
            if (nodeType == TemplateNodeType.Repeat)
            {
                if (!element.TryGetProperty("Child", out var childElement) || childElement.ValueKind == JsonValueKind.Null)
                {
                    AddError(TemplateValidationReasons.Required("Child"), $"{path}.Child");
                }
                else
                {
                    repeatChild = ParseNode(childElement, $"{path}.Child");
                }
            }
            else if (element.TryGetProperty("Child", out var extraChild) && extraChild.ValueKind != JsonValueKind.Null)
            {
                AddError(TemplateValidationReasons.Invalid("Child"), $"{path}.Child");
            }

            return new PrintTemplateNode
            {
                Type = nodeType,
                Children = children,
                Child = repeatChild,
                Size = size,
                Align = align,
                IndentCols = indentCols,
                SuppressWhenEmpty = suppressWhenEmpty,
                Dual = dual,
                GapDots = gapDots,
                Key = key,
                Args = args,
                Name = name,
                Format = format,
                Char = dividerChar,
                Lines = lines,
                Collection = collection,
                Columns = columns,
                WrapRule = wrapRule,
                Prefix = prefix,
                Variant = variant,
                TasteInline = tasteInline,
            };
        }

        private bool TryGetNodeType(JsonElement element, string path, out TemplateNodeType nodeType)
        {
            nodeType = default;
            if (!element.TryGetProperty("Type", out var typeElement))
            {
                AddError(TemplateValidationReasons.Required("Type"), $"{path}.Type");
                return false;
            }

            if (typeElement.ValueKind != JsonValueKind.String)
            {
                AddError(TemplateValidationReasons.Invalid("Type"), $"{path}.Type");
                return false;
            }

            var typeName = typeElement.GetString();
            if (typeName is nameof(TemplateNodeType.Column) || typeName is nameof(TemplateNodeType.Row)
                || typeName is nameof(TemplateNodeType.Text) || typeName is nameof(TemplateNodeType.Var)
                || typeName is nameof(TemplateNodeType.Divider) || typeName is nameof(TemplateNodeType.Spacer)
                || typeName is nameof(TemplateNodeType.Repeat) || typeName is nameof(TemplateNodeType.TableHeader)
                || typeName is nameof(TemplateNodeType.TableRow) || typeName is nameof(TemplateNodeType.TasteLine)
                || typeName is nameof(TemplateNodeType.ItemNameBlock))
            {
                nodeType = Enum.Parse<TemplateNodeType>(typeName!, ignoreCase: false);
                return true;
            }

            // Barcode / Qr：V1 保留未实现 → 专用拒绝理由（设计 §4.2 / C9 / Q5）
            if (typeName is "Barcode" or "Qr")
            {
                AddError(TemplateValidationReasons.UnsupportedNode(typeName), $"{path}.Type");
                return false;
            }

            AddError(TemplateValidationReasons.UnknownNode(typeName), $"{path}.Type");
            return false;
        }

        private void ValidateTextKey(string key, string path)
        {
            if (LanguageKeys is null)
            {
                return;
            }

            if (!key.StartsWith(TemplateVocabulary.KeyPrefix, StringComparison.Ordinal) || !LanguageKeys.Contains(key))
            {
                AddError(TemplateValidationReasons.UnknownKey(key), path);
            }
        }

        private IReadOnlyDictionary<string, string> ReadArgs(JsonElement? props, string propsPath)
        {
            if (!TryGetProp(props, "Args", out var argsElement) || argsElement.ValueKind == JsonValueKind.Null)
            {
                return PrintTemplateNode.EmptyArgs;
            }

            if (argsElement.ValueKind != JsonValueKind.Object)
            {
                AddError(TemplateValidationReasons.Invalid("Args"), $"{propsPath}.Args");
                return PrintTemplateNode.EmptyArgs;
            }

            var args = new OrderedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in argsElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String)
                {
                    AddError(TemplateValidationReasons.Invalid("Args"), $"{propsPath}.Args");
                    continue;
                }

                var value = property.Value.GetString();
                if (string.IsNullOrEmpty(property.Name) || string.IsNullOrEmpty(value))
                {
                    AddError(TemplateValidationReasons.Invalid("Args"), $"{propsPath}.Args");
                    continue;
                }

                args[property.Name] = value;
                AddVariable(value);
                if (!TemplateVocabulary.IsKnownVariable(value))
                {
                    AddError(TemplateValidationReasons.UnknownVariable(value), $"{propsPath}.Args.{property.Name}");
                }
            }

            return args;
        }

        private IReadOnlyList<TemplateColumn> ReadColumns(JsonElement? props, string propsPath)
        {
            if (!TryGetProp(props, "Columns", out var columnsElement))
            {
                AddError(TemplateValidationReasons.Required("Columns"), $"{propsPath}.Columns");
                return PrintTemplateNode.EmptyColumns;
            }

            if (columnsElement.ValueKind != JsonValueKind.Array || columnsElement.GetArrayLength() == 0)
            {
                AddError(TemplateValidationReasons.Invalid("Columns"), $"{propsPath}.Columns");
                return PrintTemplateNode.EmptyColumns;
            }

            var columns = new List<TemplateColumn>();
            foreach (var item in columnsElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    AddError(TemplateValidationReasons.Invalid("Columns"), $"{propsPath}.Columns");
                    continue;
                }

                var columnName = item.GetString();
                if (!TemplateVocabulary.IsKnownColumn(columnName))
                {
                    AddError(TemplateValidationReasons.Invalid("Columns"), $"{propsPath}.Columns");
                    continue;
                }

                var column = Enum.Parse<TemplateColumn>(columnName!, ignoreCase: false);
                if (!columns.Contains(column))
                {
                    columns.Add(column);
                }
            }

            // Dish 与 Table 互斥（设计 §4.2）
            if (columns.Contains(TemplateColumn.Dish) && columns.Contains(TemplateColumn.Table))
            {
                AddError(TemplateValidationReasons.Invalid("Columns"), $"{propsPath}.Columns");
            }

            // §4.4-3 列宽超限：列必须在该 TemplateKind 的允许列集内（ItemSlip 不允许表格节点 → 空集）
            if (kind is { } templateKind)
            {
                var allowed = TemplateVocabulary.AllowedColumns(templateKind);
                foreach (var column in columns)
                {
                    if (!allowed.Contains(column))
                    {
                        AddError(
                            TemplateValidationReasons.ColumnNotAllowedFor(column.ToString()),
                            $"{propsPath}.Columns");
                    }
                }
            }

            return columns;
        }

        private string? ReadRequiredString(JsonElement? props, string name, string propsPath)
        {
            if (!TryGetProp(props, name, out var element) || element.ValueKind == JsonValueKind.Null)
            {
                AddError(TemplateValidationReasons.Required(name), $"{propsPath}.{name}");
                return null;
            }

            if (element.ValueKind != JsonValueKind.String)
            {
                AddError(TemplateValidationReasons.Invalid(name), $"{propsPath}.{name}");
                return null;
            }

            var value = element.GetString();
            if (string.IsNullOrEmpty(value))
            {
                AddError(TemplateValidationReasons.Invalid(name), $"{propsPath}.{name}");
                return null;
            }

            return value;
        }

        private string ReadOptionalString(JsonElement? props, string name, string propsPath, string defaultValue, bool allowEmpty)
        {
            if (!TryGetProp(props, name, out var element) || element.ValueKind == JsonValueKind.Null)
            {
                return defaultValue;
            }

            if (element.ValueKind != JsonValueKind.String)
            {
                AddError(TemplateValidationReasons.Invalid(name), $"{propsPath}.{name}");
                return defaultValue;
            }

            var value = element.GetString()!;
            if (!allowEmpty && value.Length == 0)
            {
                AddError(TemplateValidationReasons.Invalid(name), $"{propsPath}.{name}");
                return defaultValue;
            }

            return value;
        }

        private int ReadInt(JsonElement? props, string name, string propsPath, int min, int max, int defaultValue)
        {
            if (!TryGetProp(props, name, out var element) || element.ValueKind == JsonValueKind.Null)
            {
                return defaultValue;
            }

            if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var value)
                || value < min || value > max)
            {
                AddError(TemplateValidationReasons.Invalid(name), $"{propsPath}.{name}");
                return defaultValue;
            }

            return value;
        }

        private bool ReadBool(JsonElement? props, string name, string propsPath, bool defaultValue)
        {
            if (!TryGetProp(props, name, out var element) || element.ValueKind == JsonValueKind.Null)
            {
                return defaultValue;
            }

            if (element.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return element.GetBoolean();
            }

            AddError(TemplateValidationReasons.Invalid(name), $"{propsPath}.{name}");
            return defaultValue;
        }

        private bool? ReadOptionalBool(JsonElement? props, string name, string propsPath)
        {
            if (!TryGetProp(props, name, out var element) || element.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (element.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return element.GetBoolean();
            }

            AddError(TemplateValidationReasons.Invalid(name), $"{propsPath}.{name}");
            return null;
        }

        private TemplateAlign ReadAlign(JsonElement? props, string propsPath)
        {
            if (!TryGetProp(props, "Align", out var element) || element.ValueKind == JsonValueKind.Null)
            {
                return TemplateAlign.Left;
            }

            if (element.ValueKind == JsonValueKind.String
                && TemplateVocabulary.TryParseAlign(element.GetString(), out var align))
            {
                return align;
            }

            AddError(TemplateValidationReasons.Invalid("Align"), $"{propsPath}.Align");
            return TemplateAlign.Left;
        }

        private TEnum ReadEnumProp<TEnum>(
            JsonElement? props,
            string name,
            string propsPath,
            TryParseEnumDelegate<TEnum> tryParse,
            TEnum defaultValue)
            where TEnum : struct, Enum
        {
            if (!TryGetProp(props, name, out var element) || element.ValueKind == JsonValueKind.Null)
            {
                return defaultValue;
            }

            if (element.ValueKind == JsonValueKind.String && tryParse(element.GetString(), out var value))
            {
                return value;
            }

            AddError(TemplateValidationReasons.Invalid(name), $"{propsPath}.{name}");
            return defaultValue;
        }

        private static bool TryGetProp(JsonElement? props, string name, out JsonElement element)
        {
            if (props is { } obj && obj.TryGetProperty(name, out element))
            {
                return true;
            }

            element = default;
            return false;
        }

        private static bool IsAllowedProp(TemplateNodeType nodeType, string propName)
        {
            if (CommonPropKeys.Contains(propName, StringComparer.Ordinal))
            {
                return true;
            }

            return nodeType switch
            {
                TemplateNodeType.Column => propName == "GapDots",
                TemplateNodeType.Row => false,
                TemplateNodeType.Text => propName is "Key" or "Args",
                TemplateNodeType.Var => propName is "Name" or "Format",
                TemplateNodeType.Divider => propName == "Char",
                TemplateNodeType.Spacer => propName == "Lines",
                TemplateNodeType.Repeat => propName == "Collection",
                TemplateNodeType.TableHeader => propName == "Columns",
                TemplateNodeType.TableRow => propName is "Columns" or "WrapRule",
                TemplateNodeType.TasteLine => propName == "Prefix",
                TemplateNodeType.ItemNameBlock => propName is "Variant" or "TasteInline",
                _ => false,
            };
        }
    }

    private delegate bool TryParseEnumDelegate<TEnum>(string? value, out TEnum result)
        where TEnum : struct, Enum;
}
