namespace Kds.Printing.Layout;

using System.Globalization;
using Kds.Printing.Fonts;
using Kds.Printing.Templates;

/// <summary>变量解析结果（主语言文本 + 副语言文本（双语文案可用时）+ 是否本地化变量）。</summary>
internal sealed record VarValue(string Primary, string? Secondary, bool IsLocalized);

/// <summary>本地化字段主/副语言解析结果。</summary>
internal sealed record LocalizedPair(string Primary, string? Secondary);

/// <summary><c>Text.Args</c> 的一项：变量引用（<see cref="VarValue"/>）或字面量（<see cref="Literal"/>）。</summary>
internal sealed record TextArg(string Name, VarValue? VarValue, string? Literal);

/// <summary>模板变量 / 本地化文本 / 表格单元格取值的共享解析器（设计 §4.3 / §6.2）。</summary>
/// <remarks>
/// Image（<see cref="LayoutEngine"/>）与 EscPos（<c>Rendering.EscPosRenderer</c>）共用本解析器，
/// 保证两种输出模式的变量取值、语言解析链（§6.2）与表格单元格语义完全一致。
/// </remarks>
internal sealed class LayoutValueResolver
{
    private readonly LayoutDocument _doc;
    private readonly string _primaryLang;
    private readonly string? _secondaryLang;
    private readonly bool _dualActive;

    /// <summary>构造解析器。</summary>
    /// <param name="doc">布局输入文档（Meta / Items / Totals / LanguagePacks）。</param>
    /// <param name="primaryLang">生效主语言（已归一：空则 zh-CN）。</param>
    /// <param name="secondaryLang">生效副语言（<paramref name="dualActive"/> 为 false 时可为 null）。</param>
    /// <param name="dualActive">双语是否生效（设计 §6.2 副语言缺失抑制后）。</param>
    public LayoutValueResolver(LayoutDocument doc, string primaryLang, string? secondaryLang, bool dualActive)
    {
        _doc = doc ?? throw new ArgumentNullException(nameof(doc));
        _primaryLang = primaryLang;
        _secondaryLang = secondaryLang;
        _dualActive = dualActive;
    }

    /// <summary>生效主语言。</summary>
    public string PrimaryLang => _primaryLang;

    /// <summary>生效副语言（仅 <see cref="DualActive"/> 时有意义）。</summary>
    public string? SecondaryLang => _secondaryLang;

    /// <summary>双语是否生效。</summary>
    public bool DualActive => _dualActive;

    /// <summary>解析 <c>Text.Args</c>：值是 §4.3 变量名则取当前作用域变量值，否则作字面量。</summary>
    /// <param name="node">Text 节点（取 <see cref="PrintTemplateNode.Args"/>）。</param>
    /// <param name="item">当前明细作用域（顶层可为 null）。</param>
    public IReadOnlyList<TextArg> ResolveArgs(PrintTemplateNode node, LayoutItem? item)
    {
        if (node.Args.Count == 0)
            return [];

        var list = new List<TextArg>(node.Args.Count);
        foreach (var pair in node.Args)
        {
            if (TemplateVocabulary.IsKnownVariable(pair.Value))
                list.Add(new TextArg(pair.Key, ResolveVar(pair.Value, item, dateFormat: null), null));
            else
                list.Add(new TextArg(pair.Key, null, pair.Value));
        }

        return list;
    }

    /// <summary>用语言包 key + 占位符实参拼出静态文本（§6.2：主/副语言各取各的语言包与变量值）。</summary>
    /// <param name="key">语言包 key。</param>
    /// <param name="lang">目标语言。</param>
    /// <param name="args">占位符实参。</param>
    /// <param name="secondary">是否取副语言值。</param>
    public string BuildText(string key, string lang, IReadOnlyList<TextArg> args, bool secondary)
    {
        var text = _doc.LanguagePacks.Resolve(key, lang, _doc.StoreMainLang, _doc.StoreDefaultLang);
        foreach (var arg in args)
        {
            var value = secondary
                ? (arg.VarValue is null ? arg.Literal ?? string.Empty : arg.VarValue.Secondary ?? string.Empty)
                : (arg.VarValue is null ? arg.Literal ?? string.Empty : arg.VarValue.Primary);
            text = text.Replace("{" + arg.Name + "}", value, StringComparison.Ordinal);
        }

        return text;
    }

