namespace Kds.Api.Contracts;

/// <summary>
/// <c>POST /api/Terminal/{terminalId}/Call</c> 请求（设计 <c>docs/Design/voice-call.md</c> §5.1 请求契约原文）。
/// </summary>
/// <param name="TableId">必填；桌台 <c>Uid</c>（本卡）。</param>
/// <param name="OrderId">必填；订单 <c>Uid</c>。</param>
/// <param name="TableNo">可选（PRD 必填，服务端容忍缺省 → 快照兜底）；用作 <c>TableCodeSnapshot</c> 与 <c>{TableNo}</c>。</param>
/// <param name="OperatorName">可选；落 <c>CallLog.OperatorName</c>。</param>
public sealed record CallRequest(
    Guid TableId,
    Guid OrderId,
    string? TableNo = null,
    string? OperatorName = null);

/// <summary>
/// 叫号响应（设计 §5.1 响应契约原文）：<c>ErrorCode="OK"</c> 叫号已受理（是否出声由后台 TTS 决定，屏端不等）；
/// <c>ErrorCode="CALL_COOLDOWN"</c> 冷却命中（200，<c>Ignored=true</c>，不写 <c>CallLog</c>）。
/// </summary>
/// <param name="ErrorCode">线上错误码（<c>OK</c> / <c>CALL_COOLDOWN</c>）。</param>
/// <param name="Uid"><c>CallLog.Uid</c>（排查用；冷却命中为 <see langword="null"/>）。</param>
/// <param name="CalledAt">叫号时刻（冷却命中为 <see langword="null"/>）。</param>
/// <param name="RenderedText">渲染后播报文本（空模板时 <c>""</c>；冷却命中为 <see langword="null"/>）。</param>
/// <param name="Lang">本次播报语言（发起屏 <c>CurrentLang</c>）。</param>
/// <param name="TemplateKind">模板场景（恒 <c>Call</c>）。</param>
/// <param name="SpeakResult"><c>CallLog.SpeakResult</c> 入队时初值（恒 <c>Skipped</c>；终值在 CallLog 里）。</param>
/// <param name="CooldownSeconds">生效的同桌冷却秒数（<c>max(0, CallCooldownSeconds)</c>）。</param>
/// <param name="CooldownRemainingSeconds">冷却剩余秒数（<c>OK</c> 为 0；冷却命中为 <c>ceil(命中行.CreatedAt + cooldown - now)</c>）。</param>
/// <param name="Ignored">本次是否被忽略（冷却命中 = <see langword="true"/>）。</param>
/// <param name="VoiceOutput">播报落点模式（<c>Screen</c> / <c>Master</c>；缺省 <c>Master</c> = 旧行为兼容；设计 voice-screen-playback §4.3）。</param>
/// <param name="PlayTerminalId">播报落点屏 <c>Uid</c>（<c>Screen</c> 模式 = 目标屏，即便被 Skipped/VoiceDisabled 也填；<c>Master</c> / 无效目标 / 冷却命中 = <see langword="null"/>）。</param>
public sealed record CallResponse(
    string ErrorCode,
    Guid? Uid,
    DateTimeOffset? CalledAt,
    string? RenderedText,
    string Lang,
    string TemplateKind,
    string SpeakResult,
    int CooldownSeconds,
    int CooldownRemainingSeconds,
    bool Ignored,
    string VoiceOutput = "Master",
    Guid? PlayTerminalId = null);

/// <summary>
/// 离线补发 / 操作提交请求（<c>POST /api/Terminal/{terminalId}/Action</c> 与 <c>/ReportAction</c>，PRD 08 §10.5.3）：
/// <c>Action="CallTable"</c> → 载荷同 <see cref="CallRequest"/>、走同一个 <c>CallService.CallAsync</c>。
/// </summary>
/// <remarks>
/// <c>ClientEventId</c> / <c>OccurredAt</c> 仅按 PRD 请求形状容忍出现，**不落 <c>CallLog</c>**（设计 Q6：不做幂等键，冷却窗口兜底）。
/// </remarks>
public sealed class TerminalActionRequest
{
    /// <summary>动作名（<c>CallTable</c> → 叫号；<c>ItemUnableToCook</c> → 屏端「做不了」；其它值 → <c>400 VALIDATION_FAILED</c> <c>Reason=UnsupportedAction</c>）。</summary>
    public string? Action { get; init; }

