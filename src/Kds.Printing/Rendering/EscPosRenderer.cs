namespace Kds.Printing.Rendering;

using System.Text;
using Kds.Printing.Fonts;
using Kds.Printing.Layout;
using Kds.Printing.Rules;
using Kds.Printing.Templates;

/// <summary>
/// <c>EscPos</c> 指令渲染器（设计 §7.3 语义子集）：模板树语义 → ESC/POS 指令字节流。
/// <para>
/// 映射表（逐条照抄 §7.3）：
/// <list type="bullet">
/// <item>初始化 <c>ESC @</c>（<c>1B 40</c>）：每个任务开头一次；</item>
/// <item>对齐 <c>ESC a 0/1/2</c>（<c>1B 61 n</c>，Left=0 / Center=1 / Right=2）：每个 run 前设置；</item>
/// <item>字号 <c>GS ! n</c>（<c>1D 21 n</c>，<c>n = ((wx-1)&lt;&lt;4) | (hy-1)</c>）：13 档全合法；</item>
/// <item>文本：<b>GB18030</b> 字节（<b>禁止 UTF-8</b>）；每行以 <c>LF</c>（<c>0A</c>）结束；</item>
/// <item>折行：同 §3.6，单位列（1 列 = 12 dots，宽字符 2 列），由 <see cref="LineBreaker"/> 以
/// <see cref="PrintRenderMode.EscPos"/> 度量口径折行；</item>
/// <item><c>Divider</c>：字面 <c>"- "</c> 重复 <c>Columns/2</c> 次，<b>不占 <c>GS !</c></b>；</item>
/// <item>末尾 <c>ESC d 4</c>（<c>1B 64 04</c>，走纸 4 行，<b>不带切刀</b>）。</item>
/// </list>
/// </para>
/// <para>
/// 不支持位图/Logo、条码/二维码、多语言、双语、任意 TTF（这些已在 §7.2 由 <see cref="RenderModeDecider"/>
/// 强制 Image）。本渲染器不是裁决点：传入 <c>LangMode=Dual</c> 或主语言 ≠ <c>zh-CN</c> 直接抛
/// <see cref="InvalidOperationException"/>（暴露误用，不静默降级）。
/// </para>
/// <para>
/// <c>Column.GapDots</c>（纵向 dots 间距）在字符流模式无对应指令，忽略（EscPos 子集外的版式差异）。
/// </para>
/// </summary>
public sealed class EscPosRenderer
{
    /// <summary>ESC 指令前缀（<c>1B</c>）。</summary>
    public const byte Esc = 0x1B;

    /// <summary>GS 指令前缀（<c>1D</c>）。</summary>
    public const byte Gs = 0x1D;

    /// <summary>行结束符 <c>LF</c>（<c>0A</c>）。</summary>
    public const byte Lf = 0x0A;

    /// <summary>初始化指令 <c>ESC @</c>（<c>1B 40</c>）。</summary>
    public static readonly byte[] InitBytes = [0x1B, 0x40];

    /// <summary>末尾走纸指令 <c>ESC d 4</c>（<c>1B 64 04</c>，不带切刀）。</summary>
    public static readonly byte[] FeedBytes = [0x1B, 0x64, 0x04];

    private readonly TextWidthMeasurer _measurer;
    private readonly LineBreaker _breaker;

    /// <summary>构造 EscPos 渲染器。</summary>
    /// <param name="measurer">文本度量器（EscPos 口径：GBK 列宽 × 12 dots；折行复用 §3.6）。</param>
    public EscPosRenderer(TextWidthMeasurer measurer)
    {
        _measurer = measurer ?? throw new ArgumentNullException(nameof(measurer));
        _breaker = new LineBreaker(_measurer);
    }