    /// <summary>按 §4.3 变量表解析变量值。</summary>
    /// <param name="name">变量名。</param>
    /// <param name="item">当前明细作用域。</param>
    /// <param name="dateFormat">时间变量格式（null 取缺省 <c>yyyy-MM-dd HH:mm:ss</c>）。</param>
    public VarValue ResolveVar(string name, LayoutItem? item, string? dateFormat)
    {
        var meta = _doc.Meta;
        switch (name)
        {
            case "StoreName":
                return NonLocalized(meta.StoreName ?? string.Empty);
            case "StationName":
                return LocalizedVar(LocalizedText(meta.StationName));
            case "StageName":
                return StageNameVar(meta.Stage);
            case "TableNo":
                return LocalizedVar(LocalizedText(meta.TableNo));
            case "TableNos":
                return LocalizedVar(LocalizedText(meta.TableNos ?? meta.TableNo));
            case "PosOrderNo":
                return NonLocalized(meta.PosOrderNo ?? string.Empty);
            case "OrderSeq":
                return NonLocalized(meta.OrderSeq.ToString(CultureInfo.InvariantCulture));
            case "DishName":
                return LocalizedVar(DishPair(item));
            case "Qty":
                return NonLocalized(FormatNumber(item?.Qty ?? 0m));
            case "Unit":
                return UnitVar(item);
            case "Spec":
                return NonLocalized(item?.Spec ?? string.Empty);
            case "Remark":
                return NonLocalized(item?.Remark ?? string.Empty);
            case "Taste":
                return LocalizedVar(TastePair(item));
            case "Method":
                return LocalizedVar(LocalizedText(item?.Method ?? LayoutLocalizedText.Empty));
            case "DishNameWithTaste":
                return DishNameWithTasteVar(item);
            case "ComboLabel":
                return LocalizedVar(LocalizedText(item?.ComboLabel ?? LayoutLocalizedText.Empty));
            case "TotalQty":
                return NonLocalized(FormatNumber(TotalQtyValue(item)));
            case "ItemCount":
                return NonLocalized(ItemCountValue().ToString(CultureInfo.InvariantCulture));
            case "OperatorName":
                return NonLocalized(meta.OperatorName ?? string.Empty);
            case "OrderCreateTime":
                return TimeVar(meta.OrderCreateTime, dateFormat);
            case "PrintTime":
                return TimeVar(meta.PrintTime, dateFormat);
            case "WaitDuration":
                return DurationVar(meta.WaitDuration);
            case "Flags":
                return NonLocalized(meta.Flags ?? string.Empty);
            case "PrintIndex":
                return NonLocalized(meta.PrintIndex.ToString(CultureInfo.InvariantCulture));
            default:
                return NonLocalized(string.Empty);
        }
    }

    /// <summary>本地化字段的主/副语言解析（§6.2）。</summary>
    /// <param name="value">本地化文本。</param>
    public LocalizedPair LocalizedText(LayoutLocalizedText value)
    {
        var primary = value.ResolvePrimary(_primaryLang, _doc.StoreMainLang, _doc.StoreDefaultLang);
        var secondary = _dualActive ? value.ResolveSecondary(_secondaryLang, primary) : null;
        return new LocalizedPair(primary, secondary);
    }

    /// <summary><c>DishName</c> 解析（主语言为空时回退 <c>MergeBaseName</c>，副语言视为缺失）。</summary>
    /// <param name="item">当前明细。</param>
    public LocalizedPair DishPair(LayoutItem? item)
    {
        var pair = LocalizedText(item?.DishName ?? LayoutLocalizedText.Empty);
        if (string.IsNullOrEmpty(pair.Primary) && !string.IsNullOrEmpty(item?.MergeBaseName))
            return new LocalizedPair(item!.MergeBaseName!, null); // 单语言回退：副语言视为缺失
        return pair;
    }