    /// <summary>桌台 <c>Uid</c>（<c>CallTable</c> 必填）。</summary>
    public Guid TableId { get; init; }

    /// <summary>订单 <c>Uid</c>（<c>CallTable</c> 必填）。</summary>
    public Guid OrderId { get; init; }

    /// <summary>桌台号（可选；缺省走快照兜底）。</summary>
    public string? TableNo { get; init; }

    /// <summary>操作员显示名（可选）。</summary>
    public string? OperatorName { get; init; }

    /// <summary>客户端幂等 ID（容忍出现，不落库）。</summary>
    public Guid? ClientEventId { get; init; }

    /// <summary>命令发生时刻（容忍出现，不落库）。</summary>
    public DateTimeOffset? OccurredAt { get; init; }

    /// <summary>明细 <c>Uid</c>（<c>ItemUnableToCook</c> 二选一之首选；设计 D12 / §9.1）。</summary>
    public Guid? DetailId { get; init; }

    /// <summary>POS 订单号（<c>ItemUnableToCook</c> 未给 <see cref="DetailId"/> 时与 <see cref="LineNo"/> 一起定位明细）。</summary>
    public string? PosOrderNo { get; init; }

    /// <summary>POS 行号（<c>ItemUnableToCook</c> 未给 <see cref="DetailId"/> 时使用）。</summary>
    public int? LineNo { get; init; }

    /// <summary>做不了原因（<c>ItemUnableToCook</c> 必填，trim 后非空且 ≤200）。</summary>
    public string? Reason { get; init; }

    /// <summary>发起人（<c>ItemUnableToCook</c> 可选，≤64；缺省 = 屏 <c>TerminalCode</c>）。</summary>
    public string? RequestedBy { get; init; }
}

/// <summary>模板诊断条目（设计 §6.2 / §6.5 <c>Errors[]</c> / <c>Warnings[]</c> 元素形状：<c>{Code, Message, Index, Length}</c>）。</summary>
/// <param name="Code">诊断码（= <c>Reason</c> 前缀，如 <c>TemplateUnknownVariable</c>）。</param>
/// <param name="Message">面向人的说明。</param>
/// <param name="Index">模板原文中的起始下标（整个正文级别的问题为 0）。</param>
/// <param name="Length">模板原文中的长度（整个正文级别的问题为正文长度）。</param>
public sealed record VoiceTemplateIssueDto(string Code, string Message, int Index, int Length);

/// <summary><c>GET /api/Admin/VoiceTemplates</c> 的 <c>Variables[]</c> 条目（8 项变量说明，形成按钮/说明区数据源）。</summary>
/// <param name="Token">占位符字面（如 <c>{TableNo}</c>）。</param>
/// <param name="Scenes">允许使用的场景（按场景顺序）。</param>
/// <param name="SampleValue">zh-CN 样例值（如 <c>A05</c>）。</param>
public sealed record VoiceTemplateVariableDto(string Token, IReadOnlyList<string> Scenes, string SampleValue);

/// <summary>
/// 样例数据（设计 §4.5 样例表；<c>GET /api/Admin/VoiceTemplates</c> 的 <c>Samples</c> 与
/// <c>Preview</c> 请求的 <c>Sample</c> 覆盖共用形状）。<see langword="null"/> = 未提供（预览沿用默认样例）。
/// </summary>
public sealed class VoiceSampleDto
{
    /// <summary>本卡桌号样例。</summary>
    public string? TableNo { get; init; }

    /// <summary>联台桌号样例。</summary>
    public string? TableNos { get; init; }

