namespace Kds.Printing.Layout;

using System.Globalization;
using Kds.Printing.Fonts;
using Kds.Printing.Rules;
using Kds.Printing.Templates;

/// <summary>
/// 布局引擎（设计 §3.1 / §3.5–§3.7 / §6.3）：遍历模板树产出
/// <see cref="LayoutPage"/>（<c>Rows[] { Runs[] { Text, FontId, FontPx, ScaleX, X, BaselineY, … } }</c>）。
/// <para>
/// 底边对齐在 Row 级统一算 baseline（H1，<see cref="BaselineLayout"/>）：同一物理行所有 run 共用
/// <c>BaselineY = Row.Top + max(run.Ascent)</c>。折行统一走 <see cref="LineBreaker"/>（§3.6）。
/// 本引擎<b>只产出坐标与文本，不画像素</b>。
/// </para>
/// </summary>
public sealed class LayoutEngine
{
    private readonly TextWidthMeasurer _measurer;
    private readonly FontResolver _resolver;
    private readonly LineBreaker _breaker;

    /// <summary>构造布局引擎。</summary>
    /// <param name="measurer">文本度量器（字体回退链 + Round3）。</param>
    /// <param name="resolver">字体解析器（逐字回退切分；<see cref="LayoutDocument.RenderMode"/> = EscPos 时不用）。</param>
    public LayoutEngine(TextWidthMeasurer measurer, FontResolver resolver)
    {
        _measurer = measurer ?? throw new ArgumentNullException(nameof(measurer));
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _breaker = new LineBreaker(_measurer);
    }

    /// <summary>按文档配置布局一页。</summary>
    /// <param name="document">布局输入文档。</param>
    /// <returns>布局页（行 / run 坐标 + Warnings）。</returns>
    public LayoutPage Layout(LayoutDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var session = new Session(this, document);
        return session.Run();
    }

    private sealed class Session
    {
        private readonly LayoutEngine _engine;
        private readonly LayoutDocument _doc;
        private readonly PaperLayout _paper;
        private readonly HashSet<string> _warningSet = new(StringComparer.Ordinal);
        private readonly List<string> _warnings = [];
        private readonly List<LayoutRow> _rows = [];
        private readonly string _primaryLang;
        private readonly string? _secondaryLang;
        private readonly bool _dualActive;
        private readonly LayoutValueResolver _values;
        private int _y;

        public Session(LayoutEngine engine, LayoutDocument document)
        {
            _engine = engine;
            _doc = document;
            _paper = PaperLayout.For(document.PaperWidth);

            _primaryLang = string.IsNullOrEmpty(document.EffectivePrimaryLang)
                ? FontCatalog.LangZhCn
                : document.EffectivePrimaryLang;

            if (document.LangMode == TemplateLangMode.Dual)
            {
                _secondaryLang = document.SecondaryLang;
                if (string.IsNullOrEmpty(_secondaryLang)
                    || string.Equals(_secondaryLang, _primaryLang, StringComparison.Ordinal))
                {
                    // §6.2 副语言缺失抑制：解析为空或与主语言相同 → 不出副行，记一次 Warnings。
                    RecordSecondaryMissing();
                    _dualActive = false;
                }
                else
                {
                    _dualActive = true;
                }
            }
            else
            {
                _dualActive = false;
            }

            _values = new LayoutValueResolver(document, _primaryLang, _secondaryLang, _dualActive);
        }

        public LayoutPage Run()
        {
            // 顶层作用域也带「当前明细」：ItemSlip 模板不包 Repeat，直接引用 Qty/Unit/DishName 等明细变量；
            // ItemSummary 标题引用 DishName/TotalQty；OrderSummary 顶层只用 Meta/Totals 变量（有明细时取首条作作用域）。
            var rootItem = _doc.Items.Count > 0 ? _doc.Items[0] : null;
            RenderNode(_doc.Template.Root, rootItem);
            return new LayoutPage(_doc.PaperWidth, _paper.WidthDots, _y, _rows, _warnings);
        }