    /// <summary>桌台显示名解析（明细无桌台时回退 <c>Meta.TableNo</c>）。</summary>
    /// <param name="item">当前明细。</param>
    public LocalizedPair TablePair(LayoutItem? item)
    {
        var pair = LocalizedText(item?.TableNo ?? LayoutLocalizedText.Empty);
        if (string.IsNullOrEmpty(pair.Primary))
            pair = LocalizedText(_doc.Meta.TableNo);
        return pair;
    }

    /// <summary>做法解析（<c>Taste</c>）。</summary>
    /// <param name="item">当前明细。</param>
    public LocalizedPair TastePair(LayoutItem? item) =>
        LocalizedText(item?.Taste ?? LayoutLocalizedText.Empty);

    /// <summary><c>ItemNameBlock</c> 的主/副语言文本（设计 §4.2 <c>Variant</c>）。</summary>
    /// <param name="node">ItemNameBlock 节点。</param>
    /// <param name="item">当前明细。</param>
    public NameBlockText NameBlockTextFor(PrintTemplateNode node, LayoutItem? item)
    {
        var variant = node.Variant ?? TemplateItemNameVariant.Dish;
        switch (variant)
        {
            case TemplateItemNameVariant.Dish:
            {
                var dish = DishPair(item);
                var missing = _dualActive && !string.IsNullOrEmpty(dish.Primary) && dish.Secondary is null;
                return new NameBlockText(dish.Primary, dish.Secondary, missing);
            }

            case TemplateItemNameVariant.Table:
            {
                var table = TablePair(item);
                var missing = _dualActive && !string.IsNullOrEmpty(table.Primary) && table.Secondary is null;
                return new NameBlockText(table.Primary, table.Secondary, missing);
            }

            case TemplateItemNameVariant.DishWithTaste:
            {
                var dish = DishPair(item);
                var taste = TastePair(item);
                var hasTaste = !string.IsNullOrEmpty(taste.Primary);

                string primary;
                if (string.IsNullOrEmpty(dish.Primary))
                    primary = taste.Primary;
                else if (node.TasteInline && hasTaste)
                    primary = $"{dish.Primary}（{taste.Primary}）";
                else
                    primary = dish.Primary;

                string? secondary = null;
                var missing = false;
                if (_dualActive && !string.IsNullOrEmpty(primary))
                {
                    if (dish.Secondary is null)
                    {
                        if (!string.IsNullOrEmpty(dish.Primary))
                        {
                            missing = true;
                        }
                        else
                        {
                            secondary = taste.Secondary;
                            if (hasTaste && taste.Secondary is null)
                                missing = true;
                        }
                    }
                    else if (node.TasteInline && hasTaste)
                    {
                        if (taste.Secondary is null)
                        {
                            missing = true;
                            secondary = dish.Secondary;
                        }
                        else
                        {
                            secondary = $"{dish.Secondary}（{taste.Secondary}）";
                        }
                    }
                    else
                    {
                        secondary = dish.Secondary;
                    }
                }

                return new NameBlockText(primary, secondary, missing);
            }

            default:
                return new NameBlockText(string.Empty, null, AnyFieldMissing: false);
        }
    }

