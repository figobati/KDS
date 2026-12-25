namespace Kds.Api.Tests;

using Kds.Core.Ports;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Printing;
using Kds.Printing.Queue;
using Kds.Printing.Snapshot;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 打印入队侧真宿主装配 + 落库冒烟（设计 §9.1 / §9.2）：<c>AddKdsPrinting</c> 注册的 <c>IPrintTaskSink</c>
/// 能在真宿主（真 Kestrel + 真 SQLite 迁移 + 真种子）里解析，并把一条划单 hint 幂等地落成 <c>PrintJob</c> 行。
/// </summary>
public sealed class PrintTaskSinkWiringTests
{
    [Fact]
    public async Task Host_registers_print_task_sink_and_enqueues_idempotently()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        // 注册口径：IPrintTaskSink scoped（与划单同一个 scoped KdsDbContext）；工厂/快照裁剪单例
        IPrintTaskSink scopedSink;
        using (var scope = host.Services.CreateScope())
        {
            scopedSink = scope.ServiceProvider.GetRequiredService<IPrintTaskSink>();
            Assert.IsType<PrintTaskSink>(scopedSink);
            Assert.Same(scopedSink, scope.ServiceProvider.GetRequiredService<IPrintTaskSink>());
            Assert.Same(scope.ServiceProvider.GetRequiredService<PrintJobFactory>(), host.Services.GetRequiredService<PrintJobFactory>());
            Assert.Same(scope.ServiceProvider.GetRequiredService<PrintSnapshotBuilder>(), host.Services.GetRequiredService<PrintSnapshotBuilder>());
        }

        using (var otherScope = host.Services.CreateScope())
            Assert.NotSame(scopedSink, otherScope.ServiceProvider.GetRequiredService<IPrintTaskSink>());   // scoped：换 scope 换实例

        // 准备打印配置（种子已有门店/档口/桌台/3 个默认模板 + 演示订单）
        Guid stationId;
        Guid templateId;
        Guid printerId;
        Guid orderId;
        Guid detailId;
        string storeId;

        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.OrderBy(c => c.Uid).FirstAsync();
            storeId = store.StoreId;

            var station = await db.Stations.FirstAsync(s => s.StoreId == storeId && s.StationCode == "ST-HTC01");
            var template = await db.PrintTemplates.FirstAsync(t =>
                t.StoreId == storeId && t.TemplateKind == "ItemSlip" && t.IsDefault && !t.IsDeleted);
            stationId = station.Uid;
            templateId = template.Uid;

            var now = new DateTimeOffset(2026, 12, 26, 11, 14, 42, TimeSpan.FromHours(8));
            var printer = new PrinterConfig
            {
                Uid = Guid.NewGuid(),
                StoreId = storeId,
                PrinterName = "热菜打印机",
                ConnectionType = "Network",
                PrinterHost = "127.0.0.1",
                PrinterPort = 9100,
                OwnerStationId = stationId,
                PaperWidth = "Mm58",
                Encoding = "GB18030",
                RenderMode = "Image",
                IsEnabled = true,
                CreatedAt = now,
                CreatedBy = "Tests",
                UpdatedAt = now,
                UpdatedBy = "Tests",
            };
            printerId = printer.Uid;
            db.PrinterConfigs.Add(printer);
            db.PrintRules.Add(new PrintRule
            {
                Uid = Guid.NewGuid(),
                StoreId = storeId,
                StationId = stationId,
                Stage = "Cook",
                Trigger = "OnStageComplete",
                TemplateId = templateId,
                PrinterId = printerId,
                Copies = 1,
                IsEnabled = true,
                CreatedAt = now,
                CreatedBy = "Tests",
                UpdatedAt = now,
                UpdatedBy = "Tests",
            });
            await db.SaveChangesAsync();

            var order = await db.OrderHeaders.FirstAsync(o => o.PosOrderNo == "DEMO-KDS-0001");
            var detail = await db.OrderDetails.Where(d => d.OrderId == order.OrderId).OrderBy(d => d.LineNo).FirstAsync();
            orderId = order.OrderId;
            detailId = detail.DetailId;
        }

        var hint = new PrintTaskHint
        {
            Kind = PrintHintKind.Print,
            OrderId = orderId,
            DetailId = detailId,
            StationId = stationId,
            Stage = "Cook",
            Trigger = "OnStageComplete",
            Qty = 2m,
            OperatorName = "张师傅",
            OccurredAt = new DateTimeOffset(2026, 12, 26, 11, 14, 42, TimeSpan.FromHours(8)),
        };

        // 第一次入队 + 重放（双击/重发）→ 幂等索引兜底只落 1 条
        for (var i = 0; i < 2; i++)
        {
            using var scope = host.Services.CreateScope();
            var sink = scope.ServiceProvider.GetRequiredService<IPrintTaskSink>();
            await sink.EnqueueAsync([hint]);
        }

        await using (var verify = host.CreateDbContext())
        {
            var job = Assert.Single(await verify.PrintJobs.Where(j => j.DetailId == detailId).ToListAsync());
            Assert.Equal($"IS:{detailId:N}:Cook:OnStageComplete", job.IdempotencyKey);
            Assert.Equal(1, job.PrintIndex);
            Assert.Equal(PrintJobStatuses.Pending, job.Status);
            Assert.Equal(printerId, job.PrinterId);
            Assert.Equal(templateId, job.TemplateId);
            Assert.Equal("Image", job.RenderMode);
            Assert.Equal("Printer", job.RenderModeSource);

            var snapshot = ContentSnapshotJson.Deserialize(job.ContentSnapshot)!;
            Assert.Equal("ItemSlip", snapshot.TemplateKind);
            Assert.Equal(detailId, Assert.Single(snapshot.Items).DetailId);
            Assert.Equal("张师傅", snapshot.Meta.OperatorName);
        }

        // 撤销划单（Kind=Cancel）→ Pending 任务就地作废
        using (var scope = host.Services.CreateScope())
        {
            var sink = scope.ServiceProvider.GetRequiredService<IPrintTaskSink>();
            await sink.EnqueueAsync(
            [
                new PrintTaskHint
                {
                    Kind = PrintHintKind.Cancel,
                    OrderId = orderId,
                    DetailId = detailId,
                    Stage = "Cook",
                    Trigger = "OnStageComplete",
                    OccurredAt = new DateTimeOffset(2026, 12, 26, 11, 15, 0, TimeSpan.FromHours(8)),
                },
            ]);
        }

        await using (var verify = host.CreateDbContext())
        {
            var job = await verify.PrintJobs.SingleAsync(j => j.DetailId == detailId);
            Assert.Equal(PrintJobStatuses.Cancelled, job.Status);
            Assert.Equal(PrintJobErrorCodes.SourceRevoked, job.ErrorCode);
        }
    }
}