        // ── 基础工具 ──────────────────────────────────────────────────────────

        private TextRunStyle StyleOf(int size, string lang, decimal scale = 1m) => new()
        {
            Lang = lang,
            Size = size,
            FontBinding = _doc.FontBindings,
            RenderMode = _doc.RenderMode,
            FontScale = scale,
        };

        private void AddWarning(string warning)
        {
            if (_warningSet.Add(warning))
                _warnings.Add(warning);
        }

        private void AddWarnings(IEnumerable<string> warnings)
        {
            foreach (var warning in warnings)
                AddWarning(warning);
        }

        private void RecordSecondaryMissing() => AddWarning($"SecondaryMissing:{_secondaryLang ?? string.Empty}");

        private decimal MeasureText(string? text, TextRunStyle style)
        {
            if (string.IsNullOrEmpty(text))
                return 0m;
            var sink = new List<string>();
            var width = _engine._measurer.Measure(text, style, sink);
            AddWarnings(sink);
            return width;
        }

        private void RecordNameBlockMissing(NameBlockText name)
        {
            if (name.Secondary is null || name.AnyFieldMissing)
                RecordSecondaryMissing();
        }

        // ── 节点分发 ──────────────────────────────────────────────────────────

        private void RenderNode(PrintTemplateNode node, LayoutItem? item)
        {
            switch (node.Type)
            {
                case TemplateNodeType.Column:
                    RenderColumn(node, item);
                    break;
                case TemplateNodeType.Row:
                    RenderRow(node, item);
                    break;
                case TemplateNodeType.Text:
                    RenderText(node, item);
                    break;
                case TemplateNodeType.Var:
                    RenderVar(node, item);
                    break;
                case TemplateNodeType.Divider:
                    EmitDivider(node.Char, node.Size, node.Align, node.IndentCols);
                    break;
                case TemplateNodeType.Spacer:
                    RenderSpacer(node);
                    break;
                case TemplateNodeType.Repeat:
                    RenderRepeat(node);
                    break;
                case TemplateNodeType.TableHeader:
                    RenderTableHeader(node);
                    break;
                case TemplateNodeType.TableRow:
                    RenderTableRow(node, item);
                    break;
                case TemplateNodeType.TasteLine:
                    RenderTasteLine(node, item);
                    break;
                case TemplateNodeType.ItemNameBlock:
                    RenderItemNameBlock(node, item);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(node), node.Type, "未知模板节点类型。");
            }
        }

        private void RenderColumn(PrintTemplateNode node, LayoutItem? item)
        {
            var first = true;
            foreach (var child in node.Children)
            {
                if (!first && node.GapDots > 0)
                    _y += node.GapDots;
                RenderNode(child, item);
                first = false;
            }
        }

        private void RenderRepeat(PrintTemplateNode node)
        {
            if (node.Child is null)
                return;
            foreach (var item in _doc.Items)
                RenderNode(node.Child, item);
        }

        private void RenderSpacer(PrintTemplateNode node)
        {
            var style = StyleOf(0, _primaryLang);
            for (var i = 0; i < node.Lines; i++)
                EmitBlankRow(style);
        }