    /// <summary>
    /// 渲染一页 EscPos 指令字节流（<c>ESC @</c> + 各语义节点指令 + <c>ESC d 4</c>）。
    /// </summary>
    /// <param name="document">布局输入文档（模板树 + Meta/Items/Totals + 语言包）。</param>
    /// <returns>指令字节流（ContentType = <c>EscPosStream</c>）。</returns>
    /// <exception cref="InvalidOperationException">传入双语或非 <c>zh-CN</c> 主语言文档（应由裁决强制 Image）。</exception>
    public byte[] Render(LayoutDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        if (document.LangMode == TemplateLangMode.Dual)
            throw new InvalidOperationException("EscPosRenderer 不支持双语（LangMode=Dual 应由 §7.2 裁决强制 Image）。");

        var primaryLang = string.IsNullOrEmpty(document.EffectivePrimaryLang)
            ? FontCatalog.LangZhCn
            : document.EffectivePrimaryLang;
        if (!string.Equals(primaryLang, FontCatalog.LangZhCn, StringComparison.Ordinal))
            throw new InvalidOperationException($"EscPosRenderer 仅支持 zh-CN 主语言（实际 {primaryLang} 应由 §7.2 裁决强制 Image）。");

        var session = new Session(this, document, primaryLang);
        return session.Run();
    }

    /// <summary>对齐指令 <c>ESC a n</c> 的 n 值（Left=0 / Center=1 / Right=2）。</summary>
    /// <param name="align">对齐。</param>
    public static byte AlignCode(TemplateAlign align) => align switch
    {
        TemplateAlign.Center => 1,
        TemplateAlign.Right => 2,
        _ => 0,
    };

    private sealed class Session
    {
        private readonly EscPosRenderer _renderer;
        private readonly LayoutDocument _doc;
        private readonly PaperLayout _paper;
        private readonly LayoutValueResolver _values;
        private readonly string _primaryLang;
        private readonly MemoryStream _out = new();

        public Session(EscPosRenderer renderer, LayoutDocument document, string primaryLang)
        {
            _renderer = renderer;
            _doc = document;
            _primaryLang = primaryLang;
            _paper = PaperLayout.For(document.PaperWidth);
            _values = new LayoutValueResolver(document, primaryLang, secondaryLang: null, dualActive: false);
        }

        public byte[] Run()
        {
            _out.Write(EscPosRenderer.InitBytes, 0, EscPosRenderer.InitBytes.Length);
            var rootItem = _doc.Items.Count > 0 ? _doc.Items[0] : null;
            RenderNode(_doc.Template.Root, rootItem);
            _out.Write(EscPosRenderer.FeedBytes, 0, EscPosRenderer.FeedBytes.Length);
            return _out.ToArray();
        }

        private TextRunStyle StyleOf(int size) => new()
        {
            Lang = FontCatalog.LangZhCn,
            Size = size,
            RenderMode = PrintRenderMode.EscPos,
        };

        private decimal Measure(string text, TextRunStyle style) => _renderer._measurer.Measure(text, style);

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
                    EmitDivider(node.Char, node.Align);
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
            foreach (var child in node.Children)
                RenderNode(child, item);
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
            for (var i = 0; i < node.Lines; i++)
                _out.WriteByte(EscPosRenderer.Lf);
        }

        private void RenderText(PrintTemplateNode node, LayoutItem? item)
        {
            if (node.Key is null)
                return;

            var args = _values.ResolveArgs(node, item);
            var text = _values.BuildText(node.Key, _primaryLang, args, secondary: false);
            if (string.IsNullOrEmpty(text))
            {
                if (!node.SuppressWhenEmpty)
                    _out.WriteByte(EscPosRenderer.Lf);
                return;
            }

            EmitWrapped(text, StyleOf(node.Size), node.Align, node.IndentCols);
        }

        private void RenderVar(PrintTemplateNode node, LayoutItem? item)
        {
            if (node.Name is null)
                return;

            var value = _values.ResolveVar(node.Name, item, node.Format);
            if (string.IsNullOrEmpty(value.Primary))
            {
                if (!node.SuppressWhenEmpty)
                    _out.WriteByte(EscPosRenderer.Lf);
                return;
            }

            EmitWrapped(value.Primary, StyleOf(node.Size), node.Align, node.IndentCols);
        }