    /// <summary>桌台名样例。</summary>
    public string? TableName { get; init; }

    /// <summary>菜名列表样例（按 LineNo 升序，可含重复）。</summary>
    public IReadOnlyList<string>? DishNames { get; init; }

    /// <summary>单个菜名样例。</summary>
    public string? DishName { get; init; }

    /// <summary>菜品数样例（只读展示；渲染时 <c>{DishCount}</c> 仍按 <see cref="DishNames"/> 去重计数）。</summary>
    public int? DishCount { get; init; }

    /// <summary>就餐人数样例。</summary>
    public int? GuestCount { get; init; }

    /// <summary>门店名样例。</summary>
    public string? StoreName { get; init; }
}

/// <summary><c>GET /api/Admin/VoiceTemplates</c> 的 <c>Items[]</c> 一行（场景 × 语言，5 × 3 = 15 行，设计 §6.2）。</summary>
/// <param name="TemplateKind">场景（<c>Call</c>/<c>AllDone</c>/<c>Timeout</c>/<c>Remind</c>/<c>SoldOut</c>）。</param>
/// <param name="Lang">语言（<c>zh-CN</c>/<c>en-US</c>/<c>zh-TW</c>）。</param>
/// <param name="Source"><c>Custom</c>（有启用行）| <c>Disabled</c>（有行但 <c>IsEnabled=false</c>）| <c>Builtin</c>（无行）。</param>
/// <param name="Body">生效正文（五级回退链解析结果；空串 = 该场景不播报）。</param>
/// <param name="IsEnabled">行是否存在启用；<c>Source=Builtin</c> 时恒 <see langword="true"/>。</param>
/// <param name="Version">行版本；无行 = 0。</param>
/// <param name="Variables">生效正文解析出的去重变量（出现顺序，带花括号）。</param>
/// <param name="UpdatedAt">最后更新时间；无行 = <see langword="null"/>。</param>
/// <param name="UpdatedBy">最后更新人（登录账号）；无行 = <see langword="null"/>。</param>
/// <param name="CharCount">样例渲染结果字数（<c>StringInfo.LengthInTextElements</c>）。</param>
/// <param name="EstimatedSeconds">样例渲染结果预计播报秒数（<c>Round(字数 / 5, 1, AwayFromZero)</c>）。</param>
/// <param name="Warnings">校验 Warning（如 <c>TemplateLong</c>）。</param>
/// <param name="BuiltInBody">内置默认正文（本语言；本语言无内置时为 zh-CN 内置）。</param>
/// <param name="BuiltInLang">内置默认实际语言。</param>
/// <param name="HasPrevious">是否有可回滚的上一版（<c>PreviousBody IS NOT NULL</c>）。</param>
/// <param name="PreviousVersion">上一版版本号（<c>HasPrevious=false</c> 时 <see langword="null"/>）。</param>
/// <param name="PreviousBody">上一版正文（<c>HasPrevious=false</c> 时 <see langword="null"/>）。</param>
public sealed record VoiceTemplateItemDto(
    string TemplateKind,
    string Lang,
    string Source,
    string Body,
    bool IsEnabled,
    int Version,
    IReadOnlyList<string> Variables,
    DateTimeOffset? UpdatedAt,
    string? UpdatedBy,
    int CharCount,
    decimal EstimatedSeconds,
    IReadOnlyList<VoiceTemplateIssueDto> Warnings,
    string? BuiltInBody,
    string? BuiltInLang,
    bool HasPrevious,
    int? PreviousVersion,
    string? PreviousBody);