        private void RenderText(PrintTemplateNode node, LayoutItem? item)
        {
            if (node.Key is null)
                return;

            var args = _values.ResolveArgs(node, item);
            var style = StyleOf(node.Size, _primaryLang);
            var indentDots = (decimal)node.IndentCols * PrintPaperWidth.ColDot;
            var budget = _paper.WidthDots - indentDots;

            var primary = _values.BuildText(node.Key, _primaryLang, args, secondary: false);
            if (string.IsNullOrEmpty(primary))
            {
                if (!node.SuppressWhenEmpty)
                    EmitBlankRow(style);
                return;
            }

            EmitTextBlock(primary, style, node.Align, LineBreaker.DefaultIndentCols, indentDots, budget);

            var localizedArgs = args
                .Where(a => a.VarValue is { IsLocalized: true } && !string.IsNullOrEmpty(a.VarValue.Primary))
                .ToList();
            if (!_dualActive || node.Dual == false || localizedArgs.Count == 0)
                return;

            var missing = localizedArgs.Any(a => a.VarValue!.Secondary is null);
            var available = localizedArgs.Any(a => a.VarValue!.Secondary is not null);
            if (missing)
                RecordSecondaryMissing();
            if (!available)
                return;

            var secondary = _values.BuildText(node.Key, _secondaryLang!, args, secondary: true);
            if (string.IsNullOrEmpty(secondary) || string.Equals(secondary, primary, StringComparison.Ordinal))
                return;

            EmitTextBlock(
                secondary,
                StyleOf(node.Size, _secondaryLang!, FontSizeTable.DualSecondaryScale),
                node.Align,
                LineBreaker.DefaultIndentCols,
                indentDots,
                budget,
                isSecondary: true);
        }

        private void RenderVar(PrintTemplateNode node, LayoutItem? item)
        {
            if (node.Name is null)
                return;

            var value = _values.ResolveVar(node.Name, item, node.Format);
            var style = StyleOf(node.Size, _primaryLang);
            var indentDots = (decimal)node.IndentCols * PrintPaperWidth.ColDot;
            var budget = _paper.WidthDots - indentDots;

            if (string.IsNullOrEmpty(value.Primary))
            {
                if (!node.SuppressWhenEmpty)
                    EmitBlankRow(style);
                return;
            }

            EmitTextBlock(value.Primary, style, node.Align, LineBreaker.DefaultIndentCols, indentDots, budget);

            // 只有含 LocalizedText 取值的节点参与双语（设计 §6.3）。
            if (!_dualActive || node.Dual == false || !value.IsLocalized)
                return;
            if (value.Secondary is null || string.Equals(value.Secondary, value.Primary, StringComparison.Ordinal))
            {
                RecordSecondaryMissing();
                return;
            }

            EmitTextBlock(
                value.Secondary,
                StyleOf(node.Size, _secondaryLang!, FontSizeTable.DualSecondaryScale),
                node.Align,
                LineBreaker.DefaultIndentCols,
                indentDots,
                budget,
                isSecondary: true);
        }

