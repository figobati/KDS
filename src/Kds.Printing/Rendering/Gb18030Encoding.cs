namespace Kds.Printing.Rendering;

using System.Text;

/// <summary>
/// GB18030 编码（设计 §3.2 / §7.3，写死）：<c>Encoding.RegisterProvider(CodePagesEncodingProvider.Instance)</c>
/// + <c>Encoding.GetEncoding("GB18030")</c>，<b>禁止 UTF-8</b>；不可编码字符抛
/// <see cref="EncoderFallbackException"/>（由 <see cref="RenderModeDecider"/> 的 <c>ForcedByEncoding</c> 裁决期拦截）。
/// </summary>
internal static class Gb18030Encoding
{
    /// <summary>严格模式（EncoderFallback.ExceptionFallback）的 GB18030 编码器。</summary>
    public static Encoding Instance { get; } = Create();

    /// <summary>文本是否可全部按 GB18030 编码（空/null 视为可编码）。</summary>
    /// <param name="text">文本。</param>
    public static bool CanEncode(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return true;

        try
        {
            Instance.GetByteCount(text);
            return true;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>按 GB18030 编码（不可编码字符抛 <see cref="EncoderFallbackException"/>）。</summary>
    /// <param name="text">文本。</param>
    public static byte[] GetBytes(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Instance.GetBytes(text);
    }

    private static Encoding Create()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(
            "GB18030",
            EncoderFallback.ExceptionFallback,
            DecoderFallback.ExceptionFallback);
    }
}
