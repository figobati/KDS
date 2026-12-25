using System.Text.Json;

namespace Kds.Printing.Templates;

/// <summary>
/// 模板保存校验所需的字体目录视图（设计 §5.1 <c>FontCatalog</c> 的只读投影）。
/// <para>
/// <c>Kds.Printing.Fonts.FontCatalog</c>（字体卡）为编译期常量表；本接口只暴露模板校验用到的
/// 四项能力，避免模板解析层与 Skia 字体加载耦合，也便于单测注入确定性替身：
/// </para>
/// <list type="bullet">
/// <item><see cref="IsKnownFont"/> ← <c>FontCatalog</c> 是否含该 <c>FontId</c>（大小写敏感）；</item>
/// <item><see cref="LangsOf"/> ← <c>FontCatalog[id].Langs</c>（语言覆盖声明，如 <c>SimHei → ["zh-CN"]</c>）；</item>
/// <item><see cref="IsAvailable"/> ← 字体文件本机是否可探测（<c>Available</c>，设计 §5.1 三处探测）；</item>
/// <item><see cref="DefaultForLang"/> ← <c>FontCatalog.DefaultForLang(lang)</c>（zh-CN→SimHei、zh-TW→NotoSansTC、en-US→Arial）。</item>
/// </list>
/// </summary>
public interface ITemplateFontCatalog
{
    /// <summary>该 <c>FontId</c> 是否在 <c>FontCatalog</c> 中（严格：大小写敏感）。</summary>
    /// <param name="fontId">字体 id（如 <c>SimHei</c>）。</param>
    bool IsKnownFont(string fontId);

    /// <summary>该字体的语言覆盖声明（<c>FontCatalog[id].Langs</c>）。</summary>
    /// <param name="fontId">已知字体 id。</param>
    IReadOnlyCollection<string> LangsOf(string fontId);

    /// <summary>该字体文件本机是否可用（空字体文件缺失 → false，仅产生 Warning，不拒绝保存）。</summary>
    /// <param name="fontId">已知字体 id。</param>
    bool IsAvailable(string fontId);

    /// <summary>某语言的默认绑定字体（<c>FontCatalog.DefaultForLang</c>）。</summary>
    /// <param name="lang">BCP-47 语言码。</param>
    string DefaultForLang(string lang);
}

/// <summary>
/// 模板保存入参（设计 §9.6 A6 写入 body：<c>TemplateName/TemplateKind/TasteLayout/LangMode?/PrimaryLang?/
/// SecondaryLang?/DualLayout?/FontBindingsJson?/BodyJson/IsDefault</c> 中与校验相关的字段）。
/// </summary>
public sealed record TemplateSaveRequest
{
    /// <summary>模板类（<c>OrderSummary</c> / <c>ItemSummary</c> / <c>ItemSlip</c>，必填）。</summary>
    public string? TemplateKind { get; init; }

    /// <summary>做法排法（<c>OwnLine</c> / <c>Column</c> / <c>Inline</c>，必填）。</summary>
    public string? TasteLayout { get; init; }

    /// <summary>单/双语（<c>Single</c> / <c>Dual</c>；空 ⇒ 缺省 <c>Single</c>）。</summary>
    public string? LangMode { get; init; }

    /// <summary>主语言（空 ⇒ 生效值取 <see cref="TemplateSaveContext.StoreMainLang"/>）。</summary>
    public string? PrimaryLang { get; init; }

    /// <summary>副语言（<c>LangMode=Dual</c> 必填且 ≠ 生效主语言；单语时忽略）。</summary>
    public string? SecondaryLang { get; init; }

    /// <summary>副语言排法（<c>SecondLine</c> / <c>Parenthesis</c>；空 ⇒ 缺省 <c>SecondLine</c>）。</summary>
    public string? DualLayout { get; init; }

    /// <summary>字体按语言绑定 JSON（空 ⇒ 缺省 <c>"{}"</c>，全部走默认绑定）。</summary>
    public string? FontBindingsJson { get; init; }