        private void RenderRow(PrintTemplateNode node, LayoutItem? item)
        {
            var primarySpans = new List<InlineSpan>();
            var secondarySpans = new List<InlineSpan>();
            var anyLocalizedContent = false;
            var anySecondaryAvailable = false;
            var anyMissing = false;
            var rowDualAllowed = _dualActive && node.Dual != false;
            var parenthesis = _doc.DualLayout == TemplateDualLayout.Parenthesis;

            foreach (var child in node.Children)
            {
                var childStyle = StyleOf(child.Size, _primaryLang);
                var dualAllowed = rowDualAllowed && child.Dual != false;

                switch (child.Type)
                {
                    case TemplateNodeType.Text:
                    {
                        if (child.Key is null)
                            break;
                        var args = _values.ResolveArgs(child, item);
                        var prim = _values.BuildText(child.Key, _primaryLang, args, secondary: false);
                        if (string.IsNullOrEmpty(prim) && child.SuppressWhenEmpty)
                            break;
                        primarySpans.Add(new InlineSpan(prim, childStyle));

                        var localizedArgs = args
                            .Where(a => a.VarValue is { IsLocalized: true } && !string.IsNullOrEmpty(a.VarValue.Primary))
                            .ToList();
                        if (!dualAllowed)
                            break;

                        if (localizedArgs.Count > 0)
                        {
                            anyLocalizedContent = true;
                            if (localizedArgs.Any(a => a.VarValue!.Secondary is null))
                                anyMissing = true;
                            var available = localizedArgs.Any(a => a.VarValue!.Secondary is not null);
                            var secText = available ? _values.BuildText(child.Key, _secondaryLang!, args, secondary: true) : null;
                            if (!string.IsNullOrEmpty(secText) && !string.Equals(secText, prim, StringComparison.Ordinal))
                            {
                                anySecondaryAvailable = true;
                                AppendSecondarySpans(primarySpans, secondarySpans, parenthesis, secText!, childStyle, child.Size);
                            }
                        }
                        else if (!parenthesis)
                        {
                            // 静态子节点在副行用副语言语言包重渲染（Row 整体参与双语时）。
                            var secStatic = _values.BuildText(child.Key, _secondaryLang!, args, secondary: true);
                            if (!string.IsNullOrEmpty(secStatic) && !string.Equals(secStatic, prim, StringComparison.Ordinal))
                                secondarySpans.Add(new InlineSpan(secStatic, SecondaryStyle(child.Size), IsSecondary: true));
                        }

                        break;
                    }

                    case TemplateNodeType.Var:
                    {
                        if (child.Name is null)
                            break;
                        var value = _values.ResolveVar(child.Name, item, child.Format);
                        if (string.IsNullOrEmpty(value.Primary) && child.SuppressWhenEmpty)
                            break;
                        primarySpans.Add(new InlineSpan(value.Primary, childStyle));
                        if (!dualAllowed)
                            break;

                        if (value.IsLocalized)
                        {
                            if (string.IsNullOrEmpty(value.Primary))
                                break;
                            anyLocalizedContent = true;
                            if (value.Secondary is null)
                            {
                                anyMissing = true;
                            }
                            else if (!string.Equals(value.Secondary, value.Primary, StringComparison.Ordinal))
                            {
                                anySecondaryAvailable = true;
                                AppendSecondarySpans(primarySpans, secondarySpans, parenthesis, value.Secondary, childStyle, child.Size);
                            }
                            else
                            {
                                anyMissing = true;
                            }
                        }
                        else if (value.Secondary is not null && value.Secondary.Length > 0 && !parenthesis)
                        {
                            secondarySpans.Add(new InlineSpan(value.Secondary, SecondaryStyle(child.Size), IsSecondary: true));
                        }

                        break;
                    }

                    case TemplateNodeType.ItemNameBlock:
                    {
                        var name = _values.NameBlockTextFor(child, item);
                        if (string.IsNullOrEmpty(name.Primary) && child.SuppressWhenEmpty)
                            break;
                        primarySpans.Add(new InlineSpan(name.Primary, childStyle));
                        if (!dualAllowed)
                            break;

                        if (string.IsNullOrEmpty(name.Primary))
                            break;
                        anyLocalizedContent = true;
                        if (name.Secondary is null || name.AnyFieldMissing)
                            anyMissing = true;
                        if (name.Secondary is not null && !string.Equals(name.Secondary, name.Primary, StringComparison.Ordinal))
                        {
                            anySecondaryAvailable = true;
                            AppendSecondarySpans(primarySpans, secondarySpans, parenthesis, name.Secondary, childStyle, child.Size);
                        }

                        break;
                    }
                }
            }

            if (primarySpans.Count == 0)
                return;

            var indentDots = (decimal)node.IndentCols * PrintPaperWidth.ColDot;
            var budget = _paper.WidthDots - indentDots;
            EmitInlineSpans(primarySpans, node.Align, LineBreaker.DefaultIndentCols, indentDots, budget);

            if (!rowDualAllowed)
                return;
            if (anyMissing)
                RecordSecondaryMissing();
            if (!anyLocalizedContent || !anySecondaryAvailable || secondarySpans.Count == 0 || parenthesis)
                return;

            EmitInlineSpans(secondarySpans, node.Align, LineBreaker.DefaultIndentCols, indentDots, budget);
        }

        private TextRunStyle SecondaryStyle(int size) => StyleOf(size, _secondaryLang!, FontSizeTable.DualSecondaryScale);