/// <summary><c>GET /api/Admin/VoiceTemplates</c> 响应（设计 §6.2 形状：Kinds/Langs/DefaultLang/Variables/Samples/Items）。</summary>
/// <param name="Kinds">5 个场景（固定顺序 <c>Call</c> → <c>AllDone</c> → <c>Timeout</c> → <c>Remind</c> → <c>SoldOut</c>）。</param>
/// <param name="Langs">V1 支持语言（<c>zh-CN</c> / <c>en-US</c> / <c>zh-TW</c>）。</param>
/// <param name="DefaultLang"><c>StoreConfig.DefaultLang</c>（回退第二级）。</param>
/// <param name="Variables">8 项变量说明。</param>
/// <param name="Samples">三语样例数据（键为语言）。</param>
/// <param name="Items">5 × 3 = 15 行，固定顺序（<see cref="Kinds"/> 顺序 × <see cref="Langs"/> 顺序）。</param>
public sealed record VoiceTemplateListResponse(
    IReadOnlyList<string> Kinds,
    IReadOnlyList<string> Langs,
    string DefaultLang,
    IReadOnlyList<VoiceTemplateVariableDto> Variables,
    Dictionary<string, VoiceSampleDto> Samples,
    IReadOnlyList<VoiceTemplateItemDto> Items);

/// <summary><c>PUT /api/Admin/VoiceTemplates/{kind}/{lang}</c> 请求（设计 §6.3；必须带 <c>X-Kds-Request: 1</c>）。</summary>
public sealed class VoiceTemplateSaveRequest
{
    /// <summary>模板正文（必填，可为 <c>""</c> = 该场景不播报；<see langword="null"/> → 400）。</summary>
    public string? Body { get; init; }

    /// <summary>是否启用（可选，缺省 <see langword="true"/>）。</summary>
    public bool? IsEnabled { get; init; }

    /// <summary>乐观锁期望版本（可选；无行时 0/缺省/1 = 首次新建（Version=1）；有行时不传 = 不做乐观锁；不一致 → 409 <c>VERSION_CONFLICT</c>）。</summary>
    public int? ExpectedVersion { get; init; }
}

/// <summary><c>POST /api/Admin/VoiceTemplates/{kind}/{lang}/Rollback</c> 请求（设计 §6.6）。</summary>
public sealed class VoiceTemplateRollbackRequest
{
    /// <summary>乐观锁期望版本（可选；与当前 <c>Version</c> 不一致 → 409 <c>VERSION_CONFLICT</c>）。</summary>
    public int? ExpectedVersion { get; init; }
}

/// <summary>
/// 模板变更响应（<c>PUT</c> / <c>DELETE</c> / <c>Rollback</c> 同形状，设计 §6.3 / §6.4 / §6.6）。
/// </summary>
/// <param name="ErrorCode">线上错误码（恒 <c>OK</c>）。</param>
/// <param name="TemplateKind">场景。</param>
/// <param name="Lang">语言。</param>
/// <param name="Source">变更后来源（<c>Custom</c> | <c>Disabled</c>）。</param>
/// <param name="Body">正文（<c>PUT</c>/<c>Rollback</c> = 行正文；<c>DELETE</c> = 生效正文 = 内置默认）。</param>
/// <param name="IsEnabled">行是否启用。</param>
/// <param name="Version">变更后版本（只增）。</param>
/// <param name="Variables">正文解析出的去重变量（出现顺序）。</param>
/// <param name="CharCount">样例渲染结果字数。</param>
/// <param name="EstimatedSeconds">样例渲染结果预计播报秒数。</param>
/// <param name="Warnings">校验 Warning（<c>TemplateLong</c> 照存并带回；无则空数组）。</param>
/// <param name="UpdatedAt">最后更新时间。</param>
/// <param name="UpdatedBy">最后更新人（登录账号）。</param>
/// <param name="PreviousVersion">上一版版本号（无前版 = <see langword="null"/>）。</param>
/// <param name="PreviousBody">上一版正文（无前版 = <see langword="null"/>）。</param>
/// <param name="BuiltInBody">内置默认正文（本语言；本语言无内置时为 zh-CN 内置）。</param>
/// <param name="BuiltInLang">内置默认实际语言。</param>
/// <param name="HasPrevious">是否有可回滚的上一版。</param>
public sealed record VoiceTemplateResponse(
    string ErrorCode,
    string TemplateKind,
    string Lang,
    string Source,
    string Body,
    bool IsEnabled,
    int Version,
    IReadOnlyList<string> Variables,
    int CharCount,
    decimal EstimatedSeconds,
    IReadOnlyList<VoiceTemplateIssueDto> Warnings,
    DateTimeOffset? UpdatedAt,
    string? UpdatedBy,
    int? PreviousVersion,
    string? PreviousBody,
    string? BuiltInBody,
    string? BuiltInLang,
    bool HasPrevious);

