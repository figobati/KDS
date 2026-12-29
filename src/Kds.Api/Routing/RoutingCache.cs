namespace Kds.Api.Routing;

using System.Diagnostics;
using Kds.Api.Snapshot;
using Kds.Core.Routing;
using Microsoft.Extensions.DependencyInjection;

/// <summary>路由快照的规模计数（设计 §3.5 / §3.7 <c>Scale</c>）。</summary>
/// <param name="Items">参与扫描的品项数（截断后）。</param>
/// <param name="Stations">参与扫描的档口数（截断后）。</param>
/// <param name="Screens">参与扫描的屏幕数（截断后）。</param>
/// <param name="Tables">参与扫描的桌台数（截断后）。</param>
/// <param name="Panes">参与扫描的屏内分区数。</param>
/// <param name="Truncated">是否有维度超限被截断。</param>
public sealed record RoutingScaleInfo(int Items, int Stations, int Screens, int Tables, int Panes, bool Truncated);

/// <summary>
/// 路由快照（设计 §3.5 缓存对象）：输入模型 + 已编译上下文 + 自检结果（按 Code 的实例列表），
/// 供 <c>Routing/SelfCheck</c> 与统一健康检查读（查询路径 **0 查库**）。
/// </summary>
/// <param name="ConfigRevision">构建时对应的 <see cref="MasterSnapshot.ConfigRevision"/>。</param>
/// <param name="BuiltAt">构建时刻（本地时间，秒级）。</param>
/// <param name="BuildDurationMs">构建耗时（毫秒；含 2 条批量读 + 编译 + 自检计算）。</param>
/// <param name="Model">路由输入模型（唯一组装点 <see cref="RoutingSnapshotBuilder"/> 产出）。</param>
/// <param name="Context">已编译上下文（<see cref="RouteResolver.Compile"/>；追溯 / 矩阵 / 自检复用，避免重复编译）。</param>
/// <param name="Findings">自检问题实例（<see cref="RouteResolver.EvaluateSelfCheck(RouteContext?)"/>；一条 = 一个实例，按 §3.3 表 1..10 顺序；超规模上限时末尾含 <c>ROUTING_SCALE_EXCEEDED</c>）。</param>
/// <param name="Scale">规模计数。</param>
/// <param name="DishTypeSortOrder">品类 <c>DishType.Uid</c> → <c>DishType.SortOrder</c>（矩阵默认排序「品类」键用，§5.2；缺省空表）。</param>
public sealed record RoutingSnapshot(
    long ConfigRevision,
    DateTimeOffset BuiltAt,
    long BuildDurationMs,
    RouteModel Model,
    RouteContext Context,
    IReadOnlyList<RoutingFinding> Findings,
    RoutingScaleInfo Scale,
    IReadOnlyDictionary<Guid, int> DishTypeSortOrder);

/// <summary>
/// 路由快照缓存（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §3.5 / §3.6）：
/// 按 <see cref="MasterSnapshot.ConfigRevision"/> 懒重建 + 单飞；不查 <c>OrderDetail</c> / <c>OrderHeader</c> / <c>PrintJob</c>。
/// </summary>
/// <remarks>
/// <para>
/// 失效：<c>MasterSnapshot.ConfigRevision</c> 只在 <c>Load</c>（整体替换投影）时 +1，行级订单变更（<c>UpdateLine</c>）
/// 不推进它 → 订单高峰不会刷爆缓存。首次访问即建（不在启动期阻塞）。
/// </para>
/// <para>
/// 单飞：<see cref="SemaphoreSlim"/> 串行重建，并发请求排队后直接复用已建好的同一份 <see cref="RoutingSnapshot"/>。
/// 重建在自建 DI scope 内取 <see cref="RoutingSnapshotBuilder"/>（scoped 的 <c>KdsDbContext</c>），不持有请求级 DbContext。
/// </para>
/// </remarks>
public sealed class RoutingCache
{
    /// <summary>规模超限告警码（§3.5：超限截断扫描时追加，Warn；不属于 §3.3 十项，由 Api 层合成）。</summary>
    public const string ScaleExceededCode = "ROUTING_SCALE_EXCEEDED";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly MasterSnapshot _master;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private volatile RoutingSnapshot? _current;
    private int _buildCount;

    /// <summary>构造单例缓存。</summary>
    /// <param name="scopeFactory">DI scope 工厂（重建时取 scoped 的 <see cref="RoutingSnapshotBuilder"/>）。</param>
    /// <param name="master">Master 内存投影（<c>ConfigRevision</c> 失效判据 + 路由数据源）。</param>
    /// <param name="clock">Master 时钟（<c>BuiltAt</c> 用）。</param>
    public RoutingCache(IServiceScopeFactory scopeFactory, MasterSnapshot master, TimeProvider clock)
    {
        _scopeFactory = scopeFactory;
        _master = master;
        _clock = clock;
    }

    /// <summary>当前已建快照（未建过为 <see langword="null"/>；只读，测试 / 诊断用）。</summary>
    public RoutingSnapshot? Current => _current;

    /// <summary>累计重建次数（测试断言「缓存命中 0 重建 / 0 查库」用）。</summary>
    public int BuildCount => Volatile.Read(ref _buildCount);

    /// <summary>
    /// 取当前路由快照：<see cref="MasterSnapshot.ConfigRevision"/> 未变 → 直接返回缓存（0 查库）；
    /// 变了（或首次访问）→ 单飞重建。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>不可变路由快照（并发请求共享同一实例）。</returns>
    public async Task<RoutingSnapshot> GetAsync(CancellationToken cancellationToken = default)
    {
        var revision = _master.ConfigRevision;
        var current = _current;
        if (current is not null && current.ConfigRevision == revision)
        {
            return current;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            revision = _master.ConfigRevision;
            current = _current;
            if (current is not null && current.ConfigRevision == revision)
            {
                return current;
            }

            var watch = Stopwatch.StartNew();
            using var scope = _scopeFactory.CreateScope();
            var builder = scope.ServiceProvider.GetRequiredService<RoutingSnapshotBuilder>();
            var build = await builder.BuildAsync(cancellationToken).ConfigureAwait(false);

            var context = RouteResolver.Compile(build.Model);
            var findings = new List<RoutingFinding>(RouteResolver.EvaluateSelfCheck(context));
            if (build.Truncated)
            {
                findings.Add(new RoutingFinding(
                    ScaleExceededCode,
                    RoutingLevels.Warn,
                    new RoutingImpact(),
                    string.Empty,
                    []));
            }

            watch.Stop();
            var snapshot = new RoutingSnapshot(
                revision,
                TruncateToSeconds(_clock.GetLocalNow()),
                watch.ElapsedMilliseconds,
                build.Model,
                context,
                findings,
                new RoutingScaleInfo(
                    build.Model.Items.Count,
                    build.Model.Stations.Count,
                    build.Model.Screens.Count,
                    build.Model.Tables.Count,
                    build.PaneCount,
                    build.Truncated),
                build.DishTypeSortOrder);

            _current = snapshot;
            Interlocked.Increment(ref _buildCount);
            return snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(value.Offset);
    }
}
