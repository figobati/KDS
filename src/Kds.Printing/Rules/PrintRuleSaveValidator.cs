namespace Kds.Printing.Rules;

using Kds.Printing.Templates;

/// <summary>
/// <c>POST/PUT /api/Admin/Print/Rules</c> 的语言校验入参（设计 D5 / §6.1：模板语言无关，语言在绑定层选）。
/// </summary>
public sealed record PrintRuleSaveRequest
{
    /// <summary>主语言（可空；空 ⇒ 生效值取 <see cref="PrintRuleSaveContext.StoreMainLang"/>，再空回退 <c>zh-CN</c>）。</summary>
    public string? PrimaryLang { get; init; }

    /// <summary>副语言（模板 <c>LangMode=Dual</c> 必填且 ≠ 生效主语言；单语时忽略）。</summary>
    public string? SecondaryLang { get; init; }
}

/// <summary>
/// 规则保存校验上下文（引用模板的 <c>LangMode</c> 与门店主语言）。
/// </summary>
public sealed record PrintRuleSaveContext
{
    /// <summary>引用模板的 <c>PrintTemplate.LangMode</c>（<c>Single</c> / <c>Dual</c>；空 ⇒ 缺省 <c>Single</c>）。</summary>
    public string? TemplateLangMode { get; init; }

    /// <summary>门店主语言 <c>StoreConfig.MainLang</c>（规则 <c>PrimaryLang</c> 空时的生效值；空则回退 <c>zh-CN</c>）。</summary>
    public string? StoreMainLang { get; init; }
}

/// <summary>规则语言校验结果（<see cref="Reason"/> 即端点 <c>VALIDATION_FAILED</c> 的 Reason 串）。</summary>
/// <param name="Errors">拒绝保存的 Reason 列表（按原因去重保序）。</param>
public sealed record PrintRuleSaveValidationResult(IReadOnlyList<string> Errors)
{
    /// <summary>是否可保存（无错误）。</summary>
    public bool IsValid => Errors.Count == 0;

    /// <summary>首个 Reason（无错误为 <see langword="null"/>）。</summary>
    public string? Reason => Errors.Count == 0 ? null : Errors[0];
}

/// <summary>
/// 打印规则保存的语言校验（设计 D5 / §6.1 / B23）：
/// <list type="bullet">
/// <item><c>PrimaryLang</c> 非空 ⇒ 必须在支持语言白名单 <c>zh-CN</c> / <c>zh-TW</c> / <c>en-US</c>（否则 <c>LangNotSupported:{code}</c>）；</item>
/// <item>模板 <c>LangMode=Dual</c> ⇒ <c>SecondaryLang</c> 必填（<c>SecondaryLangRequired</c>）、在支持语言白名单内（<c>LangNotSupported:{code}</c>）、且 ≠ 生效主语言（<c>SecondaryLangSameAsPrimary</c>；生效主语言 = <c>PrimaryLang ?? StoreConfig.MainLang ?? zh-CN</c>）；</item>
/// <item>模板 <c>LangMode=Single</c> ⇒ <c>SecondaryLang</c> 忽略（不校验语言码、不要求 ≠ 主语言）。</item>
/// </list>
/// <para>纯函数、不读库：引用模板行 / 门店配置由端点卡查好后传入。</para>
/// </summary>
public static class PrintRuleSaveValidator
{
    /// <summary>执行规则语言校验。</summary>
    /// <param name="request">规则保存入参（<c>PrimaryLang</c> / <c>SecondaryLang</c>）。</param>
    /// <param name="context">引用模板的 <c>LangMode</c> 与门店主语言。</param>
    public static PrintRuleSaveValidationResult Validate(PrintRuleSaveRequest request, PrintRuleSaveContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        var errors = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void AddError(string reason)
        {
            if (seen.Add(reason))
                errors.Add(reason);
        }

        var primary = Normalize(request.PrimaryLang);
        var secondary = Normalize(request.SecondaryLang);
        var langModeRaw = string.IsNullOrWhiteSpace(context.TemplateLangMode)
            ? TemplateVocabulary.DefaultLangMode
            : context.TemplateLangMode!.Trim();
        var isDual = TemplateVocabulary.TryParseLangMode(langModeRaw, out var langMode)
            && langMode == TemplateLangMode.Dual;

        var effectivePrimary = primary ?? Normalize(context.StoreMainLang) ?? TemplateVocabulary.BaseLang;
        if (primary is not null && !TemplateVocabulary.IsSupportedLang(primary))
            AddError(TemplateValidationReasons.LangNotSupportedFor(primary));

        if (!isDual)
            return new PrintRuleSaveValidationResult(errors);

        if (secondary is null)
        {
            AddError(TemplateValidationReasons.SecondaryLangRequired);
            return new PrintRuleSaveValidationResult(errors);
        }

        if (!TemplateVocabulary.IsSupportedLang(secondary))
            AddError(TemplateValidationReasons.LangNotSupportedFor(secondary));

        if (string.Equals(secondary, effectivePrimary, StringComparison.Ordinal))
            AddError(TemplateValidationReasons.SecondaryLangSameAsPrimary);

        return new PrintRuleSaveValidationResult(errors);
    }

    private static string? Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
