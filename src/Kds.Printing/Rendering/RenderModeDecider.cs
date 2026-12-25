namespace Kds.Printing.Rendering;

using Kds.Printing.Fonts;
using Kds.Printing.Layout;
using Kds.Printing.Templates;

/// <summary>
/// 渲染模式裁决原因（设计 §7.2：写进 <c>PrintJob.RenderModeSource</c>，值名逐字照抄）。
/// </summary>
public enum RenderModeSource
{
    /// <summary>未降级：生效值 = 打印机配置 <c>PrinterConfig.RenderMode</c>。</summary>
    Printer = 0,

    /// <summary>模板生效字体绑定非 <c>Builtin</c>（宋体/黑体/雅黑/隶书/楷体/Arial/Times/Noto 及默认绑定全算）→ 强制 Image。</summary>
    ForcedByFont = 1,

    /// <summary>模板 <c>LangMode=Dual</c> 或生效主语言 ≠ <c>zh-CN</c> → 强制 Image。</summary>
    ForcedByLang = 2,

    /// <summary>快照任一字面文本含 GB18030 无法编码字符 → 强制 Image。</summary>
    ForcedByEncoding = 3,

    /// <summary>模板含 <c>Barcode</c>/<c>Qr</c>/图片节点（EscPos 语义子集不支持）→ 强制 Image。</summary>
    ForcedByGraphics = 4,
}

/// <summary>渲染模式裁决结果（设计 §7.2）：生效值 <see cref="RenderMode"/> + 原因 <see cref="Source"/>。</summary>
/// <param name="RenderMode">生效渲染模式（写 <c>PrintJob.RenderMode</c>）。</param>
/// <param name="Source">裁决原因（写 <c>PrintJob.RenderModeSource</c>）。</param>
public sealed record RenderModeDecision(PrintRenderMode RenderMode, RenderModeSource Source)
{
    /// <summary>生效值线名（<c>Image</c> / <c>EscPos</c>，即 <c>PrintJob.RenderMode</c> 落库文本）。</summary>
    public string RenderModeName => RenderMode.ToString();

    /// <summary>原因线名（<c>Printer</c> / <c>ForcedByFont</c> / …，即 <c>PrintJob.RenderModeSource</c> 落库文本）。</summary>
    public string SourceName => Source.ToString();
}

/// <summary>
/// 渲染模式裁决输入（设计 §7.2，任务生成时单点执行）：
/// 打印机配置的 <c>RenderMode</c> + 模板语言/字体绑定 + 图形节点事实 + 快照字面文本。
/// </summary>
public sealed record RenderModeRequest
{
    private static readonly IReadOnlyDictionary<string, string> EmptyBindings =
        new Dictionary<string, string>(0);

    /// <summary>打印机配置的 <c>PrinterConfig.RenderMode</c>（<see cref="PrintRenderMode.Image"/> / <see cref="PrintRenderMode.EscPos"/>）。</summary>
    public required PrintRenderMode PrinterRenderMode { get; init; }

    /// <summary>模板级 <c>PrintTemplate.LangMode</c>（缺省 <see cref="TemplateLangMode.Single"/>）。</summary>
    public TemplateLangMode LangMode { get; init; } = TemplateLangMode.Single;

    /// <summary>生效主语言（<c>PrimaryLang ?? StoreConfig.MainLang</c>；空视作 <c>zh-CN</c>）。</summary>
    public string EffectivePrimaryLang { get; init; } = FontCatalog.LangZhCn;

    /// <summary>生效副语言（仅 <see cref="TemplateLangMode.Dual"/> 有意义）。</summary>
    public string? SecondaryLang { get; init; }

    /// <summary><c>PrintTemplate.FontBindingsJson</c> 反序列化结果（<c>{}</c> ⇒ 走 <c>DefaultForLang</c>）。</summary>
    public IReadOnlyDictionary<string, string> FontBindings { get; init; } = EmptyBindings;

    /// <summary>
    /// 模板是否含 <c>Barcode</c>/<c>Qr</c>/图片节点（EscPos 不支持）。
    /// <para>
    /// V1 的 <c>TemplateParser</c> 已拒绝这些节点（§4.4-1 / C9），已解析树恒为 <see langword="false"/>；
    /// 保留该事实位让裁决规则完整（历史数据/未来节点可显式置 true）。
    /// </para>
    /// </summary>
    public bool HasGraphicsNode { get; init; }

    /// <summary>快照中所有字面文本（<c>Meta</c> / <c>Items</c> 的字符串与 <c>LocalizedText</c> 全部取值，见 <see cref="RenderModeDecider.CollectSnapshotTexts"/>）。</summary>
    public IReadOnlyList<string> SnapshotTexts { get; init; } = [];
}