        private void RenderRow(PrintTemplateNode node, LayoutItem? item)
        {
            var spans = new List<InlineSpan>();
            foreach (var child in node.Children)
            {
                var style = StyleOf(child.Size);
                switch (child.Type)
                {
                    case TemplateNodeType.Text:
                    {
                        if (child.Key is null)
                            break;
                        var args = _values.ResolveArgs(child, item);
                        var text = _values.BuildText(child.Key, _primaryLang, args, secondary: false);
                        if (string.IsNullOrEmpty(text) && child.SuppressWhenEmpty)
                            break;
                        spans.Add(new InlineSpan(text, style));
                        break;
                    }

                    case TemplateNodeType.Var:
                    {
                        if (child.Name is null)
                            break;
                        var value = _values.ResolveVar(child.Name, item, child.Format);
                        if (string.IsNullOrEmpty(value.Primary) && child.SuppressWhenEmpty)
                            break;
                        spans.Add(new InlineSpan(value.Primary, style));
                        break;
                    }

                    case TemplateNodeType.ItemNameBlock:
                    {
                        var name = _values.NameBlockTextFor(child, item);
                        if (string.IsNullOrEmpty(name.Primary) && child.SuppressWhenEmpty)
                            break;
                        spans.Add(new InlineSpan(name.Primary, style));
                        break;
                    }
                }
            }

            if (spans.Count == 0)
                return;

            var indentDots = (decimal)node.IndentCols * PrintPaperWidth.ColDot;
            var budget = _paper.WidthDots - indentDots;
            if (budget <= 0)
                budget = _paper.WidthDots;
            foreach (var line in _renderer._breaker.Break(spans, budget, LineBreaker.DefaultIndentCols, node.Align))
                EmitBrokenLine(line, node.Align, node.IndentCols);
        }

        private void RenderTasteLine(PrintTemplateNode node, LayoutItem? item)
        {
            // TasteLine 仅在 TasteLayout = OwnLine 时生效（设计 §4.2 末注）。
            if (_doc.TasteLayout != TemplateTasteLayout.OwnLine || item is null)
                return;

            var taste = _values.TastePair(item).Primary;
            if (string.IsNullOrEmpty(taste))
                return;

            var prefix = node.Prefix ?? PrintTemplateNode.DefaultTastePrefix;
            EmitWrapped(prefix + taste, StyleOf(node.Size), node.Align, node.IndentCols);
        }

        private void RenderItemNameBlock(PrintTemplateNode node, LayoutItem? item)
        {
            var name = _values.NameBlockTextFor(node, item);
            if (string.IsNullOrEmpty(name.Primary))
            {
                if (!node.SuppressWhenEmpty)
                    _out.WriteByte(EscPosRenderer.Lf);
                return;
            }

            EmitWrapped(name.Primary, StyleOf(node.Size), node.Align, node.IndentCols);
        }

        // ── 表格 ──────────────────────────────────────────────────────────────

        private void RenderTableHeader(PrintTemplateNode node)
        {
            var columns = PaperLayout.BuildColumns(_doc.TemplateKind, _doc.TasteLayout, _doc.PaperWidth, node.Columns);
            var cells = new List<(ColumnSlot Slot, string Text)>(columns.Slots.Count);
            foreach (var slot in columns.Slots)
            {
                var key = "print.header." + slot.Column.ToString().ToLowerInvariant();
                var text = _doc.LanguagePacks.Resolve(key, _primaryLang, _doc.StoreMainLang, _doc.StoreDefaultLang);
                if (!string.IsNullOrEmpty(text))
                    cells.Add((slot, text));
            }

            EmitCellRow(cells, node.Size);

            // 表头下方自动跟随一个 Divider（设计 §4.2）。
            EmitDivider(PrintTemplateNode.DefaultDividerChar, TemplateAlign.Left);
        }