        private void AppendSecondarySpans(
            List<InlineSpan> primarySpans,
            List<InlineSpan> secondarySpans,
            bool parenthesis,
            string secondaryText,
            TextRunStyle primaryStyle,
            int size)
        {
            if (parenthesis)
            {
                // §6.3 Parenthesis：主文本 run 之后同一行追加（副语言文本）；全角括号用主语言字体，括号内副文本 0.75× 副字体。
                primarySpans.Add(new InlineSpan("（", primaryStyle));
                primarySpans.Add(new InlineSpan(secondaryText, SecondaryStyle(size), IsSecondary: true));
                primarySpans.Add(new InlineSpan("）", primaryStyle));
            }
            else
            {
                secondarySpans.Add(new InlineSpan(secondaryText, SecondaryStyle(size), IsSecondary: true));
            }
        }

        private void RenderTasteLine(PrintTemplateNode node, LayoutItem? item)
        {
            // TasteLine 仅在 TasteLayout = OwnLine 时生效（设计 §4.2 末注）。
            if (_doc.TasteLayout != TemplateTasteLayout.OwnLine || item is null)
                return;

            var taste = _values.TastePair(item);
            if (string.IsNullOrEmpty(taste.Primary))
                return; // 内容为空不出行

            var prefix = node.Prefix ?? PrintTemplateNode.DefaultTastePrefix;
            var style = StyleOf(node.Size, _primaryLang);
            var indentDots = (decimal)node.IndentCols * PrintPaperWidth.ColDot;
            var budget = _paper.WidthDots - indentDots;

            EmitTextBlock(prefix + taste.Primary, style, node.Align, LineBreaker.DefaultIndentCols, indentDots, budget);

            if (!_dualActive || node.Dual == false)
                return;
            if (taste.Secondary is null)
            {
                RecordSecondaryMissing();
                return;
            }

            EmitTextBlock(
                prefix + taste.Secondary,
                SecondaryStyle(node.Size),
                node.Align,
                LineBreaker.DefaultIndentCols,
                indentDots,
                budget,
                isSecondary: true);
        }

        private void RenderItemNameBlock(PrintTemplateNode node, LayoutItem? item)
        {
            var name = _values.NameBlockTextFor(node, item);
            var style = StyleOf(node.Size, _primaryLang);
            var indentDots = (decimal)node.IndentCols * PrintPaperWidth.ColDot;
            var budget = _paper.WidthDots - indentDots;

            if (string.IsNullOrEmpty(name.Primary))
            {
                if (!node.SuppressWhenEmpty)
                    EmitBlankRow(style);
                return;
            }

            var dualAllowed = _dualActive && node.Dual != false;
            if (dualAllowed)
                RecordNameBlockMissing(name);

            if (dualAllowed
                && _doc.DualLayout == TemplateDualLayout.Parenthesis
                && name.Secondary is not null
                && !string.Equals(name.Secondary, name.Primary, StringComparison.Ordinal))
            {
                var secStyle = SecondaryStyle(node.Size);
                var spans = new List<InlineSpan>
                {
                    new(name.Primary, style),
                    new("（", style),
                    new(name.Secondary, secStyle, IsSecondary: true),
                    new("）", style),
                };
                EmitInlineSpans(spans, node.Align, LineBreaker.DefaultIndentCols, indentDots, budget);
                return;
            }

            EmitTextBlock(name.Primary, style, node.Align, LineBreaker.DefaultIndentCols, indentDots, budget);
            if (!dualAllowed || name.Secondary is null || string.Equals(name.Secondary, name.Primary, StringComparison.Ordinal))
                return;

            EmitTextBlock(name.Secondary, SecondaryStyle(node.Size), node.Align, LineBreaker.DefaultIndentCols, indentDots, budget, isSecondary: true);
        }

        private void EmitDivider(string? charOverride, int size, TemplateAlign align, int indentCols)
        {
            var ch = charOverride ?? PrintTemplateNode.DefaultDividerChar;
            if (string.IsNullOrEmpty(ch))
                return;

            var chColumns = TextWidthMeasurer.CountColumns(ch);
            var repeat = chColumns > 0 ? Math.Max(1, _paper.Columns / chColumns) : 1;
            var text = string.Concat(Enumerable.Repeat(ch, repeat));
            var style = StyleOf(size, _primaryLang);
            var indentDots = (decimal)indentCols * PrintPaperWidth.ColDot;
            EmitTextBlock(text, style, align, LineBreaker.DefaultIndentCols, indentDots, _paper.WidthDots - indentDots);
        }

