namespace Kds.Api.Maintenance;

/// <summary>
/// 统一维护宿主的内存运行态（singleton；设计 <c>docs/Design/archive-businessday-logs.md</c> §8.2）。
/// </summary>
/// <remarks>
/// <para>
/// 只给 selfcheck / 日志 / 重试门禁使用，<b>事实真源在 DB</b>（<c>OperationLog</c> 的
/// <c>BusinessDaySwitch</c> / <c>Maintenance</c> 标记 + <c>ArchiveVolume</c> + <c>OrderDetail</c>）——
/// 重启丢内存不影响正确性：下一拍照 DB 标记判定是否已切换。
/// </para>
/// <para>不缓存「当前营业日」：每次现算 <c>BusinessDay.BusinessDateOf(now)</c>（改配置立即生效，无双份状态）。</para>
/// </remarks>
public sealed class MaintenanceState
{
    private readonly object _sync = new();
    private DateTimeOffset? _lastRunAt;
    private DateOnly? _lastSwitchBusinessDate;
    private DateOnly? _lastLogMaintenanceBusinessDate;
    private string? _lastArchiveError;
    private string? _lastRunSummary;
    private DateTimeOffset? _retryAfter;

    /// <summary>拍串行闸（同一时刻只允许一拍在跑；避免 60s 定时与测试直调并发写重复标记）。</summary>
    internal SemaphoreSlim Gate { get; } = new(1, 1);

    /// <summary>最近一次完成拍的时刻（本地时钟）。</summary>
    public DateTimeOffset? LastRunAt
    {
        get
        {
            lock (_sync)
            {
                return _lastRunAt;
            }
        }
    }

    /// <summary>本进程最近写入 <c>BusinessDaySwitch</c> 标记的营业日。</summary>
    public DateOnly? LastSwitchBusinessDate
    {
        get
        {
            lock (_sync)
            {
                return _lastSwitchBusinessDate;
            }
        }
    }

    /// <summary>本进程最近执行日志保留清理的营业日（每营业日 1 次的降频标记；重启后重跑幂等）。</summary>
    public DateOnly? LastLogMaintenanceBusinessDate
    {
        get
        {
            lock (_sync)
            {
                return _lastLogMaintenanceBusinessDate;
            }
        }
    }

    /// <summary>最近一次归档阶段错误码 / 错误消息（无错误为 null）。</summary>
    public string? LastArchiveError
    {
        get
        {
            lock (_sync)
            {
                return _lastArchiveError;
            }
        }
    }

    /// <summary>最近一拍执行的阶段清单（如 <c>P0,P1,P7</c>；空 = 本拍无动作）。</summary>
    public string? LastRunSummary
    {
        get
        {
            lock (_sync)
            {
                return _lastRunSummary;
            }
        }
    }

    /// <summary>在制明细闸 / 失败后的重试时刻（<c>now &lt; RetryAfter</c> 时 P2+ 不尝试）。</summary>
    public DateTimeOffset? RetryAfter
    {
        get
        {
            lock (_sync)
            {
                return _retryAfter;
            }
        }
    }

    /// <summary>取一份一致快照（selfcheck / 诊断用）。</summary>
    /// <returns>当前内存态快照。</returns>
    public MaintenanceStateSnapshot Snapshot()
    {
        lock (_sync)
        {
            return new MaintenanceStateSnapshot(
                _lastRunAt,
                _lastSwitchBusinessDate,
                _lastArchiveError,
                _lastRunSummary,
                _retryAfter,
                _lastLogMaintenanceBusinessDate);
        }
    }

    internal void RecordRun(DateTimeOffset at, string summary)
    {
        lock (_sync)
        {
            _lastRunAt = at;
            _lastRunSummary = summary;
        }
    }

    internal void MarkSwitch(DateOnly businessDate)
    {
        lock (_sync)
        {
            _lastSwitchBusinessDate = businessDate;
        }
    }

    internal void MarkLogMaintenance(DateOnly businessDate)
    {
        lock (_sync)
        {
            _lastLogMaintenanceBusinessDate = businessDate;
        }
    }

    internal void SetArchiveError(string? error)
    {
        lock (_sync)
        {
            _lastArchiveError = error;
        }
    }

    internal void SetRetryAfter(DateTimeOffset? retryAfter)
    {
        lock (_sync)
        {
            _retryAfter = retryAfter;
        }
    }
}

/// <summary>维护内存态快照（测试 / selfcheck / 日志用）。</summary>
/// <param name="LastRunAt">最近一拍时刻。</param>
/// <param name="LastSwitchBusinessDate">最近写入切换标记的营业日。</param>
/// <param name="LastArchiveError">最近归档阶段错误。</param>
/// <param name="LastRunSummary">最近一拍执行的阶段清单。</param>
/// <param name="RetryAfter">P2+ 重试时刻。</param>
/// <param name="LastLogMaintenanceBusinessDate">最近跑日志保留清理的营业日。</param>
public sealed record MaintenanceStateSnapshot(
    DateTimeOffset? LastRunAt,
    DateOnly? LastSwitchBusinessDate,
    string? LastArchiveError,
    string? LastRunSummary,
    DateTimeOffset? RetryAfter,
    DateOnly? LastLogMaintenanceBusinessDate);
