namespace Kds.Api.Reporting;

using Kds.Core.Domain.Enums;
using Kds.Core.Engine;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// 报表 L3 聚合落库（设计 <c>docs/Design/reporting.md</c> §4.1 / §4.3 / §4.4）。
/// </summary>
/// <remarks>
/// <para>
/// <b>取数</b>（<see cref="LoadInputAsync"/>）：固定条数只读查询（4 条业务查询 + 门店配置 + 档口/品项名称字典），
/// 全部走索引，**禁 N+1**；订单 / 档口名称等一次取全量后在内存组装。
/// </para>
/// <para>
/// <b>落库</b>（<see cref="AggregateAsync(DateOnly, DateTimeOffset, CancellationToken)"/>）：同一事务内
/// ① <c>DailyStoreStat</c> 有则覆盖业务字段 + <c>CreatedAt</c> + <c>CalcVersion</c>（保留 <c>Uid</c> / <c>HqUploadedAt</c>），
/// 无则插入（<c>Uid = Guid.NewGuid()</c>）；② <c>ExecuteDeleteAsync(DailyDimStat WHERE StoreId AND StatDate)</c>；
/// ③ <c>AddRange</c> 新 dim 行（逐行 <c>Uid = Guid.NewGuid()</c>）；④ <c>SaveChangesAsync</c> + <c>Commit</c>。
/// 同一营业日连跑 N 次结果逐字段相等（幂等），失败整事务回滚。
/// </para>
/// <para>
/// 并发：进程内 <see cref="SemaphoreSlim"/> 串行（<c>Kds.Api</c> 单宿主，不引入 DB 锁表）；跨 scoped 实例互斥，故为 static。
/// </para>
/// </remarks>
/// <param name="db">库上下文（scoped）。</param>
/// <param name="clock">Master 时钟。</param>
public sealed class ReportAggregator(KdsDbContext db, TimeProvider clock)
{
    /// <summary>阶段日志「完成」退出原因（与 <c>LineCommandService</c> 同口径）。</summary>
    private const string StageExitReasonComplete = "StageComplete";

    /// <summary>进程内聚合串行锁（design §4.3：static，进程内；跨进程由 Master 单宿主保证）。</summary>
    private static readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>按当前时钟取数（<c>BuiltAt = TruncateToSeconds(now)</c>）。</summary>
    /// <param name="date">营业日。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>当日聚合输入。</returns>
    public Task<ReportDayInput> LoadInputAsync(DateOnly date, CancellationToken cancellationToken = default)
        => LoadInputCoreAsync(date, TruncateToSeconds(clock.GetLocalNow()), cancellationToken);

    /// <summary>聚合某营业日并覆盖写 L3（<c>BuiltAt</c> 取当前时钟）。</summary>
    /// <param name="date">营业日。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本次产出的 L3 行（<c>Uid</c> 已填）。</returns>
    public Task<ReportDayStat> AggregateAsync(DateOnly date, CancellationToken cancellationToken = default)
        => AggregateAsync(date, clock.GetLocalNow(), cancellationToken);

    /// <summary>聚合某营业日并覆盖写 L3（指定重算时刻，测试 / Hosted 传确定性 <c>now</c>）。</summary>
    /// <param name="date">营业日。</param>
    /// <param name="builtAt">本次重算时刻（写入 <c>CreatedAt</c>，按秒截断）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本次产出的 L3 行（<c>Uid</c> 已填）。</returns>
    public async Task<ReportDayStat> AggregateAsync(
        DateOnly date,
        DateTimeOffset builtAt,
        CancellationToken cancellationToken = default)
    {
        var effectiveBuiltAt = TruncateToSeconds(builtAt);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var input = await LoadInputCoreAsync(date, effectiveBuiltAt, cancellationToken).ConfigureAwait(false);
            var built = ReportStatBuilder.Build(input);
            var storeStat = built.StoreStat;

            await using var transaction = await db.Database
                .BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);

            // ① DailyStoreStat：有则覆盖业务字段（保留 Uid / HqUploadedAt），无则插入。
            var existing = await db.DailyStoreStats
                .FirstOrDefaultAsync(
                    row => row.StoreId == storeStat.StoreId && row.StatDate == date,
                    cancellationToken)
                .ConfigureAwait(false);
            if (existing is null)
            {
                storeStat.Uid = Guid.NewGuid();
                storeStat.HqUploadedAt = null;
                db.DailyStoreStats.Add(storeStat);
            }
            else
            {
                CopyStoreBusinessFields(storeStat, existing);
                existing.CreatedAt = storeStat.CreatedAt;
                existing.CalcVersion = storeStat.CalcVersion;
                storeStat.Uid = existing.Uid;
                storeStat.HqUploadedAt = existing.HqUploadedAt;
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            // ② 删除该日旧维度行（全量重算，无残值）。
            await db.DailyDimStats
                .Where(row => row.StoreId == storeStat.StoreId && row.StatDate == date)
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);