        // ── 表格 ──────────────────────────────────────────────────────────────

        private void RenderTableHeader(PrintTemplateNode node)
        {
            var columns = PaperLayout.BuildColumns(_doc.TemplateKind, _doc.TasteLayout, _doc.PaperWidth, node.Columns);
            var style = StyleOf(node.Size, _primaryLang);
            var cells = new List<CellRow>(columns.Slots.Count);
            foreach (var slot in columns.Slots)
            {
                var key = "print.header." + slot.Column.ToString().ToLowerInvariant();
                var text = _doc.LanguagePacks.Resolve(key, _primaryLang, _doc.StoreMainLang, _doc.StoreDefaultLang);
                cells.Add(new CellRow(slot, text, style, slot.Align));
            }

            EmitCellRows(cells);

            // 表头下方自动跟随一个 Divider（设计 §4.2）。
            EmitDivider(PrintTemplateNode.DefaultDividerChar, size: 0, TemplateAlign.Left, indentCols: 0);
        }

        private void RenderTableRow(PrintTemplateNode node, LayoutItem? item)
        {
            var rowItem = item ?? new LayoutItem();
            var columns = PaperLayout.BuildColumns(_doc.TemplateKind, _doc.TasteLayout, _doc.PaperWidth, node.Columns);
            var style = StyleOf(node.Size, _primaryLang);

            // §3.6 OrderSummary「名称放不下」规则（A 规则，WrapRule = Auto 时生效）。
            if (_doc.TemplateKind == TemplateKind.OrderSummary && node.WrapRule == TemplateWrapRule.Auto)
            {
                var dishSlot = columns.Slots.FirstOrDefault(s => s.Column == TemplateColumn.Dish);
                if (dishSlot is not null)
                {
                    var dishText = _values.PrimaryCellText(TemplateColumn.Dish, rowItem);
                    var fits = DotMath.Fits(MeasureText(dishText, style), dishSlot.ContentWidthDots);
                    if (!fits)
                    {
                        RenderOrderSummaryOverflowRow(node, rowItem, columns, style, dishText);
                        return;
                    }
                }
            }

            var cells = new List<CellRow>(columns.Slots.Count);
            foreach (var slot in columns.Slots)
            {
                var noWrap = slot.Column == TemplateColumn.Dish && node.WrapRule == TemplateWrapRule.Never;
                cells.Add(new CellRow(slot, _values.PrimaryCellText(slot.Column, rowItem), style, slot.Align, NoWrap: noWrap));
            }

            EmitCellRows(cells);

            // 表格节点内 Parenthesis 自动降级为 SecondLine（设计 §6.3 / B27）。
            if (!_dualActive || node.Dual == false)
                return;
            var localizable = columns.Slots.Where(s => IsLocalizableColumn(s.Column)).ToList();
            if (localizable.Count == 0)
                return;

            var secStyle = SecondaryStyle(node.Size);
            var secCells = new List<CellRow>();
            var anyMissing = false;
            foreach (var slot in localizable)
            {
                var secText = _values.SecondaryCellText(slot.Column, rowItem, ref anyMissing);
                if (!string.IsNullOrEmpty(secText))
                    secCells.Add(new CellRow(slot, secText!, secStyle, slot.Align, IsSecondary: true));
            }

            if (anyMissing)
                RecordSecondaryMissing();
            if (secCells.Count > 0)
                EmitCellRows(secCells);
        }

