using System.Text;

namespace Kds.Core.Voice;

/// <summary>模板 token 类型（设计 §4.3：切词只有字面量与占位符两种）。</summary>
public enum VoiceTemplateTokenKind
{
    /// <summary>字面量（原样输出，不再扫描）。</summary>
    Literal = 0,

    /// <summary>占位符（<c>{Name}</c>，含花括号切片）。</summary>
    Placeholder = 1,
}

/// <summary>
/// 模板切词结果的一项。<see cref="Index"/> / <see cref="Length"/> 都是**模板原文**的偏移与长度
/// （校验器用它们定位错误高亮区间）。
/// </summary>
/// <param name="Kind">token 类型。</param>
/// <param name="Text">原文切片（占位符含花括号，如 <c>{TableNo}</c>）。</param>
/// <param name="Index">在模板原文中的起始下标。</param>
/// <param name="Length">在模板原文中的长度。</param>
public sealed record VoiceTemplateToken(VoiceTemplateTokenKind Kind, string Text, int Index, int Length)
{
    /// <summary>是否占位符。</summary>
    public bool IsPlaceholder => Kind == VoiceTemplateTokenKind.Placeholder;

    /// <summary>占位符内的变量名（不带花括号；字面量恒 <c>""</c>）。</summary>
    public string Name
        => Kind == VoiceTemplateTokenKind.Placeholder && Text.Length >= 2 ? Text[1..^1] : string.Empty;
}

/// <summary>
/// 一条模板诊断（校验 <c>Errors[]/Warnings[]/Infos[]</c> 与渲染 <c>Warnings[]</c> 共用形状）。
/// </summary>
/// <param name="Code">诊断码（= <c>Reason</c> 前缀），取值见 <see cref="VoiceTemplateIssueCodes"/>。</param>
/// <param name="Message">人类可读文案。</param>
/// <param name="Index">模板原文中的起始下标（整个正文级别的问题为 0）。</param>
/// <param name="Length">模板原文中的长度（整个正文级别的问题为正文长度）。</param>
public sealed record VoiceTemplateIssue(string Code, string Message, int Index, int Length);

/// <summary>模板诊断码（设计 §4.4；只增不改）。</summary>
public static class VoiceTemplateIssueCodes
{
    /// <summary>花括号未配对（未闭合 <c>{</c>、孤立 <c>}</c>、嵌套 <c>{</c>、空 <c>{}</c>）。Error。</summary>
    public const string BraceUnbalanced = "TemplateBraceUnbalanced";

    /// <summary>变量不在 8 项白名单内（含占位符内空白）。Error。</summary>
    public const string UnknownVariable = "TemplateUnknownVariable";

    /// <summary>变量与场景矩阵不匹配。Error。</summary>
    public const string VariableNotAllowedInScene = "TemplateVariableNotAllowedInScene";

    /// <summary>正文长度超过 500（<c>VoiceTemplate.Body</c> 列上限）。Error。</summary>
    public const string BodyTooLong = "TemplateBodyTooLong";

    /// <summary>含 <c>\r</c>/<c>\n</c>/<c>\t</c> 以外 <c>char &lt; 0x20</c> 的控制字符。Error。</summary>
    public const string ControlChar = "TemplateControlChar";

    /// <summary>样例渲染结果字数超过 60（软长度）。Warning。</summary>
    public const string Long = "TemplateLong";

    /// <summary>空正文（允许保存；该场景不播报）。Info。</summary>
    public const string Empty = "TemplateEmpty";

    /// <summary>渲染结果超过 500 字已截断（渲染器告警，设计 §4.3 第 5 步）。Warning。</summary>
    public const string Truncated = "TemplateTruncated";
}

/// <summary>切词结果：token 序列 + 花括号配对问题（顺序 = 扫描顺序）。</summary>
/// <param name="Tokens">token 序列（覆盖原文全部分片）。</param>
/// <param name="Issues">切词阶段发现的问题（只有 <see cref="VoiceTemplateIssueCodes.BraceUnbalanced"/>）。</param>
public sealed record VoiceTemplateParseResult(
    IReadOnlyList<VoiceTemplateToken> Tokens,
    IReadOnlyList<VoiceTemplateIssue> Issues)
{
    /// <summary>是否有花括号配对问题。</summary>
    public bool HasIssues => Issues.Count > 0;
}