/// <summary>
/// 双输出模式裁决（设计 §7.2，单点执行、写死；执行端不决策）：
/// <code>
/// effective = Printer.RenderMode; source = "Printer"
/// if effective == "EscPos":
///     if 模板任一可能被渲染语言的生效绑定 != Builtin:  source=ForcedByFont;     effective=Image
///     elif LangMode == Dual:                            source=ForcedByLang;     effective=Image
///     elif 含 Barcode/Qr/图片节点:                       source=ForcedByGraphics; effective=Image
///     elif 生效主语言 != zh-CN:                          source=ForcedByLang;     effective=Image
///     elif 快照任一字面文本含 GB18030 无法编码字符:        source=ForcedByEncoding; effective=Image
/// </code>
/// 「生效绑定」= <c>binding[lang]</c> → <c>binding["*"]</c> → <c>DefaultForLang(lang)</c>（设计 §5.2）；
/// 「可能被渲染的语言」= 生效主语言（<c>LangMode=Dual</c> 时加副语言）（设计 §7.2 字体验收写死）。
/// 默认模板（<c>FontBindingsJson={}</c> ⇒ <c>zh-CN → SimHei</c>）在 EscPos 打印机上一律 <c>ForcedByFont → Image</c>。
/// </summary>
public static class RenderModeDecider
{
    private static readonly string[] KnownNodeTypes = Enum.GetNames<TemplateNodeType>();

    /// <summary>执行裁决（设计 §7.2 五步顺序判定；命中第一条即返回）。</summary>
    /// <param name="request">裁决输入。</param>
    /// <returns>生效渲染模式 + 原因。</returns>
    public static RenderModeDecision Decide(RenderModeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.PrinterRenderMode is not (PrintRenderMode.Image or PrintRenderMode.EscPos))
            throw new ArgumentOutOfRangeException(nameof(request), request.PrinterRenderMode, "RenderMode 值域：Image / EscPos。");

        if (request.PrinterRenderMode == PrintRenderMode.Image)
            return new RenderModeDecision(PrintRenderMode.Image, RenderModeSource.Printer);

        var primaryLang = string.IsNullOrEmpty(request.EffectivePrimaryLang)
            ? FontCatalog.LangZhCn
            : request.EffectivePrimaryLang;

        // 1) 字体：任一「可能被渲染」的语言生效绑定 != Builtin → ForcedByFont（默认 {} 走 SimHei 即命中）。
        if (HasNonBuiltinEffectiveBinding(request, primaryLang))
            return new RenderModeDecision(PrintRenderMode.Image, RenderModeSource.ForcedByFont);

        // 2) 双语永不 EscPos。
        if (request.LangMode == TemplateLangMode.Dual)
            return new RenderModeDecision(PrintRenderMode.Image, RenderModeSource.ForcedByLang);

        // 3) 图形/条码节点。
        if (request.HasGraphicsNode)
            return new RenderModeDecision(PrintRenderMode.Image, RenderModeSource.ForcedByGraphics);

        // 4) 非 zh-CN 主语言（内置字库仅 GB18030 子集）。
        if (!string.Equals(primaryLang, FontCatalog.LangZhCn, StringComparison.Ordinal))
            return new RenderModeDecision(PrintRenderMode.Image, RenderModeSource.ForcedByLang);

        // 5) 快照任一字面文本含 GB18030 无法编码字符。
        if (ContainsUnencodableText(request.SnapshotTexts))
            return new RenderModeDecision(PrintRenderMode.Image, RenderModeSource.ForcedByEncoding);