/// <summary><c>POST /api/Admin/VoiceTemplates/Preview</c> 请求（设计 §6.5；<b>不写任何表</b>）。</summary>
public sealed class VoiceTemplatePreviewRequest
{
    /// <summary>场景（5 值之一）。</summary>
    public string? TemplateKind { get; init; }

    /// <summary>语言（V1 三语之一）。</summary>
    public string? Lang { get; init; }

    /// <summary>模板正文（必填；可来自未保存的输入）。</summary>
    public string? Body { get; init; }

    /// <summary>可选：覆盖样例数据的任意子集（前端「用我的真实桌号试」）。</summary>
    public VoiceSampleDto? Sample { get; init; }

    /// <summary><see langword="true"/> = 试播（用当前 TTS Provider 播一次；不写 <c>CallLog</c>；不受静音/冷却约束）。</summary>
    public bool? Speak { get; init; }
}

/// <summary><c>POST /api/Admin/VoiceTemplates/Preview</c> 响应（设计 §6.5；无论正文是否合法都 200）。</summary>
/// <param name="RenderedText">渲染结果；<c>Errors</c> 非空时 = <see langword="null"/>（校验不通过就不渲染）。</param>
/// <param name="CharCount">渲染结果字数；<c>Errors</c> 非空时 = 0。</param>
/// <param name="EstimatedSeconds">渲染结果预计播报秒数；<c>Errors</c> 非空时 = 0。</param>
/// <param name="Errors">校验 Error（非空 → 拒渲染、不试播）。</param>
/// <param name="Warnings">校验 Warning + 渲染告警。</param>
/// <param name="Spoken"><c>Speak=false</c> → <see langword="null"/>；<c>Speak=true</c> 且校验失败 → <see langword="null"/>；否则是否已出声。</param>
/// <param name="SpeakError">试播失败原因（如 <c>TtsVoiceUnavailable:zh-CN</c> / <c>TtsProviderNotImplemented:Http</c> / <c>Timeout</c> / <c>TemplateInvalid</c>）。</param>
public sealed record VoiceTemplatePreviewResponse(
    string? RenderedText,
    int CharCount,
    decimal EstimatedSeconds,
    IReadOnlyList<VoiceTemplateIssueDto> Errors,
    IReadOnlyList<VoiceTemplateIssueDto> Warnings,
    bool? Spoken,
    string? SpeakError);

/// <summary>审计历史里的改前/改后状态（设计 §6.7 的 <c>Before</c> / <c>After</c> 形状）。</summary>
/// <param name="Body">模板正文。</param>
/// <param name="IsEnabled">是否启用。</param>
/// <param name="Version">版本号。</param>
public sealed record VoiceTemplateStateDto(string? Body, bool? IsEnabled, int? Version);

/// <summary><c>GET /api/Admin/VoiceTemplates/{kind}/{lang}/History</c> 的一条审计流水（设计 §6.7）。</summary>
/// <param name="Version">该次变更后的版本号（= <c>After.Version</c>）。</param>
/// <param name="OccurredAt">发生时刻（<c>OperationLog.CreatedAt</c>）。</param>
/// <param name="OperatorName">操作人（登录账号）。</param>
/// <param name="ChangeType"><c>Save</c> | <c>Reset</c> | <c>Rollback</c>（从 <c>Remark</c> JSON 里读）。</param>
/// <param name="Before">变更前状态（首次新建 = <see langword="null"/>）。</param>
/// <param name="After">变更后状态。</param>
public sealed record VoiceTemplateHistoryItemDto(
    int Version,
    DateTimeOffset OccurredAt,
    string? OperatorName,
    string? ChangeType,
    VoiceTemplateStateDto? Before,
    VoiceTemplateStateDto? After);

