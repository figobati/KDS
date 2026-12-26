namespace Kds.Api.Reporting;

using System.Globalization;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;

/// <summary>
/// 报表快照槽（设计 <c>docs/Design/reporting.md</c> §8.1）：同一 (store, from, to, meal) 下 Summary 与
/// Details 共用的同步生成时刻与到期时刻。
/// </summary>
/// <param name="SlotKey">槽键 <c>rpt:{storeId}:{from:yyyyMMdd}:{to:yyyyMMdd}:{meal}</c>。</param>
/// <param name="DataUpdatedAt">生成时刻（秒级；同一 slot 下所有子键的 <c>DataUpdatedAt</c> 一律取它）。</param>
/// <param name="ExpiresAt">到期时刻（= 生成时刻 + 5 分钟，不滑动）。</param>
public sealed record ReportSnapshotSlot(
    string SlotKey,
    DateTimeOffset DataUpdatedAt,
    DateTimeOffset ExpiresAt);

/// <summary>
/// 报表快照存储（设计 <c>docs/Design/reporting.md</c> §8；singleton + <see cref="IMemoryCache"/>）。
/// </summary>
/// <remarks>
/// <para>
/// <b>键（§8.1）</b>：slot = <c>rpt:{storeId}:{from:yyyyMMdd}:{to:yyyyMMdd}:{meal}</c>（<c>meal</c> = 餐别枚举名或 <c>All</c>）；
/// 子键 = <c>{slotKey}:sum</c>（Summary 整份）、<c>{slotKey}:det:{type}:{kwNorm}:{page}:{pageSize}</c>（明细页）、
/// <c>{slotKey}:det:{type}:{kwNorm}:sum</c>（明细 Summary）。<c>kwNorm = keyword.Trim().ToLowerInvariant()</c>，空 → <c>-</c>。
/// </para>
/// <para>
/// <b>TTL = 5 分钟</b>：slot 写入用 <c>AbsoluteExpiration = ExpiresAt</c>（= 生成时刻 + 5min，**不滑动**），
/// 所有子键同样用 <c>AbsoluteExpiration = slot.ExpiresAt</c> → 槽到期时子键同时失效，不会出现「槽是旧的、明细是新的」。
/// 缓存实例的到期时钟由 <see cref="CreateCache"/> 绑定到 Master <see cref="TimeProvider"/>（测试推固定时钟即到期）。
/// </para>
/// <para>
/// <b>单飞</b>：每个键的缓存值是 <see cref="Lazy{T}"/>（<c>Lazy&lt;Task&lt;T&gt;&gt;</c>，<c>ExecutionAndPublication</c>），
/// 首访只跑一次工厂；「查 → 建 Lazy → 写」在进程内锁下二次确认（<c>GetOrCreate</c> 本身无原子性）。
/// 工厂抛异常 → 立即 <see cref="IMemoryCache.Remove"/> 该键并向上抛（不缓存失败）。
/// </para>
/// <para>
/// <b>失效</b>：只有 ① TTL 到期 ② 进程重启（内存清空）③ <see cref="Invalidate"/>（测试可调）。
/// **不落库、不手动失效**；<c>export=csv</c> 不走快照（调用方直接查）。
/// </para>
/// </remarks>
public sealed class ReportSnapshotStore
{
    /// <summary>快照 TTL（自生成时刻起算的绝对过期，不滑动，§8.1）。</summary>
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);

    /// <summary>餐别为空（全部）时 slot key 的 meal 段。</summary>
    public const string AllMealToken = "All";

    /// <summary>空关键字的归一化占位（§8.1）。</summary>
    public const string EmptyKeywordToken = "-";

    private readonly IMemoryCache _cache;
    private readonly TimeProvider _clock;

    /// <summary>只保护「查 → 建 Lazy → 写」这一步（工厂执行不在锁内，单飞靠 <see cref="Lazy{T}"/>）。</summary>
    private readonly object _gate = new();

    /// <summary>装配快照存储。</summary>
    /// <param name="cache">内存缓存（到期时钟应与 Master <see cref="TimeProvider"/> 对齐，见 <see cref="CreateCache"/>）。</param>
    /// <param name="clock">Master 时钟（生成时刻 / 秒级截断 / 槽到期判定）。</param>
    public ReportSnapshotStore(IMemoryCache cache, TimeProvider clock)
    {
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <summary>
    /// 建一个到期时钟跟随 <paramref name="clock"/> 的 <see cref="IMemoryCache"/>（<c>MemoryCacheOptions.Clock</c> 适配）。
    /// </summary>
    /// <param name="clock">Master 时钟（生产 = <see cref="TimeProvider.System"/>；测试 = 固定/可推时钟）。</param>
    /// <returns>内存缓存实例（容器持有并释放）。</returns>
    public static IMemoryCache CreateCache(TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        return new MemoryCache(new MemoryCacheOptions { Clock = new TimeProviderSystemClock(clock) });
    }

    /// <summary>slot 键：<c>rpt:{storeId}:{from:yyyyMMdd}:{to:yyyyMMdd}:{meal}</c>（§8.1）。</summary>
    /// <param name="storeId">门店 ID（<c>MasterSnapshot.Store.StoreId</c> 回退 <c>StoreConfig.StoreId</c>）。</param>
    /// <param name="from">窗口首日（解析后的 <c>FromDate</c>）。</param>
    /// <param name="to">窗口尾日（解析后的 <c>ToDate</c>）。</param>
    /// <param name="mealName">餐别枚举名；<see langword="null"/> / 空 = <c>All</c>。</param>
    /// <returns>slot 键。</returns>
    public static string BuildSlotKey(string storeId, DateOnly from, DateOnly to, string? mealName)
        => $"rpt:{storeId}:{from.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}:"
            + $"{to.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}:{NormalizeMeal(mealName)}";

    /// <summary>Summary 整份子键：<c>{slotKey}:sum</c>。</summary>
    /// <param name="slotKey">slot 键。</param>
    /// <returns>子键。</returns>
    public static string BuildSummaryKey(string slotKey) => slotKey + ":sum";

    /// <summary>明细 Summary 子键：<c>{slotKey}:det:{type}:{kwNorm}:sum</c>（不含 page/pageSize，§7.4 / §8.1）。</summary>
    /// <param name="slotKey">slot 键。</param>
    /// <param name="type">归一化类型（<c>Cancel|Remind|Timeout|Void|All</c>）。</param>
    /// <param name="keyword">已 Trim 的关键字（可为 <see langword="null"/>）。</param>
    /// <returns>子键。</returns>
    public static string BuildDetailSummaryKey(string slotKey, string type, string? keyword)
        => $"{slotKey}:det:{type}:{NormalizeKeyword(keyword)}:sum";

    /// <summary>明细页子键：<c>{slotKey}:det:{type}:{kwNorm}:{page}:{pageSize}</c>（page/pageSize 用夹取后最终值，§8.1）。</summary>
    /// <param name="slotKey">slot 键。</param>
    /// <param name="type">归一化类型。</param>
    /// <param name="keyword">已 Trim 的关键字（可为 <see langword="null"/>）。</param>
    /// <param name="page">夹取后的页码（≥1）。</param>
    /// <param name="pageSize">夹取后的每页条数（1..200）。</param>
    /// <returns>子键。</returns>
    public static string BuildDetailPageKey(string slotKey, string type, string? keyword, int page, int pageSize)
        => $"{slotKey}:det:{type}:{NormalizeKeyword(keyword)}:"
            + $"{page.ToString(CultureInfo.InvariantCulture)}:{pageSize.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>关键字归一化：<c>Trim()</c> + 小写；空 → <c>-</c>（§8.1）。</summary>
    /// <param name="keyword">原始关键字。</param>
    /// <returns>归一化结果（永不为空串）。</returns>
    public static string NormalizeKeyword(string? keyword)
    {
        var trimmed = keyword?.Trim();
        return string.IsNullOrEmpty(trimmed) ? EmptyKeywordToken : trimmed.ToLowerInvariant();
    }

    /// <summary>
    /// 取或建 slot（§8.1）：<c>gen = TruncateToSeconds(now)</c> → <c>DataUpdatedAt = gen</c>、<c>ExpiresAt = gen + 5min</c>。
    /// </summary>
    /// <param name="slotKey">slot 键（<see cref="BuildSlotKey"/>）。</param>
    /// <returns>当前有效的 slot（到期即按当前时刻新建）。</returns>
    public ReportSnapshotSlot GetOrCreateSlot(string slotKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(slotKey);

        if (TryGetLiveSlot(slotKey, out var existing))
        {
            return existing;
        }

        lock (_gate)
        {
            if (TryGetLiveSlot(slotKey, out existing))
            {
                return existing;
            }

            var gen = TruncateToSeconds(_clock.GetLocalNow());
            var slot = new ReportSnapshotSlot(slotKey, gen, gen + Ttl);
            _cache.Set(slotKey, slot, new MemoryCacheEntryOptions { AbsoluteExpiration = slot.ExpiresAt });
            return slot;
        }
    }

    /// <summary>
    /// 取或建聚合 Summary（<c>{slotKey}:sum</c>，§6.4 / §8.1）：工厂收到当前 slot（<c>DataUpdatedAt</c> 取 slot 的）。
    /// </summary>
    /// <typeparam name="T">Summary 载荷类型（<c>ReportSummaryDto</c>）。</typeparam>
    /// <param name="slotKey">slot 键。</param>
    /// <param name="factory">同步生成 Summary 的工厂（异常不缓存，原样上抛）。</param>
    /// <returns>缓存或新生成的 Summary。</returns>
    public Task<T> GetOrBuildSummaryAsync<T>(string slotKey, Func<ReportSnapshotSlot, Task<T>> factory)
    {
        ArgumentException.ThrowIfNullOrEmpty(slotKey);
        ArgumentNullException.ThrowIfNull(factory);

        var slot = GetOrCreateSlot(slotKey);
        return GetOrBuildAsync(BuildSummaryKey(slotKey), slot, () => factory(slot));
    }

    /// <summary>取或建明细 Summary（<c>{slotKey}:det:{type}:{kwNorm}:sum</c>）。</summary>
    /// <typeparam name="T">明细 Summary 载荷类型（<c>ReportDetailSummaryDto</c>）。</typeparam>
    /// <param name="slot">当前 slot。</param>
    /// <param name="type">归一化类型。</param>
    /// <param name="keyword">已 Trim 的关键字。</param>
    /// <param name="factory">全量 COUNT/SUM 工厂。</param>
    /// <returns>缓存或新生成的明细 Summary。</returns>
    public Task<T> GetOrBuildDetailSummaryAsync<T>(
        ReportSnapshotSlot slot,
        string type,
        string? keyword,
        Func<Task<T>> factory)
    {
        ArgumentNullException.ThrowIfNull(slot);
        ArgumentNullException.ThrowIfNull(factory);

        return GetOrBuildAsync(BuildDetailSummaryKey(slot.SlotKey, type, keyword), slot, factory);
    }

    /// <summary>取或建明细页（<c>{slotKey}:det:{type}:{kwNorm}:{page}:{pageSize}</c>）。</summary>
    /// <typeparam name="T">明细页载荷类型（行 DTO 列表）。</typeparam>
    /// <param name="slot">当前 slot。</param>
    /// <param name="type">归一化类型。</param>
    /// <param name="keyword">已 Trim 的关键字。</param>
    /// <param name="page">夹取后的页码。</param>
    /// <param name="pageSize">夹取后的每页条数。</param>
    /// <param name="factory">当前页查询工厂。</param>
    /// <returns>缓存或新生成的明细页。</returns>
    public Task<T> GetOrBuildDetailPageAsync<T>(
        ReportSnapshotSlot slot,
        string type,
        string? keyword,
        int page,
        int pageSize,
        Func<Task<T>> factory)
    {
        ArgumentNullException.ThrowIfNull(slot);
        ArgumentNullException.ThrowIfNull(factory);

        return GetOrBuildAsync(BuildDetailPageKey(slot.SlotKey, type, keyword, page, pageSize), slot, factory);
    }

    /// <summary>
    /// 单飞取或建：缓存值为 <c>Lazy&lt;Task&lt;T&gt;&gt;</c>，并发首访只执行一次 <paramref name="factory"/>；
    /// 工厂抛异常 → 立即移除该键并向上抛（不缓存失败）。
    /// </summary>
    /// <typeparam name="T">缓存载荷类型。</typeparam>
    /// <param name="key">缓存键（子键）。</param>
    /// <param name="slot">所属 slot（子键过期时刻 = <c>slot.ExpiresAt</c>）。</param>
    /// <param name="factory">生成工厂。</param>
    /// <returns>缓存或新生成的值。</returns>
    public async Task<T> GetOrBuildAsync<T>(string key, ReportSnapshotSlot slot, Func<Task<T>> factory)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(slot);
        ArgumentNullException.ThrowIfNull(factory);

        var lazy = GetOrCreateLazy(key, slot, factory);
        try
        {
            return await lazy.Value.ConfigureAwait(false);
        }
        catch
        {
            _cache.Remove(key);
            throw;
        }
    }

    /// <summary>
    /// 失效某门店的全部快照键（仅测试可调；生产只有 TTL 到期与进程重启两种失效，§8.1）。
    /// </summary>
    /// <param name="storeId">门店 ID（删 <c>rpt:{storeId}:</c> 前缀的 slot 与全部子键）。</param>
    public void Invalidate(string storeId)
    {
        ArgumentNullException.ThrowIfNull(storeId);

        var prefix = $"rpt:{storeId}:";
        lock (_gate)
        {
            if (_cache is not MemoryCache memoryCache)
            {
                return;
            }

            foreach (var key in memoryCache.Keys.OfType<string>().ToList())
            {
                if (key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    memoryCache.Remove(key);
                }
            }
        }
    }

    private static string NormalizeMeal(string? mealName)
        => string.IsNullOrWhiteSpace(mealName) ? AllMealToken : mealName;

    private bool TryGetLiveSlot(string slotKey, out ReportSnapshotSlot slot)
    {
        if (_cache.TryGetValue(slotKey, out var raw)
            && raw is ReportSnapshotSlot found
            && found.ExpiresAt > _clock.GetUtcNow())
        {
            slot = found;
            return true;
        }

        slot = null!;
        return false;
    }

    private Lazy<Task<T>> GetOrCreateLazy<T>(string key, ReportSnapshotSlot slot, Func<Task<T>> factory)
    {
        if (_cache.TryGetValue(key, out var raw) && raw is Lazy<Task<T>> cached)
        {
            return cached;
        }

        lock (_gate)
        {
            if (_cache.TryGetValue(key, out raw) && raw is Lazy<Task<T>> existing)
            {
                return existing;
            }

            var lazy = new Lazy<Task<T>>(factory, LazyThreadSafetyMode.ExecutionAndPublication);
            _cache.Set(key, lazy, new MemoryCacheEntryOptions { AbsoluteExpiration = slot.ExpiresAt });
            return lazy;
        }
    }

    /// <summary>写库 / 响应时间统一秒级精度（AGENTS.md 双引擎约定）。</summary>
    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var offset = value.Offset;
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(offset);
    }

    /// <summary>把 <see cref="TimeProvider"/> 适配为 <see cref="MemoryCacheOptions"/> 的到期时钟。</summary>
    private sealed class TimeProviderSystemClock(TimeProvider clock) : ISystemClock
    {
        public DateTimeOffset UtcNow => clock.GetUtcNow();
    }
}