        private void RenderTableRow(PrintTemplateNode node, LayoutItem? item)
        {
            var rowItem = item ?? new LayoutItem();
            var columns = PaperLayout.BuildColumns(_doc.TemplateKind, _doc.TasteLayout, _doc.PaperWidth, node.Columns);
            var style = StyleOf(node.Size);

            // §3.6 OrderSummary「名称放不下」规则（A 规则，WrapRule = Auto 时生效）。
            if (_doc.TemplateKind == TemplateKind.OrderSummary && node.WrapRule == TemplateWrapRule.Auto)
            {
                var dishSlot = columns.Slots.FirstOrDefault(s => s.Column == TemplateColumn.Dish);
                if (dishSlot is not null)
                {
                    var dishText = _values.PrimaryCellText(TemplateColumn.Dish, rowItem);
                    if (!DotMath.Fits(Measure(dishText, style), dishSlot.ContentWidthDots))
                    {
                        // 菜名整段独占一整行（整行宽折行、左对齐、续行缩进 2 列）；单位/数量另起一行按原列盒对齐。
                        if (!string.IsNullOrEmpty(dishText))
                            EmitWrapped(dishText, style, TemplateAlign.Left, node.IndentCols);

                        var others = new List<(ColumnSlot Slot, string Text)>();
                        foreach (var slot in columns.Slots)
                        {
                            if (slot.Column == TemplateColumn.Dish)
                                continue;
                            var text = _values.PrimaryCellText(slot.Column, rowItem);
                            if (!string.IsNullOrEmpty(text))
                                others.Add((slot, text));
                        }

                        EmitCellRow(others, node.Size);
                        return;
                    }
                }
            }

            var cells = new List<(ColumnSlot Slot, string Text)>(columns.Slots.Count);
            foreach (var slot in columns.Slots)
            {
                var text = _values.PrimaryCellText(slot.Column, rowItem);
                if (!string.IsNullOrEmpty(text))
                    cells.Add((slot, text));
            }

            EmitCellRow(cells, node.Size);
        }

        /// <summary>
        /// 表格行输出（EscPos 无绝对定位）：每个单元格按其列盒（§3.5）折行，逐视觉行拼成等宽字符行
        /// （用半角空格补齐到各列内容盒起点，列内按 Left/Center/Right 对齐），整行一次输出。
        /// </summary>
        private void EmitCellRow(IReadOnlyList<(ColumnSlot Slot, string Text)> cells, int size)
        {
            if (cells.Count == 0)
                return;

            var style = StyleOf(size);
            var prepared = new List<(ColumnSlot Slot, IReadOnlyList<BrokenLine> Lines)>(cells.Count);
            var maxLines = 0;
            foreach (var (slot, text) in cells)
            {
                var lines = _renderer._breaker.Break(
                    text,
                    style,
                    slot.ContentWidthDots,
                    indentCols: 0,
                    TemplateAlign.Left);
                prepared.Add((slot, lines));
                if (lines.Count > maxLines)
                    maxLines = lines.Count;
            }

            var widthFactor = style.SizeEntry.WidthFactor;
            for (var k = 0; k < maxLines; k++)
            {
                var builder = new StringBuilder();
                var cursorCols = 0;
                foreach (var (slot, lines) in prepared)
                {
                    if (k >= lines.Count)
                        continue;

                    var text = lines[k].Text;
                    if (string.IsNullOrEmpty(text))
                        continue;

                    var textCols = TextWidthMeasurer.CountColumns(text) * widthFactor;
                    var contentStartCol = slot.ContentX / PrintPaperWidth.ColDot;
                    var contentCols = slot.ContentWidthDots / PrintPaperWidth.ColDot;
                    var offset = slot.Align switch
                    {
                        TemplateAlign.Center => Math.Max(0, (contentCols - textCols) / 2),
                        TemplateAlign.Right => Math.Max(0, contentCols - textCols),
                        _ => 0,
                    };

                    var startCol = contentStartCol + offset;
                    if (startCol < cursorCols)
                        startCol = cursorCols;
                    builder.Append(' ', startCol - cursorCols);
                    builder.Append(text);
                    cursorCols = startCol + textCols;
                }

                if (builder.Length == 0)
                    continue;
                WriteComposedLine(builder.ToString(), size);
            }
        }

