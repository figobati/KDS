namespace Kds.Printing.Queue;

using System.Text.Json;
using Kds.Printing.Fonts;
using Kds.Printing.Layout;
using Kds.Printing.Rendering;
using Kds.Printing.Snapshot;
using Kds.Printing.Templates;

/// <summary>
/// 渲染输入（MasterDirect 执行器从已领取任务 + 实际执行打印机组装；补打/预览复用同一入口）。
/// </summary>
public sealed record PrintJobRenderInput
{
    /// <summary><c>PrintJob.ContentSnapshot</c> JSON（§9.3，任务生成时冻结）。</summary>
    public required string ContentSnapshot { get; init; }

    /// <summary>生效渲染模式（<c>Image</c> / <c>EscPos</c>，<c>PrintJob.RenderMode</c>）。</summary>
    public required string RenderMode { get; init; }

    /// <summary>路由目标打印机（<c>PrintJob.PrinterId</c>，恒为路由原值）。</summary>
    public Guid PrinterId { get; init; }

    /// <summary>实际执行者（<c>PrintJob.LastPrinterId</c>；非空且 ≠ <see cref="PrinterId"/> 即备打）。</summary>
    public Guid? LastPrinterId { get; init; }

    /// <summary>实际执行打印机名（备打提示行 <c>print.banner.fallback</c> 的 <c>{printer}</c>）。</summary>
    public string? ActualPrinterName { get; init; }

    /// <summary>打印序号（补打标识；本卡只做备打提示行）。</summary>
    public int PrintIndex { get; init; } = 1;

    /// <summary>触发点（<c>OnStageComplete</c> / <c>Test</c> / …）。</summary>
    public string? Trigger { get; init; }

    /// <summary>是否处于备打（<c>LastPrinterId != null &amp;&amp; LastPrinterId != PrinterId</c>）。</summary>
    public bool IsFallback => LastPrinterId is not null && LastPrinterId != PrinterId;
}

/// <summary>
/// 打印渲染器（MasterDirect 执行链路：<c>ContentSnapshot</c> → <see cref="LayoutDocument"/> → 渲染字节流）。
/// <para>
/// <b>Image</b>：<see cref="LayoutEngine"/> → <see cref="BitmapRenderer"/>（Gray8 → Floyd–Steinberg → 1bpp）→
/// <see cref="GsV0Encoder"/>（分带 <c>GS v 0</c> + 末尾 <c>ESC d 4</c>），<c>ContentType = RasterGsv0</c>。
/// <b>EscPos</b>：<see cref="EscPosRenderer"/>（ESC/POS 语义子集 + GB18030），<c>ContentType = EscPosStream</c>。
/// </para>
/// <para>
/// <b>备打提示</b>（设计 §8.1 / §9.5）：备打时在模板根 <c>Column</c> 页首注入一条
/// <c>Text(Key=print.banner.fallback, Args={printer: 实际打印机名})</c> 居中行（不进快照正文）。
/// </para>
/// <para>
/// <b>离线</b>：语言包来自 <see cref="PrintLanguagePacks.Embedded"/>（随程序集内嵌），字体来自本机/随包 —— 不依赖外网/云。
/// </para>
/// </summary>
public sealed class PrintJobRenderer
{
    /// <summary>备打提示行语言包 key（设计 §9.9）。</summary>
    public const string FallbackBannerKey = "print.banner.fallback";

    /// <summary>备打提示占位符名（<c>{printer}</c>）。</summary>
    public const string FallbackBannerArg = "printer";

    /// <summary>补打标识行语言包 key（设计 §9.5 E2 / §9.9）。</summary>
    public const string ReprintFooterKey = "print.footer.reprint";

    /// <summary>补打标识占位符名（<c>{n}</c> = <c>PrintIndex</c>）。</summary>
    public const string ReprintFooterArg = "n";

