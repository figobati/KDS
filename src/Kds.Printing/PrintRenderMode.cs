namespace Kds.Printing;

/// <summary>
/// 打印输出模式（设计 §7.1；与 <c>PrintJob.RenderMode</c> 的生效值同名：<c>Image</c> / <c>EscPos</c>）。
/// <para>
/// 裁决在任务生成时单点执行（§7.2，后续卡）；字体/度量层只按调用方传入的模式选宽度算法：
/// <see cref="Image"/> 用 Skia 前进宽度，<see cref="EscPos"/> 用 GBK 列宽 × 12 dots。
/// </para>
/// </summary>
public enum PrintRenderMode
{
    /// <summary>软字体位图渲染（<c>GS v 0</c>，默认）。</summary>
    Image = 0,

    /// <summary>ESC/POS 指令模式（仅内置字库 + GB18030 单语）。</summary>
    EscPos = 1,
}
