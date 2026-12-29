namespace Kds.App.Printing;

/// <summary>
/// E1/E2/E3 的本地 DTO（执行器专用；不引用 <c>Kds.Api.Contracts</c>，不引 SkiaSharp / Kds.Printing）。
/// 属性 PascalCase、反序列化走 <c>PropertyNameCaseInsensitive</c>；枚举一律 <see cref="string"/>（设计 §4.9）。
/// </summary>

/// <summary>E1 领到的单条任务（<c>Jobs[]</c> 元素，只含执行器用到的字段）。</summary>
public sealed class PrintClaimJob
{
    public Guid JobId { get; set; }

    public Guid PrinterId { get; set; }

    /// <summary>Windows 打印队列名（唯一来源，D5）。</summary>
    public string PrinterName { get; set; } = string.Empty;

    public string PaperWidth { get; set; } = string.Empty;

    public string RenderMode { get; set; } = string.Empty;

    public string RenderModeSource { get; set; } = string.Empty;

    public string ContentType { get; set; } = string.Empty;

    public int TotalBytes { get; set; }

    public int SuggestedChunkBytes { get; set; }

    public DateTimeOffset LeaseUntil { get; set; }

    public int PrintIndex { get; set; }

    /// <summary>响应里的相对路径（执行器忽略，E2 地址由 JobId + terminalId 自拼）。</summary>
    public string PayloadPath { get; set; } = string.Empty;
}

/// <summary>E1 响应：<c>{ ErrorCode, ServerNow, Jobs[] }</c>。</summary>
public sealed class PrintClaimResponse
{
    public string ErrorCode { get; set; } = string.Empty;

    public DateTimeOffset ServerNow { get; set; }

    public List<PrintClaimJob> Jobs { get; set; } = [];
}

/// <summary>E2 响应：已渲染字节流（Base64）。</summary>
public sealed class PrintPayloadResponse
{
    public string ErrorCode { get; set; } = string.Empty;

    public Guid JobId { get; set; }

    public string RenderMode { get; set; } = string.Empty;

    public string ContentType { get; set; } = string.Empty;

    public int WidthDots { get; set; }

    public int TotalRows { get; set; }

    public int TotalBytes { get; set; }

    public int SuggestedChunkBytes { get; set; }

    public string PayloadBase64 { get; set; } = string.Empty;

    public List<string> Warnings { get; set; } = [];
}

/// <summary>E3 回执请求：<c>{ TerminalId, Success, ErrorCode, ErrorMessage, ElapsedMs }</c>。</summary>
public sealed class PrintResultRequest
{
    public string TerminalId { get; set; } = string.Empty;

    public bool Success { get; set; }

    public string? ErrorCode { get; set; }

    public string? ErrorMessage { get; set; }

    public int ElapsedMs { get; set; }
}

/// <summary>E3 响应（成功 / 失败 / 幂等命中）。</summary>
public sealed class PrintResultResponse
{
    public string ErrorCode { get; set; } = string.Empty;

    public Guid JobId { get; set; }

    public string Status { get; set; } = string.Empty;

    public int? RetryCount { get; set; }

    public DateTimeOffset? NextRetryAt { get; set; }
}

/// <summary>失败响应信封：<c>{ ErrorCode, ErrorMessage, Reason }</c>。</summary>
public sealed class PrintApiError
{
    public string ErrorCode { get; set; } = string.Empty;

    public string ErrorMessage { get; set; } = string.Empty;

    public string? Reason { get; set; }
}
