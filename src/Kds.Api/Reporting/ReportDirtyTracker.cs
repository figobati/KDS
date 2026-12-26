namespace Kds.Api.Reporting;

/// <summary>
/// 报表 L3「脏营业日」登记器（设计 <c>docs/Design/reporting.md</c> §4.5 / §4.3 T3，singleton）。
/// </summary>
/// <remarks>
/// <para>
/// 写路径（退菜 / 报损 / 催单 / 改数 / 跨日关闭 / 划单撤销等）在事务提交成功后调用
/// <see cref="Mark"/> 登记被改动的历史营业日；<c>ReportAggregationHostedService</c> 每拍
/// <see cref="Drain"/> 原子取出并清空后逐日重算。
/// </para>
/// <para>
/// 当日（<c>businessDate &gt;= today</c>）实时算 / T0 滚动覆盖，**不登记**；同一营业日多次登记只重算 1 次。
/// 线程安全：锁内维护 <see cref="SortedSet{T}"/>（按日期升序输出）。
/// </para>
/// </remarks>
public sealed class ReportDirtyTracker
{
    private readonly object _lock = new();
    private SortedSet<DateOnly> _pending = [];

    /// <summary>登记「营业日 &lt; 今日」的明细被改动；<c>businessDate &gt;= today</c> 直接 return。</summary>
    /// <param name="businessDate">被改动的明细所属营业日。</param>
    /// <param name="today">当前营业日（<c>BusinessDateOf(now, storeConfig.BusinessDayStartHour)</c>）。</param>
    public void Mark(DateOnly businessDate, DateOnly today)
    {
        if (businessDate >= today)
        {
            return;
        }

        lock (_lock)
        {
            _pending.Add(businessDate);
        }
    }

    /// <summary>原子取出并清空（Hosted 每拍调用）；无登记返回空列表。</summary>
    /// <returns>待重算的营业日（升序去重）。</returns>
    public IReadOnlyList<DateOnly> Drain()
    {
        lock (_lock)
        {
            if (_pending.Count == 0)
            {
                return [];
            }

            var drained = _pending.ToList();
            _pending = [];
            return drained;
        }
    }
}
