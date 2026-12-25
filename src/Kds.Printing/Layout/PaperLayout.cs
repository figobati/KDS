namespace Kds.Printing.Layout;

using Kds.Printing.Rules;
using Kds.Printing.Templates;

/// <summary>
/// 纸张列宽基线（设计 §3.5）：纸宽 → 列数 / 位图宽 / <c>ColDot = 12</c>；
/// 附固定列宽表（列）与列间隔分配公式（<c>gaps = 列数 - 1</c>；<c>base = G / gaps</c>；
/// 余数 <c>r = G % gaps</c> 全部加到最后一个间隔）。
/// </summary>
/// <param name="PaperWidth">纸宽取值（<c>Mm58</c> / <c>Mm76</c> / <c>Mm80</c>）。</param>
/// <param name="Columns">GBK 半角列数（32 / 40 / 48）。</param>
/// <param name="WidthDots">位图宽度（384 / 480 / 576，= Columns × ColDot）。</param>
/// <param name="ColDot">每列宽（dots），三种纸宽恒为 12。</param>
public sealed record PaperLayout(string PaperWidth, int Columns, int WidthDots, int ColDot)
{
    /// <summary>按 <c>PrinterConfig.PaperWidth</c> 取纸张基线；非法值抛 <see cref="ArgumentOutOfRangeException"/>。</summary>
    /// <param name="paperWidth">纸宽取值。</param>
    public static PaperLayout For(string paperWidth) => new(
        paperWidth,
        PrintPaperWidth.ColumnsOf(paperWidth),
        PrintPaperWidth.WidthDotsOf(paperWidth),
        PrintPaperWidth.ColDot);

    /// <summary>
    /// 列间隔分配（设计 §3.5 末）：<c>gaps = 列数 - 1</c>；<c>base = G / gaps</c>（整除），
    /// 余数 <c>r = G % gaps</c> 全部加到最后一个间隔。
    /// <para>列数为 1（<paramref name="gapCount"/> = 0）时无间隔可分配，返回空数组。</para>
    /// </summary>
    /// <param name="gapTotalCols">列间隔合计 <c>G</c>（列）。</param>
    /// <param name="gapCount">间隔个数 = 列数 - 1。</param>
    /// <returns>每个间隔的列数（长度 = gapCount）。</returns>
    public static IReadOnlyList<int> AllocateGaps(int gapTotalCols, int gapCount)
    {
        if (gapCount < 0)
            throw new ArgumentOutOfRangeException(nameof(gapCount), gapCount, "间隔个数不能为负。");
        if (gapTotalCols < 0)
            throw new ArgumentOutOfRangeException(nameof(gapTotalCols), gapTotalCols, "列间隔合计不能为负。");
        if (gapCount == 0)
        {
            if (gapTotalCols != 0)
                throw new ArgumentException("只有一列时列间隔合计必须为 0。", nameof(gapTotalCols));
            return [];
        }

        var baseGap = gapTotalCols / gapCount;
        var remainder = gapTotalCols % gapCount;
        var gaps = new int[gapCount];
        for (var i = 0; i < gapCount; i++)
            gaps[i] = baseGap;
        gaps[^1] += remainder;
        return gaps;
    }