/// <summary><c>GET /api/Admin/VoiceTemplates/{kind}/{lang}/History</c> 响应（设计 §6.7）。</summary>
/// <param name="Items">审计流水（按时间倒序，最多 <c>limit</c> 条）。</param>
public sealed record VoiceTemplateHistoryResponse(IReadOnlyList<VoiceTemplateHistoryItemDto> Items);

/// <summary><c>GET /api/Admin/CallLogs</c> 一条叫号记录（设计 §6.11 补契约）。</summary>
/// <param name="Uid"><c>CallLog.Uid</c>。</param>
/// <param name="CreatedAt">叫号时刻。</param>
/// <param name="BusinessDate">营业日。</param>
/// <param name="OrderId">订单 <c>Uid</c>。</param>
/// <param name="TableId">桌台 <c>Uid</c>。</param>
/// <param name="TableCodeSnapshot">桌号快照。</param>
/// <param name="TerminalId">发起屏 <c>Uid</c>。</param>
/// <param name="OperatorName">操作人。</param>
/// <param name="TriggerSource"><c>Manual</c> | <c>AutoAllExpo</c>。</param>
/// <param name="TemplateKind">模板场景。</param>
/// <param name="Lang">播报语言。</param>
/// <param name="RenderedText">渲染后播报文本。</param>
/// <param name="TtsProvider">TTS 提供者列值。</param>
/// <param name="SpeakResult"><c>Skipped</c> | <c>Success</c> | <c>Failed</c>。</param>
/// <param name="SkipReason"><c>QuietHours</c> / <c>VoiceDisabled</c> / <c>TemplateEmpty</c> / <c>NoTts</c>；<c>NULL</c> 且 <c>Skipped</c> = 待播。</param>
/// <param name="ErrorMessage">失败原因。</param>
public sealed record CallLogItemDto(
    Guid Uid,
    DateTimeOffset CreatedAt,
    DateOnly BusinessDate,
    Guid? OrderId,
    Guid? TableId,
    string? TableCodeSnapshot,
    Guid? TerminalId,
    string? OperatorName,
    string TriggerSource,
    string? TemplateKind,
    string? Lang,
    string? RenderedText,
    string? TtsProvider,
    string SpeakResult,
    string? SkipReason,
    string? ErrorMessage);

/// <summary><c>GET /api/Admin/CallLogs</c> 响应（设计 §6.11：<c>{Total, Page, PageSize, Items}</c>）。</summary>
/// <param name="Total">符合筛选条件的总条数。</param>
/// <param name="Page">当前页码（1 起）。</param>
/// <param name="PageSize">每页条数（夹紧 1~200）。</param>
/// <param name="Items">当前页记录（按 <c>CreatedAt DESC</c>）。</param>
public sealed record CallLogListResponse(int Total, int Page, int PageSize, IReadOnlyList<CallLogItemDto> Items);

/// <summary>统一健康检查自检条目（PRD 08 §10.8 / 09 §11.7.4 统一 <c>Code / Level / Category / Detail</c> 模型）。</summary>
/// <param name="Code">稳定码（如 <c>TtsVoiceUnavailable:zh-CN</c> / <c>VoiceQuietHoursInvalid</c>）。</param>
/// <param name="Level"><c>Error</c> | <c>Warn</c> | <c>Info</c>。</param>
/// <param name="Category">自检类别（<c>Voice</c> / <c>Archive</c> / … / <c>I18n</c>，设计 §8.1 固定 8 类）。</param>
/// <param name="Detail">面向人的说明。</param>
/// <param name="Action">
/// 修复入口（可选；additive，设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §8.2 / §8.5 / 附录 B 闭集：
/// <c>Config.Station</c> / <c>Config.Terminal</c> / <c>Config.Table</c> / <c>Config.Dish</c> /
/// <c>Print.Printer</c> / <c>Print.Rule</c> / <c>Print.Template</c> / <c>Print.Jobs</c> / <c>Setup.DbSetup</c>）。
/// 既有 5 类旧项恒 <see langword="null"/>（不破旧构造/序列化）。
/// </param>
public sealed record HealthSelfCheckItemDto(
    string Code,
    string Level,
    string Category,
    string? Detail,
    string? Action = null);

