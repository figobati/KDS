namespace Kds.Api.I18n;

using Kds.Api.Contracts;

/// <summary>
/// 语言包自检的最近一次落库运行内存缓存（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §7.3）：
/// 启动钩子跑一次 <c>RunAsync(recordLog: true)</c> 后写入，供 <c>GET /api/Admin/I18n/SelfCheck</c> 回填
/// <c>LastRunAt</c> / <c>LastRunResult</c> 与快速参考；<b>单例</b>（跨请求共享），不写库。
/// </summary>
public sealed class I18nSelfCheckCache
{
    private readonly object _gate = new();
    private I18nSelfCheckReportDto? _lastReport;
    private DateTimeOffset? _lastRunAt;
    private string? _lastRunResult;

    /// <summary>最近一次落库运行的自检报告；未运行过为 <see langword="null"/>。</summary>
    public I18nSelfCheckReportDto? LastReport
    {
        get
        {
            lock (_gate)
            {
                return _lastReport;
            }
        }
    }

    /// <summary>最近一次落库运行时刻；未运行过为 <see langword="null"/>。</summary>
    public DateTimeOffset? LastRunAt
    {
        get
        {
            lock (_gate)
            {
                return _lastRunAt;
            }
        }
    }

    /// <summary>最近一次落库运行结果（<c>Success</c> / <c>Warn</c> / <c>Rejected</c>）。</summary>
    public string? LastRunResult
    {
        get
        {
            lock (_gate)
            {
                return _lastRunResult;
            }
        }
    }

    /// <summary>记录一次落库运行（覆盖旧值）。</summary>
    /// <param name="report">本次自检报告。</param>
    /// <param name="runAt">运行时刻。</param>
    /// <param name="result">运行结果（<c>Success</c> / <c>Warn</c> / <c>Rejected</c>）。</param>
    public void Record(I18nSelfCheckReportDto report, DateTimeOffset runAt, string result)
    {
        lock (_gate)
        {
            _lastReport = report;
            _lastRunAt = runAt;
            _lastRunResult = result;
        }
    }

    /// <summary>把缓存里的最近一次运行信息回填到实时重算的报告上（<c>CheckedAt</c>/<c>Items</c> 保持本次值）。</summary>
    /// <param name="report">实时重算的报告。</param>
    /// <returns>回填 <c>LastRunAt</c> / <c>LastRunResult</c> 后的报告。</returns>
    public I18nSelfCheckReportDto ApplyLastRun(I18nSelfCheckReportDto report)
    {
        lock (_gate)
        {
            return report with { LastRunAt = _lastRunAt, LastRunResult = _lastRunResult };
        }
    }

    /// <summary>清空缓存（测试用）。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _lastReport = null;
            _lastRunAt = null;
            _lastRunResult = null;
        }
    }
}