        // ── 指令输出 ──────────────────────────────────────────────────────────

        private void EmitWrapped(string text, TextRunStyle style, TemplateAlign align, int baseIndentCols)
        {
            var indentDots = (decimal)baseIndentCols * PrintPaperWidth.ColDot;
            var budget = _paper.WidthDots - indentDots;
            if (budget <= 0)
                budget = _paper.WidthDots;

            var lines = _renderer._breaker.Break(text, style, budget, LineBreaker.DefaultIndentCols, align);
            foreach (var line in lines)
                EmitBrokenLine(line, align, baseIndentCols);
        }

        private void EmitBrokenLine(BrokenLine line, TemplateAlign align, int baseIndentCols)
        {
            // 左对齐块：块左缩进（node.IndentCols）+ 续行缩进（§3.6 第 6 步，line.X = IndentCols × 12 dots）
            // → 前置等量半角空格；Center / Right 块不缩进（由 ESC a 1/2 逐行居中/右对齐）。
            var indentCols = align == TemplateAlign.Left
                ? baseIndentCols + (int)Math.Round(line.X / PrintPaperWidth.ColDot, 0, MidpointRounding.AwayFromZero)
                : 0;

            var anySpan = false;
            foreach (var span in line.Spans)
            {
                if (string.IsNullOrEmpty(span.Text))
                    continue;

                WriteEscAlign(align);
                WriteGsSize(span.Style.Size);
                if (!anySpan && indentCols > 0)
                    WriteText(new string(' ', indentCols));
                WriteText(span.Text);
                anySpan = true;
            }

            _out.WriteByte(EscPosRenderer.Lf);
        }

        private void WriteComposedLine(string text, int size)
        {
            WriteEscAlign(TemplateAlign.Left);
            WriteGsSize(size);
            WriteText(text);
            _out.WriteByte(EscPosRenderer.Lf);
        }

        private void EmitDivider(string? charOverride, TemplateAlign align)
        {
            var ch = charOverride ?? PrintTemplateNode.DefaultDividerChar;
            if (string.IsNullOrEmpty(ch))
                return;

            var chColumns = TextWidthMeasurer.CountColumns(ch);
            var repeat = chColumns > 0 ? Math.Max(1, _paper.Columns / chColumns) : 1;
            var text = string.Concat(Enumerable.Repeat(ch, repeat));

            // §7.3：Divider 字面 "- " 重复 Columns/2 次，不占 GS !。
            WriteEscAlign(align);
            WriteText(text);
            _out.WriteByte(EscPosRenderer.Lf);
        }

        private void WriteEscAlign(TemplateAlign align)
        {
            _out.WriteByte(EscPosRenderer.Esc);
            _out.WriteByte(0x61); // 'a'
            _out.WriteByte(AlignCode(align));
        }

        private void WriteGsSize(int size)
        {
            _out.WriteByte(EscPosRenderer.Gs);
            _out.WriteByte(0x21); // '!'
            _out.WriteByte(FontSizeTable.EscPosGsBangNFor(size));
        }

        private void WriteText(string text)
        {
            if (string.IsNullOrEmpty(text))
                return;

            byte[] bytes;
            try
            {
                bytes = Gb18030Encoding.GetBytes(text);
            }
            catch (EncoderFallbackException ex)
            {
                throw new InvalidOperationException("文本含 GB18030 无法编码的字符（按设计 §7.2 应由裁决强制 Image）。", ex);
            }

            _out.Write(bytes, 0, bytes.Length);
        }
    }
}