/// <summary>统一健康检查的一个类别（<c>GET /api/Admin/Health/SelfCheck</c> 的 <c>Categories[]</c> 元素）。</summary>
/// <param name="Category">类别名（<c>Voice</c>）。</param>
/// <param name="Errors">Error 级条目数。</param>
/// <param name="Warnings">Warn 级条目数。</param>
/// <param name="Items">条目清单。</param>
public sealed record HealthSelfCheckCategoryDto(
    string Category,
    int Errors,
    int Warnings,
    IReadOnlyList<HealthSelfCheckItemDto> Items);

/// <summary><c>GET /api/Admin/Health/SelfCheck</c> 响应（PRD 09 §11.7.4 统一结果结构）。</summary>
/// <param name="CheckedAt">检查时刻。</param>
/// <param name="Categories">各类别自检结果（固定 8 类，顺序见 <c>HealthSelfCheckAggregator.CategoryOrder</c>）。</param>
public sealed record HealthSelfCheckResponse(DateTimeOffset CheckedAt, IReadOnlyList<HealthSelfCheckCategoryDto> Categories);

/// <summary>
/// <c>POST /api/Terminal/{terminalId}/Voice/Ack</c> 请求（设计 <c>docs/Design/voice-screen-playback.md</c> §4.9）。
/// </summary>
/// <remarks>
/// 字段缺省容忍（不抛 JSON 绑定异常）：<c>CallLogUid</c> 缺省/空 → 400 <c>MissingCallLogUid</c>；
/// <c>Result</c> 非 <c>Played</c> / <c>Failed</c>（Ordinal）→ 400 <c>InvalidAckResult</c>；
/// <c>Error</c> 长 &gt; 200 → 400 <c>AckErrorTooLong</c>。
/// </remarks>
public sealed class VoiceAckRequest
{
    /// <summary>对应的 <c>CallLog.Uid</c>（必填，非空 guid）。</summary>
    public Guid? CallLogUid { get; init; }

    /// <summary>播放结果：<c>"Played"</c> | <c>"Failed"</c>（必填，Ordinal 精确匹配）。</summary>
    public string? Result { get; init; }

    /// <summary>失败原因（可选；<c>Result=Failed</c> 且缺省/空白 → 落 <c>ErrorMessage="PlayFailed"</c>；长度 ≤200）。</summary>
    public string? Error { get; init; }
}

/// <summary><c>POST …/Voice/Ack</c> 响应信封的 <c>Item</c>（设计 §4.9）。</summary>
/// <param name="Accepted">
/// <see langword="true"/> = pending 命中且条件 UPDATE 已落库（行回填 <c>Success</c>/<c>Failed</c>）；
/// <see langword="false"/> = 未命中（已超时 / 已终值 / 别屏 / 未知 id，行未被改动；幂等）。
/// </param>
public sealed record VoiceAckItem(bool Accepted);

/// <summary>
/// <c>POST /api/Terminal/{terminalId}/Voice/Ack</c> 响应（设计 §4.9；重复/迟到/未知也 200，幂等）：
/// <c>{ "ErrorCode": "OK", "Item": { "Accepted": true } }</c>。
/// </summary>
/// <param name="ErrorCode">线上错误码（恒 <c>OK</c>）。</param>
/// <param name="Item">回执受理结果。</param>
public sealed record VoiceAckResponse(string ErrorCode, VoiceAckItem Item);