    /// <summary>模板树 JSON（<c>PrintTemplate.BodyJson</c>）。</summary>
    public string? BodyJson { get; init; }

    /// <summary>是否该类默认模板（§4.4-8 事务行为由保存端点执行，见 <see cref="TemplateSavePolicy"/>）。</summary>
    public bool IsDefault { get; init; }
}

/// <summary>
/// 模板保存校验上下文（环境事实）。
/// </summary>
public sealed record TemplateSaveContext
{
    /// <summary>基准语言包（zh-CN）key 集合（§4.4-2）。</summary>
    public required IReadOnlySet<string> ZhCnLanguageKeys { get; init; }

    /// <summary>字体目录只读投影（§4.4-6 / §4.4-7）。</summary>
    public required ITemplateFontCatalog FontCatalog { get; init; }

    /// <summary>门店主语言 <c>StoreConfig.MainLang</c>（<c>PrimaryLang</c> 空时的生效值；空则回退 zh-CN）。</summary>
    public string? StoreMainLang { get; init; }
}

/// <summary>
/// 模板保存校验结果（§4.4-1~7）。
/// </summary>
/// <param name="Tree">解析出的模板树（有错误时为 null）。</param>
/// <param name="Errors">拒绝保存的错误列表（按 Reason 去重保序）。</param>
/// <param name="Warnings">不拒绝保存的告警（§4.4-7 <c>FontUnavailable:{fontId}</c>，顶层附加）。</param>
/// <param name="Variables">静态扫描出的变量名（写 <c>PrintTemplate.Variables</c>）。</param>
public sealed record TemplateSaveValidationResult(
    TemplateTree? Tree,
    IReadOnlyList<TemplateValidationError> Errors,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Variables)
{
    /// <summary>是否可保存（无错误）。</summary>
    public bool IsValid => Errors.Count == 0;

    /// <summary>变量清单 JSON 数组（<c>PrintTemplate.Variables</c> 取值）。</summary>
    public string VariablesJson => JsonSerializer.Serialize(Variables);
}

/// <summary>
/// §4.4-8 / §4.4-9 的保存事务口径（纯函数；写库由保存端点卡在同一事务内执行，本层不碰数据库）：
/// <list type="bullet">
/// <item>§4.4-8：<c>IsDefault=true</c> ⇒ 同 <c>StoreId + TemplateKind</c> 其它未删行 <c>IsDefault</c> 必须在同一事务置 0；</item>
/// <item>§4.4-9：保存成功后 <c>Version = Version + 1</c>、<c>UpdatedAt/By</c> 更新（PUT 不做幂等语义，每次改版都 +1）。</item>
/// </list>
/// </summary>
public static class TemplateSavePolicy
{
    /// <summary>§4.4-8：本次保存是否需要在同事务把同 <c>TemplateKind</c> 其它行 <c>IsDefault</c> 置 0。</summary>
    /// <param name="isDefault">本次保存的 <c>IsDefault</c>。</param>
    public static bool RequiresExclusiveDefaultClear(bool isDefault) => isDefault;

    /// <summary>§4.4-9：保存成功后的版本号（每次保存 +1）。</summary>
    /// <param name="currentVersion">保存前 <c>Version</c>（新增行传 0）。</param>
    public static int NextVersion(int currentVersion) => checked(currentVersion + 1);
}