    /// <summary>
    /// 按 §3.5 固定列宽表 + 列间隔分配公式构造某模板 / 做法排法 / 纸宽下的列盒集合。
    /// <para>
    /// 列对齐（§3.5 对齐列）：<c>Dish/Table/Taste</c> 左、<c>Unit</c> 居中、<c>Qty</c> 右。
    /// <c>TableHeader/TableRow.Columns</c> 传入的列顺序被保留；<c>ItemSummary</c> 且
    /// <c>TasteLayout != Column</c> 时 <c>Taste</c> 列合并进 <c>Table</c> 列（自动剔除，按非列布局的桌台列宽），
    /// 与设计 §4.2 末注一致。
    /// </para>
    /// <para>
    /// 每列渲染宽 = <c>(列宽 + 其前间隔) × 12</c>（首列无前间隔）；内容盒起点 = 渲染盒起点 + 前间隔 × 12，
    /// 对齐在内容盒内进行。
    /// </para>
    /// </summary>
    /// <param name="kind">模板类（<c>OrderSummary</c> / <c>ItemSummary</c>；<c>ItemSlip</c> 无表格）。</param>
    /// <param name="tasteLayout">做法排法（表字段）。</param>
    /// <param name="paperWidth">纸宽取值。</param>
    /// <param name="columns">节点声明的列排列（空则取该模板的基线全列）。</param>
    public static PrintableColumns BuildColumns(
        TemplateKind kind,
        TemplateTasteLayout tasteLayout,
        string paperWidth,
        IReadOnlyList<TemplateColumn> columns)
    {
        ArgumentNullException.ThrowIfNull(columns);

        var paper = For(paperWidth);
        var (widths, gapTotalCols) = FixedColumns(kind, tasteLayout, paperWidth);

        var requested = columns.Count > 0 ? columns : CanonicalColumns(kind, tasteLayout);
        var effective = new List<TemplateColumn>(requested.Count);
        foreach (var column in requested)
        {
            if (column == TemplateColumn.Taste && kind == TemplateKind.ItemSummary && tasteLayout != TemplateTasteLayout.Column)
                continue; // Taste 列合并进 Table 列（§4.2 末注）
            if (!effective.Contains(column))
                effective.Add(column);
        }

        if (effective.Count == 0)
            throw new ArgumentException("表格至少需要一列。", nameof(columns));

        var columnWidths = new int[effective.Count];
        for (var i = 0; i < effective.Count; i++)
        {
            var col = effective[i];
            if (!widths.TryGetValue(col, out var width))
                throw new ArgumentException($"{kind}（TasteLayout={tasteLayout}）的 §3.5 列宽表不含列 {col}。", nameof(columns));
            columnWidths[i] = width;
        }

        var gaps = AllocateGaps(gapTotalCols, effective.Count - 1);
        var slots = new ColumnSlot[effective.Count];
        var x = 0;
        for (var i = 0; i < effective.Count; i++)
        {
            var gapBefore = i == 0 ? 0 : gaps[i - 1];
            var renderWidth = (columnWidths[i] + gapBefore) * paper.ColDot;
            var contentX = x + gapBefore * paper.ColDot;
            var contentWidth = columnWidths[i] * paper.ColDot;
            slots[i] = new ColumnSlot(
                effective[i],
                columnWidths[i],
                gapBefore,
                x,
                renderWidth,
                contentX,
                contentWidth,
                AlignOf(effective[i]));
            x += renderWidth;
        }

        // §3.5 基线表的列组合（含合并后的列集）恰好铺满 WidthDots；若调用方给了设计表未列出的子集，
        // 把剩余宽度补到最后一个列盒的内容区（保证总宽仍 = WidthDots，不丢信息）。
        var leftover = paper.WidthDots - x;
        if (leftover < 0)
            throw new InvalidOperationException($"列宽合计 {x} 超过纸张宽度 {paper.WidthDots}。");
        if (leftover > 0)
        {
            var last = slots[^1];
            slots[^1] = last with
            {
                RenderWidthDots = last.RenderWidthDots + leftover,
                ContentWidthDots = last.ContentWidthDots + leftover,
            };
        }

        return new PrintableColumns(kind, tasteLayout, paper, gapTotalCols, slots);
    }

    /// <summary>列缺省对齐（§3.5 对齐列）：Dish/Table/Taste 左、Unit 居中、Qty 右。</summary>
    /// <param name="column">列。</param>
    public static TemplateAlign AlignOf(TemplateColumn column) => column switch
    {
        TemplateColumn.Unit => TemplateAlign.Center,
        TemplateColumn.Qty => TemplateAlign.Right,
        _ => TemplateAlign.Left,
    };

    /// <summary>该模板 / 做法排法下的基线全列（节点未声明列时使用）。</summary>
    /// <param name="kind">模板类。</param>
    /// <param name="tasteLayout">做法排法。</param>
    public static IReadOnlyList<TemplateColumn> CanonicalColumns(TemplateKind kind, TemplateTasteLayout tasteLayout) => kind switch
    {
        TemplateKind.OrderSummary => [TemplateColumn.Dish, TemplateColumn.Unit, TemplateColumn.Qty],
        TemplateKind.ItemSummary => tasteLayout == TemplateTasteLayout.Column
            ? [TemplateColumn.Table, TemplateColumn.Taste, TemplateColumn.Unit, TemplateColumn.Qty]
            : [TemplateColumn.Table, TemplateColumn.Unit, TemplateColumn.Qty],
        _ => throw new ArgumentException("ItemSlip 不允许表格节点。", nameof(kind)),
    };