    /// <summary>表格单元格主语言文本（<c>Dish/Table/Taste/Unit/Qty</c>；含 <c>TasteLayout=Inline</c> 内联全角括号）。</summary>
    /// <param name="column">列。</param>
    /// <param name="item">当前明细。</param>
    public string PrimaryCellText(TemplateColumn column, LayoutItem item)
    {
        switch (column)
        {
            case TemplateColumn.Dish:
            {
                var dish = DishPair(item).Primary;
                var taste = TastePair(item).Primary;
                if (_doc.TasteLayout == TemplateTasteLayout.Inline && !string.IsNullOrEmpty(taste))
                {
                    if (string.IsNullOrEmpty(dish))
                        return taste;
                    return $"{dish}（{taste}）";
                }

                return dish;
            }

            case TemplateColumn.Table:
            {
                var table = TablePair(item).Primary;
                var taste = TastePair(item).Primary;
                if (_doc.TasteLayout == TemplateTasteLayout.Inline && !string.IsNullOrEmpty(taste) && !string.IsNullOrEmpty(table))
                    return $"{table}（{taste}）";
                return table;
            }

            case TemplateColumn.Taste:
                return TastePair(item).Primary;

            case TemplateColumn.Unit:
                return UnitText(item, _primaryLang);

            case TemplateColumn.Qty:
                return FormatNumber(item.Qty);

            default:
                return string.Empty;
        }
    }

    /// <summary>表格单元格副语言文本（仅 <c>Dish/Table/Taste</c> 可本地化；Unit/Qty 返回 null）。</summary>
    /// <param name="column">列。</param>
    /// <param name="item">当前明细。</param>
    /// <param name="anyMissing">发现某字段副语言缺失时置 true。</param>
    public string? SecondaryCellText(TemplateColumn column, LayoutItem item, ref bool anyMissing)
    {
        switch (column)
        {
            case TemplateColumn.Dish:
            {
                var dish = DishPair(item);
                if (dish.Secondary is null)
                {
                    if (!string.IsNullOrEmpty(dish.Primary))
                        anyMissing = true;
                    return null;
                }

                if (_doc.TasteLayout == TemplateTasteLayout.Inline)
                {
                    var taste = TastePair(item);
                    if (!string.IsNullOrEmpty(taste.Primary) && !string.IsNullOrEmpty(dish.Primary))
                    {
                        if (taste.Secondary is null)
                        {
                            anyMissing = true;
                            return dish.Secondary;
                        }

                        return $"{dish.Secondary}（{taste.Secondary}）";
                    }
                }

                return dish.Secondary;
            }

            case TemplateColumn.Table:
            {
                var table = TablePair(item);
                if (table.Secondary is null)
                {
                    if (!string.IsNullOrEmpty(table.Primary))
                        anyMissing = true;
                    return null;
                }

                if (_doc.TasteLayout == TemplateTasteLayout.Inline)
                {
                    var taste = TastePair(item);
                    if (!string.IsNullOrEmpty(taste.Primary) && !string.IsNullOrEmpty(table.Primary))
                    {
                        if (taste.Secondary is null)
                        {
                            anyMissing = true;
                            return table.Secondary;
                        }

                        return $"{table.Secondary}（{taste.Secondary}）";
                    }
                }

                return table.Secondary;
            }

            case TemplateColumn.Taste:
            {
                var taste = TastePair(item);
                if (taste.Secondary is null)
                {
                    if (!string.IsNullOrEmpty(taste.Primary))
                        anyMissing = true;
                    return null;
                }

                return taste.Secondary;
            }

            default:
                // Unit / Qty 无本地化内容，副行不重复（设计 §6.3）。
                return null;
        }
    }

    /// <summary>单位文本（明细 <c>Unit</c> 空 ⇒ 语言包 <c>print.unit.default</c>）。</summary>
    /// <param name="item">当前明细。</param>
    /// <param name="lang">目标语言。</param>
    public string UnitText(LayoutItem item, string lang)
    {
        if (!string.IsNullOrEmpty(item.Unit))
            return item.Unit;
        return _doc.LanguagePacks.Resolve("print.unit.default", lang, _doc.StoreMainLang, _doc.StoreDefaultLang);
    }

    /// <summary>数值格式化（<c>0.###</c>，InvariantCulture）。</summary>
    /// <param name="value">数值。</param>
    public static string FormatNumber(decimal value) =>
        value.ToString("0.###", CultureInfo.InvariantCulture);

    private VarValue NonLocalized(string text) =>
        new(text, _dualActive ? text : null, IsLocalized: false);

