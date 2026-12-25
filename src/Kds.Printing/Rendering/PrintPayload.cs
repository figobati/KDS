namespace Kds.Printing.Rendering;

/// <summary>
/// 已渲染的打印字节流（设计 §9.5 E2 / §3.1 输出）：执行端只搬字节，不再决策（D8）。
/// </summary>
public sealed record PrintPayload
{
    /// <summary>位图分带 GS v 0 指令流（<c>Image</c> 模式产物）。</summary>
    public const string ContentTypeRasterGsv0 = "RasterGsv0";

    /// <summary>ESC/POS 指令字节流（<c>EscPos</c> 模式产物）。</summary>
    public const string ContentTypeEscPosStream = "EscPosStream";

    /// <summary>网络打印机建议分块大小（设计 §9.5：<c>Network→4096</c>）。</summary>
    public const int NetworkSuggestedChunkBytes = 4096;

    /// <summary>内容类型：<c>RasterGsv0</c>（分带 GS v 0 + 末尾 ESC d 4）｜<c>EscPosStream</c>。</summary>
    public required string ContentType { get; init; }

    /// <summary>页宽（dots；Image = 页码宽，EscPos = 纸张列宽换算 dots）。</summary>
    public int WidthDots { get; init; }

    /// <summary>页高（点数 / 行数；EscPos 流无固定高度，为 0）。</summary>
    public int TotalRows { get; init; }

    /// <summary>建议分块字节数（网络机 4096）。</summary>
    public int SuggestedChunkBytes { get; init; } = NetworkSuggestedChunkBytes;

    /// <summary>待发送字节（Image：<c>GS v 0</c> 分带流；EscPos：<c>ESC @ … ESC d 4</c>）。</summary>
    public required byte[] Bytes { get; init; }

    /// <summary>渲染告警（字体回退 / 副语言缺失等，来自布局页）。</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}
