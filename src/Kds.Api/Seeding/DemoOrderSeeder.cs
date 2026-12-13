namespace Kds.Api.Seeding;

using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// 演示订单种子（最小可协作的「有菜可划」前提）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么在 Api 而不在 Infrastructure</b>：Infrastructure 的 <see cref="SeedData"/> 只负责门店主数据
/// （门店配置 / 品项 / 档口 / 桌台 / 屏配置 / 账号），**没有订单行**；而 <c>ActiveItems</c> 的语义是
/// 「订单明细行」。本卡红线要求不改 Infrastructure，故演示订单在 Api 侧生成。
/// </para>
/// <para>
/// <b>幂等</b>：按 <c>PosOrderNo</c> 判存在（业务键），主键由 <see cref="SeedIdentifiers.Create"/> 稳定派生，
/// 连跑两次不产生重复订单。可用 <c>Kds:SeedDemoOrders=false</c> 关闭（生产接真 POS 时应关闭）。
/// </para>
/// </remarks>
internal static class DemoOrderSeeder
{
    /// <summary>演示订单号（幂等键）。</summary>
    private const string DemoOrderNo1 = "DEMO-KDS-0001";

    /// <summary>演示订单号（幂等键）。</summary>
    private const string DemoOrderNo2 = "DEMO-KDS-0002";

    /// <summary>默认工序流程（与品类种子一致）。</summary>
    private const string DefaultStagePath = "Prep,Cook,Expo";

    /// <summary>写入演示订单（已存在则跳过）。</summary>
    /// <param name="db">门店运行库上下文。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本次写入的明细行数（0 = 已存在或缺少主数据）。</returns>
    public static async Task<int> SeedAsync(KdsDbContext db, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);

        if (await db.OrderHeaders.AnyAsync(
                order => order.PosOrderNo == DemoOrderNo1 || order.PosOrderNo == DemoOrderNo2,
                cancellationToken).ConfigureAwait(false))
        {
            return 0;
        }

        var store = await db.StoreConfigs
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (store is null)
        {
            return 0;
        }

        var dishes = await db.DishItems
            .Where(item => !item.IsDeleted && item.IsEnabled)
            .OrderBy(item => item.SortOrder)
            .ThenBy(item => item.Uid)
            .Take(4)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var tables = await db.DiningTables
            .Where(table => !table.IsDeleted && table.IsEnabled)
            .OrderBy(table => table.SortOrder)
            .ThenBy(table => table.Uid)
            .Take(2)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (dishes.Count < 2 || tables.Count < 2)
        {
            // 主数据没就绪（种子未跑）：不硬造订单行
            return 0;
        }

        var writtenAt = TruncateToSeconds(now);
        var businessDate = BusinessDateOf(writtenAt, store.BusinessDayStartHour);
        var lines = 0;