/// <summary>
/// 模板切词器（设计 §4.3 / §4.4）：从左到右把正文切成 <c>Literal</c> / <c>Placeholder</c>，校验与渲染共用。
/// </summary>
/// <remarks>
/// <para>
/// 纯函数、0 IO、不抛异常（脏数据也给出确定结果）。
/// </para>
/// <para>
/// 容错口径（这些输入都会被校验器判 <see cref="VoiceTemplateIssueCodes.BraceUnbalanced"/>，不会入库；
/// 但库里手改的脏数据仍要能渲染）：未闭合 <c>{</c> 的剩余全部按字面量（不改写不丢字）；
/// 嵌套 <c>{{</c> 丢弃外层 <c>{</c>、继续扫内层占位符；孤立 <c>}</c> 按字面量；<c>{}</c> 产出空名占位符（渲染期当未知变量 → <c>""</c>）。
/// </para>
/// </remarks>
public static class VoiceTemplateParser
{
    /// <summary>切词。</summary>
    /// <param name="template">模板正文（<see langword="null"/> 当空串）。</param>
    public static VoiceTemplateParseResult Parse(string? template)
    {
        var body = template ?? string.Empty;
        var tokens = new List<VoiceTemplateToken>();
        var issues = new List<VoiceTemplateIssue>();

        var pending = new StringBuilder();
        var pendingStart = -1;

        void AppendLiteral(char ch, int index)
        {
            if (pending.Length == 0 && pendingStart < 0)
            {
                pendingStart = index;
            }

            pending.Append(ch);
        }

        void FlushLiteral()
        {
            if (pending.Length == 0)
            {
                pendingStart = -1;
                return;
            }

            tokens.Add(new VoiceTemplateToken(VoiceTemplateTokenKind.Literal, pending.ToString(), pendingStart, pending.Length));
            pending.Clear();
            pendingStart = -1;
        }

        var i = 0;
        while (i < body.Length)
        {
            var ch = body[i];
            if (ch == '{')
            {
                FlushLiteral();

                // 向后找最近的 '}' 或 '{'
                var j = i + 1;
                while (j < body.Length && body[j] != '}' && body[j] != '{')
                {
                    j++;
                }

                if (j == body.Length)
                {
                    // 未闭合 '{'：剩余原文按字面量（不丢字、不抛异常）
                    issues.Add(new VoiceTemplateIssue(
                        VoiceTemplateIssueCodes.BraceUnbalanced,
                        "花括号未配对：\"{\" 缺少配对的 \"}\"",
                        i,
                        body.Length - i));
                    tokens.Add(new VoiceTemplateToken(
                        VoiceTemplateTokenKind.Literal,
                        body[i..],
                        i,
                        body.Length - i));
                    break;
                }

                if (body[j] == '{')
                {
                    // 嵌套 '{'：外层 '{' 未闭合先遇 '{'
                    issues.Add(new VoiceTemplateIssue(
                        VoiceTemplateIssueCodes.BraceUnbalanced,
                        "花括号未配对：占位符内出现嵌套的 \"{\"",
                        i,
                        j - i));
                    i = j;
                    continue;
                }

                // body[j] == '}'
                var length = j - i + 1;
                if (j == i + 1)
                {
                    issues.Add(new VoiceTemplateIssue(
                        VoiceTemplateIssueCodes.BraceUnbalanced,
                        "花括号未配对：占位符 \"{}\" 为空",
                        i,
                        2));
                }

                tokens.Add(new VoiceTemplateToken(VoiceTemplateTokenKind.Placeholder, body.Substring(i, length), i, length));
                i = j + 1;
                continue;
            }

            if (ch == '}')
            {
                FlushLiteral();
                issues.Add(new VoiceTemplateIssue(
                    VoiceTemplateIssueCodes.BraceUnbalanced,
                    "花括号未配对：多余的 \"}\"",
                    i,
                    1));
                tokens.Add(new VoiceTemplateToken(VoiceTemplateTokenKind.Literal, "}", i, 1));
                i++;
                continue;
            }

            AppendLiteral(ch, i);
            i++;
        }

        FlushLiteral();
        return new VoiceTemplateParseResult(tokens, issues);
    }

    /// <summary>
    /// 解析出的占位符变量（出现顺序、去重、带花括号，如 <c>["{TableNo}", "{DishNames}"]</c>）。
    /// <para>
    /// 供管理端 <c>GET /api/Admin/VoiceTemplates</c> 的 <c>Variables</c> 字段与 <c>VoiceTemplate.Variables</c> 列使用（设计 §6.2 / D16）。
    /// 不区分是否合法（校验器负责合法性）。
    /// </para>
    /// </summary>
    /// <param name="template">模板正文。</param>
    public static IReadOnlyList<string> DistinctTokens(string? template)
    {
        var parse = Parse(template);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var token in parse.Tokens)
        {
            if (token.IsPlaceholder && seen.Add(token.Text))
            {
                result.Add(token.Text);
            }
        }

        return result;
    }

    /// <summary>
    /// 解析出的占位符变量按出现顺序拼成 <c>{A},{B}</c>（与 <c>SeedData</c> 现有种子 <c>Variables</c> 列同格式，D16）。
    /// </summary>
    /// <param name="template">模板正文。</param>
    public static string JoinDistinctTokens(string? template)
        => string.Join(',', DistinctTokens(template));
}
