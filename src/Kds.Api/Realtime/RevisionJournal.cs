namespace Kds.Api.Realtime;

using Kds.Api.Snapshot;

/// <summary>
/// 一次行变更的形状（PRD 02 §2.10.4 ②：门店级 <c>Revision</c> + 最近 N 个变更集的内存环缓冲）。
/// </summary>
/// <param name="Revision">本次变更后门店 <c>Revision</c>。</param>
/// <param name="Kind">变更形态。</param>
/// <param name="Before">变更前的行投影（判定「该屏原本可见 → 现在不可见 = 删除」用）。</param>
/// <param name="After">变更后的行投影（判定「该屏现在可见 → 下发 upsert」用）。</param>
/// <param name="Action">推送动作名（<c>LineCompleted</c> / <c>LineReverted</c>，PRD 08 §10.5 Hub 方法口径）。</param>
/// <param name="OccurredAt">业务发生时刻（Master 时钟）。</param>
public sealed record RevisionEntry(
    long Revision,
    RevisionChangeKind Kind,
    LineState? Before,
    LineState? After,
    string Action,
    DateTimeOffset OccurredAt)
{
    /// <summary>本次变更的明细行主键。</summary>
    public Guid DetailId => (After ?? Before)?.DetailId ?? Guid.Empty;
}

/// <summary>变更形态。</summary>
public enum RevisionChangeKind
{
    /// <summary>行新增 / 行替换（本卡的划单、撤单都落这里）。</summary>
    Upsert = 0,

    /// <summary>行从投影里消失（后续卡的退菜 / 整单完成清理用）。</summary>
    Delete = 1,
}

/// <summary>一次 <c>Poll</c> 读出来的增量窗口。</summary>
/// <param name="WithinWindow"><see langword="false"/> = <c>sinceRevision</c> 落在窗口外，客户端必须全量同步。</param>
/// <param name="LatestRevision">服务端当前门店 <c>Revision</c>。</param>
/// <param name="Entries">窗口内 <c>Revision &gt; sinceRevision</c> 的变更（按 Revision 升序）。</param>
public sealed record RevisionWindow(
    bool WithinWindow,
    long LatestRevision,
    IReadOnlyList<RevisionEntry> Entries);

/// <summary>
/// 门店级 <c>Revision</c> 计数器 + 最近 N 个变更集的内存环缓冲（PRD 02 §2.10.4 ①②，PRD 08 §10.5 <c>Poll</c>）。
/// </summary>
/// <remarks>
/// <para>
/// <b>Revision 的唯一起点在这里</b>：写操作在自己的锁内「先更新 <see cref="MasterSnapshot"/> 拿新 Revision，
/// 再把同一份变更入环缓冲」，读操作（<c>Poll</c>）在同一把锁内「取最新 Revision + 取窗口内变更」。
/// 这样不会出现「读到新 Revision 但变更还没入环」的漏单窗口——那是轮询兜底最怕的形态
/// （数据已变、Revision 没变 / 变了但增量里没有）。
/// </para>
/// <para>
/// 环缓冲容量默认 300（PRD 02 §2.10.4 ②，约 10 分钟）；<c>sinceRevision</c> 落在窗口外或早于
/// 最近一次整体加载（<see cref="Reset"/>）的基线 → 要求客户端全量同步。
/// </para>
/// </remarks>
public sealed class RevisionJournal
{
    /// <summary>缺省环缓冲容量（PRD 02 §2.10.4 ②：最近 300 个 Revision）。</summary>
    public const int DefaultCapacity = 300;

    private readonly object _gate = new();
    private readonly Queue<RevisionEntry> _entries = [];
    private readonly int _capacity;

    private long _baseRevision;
    private long _latestRevision;

    /// <summary>按缺省容量构造。</summary>
    public RevisionJournal()
        : this(DefaultCapacity)
    {
    }

    /// <summary>指定环缓冲容量（测试 / 调优用）。</summary>
    /// <param name="capacity">保留的变更集个数（≥ 1）。</param>
    public RevisionJournal(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _capacity = capacity;
    }

    /// <summary>环缓冲容量。</summary>
    public int Capacity => _capacity;

    /// <summary>当前门店 <c>Revision</c>（与 <see cref="MasterSnapshot.Revision"/> 同源）。</summary>
    public long LatestRevision
    {
        get
        {
            lock (_gate)
            {
                return _latestRevision;
            }
        }
    }

    /// <summary>最近一次整体加载对应的 <c>Revision</c>；早于它的 <c>sinceRevision</c> 一律全量。</summary>
    public long BaseRevision
    {
        get
        {
            lock (_gate)
            {
                return _baseRevision;
            }
        }
    }

    /// <summary>环缓冲里当前的变更条数（诊断 / 测试用）。</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>
    /// 整体加载投影后重置基线（启动 / 配置重载）：环缓冲清空，此后任何旧 <c>sinceRevision</c> 都要全量。
    /// </summary>
    /// <param name="revision">加载完成后的门店 <c>Revision</c>。</param>
    public void Reset(long revision)
    {
        lock (_gate)
        {
            _entries.Clear();
            _baseRevision = revision;
            _latestRevision = revision;
        }
    }

    /// <summary>
    /// 记录一次行变更并推进 <c>Revision</c>（写路径专用：更新投影 + 入环在**同一把锁**内完成）。
    /// </summary>
    /// <param name="before">变更前的行投影（可空：新增行没有前态）。</param>
    /// <param name="after">变更后的行投影。</param>
    /// <param name="action">推送动作名（<c>LineCompleted</c> / <c>LineReverted</c>）。</param>
    /// <param name="occurredAt">业务发生时刻。</param>
    /// <param name="applyLine">真正更新投影并返回新 <c>Revision</c> 的委托（通常是 <see cref="MasterSnapshot.UpdateLine"/>）。</param>
    /// <returns>本次变更后的门店 <c>Revision</c>。</returns>
    public long Record(
        LineState? before,
        LineState after,
        string action,
        DateTimeOffset occurredAt,
        Func<LineState, long> applyLine)
    {
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(applyLine);

        lock (_gate)
        {
            var revision = applyLine(after);
            _entries.Enqueue(new RevisionEntry(revision, RevisionChangeKind.Upsert, before, after, action, occurredAt));
            while (_entries.Count > _capacity)
            {
                _entries.Dequeue();
            }

            if (revision > _latestRevision)
            {
                _latestRevision = revision;
            }

            return revision;
        }
    }

    /// <summary>读 <c>sinceRevision</c> 之后的增量窗口（无变化时返回空集，不重查询）。</summary>
    /// <param name="sinceRevision">客户端已应用的 <c>Revision</c>。</param>
    /// <returns>增量窗口；<c>WithinWindow = false</c> 时调用方必须让客户端全量同步。</returns>
    public RevisionWindow Read(long sinceRevision)
    {
        lock (_gate)
        {
            if (sinceRevision < _baseRevision || sinceRevision > _latestRevision)
            {
                return new RevisionWindow(false, _latestRevision, []);
            }

            if (_entries.Count > 0 && sinceRevision < _entries.Peek().Revision - 1)
            {
                // 环缓冲已把 sinceRevision 之后的变更挤掉了 → 增量不完整，必须全量
                return new RevisionWindow(false, _latestRevision, []);
            }

            var entries = new List<RevisionEntry>();
            foreach (var entry in _entries)
            {
                if (entry.Revision > sinceRevision)
                {
                    entries.Add(entry);
                }
            }

            entries.Sort(static (left, right) => left.Revision.CompareTo(right.Revision));
            return new RevisionWindow(true, _latestRevision, entries);
        }
    }
}