    private VarValue LocalizedVar(LocalizedPair pair) =>
        new(pair.Primary, pair.Secondary, IsLocalized: true);

    private VarValue StageNameVar(string? stage)
    {
        if (string.IsNullOrEmpty(stage))
            return new VarValue(string.Empty, null, IsLocalized: true);

        var key = "status.stage." + stage;
        var primary = _doc.LanguagePacks.Resolve(key, _primaryLang, _doc.StoreMainLang, _doc.StoreDefaultLang);
        string? secondary = null;
        if (_dualActive)
        {
            var value = _doc.LanguagePacks.Resolve(key, _secondaryLang, _doc.StoreMainLang, _doc.StoreDefaultLang);
            if (!string.Equals(value, primary, StringComparison.Ordinal))
                secondary = value;
        }

        return new VarValue(primary, secondary, IsLocalized: true);
    }

    private VarValue UnitVar(LayoutItem? item)
    {
        var unit = item?.Unit;
        if (!string.IsNullOrEmpty(unit))
            return NonLocalized(unit);

        var primary = _doc.LanguagePacks.Resolve("print.unit.default", _primaryLang, _doc.StoreMainLang, _doc.StoreDefaultLang);
        var secondary = _dualActive
            ? _doc.LanguagePacks.Resolve("print.unit.default", _secondaryLang!, _doc.StoreMainLang, _doc.StoreDefaultLang)
            : null;
        return new VarValue(primary, secondary, IsLocalized: false);
    }

    private VarValue DishNameWithTasteVar(LayoutItem? item)
    {
        var dish = DishPair(item);
        var taste = TastePair(item);

        var primary = string.IsNullOrEmpty(taste.Primary)
            ? dish.Primary
            : string.IsNullOrEmpty(dish.Primary)
                ? taste.Primary
                : $"{dish.Primary}（{taste.Primary}）";

        string? secondary = null;
        if (_dualActive)
        {
            if (dish.Secondary is not null)
            {
                secondary = string.IsNullOrEmpty(taste.Secondary)
                    ? dish.Secondary
                    : $"{dish.Secondary}（{taste.Secondary}）";
            }
            else if (string.IsNullOrEmpty(dish.Primary) && taste.Secondary is not null)
            {
                secondary = taste.Secondary;
            }
        }

        return new VarValue(primary, secondary, IsLocalized: true);
    }

    private VarValue TimeVar(DateTimeOffset? value, string? format)
    {
        if (value is null)
            return NonLocalized(string.Empty);
        var text = value.Value.ToString(format ?? PrintTemplateNode.DefaultDateFormat, CultureInfo.InvariantCulture);
        return NonLocalized(text);
    }

    private VarValue DurationVar(TimeSpan? value)
    {
        if (value is null)
            return NonLocalized(string.Empty);
        return NonLocalized(value.Value.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture));
    }

    private decimal TotalQtyValue(LayoutItem? item)
    {
        if (_doc.TemplateKind == TemplateKind.ItemSummary)
        {
            if (_doc.Totals.TotalQty != 0m)
                return _doc.Totals.TotalQty;
            var sum = 0m;
            foreach (var it in _doc.Items)
                sum += it.Qty;
            return sum;
        }

        return item?.Qty ?? _doc.Totals.TotalQty;
    }

    private int ItemCountValue()
    {
        if (_doc.Totals.ItemCount > 0)
            return _doc.Totals.ItemCount;
        return _doc.TemplateKind == TemplateKind.ItemSummary ? 1 : _doc.Items.Count;
    }
}

/// <summary><c>ItemNameBlock</c> 的主/副语言文本（含副语言字段缺失标记）。</summary>
/// <param name="Primary">主语言文本。</param>
/// <param name="Secondary">副语言文本（缺失为 null）。</param>
/// <param name="AnyFieldMissing">副语言字段缺失（用于 <c>SecondaryMissing</c> 告警）。</param>
internal sealed record NameBlockText(string Primary, string? Secondary, bool AnyFieldMissing);