    private readonly FontResolver _resolver;
    private readonly LayoutLanguagePacks _languagePacks;
    private readonly LayoutEngine _layout;
    private readonly BitmapRenderer _bitmap;
    private readonly EscPosRenderer _escPos;

    /// <summary>构造渲染器。</summary>
    /// <param name="resolver">字体解析器（本机系统字体 / 门店字体 / 随包 Noto）。</param>
    /// <param name="languagePacks">语言包（缺省 = 随程序集内嵌三语）。</param>
    public PrintJobRenderer(FontResolver resolver, LayoutLanguagePacks? languagePacks = null)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _languagePacks = languagePacks ?? PrintLanguagePacks.Embedded;

        var measurer = new TextWidthMeasurer(_resolver);
        _layout = new LayoutEngine(measurer, _resolver);
        _bitmap = new BitmapRenderer(_resolver);
        _escPos = new EscPosRenderer(measurer);
    }

    /// <summary>把快照 + 渲染模式 + 备打上下文组装成布局文档（渲染与测试共用）。</summary>
    /// <param name="input">渲染输入。</param>
    /// <exception cref="InvalidOperationException">快照缺失 / 模板树解析失败 / 渲染模式非法。</exception>
    public LayoutDocument BuildDocument(PrintJobRenderInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var snapshot = ContentSnapshotJson.Deserialize(input.ContentSnapshot)
            ?? throw new InvalidOperationException("ContentSnapshot 为空或无法反序列化。");

        // 渲染期重读已保存模板：只做结构解析（语言包 key 存在性在保存期校验，§4.4-2）
        var bodyJson = snapshot.Template.BodyJson.ValueKind == JsonValueKind.Undefined
            ? "{}"
            : snapshot.Template.BodyJson.GetRawText();
        var parsed = TemplateParser.Parse(bodyJson);
        if (!parsed.IsValid || parsed.Tree is null)
        {
            var reasons = string.Join("; ", parsed.Errors.Select(static e => e.Reason));
            throw new InvalidOperationException($"快照模板树解析失败：{reasons}");
        }

        if (!TemplateVocabulary.TryParseTemplateKind(snapshot.TemplateKind, out var kind))
            throw new InvalidOperationException($"未知模板类型：{snapshot.TemplateKind}");

        // 页首页脚注入（设计 §9.5 E2 / §8.1）：备打提示行 + 补打标识行（不进快照正文）
        var tree = parsed.Tree;
        if (input.IsFallback)
            tree = InjectFallbackBanner(tree, input.ActualPrinterName);
        if (input.PrintIndex > 1)
            tree = InjectReprintFooter(tree, input.PrintIndex);

        var renderMode = ParseRenderMode(input.RenderMode);

        var langMode = TemplateVocabulary.TryParseLangMode(snapshot.Lang.Mode, out var parsedLangMode)
            ? parsedLangMode
            : TemplateLangMode.Single;
        var dualLayout = TemplateVocabulary.TryParseDualLayout(snapshot.Lang.DualLayout, out var parsedDualLayout)
            ? parsedDualLayout
            : TemplateDualLayout.SecondLine;
        var tasteLayout = TemplateVocabulary.TryParseTasteLayout(snapshot.Template.TasteLayout, out var parsedTasteLayout)
            ? parsedTasteLayout
            : TemplateTasteLayout.OwnLine;

        var primaryLang = string.IsNullOrEmpty(snapshot.Lang.Primary) ? FontCatalog.LangZhCn : snapshot.Lang.Primary;
        var secondaryLang = langMode == TemplateLangMode.Dual ? snapshot.Lang.Secondary : null;

        var meta = snapshot.Meta;
        var items = new List<LayoutItem>(snapshot.Items.Count);
        foreach (var item in snapshot.Items)
        {
            items.Add(new LayoutItem
            {
                DetailId = item.DetailId,
                LineNo = item.LineNo,
                DishName = LayoutLocalizedText.From(item.DishName),
                Taste = LayoutLocalizedText.From(item.Taste),
                Method = LayoutLocalizedText.From(item.Method),
                Qty = item.Qty,
                Unit = item.Unit,
                Spec = item.Spec,
                Remark = item.Remark,
                ComboLabel = LayoutLocalizedText.From(item.ComboLabel),
                TableNo = LayoutLocalizedText.From(item.TableNo),
                Flags = item.Flags,
            });
        }

        return new LayoutDocument
        {
            Template = tree,
            TemplateKind = kind,
            TasteLayout = tasteLayout,
            LangMode = langMode,
            EffectivePrimaryLang = primaryLang,
            SecondaryLang = secondaryLang,
            DualLayout = dualLayout,
            FontBindings = ReadFontBindings(snapshot.Template.FontBindingsJson),
            PaperWidth = string.IsNullOrEmpty(snapshot.PaperWidth) ? Rules.PrintPaperWidth.Mm58 : snapshot.PaperWidth,
            RenderMode = renderMode,
            StoreMainLang = primaryLang,
            StoreDefaultLang = primaryLang,
            LanguagePacks = _languagePacks,
            Meta = new LayoutMeta
            {
                StoreName = meta.StoreName,
                StationName = LayoutLocalizedText.From(meta.StationName),
                Stage = meta.Stage,
                TableNo = LayoutLocalizedText.From(meta.TableNo),
                TableNos = meta.TableNos is null ? null : LayoutLocalizedText.From(meta.TableNos),
                PosOrderNo = meta.PosOrderNo,
                OrderSeq = meta.OrderSeq,
                OperatorName = meta.OperatorName,
                OrderCreateTime = meta.OrderCreateTime,
                PrintTime = meta.PrintTime,
                WaitDuration = TimeSpan.FromSeconds(meta.WaitDurationSeconds),
                PrintIndex = meta.PrintIndex,
                Flags = meta.Flags,
            },
            Items = items,
            Totals = new LayoutTotals(snapshot.Totals.ItemCount, snapshot.Totals.TotalQty),
        };
    }

    /// <summary>渲染成待发送字节流（Image → <c>GS v 0</c>；EscPos → ESC/POS 指令流）。</summary>
    /// <param name="input">渲染输入。</param>
    public PrintPayload Render(PrintJobRenderInput input)
    {
        var document = BuildDocument(input);

        if (document.RenderMode == PrintRenderMode.EscPos)
        {
            var stream = _escPos.Render(document);
            return new PrintPayload
            {
                ContentType = PrintPayload.ContentTypeEscPosStream,
                WidthDots = PaperLayout.For(document.PaperWidth).WidthDots,
                TotalRows = 0,
                SuggestedChunkBytes = PrintPayload.NetworkSuggestedChunkBytes,
                Bytes = stream,
                Warnings = [],
            };
        }

        var page = _layout.Layout(document);
        var bitmap = _bitmap.Render(page);
        var bytes = GsV0Encoder.Encode(bitmap);
        return new PrintPayload
        {
            ContentType = PrintPayload.ContentTypeRasterGsv0,
            WidthDots = page.WidthDots,
            TotalRows = page.HeightDots,
            SuggestedChunkBytes = PrintPayload.NetworkSuggestedChunkBytes,
            Bytes = bytes,
            Warnings = page.Warnings,
        };
    }

    private static PrintRenderMode ParseRenderMode(string? renderMode)
    {
        if (string.Equals(renderMode, nameof(PrintRenderMode.Image), StringComparison.Ordinal))
            return PrintRenderMode.Image;
        if (string.Equals(renderMode, nameof(PrintRenderMode.EscPos), StringComparison.Ordinal))
            return PrintRenderMode.EscPos;
        throw new InvalidOperationException($"未知渲染模式：{renderMode}");
    }

    private static IReadOnlyDictionary<string, string> ReadFontBindings(JsonElement element)
    {
        var bindings = new Dictionary<string, string>(StringComparer.Ordinal);
        if (element.ValueKind != JsonValueKind.Object)
            return bindings;

        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String
                && !string.IsNullOrEmpty(property.Name)
                && property.Value.GetString() is { Length: > 0 } value)
            {
                bindings[property.Name] = value;
            }
        }

        return bindings;
    }

    /// <summary>
    /// 备打提示行注入（页首）：在模板根 <c>Column</c> 的 <c>Children</c> 最前插一条居中
    /// <c>Text(Key=print.banner.fallback, Args={printer})</c>；根不是 <c>Column</c> 则外包一层 <c>Column</c>。
    /// </summary>
    private static TemplateTree InjectFallbackBanner(TemplateTree tree, string? printerName)
    {
        var banner = new PrintTemplateNode
        {
            Type = TemplateNodeType.Text,
            Key = FallbackBannerKey,
            Args = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [FallbackBannerArg] = printerName ?? string.Empty,
            },
            Align = TemplateAlign.Center,
            SuppressWhenEmpty = false,
        };

        return PrependRootChild(tree, banner);
    }

    /// <summary>
    /// 补打标识行注入（页脚，设计 §9.5 E2）：<c>PrintIndex &gt; 1</c> 时在模板根 <c>Column</c> 末尾追加一条居中
    /// <c>Text(Key=print.footer.reprint, Args={n: PrintIndex})</c>；根不是 <c>Column</c> 则外包一层 <c>Column</c>。
    /// <para>
    /// 测试页（<c>Trigger=Test</c> 且 <c>PrintIndex=1</c>）不注入补打标识（设计 §9.6 A3 末条：测试页不写补打标识）。
    /// </para>
    /// </summary>
    private static TemplateTree InjectReprintFooter(TemplateTree tree, int printIndex)
    {
        var footer = new PrintTemplateNode
        {
            Type = TemplateNodeType.Text,
            Key = ReprintFooterKey,
            Args = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [ReprintFooterArg] = printIndex.ToString(System.Globalization.CultureInfo.InvariantCulture),
            },
            Align = TemplateAlign.Center,
            SuppressWhenEmpty = false,
        };

        return AppendRootChild(tree, footer);
    }

    private static TemplateTree PrependRootChild(TemplateTree tree, PrintTemplateNode node)
    {
        if (tree.Root.Type != TemplateNodeType.Column)
            return new TemplateTree(tree.SchemaVersion, new PrintTemplateNode
            {
                Type = TemplateNodeType.Column,
                Children = [node, tree.Root],
            });

        var children = new List<PrintTemplateNode>(tree.Root.Children.Count + 1) { node };
        children.AddRange(tree.Root.Children);
        return new TemplateTree(tree.SchemaVersion, CloneColumn(tree.Root, children));
    }

    private static TemplateTree AppendRootChild(TemplateTree tree, PrintTemplateNode node)
    {
        if (tree.Root.Type != TemplateNodeType.Column)
            return new TemplateTree(tree.SchemaVersion, new PrintTemplateNode
            {
                Type = TemplateNodeType.Column,
                Children = [tree.Root, node],
            });

        var children = new List<PrintTemplateNode>(tree.Root.Children.Count + 1);
        children.AddRange(tree.Root.Children);
        children.Add(node);
        return new TemplateTree(tree.SchemaVersion, CloneColumn(tree.Root, children));
    }

    private static PrintTemplateNode CloneColumn(PrintTemplateNode source, List<PrintTemplateNode> children) => new()
    {
        Type = TemplateNodeType.Column,
        Children = children,
        Size = source.Size,
        Align = source.Align,
        IndentCols = source.IndentCols,
        SuppressWhenEmpty = source.SuppressWhenEmpty,
        Dual = source.Dual,
        GapDots = source.GapDots,
    };
}