/// <summary>
/// 模板保存校验（设计 §4.4 全 9 条中的 1–7 同步执行；8/9 事务行为见 <see cref="TemplateSavePolicy"/>）。
/// <para>
/// 只返回错误/告警/扫描出的变量，<b>不写库</b>（保存事务由端点卡接）。
/// </para>
/// </summary>
public static class TemplateSaveValidator
{
    /// <summary>执行 §4.4 保存校验（1–7）。</summary>
    /// <param name="request">保存入参。</param>
    /// <param name="context">环境事实（语言包 key、字体目录、门店主语言）。</param>
    public static TemplateSaveValidationResult Validate(TemplateSaveRequest request, TemplateSaveContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        var errors = new List<TemplateValidationError>();
        var warnings = new List<string>();
        var errorReasons = new HashSet<string>(StringComparer.Ordinal);
        var warningSeen = new HashSet<string>(StringComparer.Ordinal);

        void AddError(string reason, string? path)
        {
            if (errorReasons.Add(reason))
            {
                errors.Add(new TemplateValidationError(reason, path));
            }
        }

        void AddWarning(string warning)
        {
            if (warningSeen.Add(warning))
            {
                warnings.Add(warning);
            }
        }

        // ── §4.4-4 模板字段枚举 ─────────────────────────────────────────────
        var kindValid = TemplateVocabulary.TryParseTemplateKind(request.TemplateKind, out _);
        if (!kindValid)
        {
            AddError(TemplateValidationReasons.TemplateKindInvalidFor(request.TemplateKind ?? string.Empty), nameof(request.TemplateKind));
        }

        if (!TemplateVocabulary.TryParseTasteLayout(request.TasteLayout, out _))
        {
            AddError(TemplateValidationReasons.TasteLayoutInvalidFor(request.TasteLayout ?? string.Empty), nameof(request.TasteLayout));
        }

        var langModeRaw = string.IsNullOrWhiteSpace(request.LangMode)
            ? TemplateVocabulary.DefaultLangMode
            : request.LangMode;
        var langModeValid = TemplateVocabulary.TryParseLangMode(langModeRaw, out var langMode);
        if (!langModeValid)
        {
            AddError(TemplateValidationReasons.LangModeInvalidFor(request.LangMode ?? string.Empty), nameof(request.LangMode));
        }

        var dualLayoutRaw = string.IsNullOrWhiteSpace(request.DualLayout)
            ? TemplateVocabulary.DefaultDualLayout
            : request.DualLayout;
        if (!TemplateVocabulary.TryParseDualLayout(dualLayoutRaw, out _))
        {
            AddError(TemplateValidationReasons.DualLayoutInvalidFor(request.DualLayout ?? string.Empty), nameof(request.DualLayout));
        }

        // ── §4.4-1 / 2 / 3 模板树（节点 / Props / 变量 / key / 列集） ──────
        var parse = TemplateParser.Parse(
            request.BodyJson,
            kindValid ? request.TemplateKind : null,
            context.ZhCnLanguageKeys);
        foreach (var error in parse.Errors)
        {
            AddError(error.Reason, error.Path);
        }

        // ── §4.4-5 双语与语言码 ────────────────────────────────────────────
        var effectivePrimary = EffectivePrimaryLang(request, context);
        if (!string.IsNullOrWhiteSpace(request.PrimaryLang) && !TemplateVocabulary.IsSupportedLang(request.PrimaryLang))
        {
            AddError(TemplateValidationReasons.LangNotSupportedFor(request.PrimaryLang), nameof(request.PrimaryLang));
        }

        if (langModeValid && langMode == TemplateLangMode.Dual)
        {
            if (string.IsNullOrWhiteSpace(request.SecondaryLang))
            {
                AddError(TemplateValidationReasons.SecondaryLangRequired, nameof(request.SecondaryLang));
            }
            else
            {
                if (!TemplateVocabulary.IsSupportedLang(request.SecondaryLang))
                {
                    AddError(TemplateValidationReasons.LangNotSupportedFor(request.SecondaryLang), nameof(request.SecondaryLang));
                }

                if (string.Equals(request.SecondaryLang, effectivePrimary, StringComparison.Ordinal))
                {
                    AddError(TemplateValidationReasons.SecondaryLangSameAsPrimary, nameof(request.SecondaryLang));
                }
            }
        }

        // ── §4.4-6 / §4.4-7 字体绑定与可用性 ───────────────────────────────
        var fontsInUse = new List<string>();
        void TrackFont(string? fontId)
        {
            if (!string.IsNullOrEmpty(fontId) && !fontsInUse.Contains(fontId, StringComparer.Ordinal))
            {
                fontsInUse.Add(fontId);
            }
        }

        var fontBindingsRaw = string.IsNullOrWhiteSpace(request.FontBindingsJson)
            ? TemplateVocabulary.DefaultFontBindingsJson
            : request.FontBindingsJson!;
        var bindings = ValidateFontBindings(fontBindingsRaw, context.FontCatalog, AddError, TrackFont);

        // 生效字体 = binding[lang] → binding["*"] → DefaultForLang(lang)（设计 §5.2 生效顺序）
        TrackFont(ResolveBoundFont(bindings, effectivePrimary, context.FontCatalog));
        if (langModeValid && langMode == TemplateLangMode.Dual
            && !string.IsNullOrWhiteSpace(request.SecondaryLang)
            && TemplateVocabulary.IsSupportedLang(request.SecondaryLang))
        {
            TrackFont(ResolveBoundFont(bindings, request.SecondaryLang!, context.FontCatalog));
        }

        foreach (var fontId in fontsInUse)
        {
            if (context.FontCatalog.IsKnownFont(fontId) && !context.FontCatalog.IsAvailable(fontId))
            {
                AddWarning(TemplateValidationReasons.FontUnavailableFor(fontId));
            }
        }

        return new TemplateSaveValidationResult(
            errors.Count == 0 ? parse.Tree : null,
            errors,
            warnings,
            parse.Variables);
    }

