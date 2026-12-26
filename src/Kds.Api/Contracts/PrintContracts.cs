namespace Kds.Api.Contracts;

using System.Text.Json;

/// <summary>
/// 打印子系统端点契约（设计 <c>docs/Design/print-subsystem.md</c> §9.5–§9.8）：
/// 执行端 E1–E4 + 管理端 A1–A12 的请求/响应 DTO。属性名 PascalCase（PRD §1.5 强制）。
/// </summary>

// ───────────────────────── 执行端 E1–E4 ─────────────────────────

/// <summary>E1 领到的单条任务（<c>GET /api/Print/Jobs</c> 的 <c>Jobs[]</c> 元素）。</summary>
public sealed record PrintClaimJobDto(
    Guid JobId,
    Guid PrinterId,
    string PrinterName,
    string PaperWidth,
    string RenderMode,
    string RenderModeSource,
    string ContentType,
    int TotalBytes,
    int SuggestedChunkBytes,
    DateTimeOffset LeaseUntil,
    int PrintIndex,
    string PayloadPath);

/// <summary>E1 响应：<c>{ ErrorCode, ServerNow, Jobs[] }</c>（空队列 200 + 空 <c>Jobs</c>）。</summary>
public sealed record PrintClaimResponse(string ErrorCode, DateTimeOffset ServerNow, IReadOnlyList<PrintClaimJobDto> Jobs);

/// <summary>E2 响应：已渲染字节流（Base64）+ 分块提示 + 尺寸/告警。</summary>
public sealed record PrintPayloadResponse(
    string ErrorCode,
    Guid JobId,
    string RenderMode,
    string ContentType,
    int WidthDots,
    int TotalRows,
    int TotalBytes,
    int SuggestedChunkBytes,
    string PayloadBase64,
    IReadOnlyList<string> Warnings);

/// <summary>E3 回执请求：<c>{ TerminalId, Success, ErrorCode, ErrorMessage, ElapsedMs }</c>。</summary>
public sealed class PrintResultRequest
{
    /// <summary>执行终端 <c>Uid</c>（与 deviceKey 一起校验）。</summary>
    public Guid? TerminalId { get; init; }

    /// <summary>是否打印成功。</summary>
    public bool Success { get; init; }

    /// <summary>失败时的任务级错误码（白名单；未知值归一为 <c>UNKNOWN</c>）。</summary>
    public string? ErrorCode { get; init; }

    /// <summary>失败说明（≤500 字符截断）。</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>本次执行耗时（毫秒）。</summary>
    public int? ElapsedMs { get; init; }
}

/// <summary>E3 回执响应（成功 / 失败 / 幂等命中）。</summary>
public sealed record PrintResultResponse(
    string ErrorCode,
    Guid JobId,
    string Status,
    DateTimeOffset? FinishedAt = null,
    int? RetryCount = null,
    DateTimeOffset? NextRetryAt = null,
    bool Idempotent = false);

/// <summary>补打请求体（A11 / E4：<c>{ ReRender }</c>，缺省 <see langword="false"/>）。</summary>
public sealed class PrintReprintRequest
{
    /// <summary>是否按当前订单/品项/模板重裁快照（缺省 <see langword="false"/> = 逐字复制原快照）。</summary>
    public bool? ReRender { get; init; }
}

/// <summary>E4 请求体（终端补打）：<c>{ JobId, ReRender }</c>。</summary>
public sealed class PrintTerminalReprintRequest
{
    /// <summary>被补打任务 <c>Uid</c>。</summary>
    public Guid? JobId { get; init; }

    /// <summary>是否重裁快照（缺省 <see langword="false"/>）。</summary>
    public bool? ReRender { get; init; }
}

// ───────────────────────── 列表通用 ─────────────────────────

/// <summary>打印配置/字体列表响应：<c>{ ErrorCode, Total, Items[] }</c>。</summary>
public sealed record PrintListResponse<T>(string ErrorCode, int Total, IReadOnlyList<T> Items);

// ───────────────────────── A1 / A2 打印机 ─────────────────────────