        foreach (var (orderNo, table, dishIndex) in new[]
        {
            (DemoOrderNo1, tables[0], 0),
            (DemoOrderNo2, tables[1], 2),
        })
        {
            var orderId = SeedIdentifiers.Create("demo-order:" + orderNo);
            var orderCreateTime = writtenAt.AddMinutes(-8);

            db.OrderHeaders.Add(new OrderHeader
            {
                OrderId = orderId,
                StoreId = store.StoreId,
                PosOrderNo = orderNo,
                OrderType = OrderType.DineIn,
                GuestCount = 2,
                TableUids = table.Uid.ToString("D"),
                PosSource = "Demo",
                IsSharedTable = false,
                IsHeld = false,
                OrderCreateTime = orderCreateTime,
                ReceivedAt = orderCreateTime,
                BusinessDate = businessDate,
                Remark = "演示订单（Kds.Api 启动种子，Kds:SeedDemoOrders 可关闭）",
                OrderStatus = OrderStatus.Normal,
                Version = 1,
                CreatedAt = writtenAt,
                CreatedBy = "DemoOrderSeeder",
                UpdatedAt = writtenAt,
                UpdatedBy = "DemoOrderSeeder",
            });

            db.OrderTableRels.Add(new OrderTableRel
            {
                Uid = SeedIdentifiers.Create($"demo-order-table:{orderNo}:{table.TableCode}"),
                OrderId = orderId,
                TableId = table.Uid,
                TableCodeSnapshot = table.TableCode,
                SortOrderSnapshot = table.SortOrder,
                AreaNameSnapshot = table.AreaName,
                Status = "Active",
                OpenedAt = orderCreateTime,
                CreatedAt = writtenAt,
                CreatedBy = "DemoOrderSeeder",
                UpdatedAt = writtenAt,
                UpdatedBy = "DemoOrderSeeder",
            });

            for (var offset = 0; offset < 2; offset++)
            {
                var index = (dishIndex + offset) % dishes.Count;
                var dish = dishes[index];
                var lineNo = offset + 1;

                // 第一单两行都在「制作」（制作屏有菜可划），第二单第一行在「切配」（切配屏也有菜）
                var workflowStage = orderNo == DemoOrderNo2 && offset == 0 ? WorkflowStage.Prep : WorkflowStage.Cook;

                db.OrderDetails.Add(new OrderDetail
                {
                    DetailId = SeedIdentifiers.Create($"demo-detail:{orderNo}:{lineNo}"),
                    OrderId = orderId,
                    TableId = table.Uid,
                    LineNo = lineNo,
                    DishItemId = dish.Uid,
                    DishName = ResolveName(dish.ItemName),
                    Qty = offset == 0 ? 2m : 1m,
                    CompletedQty = 0m,
                    CancelledQty = 0m,
                    QtyStepSnapshot = dish.QtyStep > 0m ? dish.QtyStep : 1m,
                    Unit = dish.Unit ?? "份",
                    TableNo = table.TableCode,
                    TableSortOrder = table.SortOrder,
                    IsGift = false,
                    GiftQty = 0m,
                    IsRush = false,
                    IsRemind = false,
                    IsHold = false,
                    WorkflowStage = workflowStage,
                    StageStatus = StageStatus.Waiting,
                    StagePathSnapshot = DefaultStagePath,
                    StageBeginTime = orderCreateTime,
                    StatusUpdatedAt = writtenAt,
                    NotifyState = (int)NotifyState.Placed,
                    FirstFireAt = orderCreateTime,
                    LastFireAt = orderCreateTime,
                    TotalWaitBeginTime = orderCreateTime,
                    TotalTimeoutSeconds = dish.TotalTimeoutSeconds ?? store.DefaultTotalTimeoutSeconds,
                    TotalTimeoutSource = dish.TotalTimeoutSeconds is > 0
                        ? TimeoutSource.Item
                        : TimeoutSource.Store,
                    BusinessDate = businessDate,
                    Version = 1,
                    CreatedAt = writtenAt,
                    CreatedBy = "DemoOrderSeeder",
                    UpdatedAt = writtenAt,
                    UpdatedBy = "DemoOrderSeeder",
                });

                lines++;
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return lines;
    }

    /// <summary>LocalizedText JSON → 展示名（种子是 <c>{"zh-CN":"宫保鸡丁",...}</c>，取主语言即可）。</summary>
    private static string ResolveName(string localizedJson)
    {
        if (string.IsNullOrWhiteSpace(localizedJson) || !localizedJson.TrimStart().StartsWith('{'))
        {
            return localizedJson;
        }

        var name = Kds.Core.Engine.MergeBaseNameResolver.Resolve(localizedJson, "zh-CN");
        return string.IsNullOrEmpty(name) ? localizedJson : name;
    }

    private static DateOnly BusinessDateOf(DateTimeOffset at, int businessDayStartHour)
    {
        var local = at.LocalDateTime;
        var date = DateOnly.FromDateTime(local);
        return local.Hour < businessDayStartHour ? date.AddDays(-1) : date;
    }

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var offset = value.Offset;
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(offset);
    }
}
