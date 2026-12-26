using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Kds.Core.Voice;

/// <summary>渲染文本的度量结果（字数 / 预计秒数）。</summary>
/// <param name="CharCount">文本元素数（<c>StringInfo.LengthInTextElements</c>）。</param>
/// <param name="EstimatedSeconds">预计播报秒数（<c>Round(字数 / 5, 1, AwayFromZero)</c>）。</param>
public readonly record struct VoiceTextMetrics(int CharCount, decimal EstimatedSeconds);

/// <summary>
/// 模板字数 / 预计秒数 / 摘要哈希（设计 §4.4 / D11 / §6.8）。
/// </summary>
/// <remarks>
/// <para>
/// <b>字数口径</b>：样例**渲染结果**的文本元素数（<see cref="StringInfo.LengthInTextElements"/>），不是模板原文长度。
/// emoji / 代理对 / 组合字符按 1 个文本元素计。
/// </para>
/// <para>
/// <b>预计秒数</b> = <c>Math.Round(字数 / 5m, 1, MidpointRounding.AwayFromZero)</c>；空文本 → 0 字 0.0 秒。
/// </para>
/// </remarks>
public static class VoiceTemplateMetrics
{
    /// <summary>软长度阈值：样例渲染字数 &gt; 60 → <c>TemplateLong</c> Warning（仅警告，照存）。</summary>
    public const int LongThreshold = 60;

    /// <summary>硬长度上限：<c>VoiceTemplate.Body</c> / <c>CallLog.RenderedText</c> 列上限 500（> 拒存 / 渲染截断）。</summary>
    public const int MaxLength = 500;

    /// <summary>语速口径：每秒 5 个文本元素。</summary>
    public const decimal CharsPerSecond = 5m;

    /// <summary>文本元素数（空/null → 0）。</summary>
    /// <param name="text">已渲染文本。</param>
    public static int CharCount(string? text)
        => string.IsNullOrEmpty(text) ? 0 : new StringInfo(text).LengthInTextElements;

    /// <summary>由字数算预计秒数：<c>Round(n / 5, 1, AwayFromZero)</c>；n ≤ 0 → 0。</summary>
    /// <param name="charCount">文本元素数。</param>
    public static decimal EstimatedSeconds(int charCount)
        => charCount <= 0 ? 0m : Math.Round(charCount / CharsPerSecond, 1, MidpointRounding.AwayFromZero);

    /// <summary>文本的预计播报秒数。</summary>
    /// <param name="text">已渲染文本。</param>
    public static decimal EstimatedSeconds(string? text) => EstimatedSeconds(CharCount(text));

    /// <summary>一次求出字数与预计秒数。</summary>
    /// <param name="text">已渲染文本。</param>
    public static VoiceTextMetrics Measure(string? text)
    {
        var count = CharCount(text);
        return new VoiceTextMetrics(count, EstimatedSeconds(count));
    }

    /// <summary>预计秒数的固定一位小数字符串（<c>InvariantCulture</c>，如 <c>14.0</c>）。</summary>
    /// <param name="seconds">预计秒数。</param>
    public static string FormatSeconds(decimal seconds) => seconds.ToString("0.0", CultureInfo.InvariantCulture);

    /// <summary>
    /// 正文摘要哈希：<c>SHA-256(UTF8(text))</c> 前 8 位小写 hex（设计 §6.8 <c>BodyHash</c>，仅审计/排查用，不作回滚源）。
    /// </summary>
    /// <param name="text">模板正文（null 当空串）。</param>
    public static string SummaryHash(string? text)
    {
        var bytes = Encoding.UTF8.GetBytes(text ?? string.Empty);
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash)[..8].ToLowerInvariant();
    }
}
