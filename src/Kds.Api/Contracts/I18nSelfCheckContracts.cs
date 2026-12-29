namespace Kds.Api.Contracts;

/// <summary>
/// <c>GET /api/Admin/I18n/SelfCheck</c> 响应信封（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §7.4 / Q2）：
/// <c>{ ErrorCode:"OK", Item:{…} }</c>。
/// </summary>
/// <param name="ErrorCode">线上错误码；成功恒为 <c>OK</c>。</param>
/// <param name="Item">语言包自检报告。</param>
public sealed record I18nSelfCheckResponse(string ErrorCode, I18nSelfCheckReportDto Item);

/// <summary>语言包自检报告（PRD 09 §11.7.2 九项 + §7.4 契约）。</summary>
/// <param name="CheckedAt">本次检查时刻（Master 时钟本地时间带偏移）。</param>
/// <param name="DurationMs">本次检查耗时（毫秒）。</param>
/// <param name="BaseLang">基准语言，固定 <c>zh-CN</c>（C10）。</param>
/// <param name="Langs">检查的语言清单（固定 <c>zh-CN</c> / <c>zh-TW</c> / <c>en-US</c>）。</param>
/// <param name="KeyCounts">各语言已加载 key 数（解析失败为 0）。</param>
/// <param name="Summary">级别汇总（<c>Info</c> 不计入 Errors / Warnings）。</param>
/// <param name="Items">自检条目（每 (Code, Lang) 最多 1 条，总计 ≤ 50）。</param>
/// <param name="LastRunAt">最近一次落库运行（启动钩子）时刻；未运行过为 null。</param>
/// <param name="LastRunResult">最近一次落库运行结果（<c>Success</c> / <c>Warn</c> / <c>Rejected</c>）；未运行过为 null。</param>
public sealed record I18nSelfCheckReportDto(
    DateTimeOffset CheckedAt,
    long DurationMs,
    string BaseLang,
    IReadOnlyList<string> Langs,
    IReadOnlyDictionary<string, int> KeyCounts,
    I18nSelfCheckSummaryDto Summary,
    IReadOnlyList<I18nSelfCheckItemDto> Items,
    DateTimeOffset? LastRunAt,
    string? LastRunResult);

/// <summary>语言包自检级别汇总。</summary>
/// <param name="Errors"><c>Level="Error"</c> 条目数。</param>
/// <param name="Warnings"><c>Level="Warn"</c> 条目数。</param>
/// <param name="Infos"><c>Level="Info"</c> 条目数（不计入 Errors / Warnings）。</param>
public sealed record I18nSelfCheckSummaryDto(int Errors, int Warnings, int Infos);

/// <summary>语言包自检单条（每个 <c>(Code, Lang)</c> 组合 1 条）。</summary>
/// <param name="Code">稳定 Code（<c>I18N_*</c> 九项之一）。</param>
/// <param name="Level"><c>Error</c> / <c>Warn</c> / <c>Info</c>。</param>
/// <param name="Category">类别名，固定 <c>I18n</c>。</param>
/// <param name="Lang">涉事语言码（或非法语言码）。</param>
/// <param name="Message">面向人的中文说明（按 §7.1 文案模板）。</param>
/// <param name="Keys">关联 key / 文件 / 覆盖 Uid 引用（按字典序稳定取前 20 条）。</param>
/// <param name="TotalCount">真实总数（截断前）。</param>
/// <param name="Truncated"><c>TotalCount &gt; Keys.Count</c>（阈值 20）。</param>
public sealed record I18nSelfCheckItemDto(
    string Code,
    string Level,
    string Category,
    string Lang,
    string Message,
    IReadOnlyList<string> Keys,
    int TotalCount,
    bool Truncated);
