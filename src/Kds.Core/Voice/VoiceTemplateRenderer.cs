using System.Globalization;
using System.Text;

namespace Kds.Core.Voice;

/// <summary>渲染结果：最终文本 + 渲染期告警（未知变量 / 超长截断）。</summary>
/// <param name="Text">渲染后文本（已折叠换行空白、已 Trim、≤ 500 字）。</param>
/// <param name="Warnings">渲染期告警（空 = 无告警）。</param>
public sealed record VoiceRenderResult(string Text, IReadOnlyList<VoiceTemplateIssue> Warnings)
{
    /// <summary>无告警且空文本的结果。</summary>
    public static VoiceRenderResult Empty { get; } = new(string.Empty, []);
}

/// <summary>
/// 语音模板渲染器（设计 §4.3 五步，纯函数 0 IO）。
/// </summary>
/// <remarks>
/// <para>① <b>单遍扫描</b>（★B12）：<see cref="VoiceTemplateParser"/> 切词后一次 <see cref="StringBuilder"/> 追加，
/// <b>替换结果绝不再扫描</b>——菜名里含 <c>{TableNo}</c> 原样输出，防变量注入。</para>
/// <para>② 白名单外占位符（只可能来自手改库/旧数据）→ 替换成 <c>""</c> 并返回
/// <c>{Code: TemplateUnknownVariable, Message: "TemplateUnknownVariable@{Index}:{token}"}</c> 告警；<b>永不输出 <c>{X}</c> 原文</b>。</para>
/// <para>③ 值缺失 → <c>""</c>；不做「悬挂标点清理」（避免把正常文案改坏）。</para>
/// <para>④ 收尾：<c>\r\n</c> / <c>\n</c> / <c>\r</c> / <c>\t</c> 折叠为单个空格，再 <c>Trim()</c>。</para>
/// <para>⑤ 输出 &gt; 500 字（<c>CallLog.RenderedText</c> 列上限）→ 按文本元素截断到 ≤ 500 字 + <c>TemplateTruncated</c> 告警。</para>
/// </remarks>
public static class VoiceTemplateRenderer
{
    /// <summary>渲染（使用上下文里的语言）。</summary>
    /// <param name="template">模板正文（含 <c>{变量}</c>；null 当空串）。</param>
    /// <param name="context">渲染上下文（null 当 <see cref="VoiceRenderContext.Empty"/>）。</param>
    public static VoiceRenderResult Render(string? template, VoiceRenderContext? context)
    {
        var ctx = context ?? VoiceRenderContext.Empty;
        var parse = VoiceTemplateParser.Parse(template);
        var warnings = new List<VoiceTemplateIssue>();
        var builder = new StringBuilder();

        foreach (var token in parse.Tokens)
        {
            if (!token.IsPlaceholder)
            {
                builder.Append(token.Text);
                continue;
            }

            var name = token.Name;
            if (!VoiceVariables.IsKnown(name))
            {
                // 白名单外：替换为 ""，永不输出 {X} 原文
                warnings.Add(new VoiceTemplateIssue(
                    VoiceTemplateIssueCodes.UnknownVariable,
                    string.Format(CultureInfo.InvariantCulture, "{0}@{1}:{2}", VoiceTemplateIssueCodes.UnknownVariable, token.Index, token.Text),
                    token.Index,
                    token.Length));
                continue;
            }

            builder.Append(ResolveValue(name, ctx));
        }

        var text = CollapseWhitespace(builder.ToString());
        if (text.Length > VoiceTemplateMetrics.MaxLength)
        {
            var originalLength = text.Length;
            text = TruncateByTextElements(text, VoiceTemplateMetrics.MaxLength);
            warnings.Add(new VoiceTemplateIssue(
                VoiceTemplateIssueCodes.Truncated,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "渲染结果 {0} 字超过 {1} 字上限，已截断为 {2} 字",
                    originalLength,
                    VoiceTemplateMetrics.MaxLength,
                    text.Length),
                0,
                originalLength));
        }

        return new VoiceRenderResult(text, warnings);
    }

    /// <summary>变量取值（变量名必须已在白名单内；调用方先判 <see cref="VoiceVariables.IsKnown"/>）。</summary>
    private static string ResolveValue(string name, VoiceRenderContext ctx) => name switch
    {
        VoiceVariables.TableNo => ctx.TableNo ?? string.Empty,
        VoiceVariables.TableNos => ctx.TableNos ?? string.Empty,
        VoiceVariables.TableName => FirstNonBlank(ctx.TableName, ctx.TableNo),
        VoiceVariables.DishNames => VoiceVariables.FormatDishNames(ctx.DishNames, ctx.Lang),
        VoiceVariables.DishName => ResolveDishName(ctx),
        VoiceVariables.DishCount => VoiceVariables.DedupeDishNames(ctx.DishNames).Count.ToString(CultureInfo.InvariantCulture),
        VoiceVariables.GuestCount => ctx.GuestCount is > 0
            ? ctx.GuestCount.Value.ToString(CultureInfo.InvariantCulture)
            : string.Empty,
        VoiceVariables.StoreName => ctx.StoreName ?? string.Empty,
        _ => string.Empty,
    };

    private static string ResolveDishName(VoiceRenderContext ctx)
    {
        if (!string.IsNullOrWhiteSpace(ctx.DishName))
        {
            return ctx.DishName;
        }

        var distinct = VoiceVariables.DedupeDishNames(ctx.DishNames);
        return distinct.Count > 0 ? distinct[0] : string.Empty;
    }

    private static string FirstNonBlank(string? preferred, string? fallback)
        => string.IsNullOrWhiteSpace(preferred) ? fallback ?? string.Empty : preferred;

    /// <summary>
    /// 收尾：把 <c>\r\n</c> / <c>\n</c> / <c>\r</c> / <c>\t</c> 连同一段里的空白折叠为**单个空格**，再 Trim。
    /// 普通空格不折叠（不做「多空格归一」）。
    /// </summary>
    private static string CollapseWhitespace(string raw)
    {
        if (raw.Length == 0)
        {
            return raw;
        }

        var builder = new StringBuilder(raw.Length);
        var i = 0;
        while (i < raw.Length)
        {
            var ch = raw[i];
            if (ch is '\r' or '\n' or '\t')
            {
                // 消费整段换行/制表符及其相邻空格
                while (i < raw.Length && raw[i] is '\r' or '\n' or '\t' or ' ')
                {
                    i++;
                }

                if (builder.Length > 0 && i < raw.Length && builder[^1] != ' ')
                {
                    builder.Append(' ');
                }

                continue;
            }

            builder.Append(ch);
            i++;
        }

        return builder.ToString().Trim();
    }

    /// <summary>按文本元素截断到 ≤ <paramref name="maxChars"/> 个 UTF-16 码元（不劈开代理对 / 组合字符）。</summary>
    private static string TruncateByTextElements(string text, int maxChars)
    {
        var builder = new StringBuilder(text.Length);
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
        {
            var element = (string)enumerator.Current;
            if (builder.Length + element.Length > maxChars)
            {
                break;
            }

            builder.Append(element);
        }

        return builder.ToString();
    }
}