    private static string EffectivePrimaryLang(TemplateSaveRequest request, TemplateSaveContext context)
    {
        if (!string.IsNullOrWhiteSpace(request.PrimaryLang))
        {
            return request.PrimaryLang!;
        }

        if (!string.IsNullOrWhiteSpace(context.StoreMainLang))
        {
            return context.StoreMainLang!;
        }

        return TemplateVocabulary.BaseLang;
    }

    private static string ResolveBoundFont(
        IReadOnlyDictionary<string, string> bindings,
        string lang,
        ITemplateFontCatalog fontCatalog)
    {
        if (bindings.TryGetValue(lang, out var bound))
        {
            return bound;
        }

        if (bindings.TryGetValue("*", out var wildcard))
        {
            return wildcard;
        }

        return fontCatalog.DefaultForLang(lang);
    }

    private static Dictionary<string, string> ValidateFontBindings(
        string fontBindingsJson,
        ITemplateFontCatalog fontCatalog,
        Action<string, string?> addError,
        Action<string?> trackFont)
    {
        const string path = nameof(TemplateSaveRequest.FontBindingsJson);
        var bindings = new Dictionary<string, string>(StringComparer.Ordinal);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(fontBindingsJson);
        }
        catch (JsonException)
        {
            addError(TemplateValidationReasons.Invalid("FontBindingsJson"), path);
            return bindings;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                addError(TemplateValidationReasons.Invalid("FontBindingsJson"), path);
                return bindings;
            }

            foreach (var property in root.EnumerateObject())
            {
                var bindingKey = property.Name;
                var isWildcard = string.Equals(bindingKey, "*", StringComparison.Ordinal);
                if (!isWildcard && !TemplateVocabulary.IsSupportedLang(bindingKey))
                {
                    addError(TemplateValidationReasons.LangNotSupportedFor(bindingKey), path);
                }

                if (property.Value.ValueKind != JsonValueKind.String)
                {
                    addError(TemplateValidationReasons.Invalid("FontBindingsJson"), path);
                    continue;
                }

                var fontId = property.Value.GetString();
                if (string.IsNullOrEmpty(fontId) || !fontCatalog.IsKnownFont(fontId))
                {
                    addError(TemplateValidationReasons.FontUnknownFor(fontId ?? string.Empty), path);
                    continue;
                }

                trackFont(fontId);
                bindings[bindingKey] = fontId;

                // 语言覆盖校验：* 不校验；其余 key 必须被 FontCatalog[id].Langs 覆盖（zh-TW 禁绑 SC 字体）
                if (!isWildcard
                    && TemplateVocabulary.IsSupportedLang(bindingKey)
                    && !fontCatalog.LangsOf(fontId).Contains(bindingKey, StringComparer.Ordinal))
                {
                    addError(TemplateValidationReasons.FontLangUnsupportedFor(fontId, bindingKey), path);
                }
            }
        }

        return bindings;
    }
}