    /// <summary>§3.5 固定列宽表（列）+ 列间隔合计 G（列）。</summary>
    private static (Dictionary<TemplateColumn, int> Widths, int GapTotalCols) FixedColumns(
        TemplateKind kind,
        TemplateTasteLayout tasteLayout,
        string paperWidth)
    {
        // 先校验纸宽取值（非法值在 For 内抛 ArgumentOutOfRangeException）。
        _ = For(paperWidth);

        if (kind == TemplateKind.OrderSummary)
        {
            return paperWidth switch
            {
                PrintPaperWidth.Mm58 => (Dish(20, unit: 4, qty: 6), 2),
                PrintPaperWidth.Mm76 => (Dish(28, unit: 4, qty: 6), 2),
                PrintPaperWidth.Mm80 => (Dish(32, unit: 4, qty: 6), 6),
                _ => throw new ArgumentOutOfRangeException(nameof(paperWidth), paperWidth, null),
            };
        }

        if (kind == TemplateKind.ItemSummary)
        {
            if (tasteLayout == TemplateTasteLayout.Column)
            {
                return paperWidth switch
                {
                    PrintPaperWidth.Mm58 => (ItemSummaryColumns(table: 8, taste: 10, unit: 4, qty: 6), 4),
                    PrintPaperWidth.Mm76 => (ItemSummaryColumns(table: 12, taste: 14, unit: 4, qty: 6), 4),
                    PrintPaperWidth.Mm80 => (ItemSummaryColumns(table: 12, taste: 16, unit: 4, qty: 6), 10),
                    _ => throw new ArgumentOutOfRangeException(nameof(paperWidth), paperWidth, null),
                };
            }

            // OwnLine / Inline：桌台列吃下做法列（18/26/28），Taste 列不占列盒。
            return paperWidth switch
            {
                PrintPaperWidth.Mm58 => (ItemSummaryColumns(table: 18, taste: 0, unit: 4, qty: 6), 4),
                PrintPaperWidth.Mm76 => (ItemSummaryColumns(table: 26, taste: 0, unit: 4, qty: 6), 4),
                PrintPaperWidth.Mm80 => (ItemSummaryColumns(table: 28, taste: 0, unit: 4, qty: 6), 10),
                _ => throw new ArgumentOutOfRangeException(nameof(paperWidth), paperWidth, null),
            };
        }

        throw new ArgumentException("ItemSlip 不允许表格节点。", nameof(kind));

        static Dictionary<TemplateColumn, int> Dish(int dish, int unit, int qty) => new()
        {
            [TemplateColumn.Dish] = dish,
            [TemplateColumn.Unit] = unit,
            [TemplateColumn.Qty] = qty,
        };

        static Dictionary<TemplateColumn, int> ItemSummaryColumns(int table, int taste, int unit, int qty) => new()
        {
            [TemplateColumn.Table] = table,
            [TemplateColumn.Taste] = taste,
            [TemplateColumn.Unit] = unit,
            [TemplateColumn.Qty] = qty,
        };
    }
}

/// <summary>
/// 一个列盒（设计 §3.5）：渲染宽 = <c>(列宽 + 前间隔) × 12</c>（首列无前间隔）；
/// 对齐在内容盒（<see cref="ContentX"/> / <see cref="ContentWidthDots"/>）内进行。
/// </summary>
/// <param name="Column">列。</param>
/// <param name="WidthCols">固定列宽（列，§3.5 表值）。</param>
/// <param name="GapBeforeCols">其前间隔（列；首列为 0）。</param>
/// <param name="X">渲染盒起点（dots，= 前面所有列渲染宽之和）。</param>
/// <param name="RenderWidthDots">渲染宽（dots）= <c>(列宽 + 前间隔) × 12</c>。</param>
/// <param name="ContentX">内容盒起点（dots）= X + 前间隔 × 12。</param>
/// <param name="ContentWidthDots">内容盒宽（dots）= 列宽 × 12。</param>
/// <param name="Align">列缺省对齐（Dish/Table/Taste 左、Unit 居中、Qty 右）。</param>
public sealed record ColumnSlot(
    TemplateColumn Column,
    int WidthCols,
    int GapBeforeCols,
    int X,
    int RenderWidthDots,
    int ContentX,
    int ContentWidthDots,
    TemplateAlign Align);

/// <summary>一次表格布局的列盒集合（<see cref="PaperLayout.BuildColumns"/> 结果）。</summary>
/// <param name="Kind">模板类。</param>
/// <param name="TasteLayout">做法排法。</param>
/// <param name="Paper">纸张基线。</param>
/// <param name="GapTotalCols">§3.5 固定列间隔合计 <c>G</c>（列）。</param>
/// <param name="Slots">列盒（按节点列顺序；已按 TasteLayout 合并列）。</param>
public sealed record PrintableColumns(
    TemplateKind Kind,
    TemplateTasteLayout TasteLayout,
    PaperLayout Paper,
    int GapTotalCols,
    IReadOnlyList<ColumnSlot> Slots);