        private void RenderOrderSummaryOverflowRow(
            PrintTemplateNode node,
            LayoutItem item,
            PrintableColumns columns,
            TextRunStyle style,
            string dishText)
        {
            // 菜名整段独占一整行：整行宽折行、左对齐、续行缩进 2 列。
            if (!string.IsNullOrEmpty(dishText))
                EmitTextBlock(dishText, style, TemplateAlign.Left, LineBreaker.DefaultIndentCols, offsetX: 0m, _paper.WidthDots);

            // 单位/数量另起一行，按原列盒右/居中（Dish 列不重复）。
            var others = new List<CellRow>();
            foreach (var slot in columns.Slots)
            {
                if (slot.Column == TemplateColumn.Dish)
                    continue;
                others.Add(new CellRow(slot, _values.PrimaryCellText(slot.Column, item), style, slot.Align));
            }

            EmitCellRows(others);

            if (!_dualActive || node.Dual == false)
                return;
            var anyMissing = false;
            var secDish = _values.SecondaryCellText(TemplateColumn.Dish, item, ref anyMissing);
            if (anyMissing)
                RecordSecondaryMissing();
            if (string.IsNullOrEmpty(secDish))
                return;

            EmitTextBlock(secDish!, SecondaryStyle(node.Size), TemplateAlign.Left, LineBreaker.DefaultIndentCols, offsetX: 0m, _paper.WidthDots, isSecondary: true);
        }

        private static bool IsLocalizableColumn(TemplateColumn column) =>
            column is TemplateColumn.Dish or TemplateColumn.Table or TemplateColumn.Taste;

        private void EmitCellRows(IReadOnlyList<CellRow> cells)
        {
            if (cells.Count == 0)
                return;

            var prepared = new List<(CellRow Cell, IReadOnlyList<BrokenLine> Lines)>(cells.Count);
            var maxLines = 0;
            foreach (var cell in cells)
            {
                if (string.IsNullOrEmpty(cell.Text))
                {
                    prepared.Add((cell, []));
                    continue;
                }

                IReadOnlyList<BrokenLine> lines;
                if (cell.NoWrap)
                {
                    var width = MeasureText(cell.Text, cell.Style);
                    var x = cell.Align switch
                    {
                        TemplateAlign.Center => DotMath.CenterX(cell.Slot.ContentWidthDots, width),
                        TemplateAlign.Right => DotMath.RightX(cell.Slot.ContentWidthDots, width),
                        _ => 0m,
                    };
                    lines = [new BrokenLine([new BrokenSpan(cell.Text, cell.Style, cell.IsSecondary)], width, x, IsFirstLine: true)];
                }
                else
                {
                    var sink = new List<string>();
                    lines = _engine._breaker.Break(
                        cell.Text,
                        cell.Style,
                        cell.Slot.ContentWidthDots,
                        indentCols: 0,
                        cell.Align,
                        sink);
                    AddWarnings(sink);
                }

                maxLines = Math.Max(maxLines, lines.Count);
                prepared.Add((cell, lines));
            }

            for (var k = 0; k < maxLines; k++)
            {
                var positioned = new List<PositionedText>();
                foreach (var (cell, lines) in prepared)
                {
                    if (k >= lines.Count)
                        continue;
                    var line = lines[k];
                    var cursor = cell.Slot.ContentX + line.X;
                    foreach (var span in line.Spans)
                    {
                        if (string.IsNullOrEmpty(span.Text))
                            continue;
                        positioned.Add(new PositionedText(span.Text, span.Style, cursor, cell.IsSecondary || span.IsSecondary));
                        cursor += MeasureText(span.Text, span.Style);
                    }
                }

                if (positioned.Count > 0)
                    EmitRow(positioned);
            }
        }

        // ── 文本输出 / 物理行构造 ─────────────────────────────────────────────

        private void EmitTextBlock(
            string text,
            TextRunStyle style,
            TemplateAlign align,
            int indentCols,
            decimal offsetX,
            decimal budget,
            bool isSecondary = false)
        {
            if (budget <= 0)
                budget = _paper.WidthDots;
            var sink = new List<string>();
            var lines = _engine._breaker.Break([new InlineSpan(text, style, isSecondary)], budget, indentCols, align, sink);
            AddWarnings(sink);
            foreach (var line in lines)
                EmitBrokenLine(line, offsetX);
        }

