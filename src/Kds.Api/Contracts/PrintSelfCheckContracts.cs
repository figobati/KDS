namespace Kds.Api.Contracts;

/// <summary>
/// <c>GET /api/Admin/Print/SelfCheck</c> 响应（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §6.5 / §3.7）：
/// 走 <c>Success(Item)</c> 信封（<c>AdminWriteResponse&lt;PrintSelfCheckResponse&gt;</c>）。
/// </summary>
/// <param name="CheckedAt">检查时刻（本地时间带时区，秒级）。</param>
/// <param name="DurationMs">检查耗时（毫秒，含 TCP 探测与模板样例渲染）。</param>
/// <param name="Scale">检查规模计数。</param>
/// <param name="Summary">按级别汇总 + 每个失败 Code 的未截断实例数。</param>
/// <param name="Items">逐实例问题清单（每 Code ≤ 50 条）。</param>
public sealed record PrintSelfCheckResponse(
    DateTimeOffset CheckedAt,
    long DurationMs,
    PrintSelfCheckScaleDto Scale,
    PrintSelfCheckSummaryDto Summary,
    IReadOnlyList<PrintSelfCheckItemDto> Items);

/// <summary>打印自检规模计数（设计 §6.5 <c>Scale{Printers, Rules, Templates, PendingJobs, DeadLetterJobs}</c>）。</summary>
/// <param name="Printers">未删除打印机数。</param>
/// <param name="Rules">未删除打印规则数。</param>
/// <param name="Templates">未删除打印模板数。</param>
/// <param name="PendingJobs"><c>Status=Pending</c> 打印任务总数。</param>
/// <param name="DeadLetterJobs"><c>Status=DeadLetter</c> 打印任务数。</param>
public sealed record PrintSelfCheckScaleDto(
    int Printers,
    int Rules,
    int Templates,
    int PendingJobs,
    int DeadLetterJobs);

/// <summary>打印自检汇总（设计 §6.5）。</summary>
/// <param name="Errors">Error 级问题实例总数（未截断）。</param>
/// <param name="Warnings">Warn 级问题实例总数（未截断）。</param>
/// <param name="Infos">Info 级问题实例总数（未截断）。</param>
/// <param name="ByCode">每个失败检查项 1 条（无问题的检查项不出现）。</param>
public sealed record PrintSelfCheckSummaryDto(
    int Errors,
    int Warnings,
    int Infos,
    IReadOnlyList<PrintSelfCheckCodeCountDto> ByCode);

/// <summary>按检查项 Code 的汇总计数。</summary>
/// <param name="Code">稳定检查项 Code（如 <c>PRINTER_UNREACHABLE</c>）。</param>
/// <param name="Level"><c>Error</c> | <c>Warn</c> | <c>Info</c>。</param>
/// <param name="Count">未截断的实例总数。</param>
public sealed record PrintSelfCheckCodeCountDto(string Code, string Level, int Count);

/// <summary>打印自检逐实例条目（与统一健康检查同构的 <c>Code / Level / Category / Message</c>）。</summary>
/// <param name="Code">稳定检查项 Code（13 项之一）。</param>
/// <param name="Level"><c>Error</c> | <c>Warn</c> | <c>Info</c>。</param>
/// <param name="Category">恒为 <c>Printing</c>。</param>
/// <param name="Message">面向门店的说明文案（不出现技术字段名/错误码）。</param>
/// <param name="Refs">关联对象（打印机 / 规则 / 模板 / 任务）。</param>
/// <param name="DetailTotal">该 Code 的实例总数（未截断）。</param>
/// <param name="Truncated">该 Code 是否因超过 50 条被截断。</param>
public sealed record PrintSelfCheckItemDto(
    string Code,
    string Level,
    string Category,
    string Message,
    IReadOnlyList<PrintSelfCheckRefDto> Refs,
    int DetailTotal,
    bool Truncated);

/// <summary>打印自检条目关联对象。</summary>
/// <param name="Kind"><c>Printer</c> | <c>Rule</c> | <c>Template</c> | <c>Job</c>。</param>
/// <param name="Uid">对象 <c>Uid</c>。</param>
/// <param name="Name">对象显示名（任务可为空）。</param>
public sealed record PrintSelfCheckRefDto(string Kind, Guid? Uid, string? Name);
