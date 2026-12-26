using System.Globalization;

namespace Kds.Core.Voice;

/// <summary>校验结果：<see cref="Errors"/>（拒存）/ <see cref="Warnings"/>（照存）/ <see cref="Infos"/>（提示）。</summary>
/// <param name="Errors">Error 级诊断（非空 = 拒存，<c>400 VALIDATION_FAILED</c>，<c>Reason = 首个 Error.Code@Index</c>）。</param>
/// <param name="Warnings">Warning 级诊断（照存，随响应带回）。</param>
/// <param name="Infos">Info 级诊断（非错、非警，如 <c>TemplateEmpty</c>）。</param>
public sealed record VoiceTemplateValidationResult(
    IReadOnlyList<VoiceTemplateIssue> Errors,
    IReadOnlyList<VoiceTemplateIssue> Warnings,
    IReadOnlyList<VoiceTemplateIssue> Infos)
{
    /// <summary>无任何诊断。</summary>
    public static VoiceTemplateValidationResult Empty { get; } = new([], [], []);

    /// <summary>是否可保存（无 Error）。</summary>
    public bool IsValid => Errors.Count == 0;

    /// <summary>首个 Error 的 <c>Reason</c> 形状：<c>&lt;Code&gt;@&lt;Index&gt;</c>（设计 D9 / §6.3）；无 Error → <see langword="null"/>。</summary>
    public string? FirstReason
        => Errors.Count == 0
            ? null
            : string.Format(CultureInfo.InvariantCulture, "{0}@{1}", Errors[0].Code, Errors[0].Index);
}

/// <summary>
/// 语音模板校验器（设计 §4.4；纯函数 0 IO）。保存校验（<c>PUT</c>）与编辑页实时预览（<c>Preview</c>）共用这一份真值。
/// </summary>
/// <remarks>
/// <para>Error：<c>TemplateBraceUnbalanced</c> / <c>TemplateUnknownVariable</c> / <c>TemplateVariableNotAllowedInScene</c> /
/// <c>TemplateBodyTooLong</c>(&gt;500) / <c>TemplateControlChar</c>。</para>
/// <para>Warning：<c>TemplateLong</c>（样例渲染结果字数 &gt; 60，Message 含预计秒数）。</para>
/// <para>Info：<c>TemplateEmpty</c>（<c>body == ""</c>：允许保存，渲染为空，叫号 <c>Skipped/TemplateEmpty</c>）。</para>
/// <para>Errors 按 <see cref="VoiceTemplateIssue.Index"/> 升序（同一下标保持检出顺序）。<c>TemplateLong</c> 只在无 Error 时计算
/// （有 Error 的正文渲染结果不可信，算字数无意义）。</para>
/// </remarks>
public static class VoiceTemplateValidator
{
    /// <summary>校验一份模板正文。</summary>
    /// <param name="kind">场景（<c>Call</c>/<c>AllDone</c>/<c>Timeout</c>/<c>Remind</c>/<c>SoldOut</c>）。</param>
    /// <param name="lang">语言（决定样例数据与软长度字数）。</param>
    /// <param name="body">模板正文（null 当空串）。</param>
    public static VoiceTemplateValidationResult Validate(string? kind, string? lang, string? body)
    {
        var text = body ?? string.Empty;
        var ordered = new List<(int Index, int Sequence, VoiceTemplateIssue Issue)>();
        var warnings = new List<VoiceTemplateIssue>();
        var infos = new List<VoiceTemplateIssue>();
        var sequence = 0;

        void AddError(VoiceTemplateIssue issue) => ordered.Add((issue.Index, sequence++, issue));

        // ① 硬长度（VoiceTemplate.Body 列上限 500）
        if (text.Length > VoiceTemplateMetrics.MaxLength)
        {
            AddError(new VoiceTemplateIssue(
                VoiceTemplateIssueCodes.BodyTooLong,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "正文长度 {0} 超过上限 {1} 字",
                    text.Length,
                    VoiceTemplateMetrics.MaxLength),
                0,
                text.Length));
        }

        // ② 控制字符（\r / \n / \t 允许）
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch < 0x20 && ch is not ('\r' or '\n' or '\t'))
            {
                AddError(new VoiceTemplateIssue(
                    VoiceTemplateIssueCodes.ControlChar,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "含非法控制字符 U+{0:X4}（位置 {1}）",
                        (int)ch,
                        i),
                    i,
                    1));
            }
        }

        // ③ 花括号配对 + 切词
        var parse = VoiceTemplateParser.Parse(text);
        foreach (var issue in parse.Issues)
        {
            AddError(issue);
        }

        // ④ 变量白名单 + 场景矩阵（逐处检查，重复变量逐处报告）
        foreach (var token in parse.Tokens)
        {
            if (!token.IsPlaceholder)
            {
                continue;
            }

            var name = token.Name;
            if (!VoiceVariables.IsKnown(name))
            {
                AddError(new VoiceTemplateIssue(
                    VoiceTemplateIssueCodes.UnknownVariable,
                    $"未知变量 {token.Text}，可用变量：{AvailableVariableList()}",
                    token.Index,
                    token.Length));
                continue;
            }

            if (!VoiceVariables.IsAllowed(kind, name))
            {
                AddError(new VoiceTemplateIssue(
                    VoiceTemplateIssueCodes.VariableNotAllowedInScene,
                    $"场景 {kind} 不允许使用变量 {token.Text}，本场景可用：{AllowedVariableList(kind)}",
                    token.Index,
                    token.Length));
            }
        }

        // ⑤ 空正文：Info（非错）
        if (text.Length == 0)
        {
            infos.Add(new VoiceTemplateIssue(VoiceTemplateIssueCodes.Empty, "正文为空：该场景不播报", 0, 0));
        }

        var errors = ordered
            .OrderBy(static item => item.Index)
            .ThenBy(static item => item.Sequence)
            .Select(static item => item.Issue)
            .ToArray();

        // ⑥ 软长度（样例渲染字数 > 60）→ Warning；仅在无 Error 时计算
        if (errors.Length == 0 && text.Length > 0)
        {
            var sample = VoiceTemplateSample.ForLang(lang);
            var rendered = VoiceTemplateRenderer.Render(text, sample).Text;
            var charCount = VoiceTemplateMetrics.CharCount(rendered);
            if (charCount > VoiceTemplateMetrics.LongThreshold)
            {
                var seconds = VoiceTemplateMetrics.EstimatedSeconds(charCount);
                warnings.Add(new VoiceTemplateIssue(
                    VoiceTemplateIssueCodes.Long,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "超过 {0} 字，预计播报 {1} 秒",
                        VoiceTemplateMetrics.LongThreshold,
                        VoiceTemplateMetrics.FormatSeconds(seconds)),
                    0,
                    text.Length));
            }
        }

        return new VoiceTemplateValidationResult(errors, warnings, infos);
    }

    /// <summary>可用变量清单（带花括号，顿号分隔），用于 <c>ErrorMessage</c>。</summary>
    public static string AvailableVariableList()
        => string.Join("、", VoiceVariables.All.Select(VoiceVariables.Token));

    /// <summary>某场景可用变量清单（带花括号，顿号分隔）；未知场景 → 空串。</summary>
    /// <param name="kind">场景。</param>
    public static string AllowedVariableList(string? kind)
        => string.Join("、", VoiceVariables.AllowedVariables(kind).Select(VoiceVariables.Token));
}