        private void EmitInlineSpans(IReadOnlyList<InlineSpan> spans, TemplateAlign align, int indentCols, decimal offsetX, decimal budget)
        {
            if (budget <= 0)
                budget = _paper.WidthDots;
            var sink = new List<string>();
            var lines = _engine._breaker.Break(spans, budget, indentCols, align, sink);
            AddWarnings(sink);
            foreach (var line in lines)
                EmitBrokenLine(line, offsetX);
        }

        private void EmitBrokenLine(BrokenLine line, decimal offsetX)
        {
            var positioned = new List<PositionedText>(line.Spans.Count);
            var cursor = offsetX + line.X;
            foreach (var span in line.Spans)
            {
                if (string.IsNullOrEmpty(span.Text))
                    continue;
                positioned.Add(new PositionedText(span.Text, span.Style, cursor, span.IsSecondary));
                cursor += MeasureText(span.Text, span.Style);
            }

            if (positioned.Count > 0)
                EmitRow(positioned);
        }

        private void EmitBlankRow(TextRunStyle style) =>
            EmitRow([new PositionedText(" ", style, 0m, IsSecondary: false)]);

        /// <summary>
        /// 构造一个物理行：各 <see cref="PositionedText"/> 经字体回退切分成 run，按 H1 统一算 baseline。
        /// </summary>
        private void EmitRow(IReadOnlyList<PositionedText> items)
        {
            var runInputs = new List<RowRunInput>();
            var metas = new List<RunMeta>();

            foreach (var item in items)
            {
                if (string.IsNullOrEmpty(item.Text))
                    continue;

                if (_doc.RenderMode == PrintRenderMode.EscPos)
                {
                    var width = MeasureText(item.Text, item.Style);
                    runInputs.Add(new RowRunInput(item.Text, FontCatalog.Builtin, item.Style.FontPx, item.Style.FontPx, 0));
                    metas.Add(new RunMeta(item.X, item.Style, item.IsSecondary, width));
                    continue;
                }

                var cursor = item.X;
                var sink = new List<string>();
                var runs = _engine._resolver.SplitRuns(item.Text, item.Style.Lang, item.Style.FontBinding, sink);
                AddWarnings(sink);
                foreach (var run in runs)
                {
                    var metrics = _engine._measurer.MeasureMetrics(run, item.Style);
                    runInputs.Add(new RowRunInput(metrics.Text, metrics.FontId, metrics.FontPx, metrics.Ascent, metrics.Descent));
                    metas.Add(new RunMeta(cursor, item.Style, item.IsSecondary, metrics.Width));
                    cursor += metrics.Width;
                }
            }

            if (runInputs.Count == 0)
            {
                EmitBlankRow(StyleOf(0, _primaryLang));
                return;
            }

            var baseline = BaselineLayout.LayoutRow(runInputs, _y);
            var layoutRuns = new List<LayoutRun>(runInputs.Count);
            for (var i = 0; i < runInputs.Count; i++)
            {
                var input = runInputs[i];
                var meta = metas[i];
                var placement = baseline.Runs[i];
                layoutRuns.Add(new LayoutRun(
                    input.Text,
                    input.FontId,
                    input.FontPx,
                    meta.Style.HorizontalScale,
                    meta.X,
                    placement.BaselineY,
                    meta.Width,
                    meta.Style.Size,
                    meta.IsSecondary));
            }

            _rows.Add(new LayoutRow(baseline.Top, baseline.Height, baseline.Ascent, baseline.Descent, baseline.BaselineY, layoutRuns));
            _y += baseline.Height;
        }
        private sealed record PositionedText(string Text, TextRunStyle Style, decimal X, bool IsSecondary);

        private sealed record RunMeta(decimal X, TextRunStyle Style, bool IsSecondary, decimal Width);

        private sealed record CellRow(
            ColumnSlot Slot,
            string Text,
            TextRunStyle Style,
            TemplateAlign Align,
            bool IsSecondary = false,
            bool NoWrap = false);
    }
}