/// <summary>打印机条目（A1 列表 / A2 写入响应）。</summary>
public sealed record PrintPrinterDto(
    Guid Uid,
    string PrinterName,
    string? Model,
    string ConnectionType,
    string? PrinterHost,
    int? PrinterPort,
    Guid? ExecutorTerminalId,
    Guid? OwnerStationId,
    string PaperWidth,
    string Encoding,
    string RenderMode,
    Guid? FallbackPrinterId,
    bool IsEnabled,
    bool IsOnline,
    DateTimeOffset? QueueClearedAt,
    DateTimeOffset? LastSeenAt,
    int PendingCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>A2 打印机写入请求（<c>POST/PUT /api/Admin/Print/Printers</c>）。</summary>
public sealed class PrintPrinterRequest
{
    /// <summary>打印机名（必填，≤200）。</summary>
    public string? PrinterName { get; init; }

    /// <summary>型号（可选，≤100）。</summary>
    public string? Model { get; init; }

    /// <summary>连接类型：<c>Network</c> / <c>Usb</c> / <c>Bluetooth</c>。</summary>
    public string? ConnectionType { get; init; }

    /// <summary>网络打印机主机（<c>Network</c> 必填，≤64）。</summary>
    public string? PrinterHost { get; init; }

    /// <summary>网络打印机端口（1–65535；缺省 9100）。</summary>
    public int? PrinterPort { get; init; }

    /// <summary>执行终端（<c>Usb</c>/<c>Bluetooth</c> 必填；<c>Network</c> 必须为空）。</summary>
    public Guid? ExecutorTerminalId { get; init; }

    /// <summary>所属档口（可选；提供时必须存在）。</summary>
    public Guid? OwnerStationId { get; init; }

    /// <summary>纸张宽度：<c>Mm58</c> / <c>Mm76</c> / <c>Mm80</c>（缺省 <c>Mm58</c>）。</summary>
    public string? PaperWidth { get; init; }

    /// <summary>编码：V1 只接受 <c>GB18030</c>（服务端恒写 GB18030）。</summary>
    public string? Encoding { get; init; }

    /// <summary>渲染模式：<c>Image</c> / <c>EscPos</c>（缺省 <c>Image</c>）。</summary>
    public string? RenderMode { get; init; }

    /// <summary>备打打印机（可选；禁自环/成环）。</summary>
    public Guid? FallbackPrinterId { get; init; }

    /// <summary>是否启用（省略 = <see langword="true"/>）。</summary>
    public bool IsEnabled { get; init; } = true;
}

/// <summary>A3 测试页响应。</summary>
public sealed record PrintPrinterTestResponse(
    string ErrorCode,
    bool Reachable,
    Guid PrintJobId,
    string RenderMode,
    string RenderModeSource,
    IReadOnlyList<string> Warnings);

/// <summary>A4 清空队列请求（body 可空 / <c>{} </c> / <c>{ Before }</c>）。</summary>
public sealed class PrintClearQueueRequest
{
    /// <summary>清空时间点（ISO 8601；缺省 = 服务器 now 秒级；不得晚于 now）。</summary>
    public DateTimeOffset? Before { get; init; }
}

/// <summary>A4 清空队列响应载荷。</summary>
public sealed record PrintClearQueueDto(Guid PrinterUid, DateTimeOffset QueueClearedAt, int AffectedPendingCount);

// ───────────────────────── A5 规则 ─────────────────────────

/// <summary>打印规则条目（含展示字段）。</summary>
public sealed record PrintRuleDto(
    Guid Uid,
    Guid StationId,
    string StationName,
    string Stage,
    string Trigger,
    Guid? TemplateId,
    string? TemplateName,
    Guid? PrinterId,
    string? PrinterName,
    int Copies,
    bool IsEnabled,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>A5 规则写入请求。</summary>
public sealed class PrintRuleRequest
{
    /// <summary>档口 <c>Uid</c>。</summary>
    public Guid? StationId { get; init; }

    /// <summary>阶段：<c>Prep</c> / <c>Cook</c> / <c>Expo</c> 或 <c>*</c>。</summary>
    public string? Stage { get; init; }

    /// <summary>触发点：<c>OnStageEnter</c> / <c>OnStageComplete</c> / <c>OnOrderDone</c> / <c>OnItemCancel</c> / <c>OnRemind</c> / <c>None</c>。</summary>
    public string? Trigger { get; init; }

    /// <summary>模板 <c>Uid</c>（<c>Trigger != None && IsEnabled</c> 时必填）。</summary>
    public Guid? TemplateId { get; init; }

    /// <summary>打印机 <c>Uid</c>（<c>Trigger != None && IsEnabled</c> 时必填）。</summary>
    public Guid? PrinterId { get; init; }

    /// <summary>份数（V1 只接受 1）。</summary>
    public int? Copies { get; init; }

    /// <summary>是否启用（省略 = <see langword="true"/>）。</summary>
    public bool IsEnabled { get; init; } = true;
}

// ───────────────────────── A6 模板 ─────────────────────────

/// <summary>模板列表项（轻量）。</summary>
public sealed record PrintTemplateListItemDto(
    Guid Uid,
    string TemplateName,
    string TemplateKind,
    string TasteLayout,
    string LangMode,
    string? PrimaryLang,
    string? SecondaryLang,
    string DualLayout,
    JsonElement FontBindingsJson,
    int Version,
    bool IsDefault,
    DateTimeOffset UpdatedAt);

/// <summary>模板详情（列表项 + BodyJson + Variables[] + Warnings[]）。</summary>
public sealed record PrintTemplateDetailDto(
    Guid Uid,
    string TemplateName,
    string TemplateKind,
    string TasteLayout,
    string LangMode,
    string? PrimaryLang,
    string? SecondaryLang,
    string DualLayout,
    JsonElement FontBindingsJson,
    JsonElement BodyJson,
    IReadOnlyList<string> Variables,
    IReadOnlyList<string> Warnings,
    int Version,
    bool IsDefault,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>A6 模板写入请求（设计 §9.6 A6 写入 body）。</summary>
public sealed class PrintTemplateRequest
{
    /// <summary>模板名（必填，≤200）。</summary>
    public string? TemplateName { get; init; }

    /// <summary>模板类：<c>OrderSummary</c> / <c>ItemSummary</c> / <c>ItemSlip</c>。</summary>
    public string? TemplateKind { get; init; }

    /// <summary>做法排法：<c>OwnLine</c> / <c>Column</c> / <c>Inline</c>。</summary>
    public string? TasteLayout { get; init; }

    /// <summary>单/双语（缺省 <c>Single</c>）。</summary>
    public string? LangMode { get; init; }

    /// <summary>主语言（空 ⇒ 门店 <c>MainLang</c>）。</summary>
    public string? PrimaryLang { get; init; }

    /// <summary>副语言（<c>Dual</c> 必填且 ≠ 生效主语言）。</summary>
    public string? SecondaryLang { get; init; }

    /// <summary>副语言排法（缺省 <c>SecondLine</c>）。</summary>
    public string? DualLayout { get; init; }

    /// <summary>字体按语言绑定（JSON 对象；缺省 <c>{}</c>）。</summary>
    public JsonElement? FontBindingsJson { get; init; }

    /// <summary>模板树 JSON（SchemaVersion 1）。</summary>
    public JsonElement? BodyJson { get; init; }

    /// <summary>是否该类默认模板（缺省 <see langword="false"/>）。</summary>
    public bool? IsDefault { get; init; }
}

/// <summary>A6 写入响应：<c>{ ErrorCode, Item, Warnings }</c>（<c>Warnings</c> 顶层附加）。</summary>
public sealed record PrintTemplateWriteResponse(string ErrorCode, PrintTemplateDetailDto Item, IReadOnlyList<string> Warnings);

// ───────────────────────── A7 字体 ─────────────────────────

/// <summary>A7 字体目录条目（<c>Available=false</c> 也列出灰显）。</summary>
public sealed record PrintFontDto(
    string FontId,
    string DisplayName,
    IReadOnlyList<string> Langs,
    string Source,
    bool Available,
    string? ResolvedPath,
    IReadOnlyList<string> DefaultForLangs,
    bool IsBundled,
    string License);

// ───────────────────────── A8 预览 ─────────────────────────

/// <summary>A8 预览请求。</summary>
public sealed class PrintPreviewRequest
{
    /// <summary>模板 <c>Uid</c>（空 ⇒ 取该 <c>TemplateKind</c> 的默认模板）。</summary>
    public Guid? TemplateId { get; init; }

    /// <summary>模板类（<c>TemplateId</c> 空时必填）。</summary>
    public string? TemplateKind { get; init; }

    /// <summary>纸张宽度（覆盖模板当前值；缺省打印机纸宽或 <c>Mm58</c>）。</summary>
    public string? PaperWidth { get; init; }

    /// <summary>语言模式覆盖：<c>Single</c> / <c>Dual</c>。</summary>
    public string? LangMode { get; init; }

    /// <summary>主语言覆盖。</summary>
    public string? PrimaryLang { get; init; }

    /// <summary>副语言覆盖。</summary>
    public string? SecondaryLang { get; init; }

    /// <summary>副语言排法覆盖：<c>SecondLine</c> / <c>Parenthesis</c>。</summary>
    public string? DualLayout { get; init; }

    /// <summary>样例数据：V1 只 <c>Default</c>。</summary>
    public string? Sample { get; init; }

    /// <summary>打印机 <c>Uid</c>（参与渲染模式裁决；空 ⇒ 默认打印机）。</summary>
    public Guid? PrinterId { get; init; }
}

/// <summary>A8 预览响应（恒出位图 PNG；不写 <c>PrintJob</c>）。</summary>
public sealed record PrintPreviewResponse(
    string ErrorCode,
    string PngBase64,
    string RenderMode,
    string RenderModeSource,
    int WidthDots,
    int HeightDots,
    IReadOnlyList<string> Warnings);

// ───────────────────────── A9 / A10 / A11 打印记录 ─────────────────────────

/// <summary>A9 打印记录列表项。</summary>
public sealed record PrintJobListItemDto(
    Guid Uid,
    string Status,
    string Trigger,
    int PrintIndex,
    Guid? StationId,
    string? Stage,
    Guid? OrderId,
    Guid? DetailId,
    string? TableCodeSnapshot,
    string? ItemNameSnapshot,
    Guid PrinterId,
    Guid? LastPrinterId,
    Guid? ExecutorTerminalId,
    Guid? TemplateId,
    int? TemplateVersion,
    string RenderMode,
    string RenderModeSource,
    int RetryCount,
    string? ErrorCode,
    string? ErrorMessage,
    int? ElapsedMs,
    Guid? SourceJobId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt);

/// <summary>A9 列表响应：<c>{ ErrorCode, Total, Page, PageSize, Items[] }</c>。</summary>
public sealed record PrintJobListResponse(
    string ErrorCode,
    int Total,
    int Page,
    int PageSize,
    IReadOnlyList<PrintJobListItemDto> Items);

/// <summary>A11 / E4 补打响应载荷（也作 A10 详情基类）。</summary>
public record PrintJobDto
{
    /// <summary>任务主键。</summary>
    public Guid Uid { get; init; }

    /// <summary>状态：<c>Pending</c> / <c>Printing</c> / <c>Success</c> / <c>Failed</c> / <c>Cancelled</c> / <c>DeadLetter</c>。</summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>触发点。</summary>
    public string Trigger { get; init; } = string.Empty;

    /// <summary>打印序号（补打 MAX+1）。</summary>
    public int PrintIndex { get; init; }

    /// <summary>档口 <c>Uid</c>。</summary>
    public Guid? StationId { get; init; }

    /// <summary>阶段（二态门店为 <see langword="null"/>）。</summary>
    public string? Stage { get; init; }

    /// <summary>订单 <c>Uid</c>。</summary>
    public Guid? OrderId { get; init; }

    /// <summary>明细 <c>Uid</c>。</summary>
    public Guid? DetailId { get; init; }

    /// <summary>桌台号快照。</summary>
    public string? TableCodeSnapshot { get; init; }

    /// <summary>品项名快照。</summary>
    public string? ItemNameSnapshot { get; init; }

    /// <summary>路由目标打印机。</summary>
    public Guid PrinterId { get; init; }

    /// <summary>实际执行打印机（备打切换后 ≠ <see cref="PrinterId"/>）。</summary>
    public Guid? LastPrinterId { get; init; }

    /// <summary>执行终端（空 = MasterDirect）。</summary>
    public Guid? ExecutorTerminalId { get; init; }

    /// <summary>模板 <c>Uid</c>。</summary>
    public Guid? TemplateId { get; init; }

    /// <summary>模板版本。</summary>
    public int? TemplateVersion { get; init; }

    /// <summary>生效渲染模式。</summary>
    public string RenderMode { get; init; } = string.Empty;

    /// <summary>渲染模式裁决原因。</summary>
    public string RenderModeSource { get; init; } = string.Empty;

    /// <summary>累计失败次数。</summary>
    public int RetryCount { get; init; }

    /// <summary>任务级错误码。</summary>
    public string? ErrorCode { get; init; }

    /// <summary>错误说明。</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>单次执行耗时（毫秒）。</summary>
    public int? ElapsedMs { get; init; }

    /// <summary>补打溯源：被补打任务 <c>Uid</c>（原任务为空）。</summary>
    public Guid? SourceJobId { get; init; }

    /// <summary>创建时刻。</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>最后更新时刻。</summary>
    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>完成时刻。</summary>
    public DateTimeOffset? CompletedAt { get; init; }

    /// <summary>内容快照（§9.3 全文 JSON）。</summary>
    public JsonElement ContentSnapshot { get; init; }
}

/// <summary>A10 详情：任务字段 + 补打链。</summary>
public sealed record PrintJobDetailDto : PrintJobDto
{
    /// <summary>补打链（根 + 根后代；父任务 60 天被清时容错）。</summary>
    public required PrintReprintChainDto ReprintChain { get; init; }
}

/// <summary>补打链节点。</summary>
public sealed record PrintReprintChainJobDto(Guid Uid, int PrintIndex, string Status, DateTimeOffset CreatedAt, bool ReRender);

/// <summary>补打链（<see cref="RootJobId"/> = 链上最早存在的任务）。</summary>
public sealed record PrintReprintChainDto(Guid RootJobId, IReadOnlyList<PrintReprintChainJobDto> Jobs);

// ───────────────────────── A12 自检 ─────────────────────────

/// <summary>自检结果条目（统一结果模型：<c>Code</c> / <c>Level</c> / <c>Category</c> / <c>Message</c> / <c>RefUid?</c>）。</summary>
public sealed record PrintSelfCheckItemDto(string Code, string Level, string Category, string Message, Guid? RefUid = null);

/// <summary>A12 自检响应。</summary>
public sealed record PrintSelfCheckResponse(string ErrorCode, IReadOnlyList<PrintSelfCheckItemDto> Items);