            // ③ 插入新维度行（逐行新 Uid）。
            var dimStats = built.DimStats;
            foreach (var dim in dimStats)
            {
                dim.Uid = Guid.NewGuid();
                dim.HqUploadedAt = null;
            }

            db.DailyDimStats.AddRange(dimStats);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            // ④ 提交（异常由调用方感知，未提交即整事务回滚）。
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            return built;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 取一天的聚合输入（固定条数查询，禁 N+1）：门店配置 → 订单头 → 明细 → 阶段日志 → 区域 → 名称字典。
    /// </summary>
    private async Task<ReportDayInput> LoadInputCoreAsync(
        DateOnly date,
        DateTimeOffset builtAt,
        CancellationToken cancellationToken)
    {
        // 门店配置（单行小表）：StoreId。
        var storeConfig = await db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        var storeId = storeConfig?.StoreId ?? string.Empty;
        var mainLang = storeConfig?.MainLang ?? "zh-CN";

        // ② OrderHeader（走 IX_OrderHeader_BusinessDate）：订单事实 + 订单类型 / 下单本地小时。
        var orderRows = await db.OrderHeaders
            .AsNoTracking()
            .Where(header => !header.IsDeleted && header.BusinessDate == date)
            .Select(header => new
            {
                header.OrderId,
                header.OrderType,
                header.GuestCount,
                header.OrderCreateTime,
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var orders = new List<ReportOrderFact>(orderRows.Count);
        var orderInfo = new Dictionary<Guid, (OrderType OrderType, int LocalHour)>(orderRows.Count);
        foreach (var header in orderRows)
        {
            orders.Add(new ReportOrderFact(header.OrderId, header.OrderType, header.GuestCount));
            // 本地小时按订单头 OrderCreateTime 换算（明细不带该列）；缺失/孤儿明细按 0 点桶。
            orderInfo[header.OrderId] = (header.OrderType, header.OrderCreateTime.ToLocalTime().Hour);
        }

        // ① OrderDetail（走 IX_OrderDetail_Biz）：明细事实投影（R）。
        var detailRows = await db.OrderDetails
            .AsNoTracking()
            .Where(detail => !detail.IsDeleted && detail.BusinessDate == date)
            .Select(detail => new
            {
                detail.DetailId,
                detail.OrderId,
                detail.TableId,
                detail.DishItemId,
                detail.DishName,
                detail.Qty,
                detail.CancelledQty,
                detail.GiftQty,
                detail.IsGift,
                detail.UnitPrice,
                detail.Amount,
                detail.RemindCount,
                detail.IsRemind,
                detail.VoidQty,
                HasProduced = detail.ProducedAt != null,
                detail.ProducedSeconds,
                detail.IsTimeout,
                detail.WorkflowStage,
                detail.SkippedStages,
                detail.MealPeriod,
                detail.IsCrossDay,
                detail.ClosedReason,
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var details = new List<ReportDetailFact>(detailRows.Count);
        foreach (var row in detailRows)
        {
            var orderType = OrderType.DineIn;
            var localHour = 0;
            if (orderInfo.TryGetValue(row.OrderId, out var info))
            {
                orderType = info.OrderType;
                localHour = info.LocalHour;
            }

            details.Add(new ReportDetailFact(
                row.DetailId,
                row.OrderId,
                row.TableId,
                row.DishItemId,
                row.DishName,
                row.Qty,
                row.CancelledQty,
                row.GiftQty,
                row.IsGift,
                row.UnitPrice,
                row.Amount,
                row.RemindCount,
                row.IsRemind,
                row.VoidQty,
                row.HasProduced,
                row.ProducedSeconds,
                row.IsTimeout,
                row.WorkflowStage,
                row.SkippedStages,
                row.MealPeriod,
                orderType,
                localHour,
                row.IsCrossDay,
                row.ClosedReason));
        }

        // ③ OrderDetailStageLog（走 IX_StageLog_Biz_Stage）：仅 StageComplete 且未回退（S）。
        var stageRows = await db.OrderDetailStageLogs
            .AsNoTracking()
            .Where(log => log.BusinessDate == date
                && log.ExitReason == StageExitReasonComplete
                && !log.IsReverted)
            .Select(log => new { log.DetailId, log.StationId, log.Stage })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var stageLogs = new List<ReportStageFact>(stageRows.Count);
        foreach (var log in stageRows)
        {
            stageLogs.Add(new ReportStageFact(log.DetailId, log.StationId, log.Stage.ToString()));
        }

        // ④ OrderTableRel（走 IX_OrderTableRel_Order）：按 (OrderId, TableId) → AreaNameSnapshot。
        var orderIds = orderRows.Select(header => header.OrderId).ToList();
        var areaNames = new Dictionary<(Guid OrderId, Guid TableId), string?>();
        if (orderIds.Count > 0)
        {
            var relRows = await db.OrderTableRels
                .AsNoTracking()
                .Where(rel => orderIds.Contains(rel.OrderId))
                .OrderBy(rel => rel.Uid)
                .Select(rel => new { rel.OrderId, rel.TableId, rel.AreaNameSnapshot })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var rel in relRows)
            {
                areaNames[(rel.OrderId, rel.TableId)] = rel.AreaNameSnapshot;
            }
        }

        // 名称字典：Station 全表小表（含已停用 / 已删，历史也要有名字）。
        var stationRows = await db.Stations
            .AsNoTracking()
            .Select(station => new { station.Uid, station.Name })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var stationNames = new Dictionary<Guid, string>(stationRows.Count);
        foreach (var station in stationRows)
        {
            // LocalizedText JSON → 展示名（主语言优先，与 SnapshotLoader 同口径）
            stationNames[station.Uid] = ResolveName(station.Name, mainLang);
        }

        // 名称字典：DishItem 按需 Contains（含已删，历史快照名仍可取）。
        var dishIds = detailRows
            .Where(row => row.DishItemId is { } dishItemId && dishItemId != Guid.Empty)
            .Select(row => row.DishItemId!.Value)
            .Distinct()
            .ToList();
        var dishNames = new Dictionary<Guid, string>();
        if (dishIds.Count > 0)
        {
            var dishRows = await db.DishItems
                .AsNoTracking()
                .Where(dish => dishIds.Contains(dish.Uid))
                .Select(dish => new { dish.Uid, dish.ItemName })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            foreach (var dish in dishRows)
            {
                dishNames[dish.Uid] = ResolveName(dish.ItemName, mainLang);
            }
        }

        return new ReportDayInput(
            storeId,
            date,
            builtAt,
            details,
            orders,
            stageLogs,
            stationNames,
            dishNames,
            areaNames);
    }

    /// <summary>覆盖 store 行业务字段（除 <c>Uid</c> / <c>HqUploadedAt</c> 外逐字段拷贝）。</summary>
    private static void CopyStoreBusinessFields(DailyStoreStat source, DailyStoreStat target)
    {
        target.StoreId = source.StoreId;
        target.StatDate = source.StatDate;
        target.OrderCount = source.OrderCount;
        target.DetailCount = source.DetailCount;
        target.TotalQty = source.TotalQty;
        target.OutputQty = source.OutputQty;
        target.CancelledCount = source.CancelledCount;
        target.CancelledQty = source.CancelledQty;
        target.CancelledAmount = source.CancelledAmount;
        target.CancelledAmountCount = source.CancelledAmountCount;
        target.DoneCount = source.DoneCount;
        target.RemindCount = source.RemindCount;
        target.RemindQty = source.RemindQty;
        target.GiftCount = source.GiftCount;
        target.GiftQty = source.GiftQty;
        target.GuestCount = source.GuestCount;
        target.TableCount = source.TableCount;
        target.AvgElapsedSeconds = source.AvgElapsedSeconds;
        target.SumElapsedSeconds = source.SumElapsedSeconds;
        target.ElapsedCount = source.ElapsedCount;
        target.P50ElapsedSeconds = source.P50ElapsedSeconds;
        target.P90ElapsedSeconds = source.P90ElapsedSeconds;
        target.MaxElapsedSeconds = source.MaxElapsedSeconds;
        target.ElapsedBuckets = source.ElapsedBuckets;
        target.TimeoutCount = source.TimeoutCount;
        target.TimeoutQty = source.TimeoutQty;
        target.TimeoutRate = source.TimeoutRate;
        target.SumWaitBeforeBumpSeconds = source.SumWaitBeforeBumpSeconds;
        target.SkipDoneCount = source.SkipDoneCount;
        target.VoidCount = source.VoidCount;
        target.VoidQty = source.VoidQty;
        target.VoidAmount = source.VoidAmount;
        target.VoidAmountCount = source.VoidAmountCount;
        target.UndoCount = source.UndoCount;
        target.UndoRate = source.UndoRate;
        target.CrossDayOpenCount = source.CrossDayOpenCount;
        target.CrossDayClosedCount = source.CrossDayClosedCount;
        target.CreatedAt = source.CreatedAt;
        target.CalcVersion = source.CalcVersion;
    }

    /// <summary>LocalizedText JSON → 展示名（主语言优先；解析不出时回落原串，不抛异常）。</summary>
    private static string ResolveName(string? localizedJson, string? mainLang)
    {
        if (string.IsNullOrWhiteSpace(localizedJson))
        {
            return string.Empty;
        }

        if (localizedJson.TrimStart().StartsWith('{'))
        {
            var name = MergeBaseNameResolver.Resolve(localizedJson, mainLang);
            return string.IsNullOrEmpty(name) ? localizedJson : name;
        }

        return localizedJson;
    }

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var offset = value.Offset;
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(offset);
    }
}