        return new RenderModeDecision(PrintRenderMode.EscPos, RenderModeSource.Printer);
    }

    /// <summary>按布局文档组装裁决输入并执行裁决（<see cref="LayoutDocument"/> 持有模板语言/字体/快照全部事实）。</summary>
    /// <param name="document">布局输入文档。</param>
    /// <param name="printerRenderMode">打印机配置 <c>RenderMode</c>。</param>
    /// <param name="hasGraphicsNode">
    /// 模板是否含图形/条码节点；<see langword="null"/> = 自动扫描模板树（V1 已解析树恒 false）。
    /// </param>
    public static RenderModeDecision Decide(
        LayoutDocument document,
        PrintRenderMode printerRenderMode,
        bool? hasGraphicsNode = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        return Decide(RequestFor(document, printerRenderMode, hasGraphicsNode));
    }

    /// <summary>由布局文档组装裁决输入。</summary>
    /// <param name="document">布局输入文档。</param>
    /// <param name="printerRenderMode">打印机配置 <c>RenderMode</c>。</param>
    /// <param name="hasGraphicsNode">模板是否含图形/条码节点；<see langword="null"/> = 自动扫描模板树。</param>
    public static RenderModeRequest RequestFor(
        LayoutDocument document,
        PrintRenderMode printerRenderMode,
        bool? hasGraphicsNode = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        return new RenderModeRequest
        {
            PrinterRenderMode = printerRenderMode,
            LangMode = document.LangMode,
            EffectivePrimaryLang = document.EffectivePrimaryLang,
            SecondaryLang = document.SecondaryLang,
            FontBindings = document.FontBindings,
            HasGraphicsNode = hasGraphicsNode ?? TemplateHasGraphicsNode(document.Template),
            SnapshotTexts = CollectSnapshotTexts(document),
        };
    }

    /// <summary>某语言下的生效字体绑定：<c>binding[lang]</c> → <c>binding["*"]</c> → <c>DefaultForLang(lang)</c>（§5.2）。</summary>
    /// <param name="bindings">模板字体绑定；null 等价 <c>{}</c>。</param>
    /// <param name="lang">目标语言码。</param>
    /// <returns>生效 FontId（原样，不校验是否为 Builtin）。</returns>
    public static string EffectiveBinding(IReadOnlyDictionary<string, string>? bindings, string? lang)
    {
        if (bindings is not null)
        {
            if (!string.IsNullOrEmpty(lang)
                && bindings.TryGetValue(lang, out var exact)
                && !string.IsNullOrEmpty(exact))
            {
                return exact;
            }

            if (bindings.TryGetValue(FontCatalog.WildcardLang, out var wildcard) && !string.IsNullOrEmpty(wildcard))
                return wildcard;
        }

        return FontCatalog.DefaultForLang(lang);
    }

    /// <summary>
    /// 模板树是否含 EscPos 不支持的节点（<c>Barcode</c>/<c>Qr</c>/图片等未知节点类型）。
    /// V1 解析器已拒绝这些节点，已解析种子树恒为 <see langword="false"/>。
    /// </summary>
    /// <param name="template">模板树。</param>
    public static bool TemplateHasGraphicsNode(TemplateTree? template)
    {
        if (template is null)
            return false;
        return NodeHasGraphics(template.Root);

        static bool NodeHasGraphics(PrintTemplateNode? node)
        {
            if (node is null)
                return false;
            if (!KnownNodeTypes.Contains(node.Type.ToString(), StringComparer.Ordinal))
                return true;
            if (NodeHasGraphics(node.Child))
                return true;
            foreach (var child in node.Children)
            {
                if (NodeHasGraphics(child))
                    return true;
            }

            return false;
        }
    }

    /// <summary>
    /// 收集快照（<c>Meta</c> / <c>Items</c>）中的全部字面文本（设计 §7.2：快照任一字面文本）。
    /// <c>LocalizedText</c> 的全部语言取值都纳入（保守：任一值不可编码即强制 Image）。
    /// </summary>
    /// <param name="document">布局输入文档。</param>
    /// <returns>快照字面文本集合（非空值，保序）。</returns>
    public static IReadOnlyList<string> CollectSnapshotTexts(LayoutDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var texts = new List<string>();
        var meta = document.Meta;

        AddPlain(texts, meta.StoreName);
        AddLocalized(texts, meta.StationName);
        AddLocalized(texts, meta.TableNo);
        AddLocalized(texts, meta.TableNos);
        AddPlain(texts, meta.PosOrderNo);
        AddPlain(texts, meta.OperatorName);
        AddPlain(texts, meta.Flags);

        foreach (var item in document.Items)
        {
            AddLocalized(texts, item.DishName);
            AddPlain(texts, item.MergeBaseName);
            AddLocalized(texts, item.Taste);
            AddLocalized(texts, item.Method);
            AddPlain(texts, item.Unit);
            AddPlain(texts, item.Spec);
            AddPlain(texts, item.Remark);
            AddLocalized(texts, item.ComboLabel);
            AddLocalized(texts, item.TableNo);
            AddPlain(texts, item.Flags);
        }

        return texts;
    }

    private static bool HasNonBuiltinEffectiveBinding(RenderModeRequest request, string primaryLang)
    {
        var langs = new List<string>(2) { primaryLang };
        if (request.LangMode == TemplateLangMode.Dual && !string.IsNullOrEmpty(request.SecondaryLang))
            langs.Add(request.SecondaryLang);

        foreach (var lang in langs)
        {
            var effective = EffectiveBinding(request.FontBindings, lang);
            if (!string.Equals(effective, FontCatalog.Builtin, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static bool ContainsUnencodableText(IReadOnlyList<string>? texts)
    {
        if (texts is null)
            return false;
        foreach (var text in texts)
        {
            if (!Gb18030Encoding.CanEncode(text))
                return true;
        }

        return false;
    }

    private static void AddPlain(List<string> texts, string? text)
    {
        if (!string.IsNullOrEmpty(text))
            texts.Add(text);
    }

    private static void AddLocalized(List<string> texts, LayoutLocalizedText? value)
    {
        if (value is null)
            return;
        foreach (var text in value.AllValues())
            AddPlain(texts, text);
    }
}
