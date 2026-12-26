namespace Kds.Printing.Tests;

using System.Text.Json;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Printing;
using Kds.Infrastructure.Seed;
using Kds.Printing.Queue;
using Kds.Printing.Snapshot;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// <c>IPrintTaskSink</c> 落库集成单测（设计 §9.1 / §9.2 / §9.3 / §7.2 / §6.4，真实 SQLite 临时库 + 真迁移 + 真种子）：
/// 幂等 INSERT（UX_PrintJob_Idempotency 命中静默跳过）、RenderMode 裁决落库、双语快照冻结落库、
/// 作废（Pending/Failed → Cancelled + SOURCE_REVOKED，Success 不动）、调用方写事务内原子回滚。
/// </summary>
public sealed class PrintTaskSinkTests : IAsyncLifetime
{
    private const string StoreId = "123";

    private static readonly Guid OrderA = Guid.Parse("55555555-5555-5555-5555-555555555511");
    private static readonly Guid OrderB = Guid.Parse("55555555-5555-5555-5555-555555555512");
    private static readonly Guid Detail1 = Guid.Parse("77777777-7777-7777-7777-777777777711");
    private static readonly Guid Detail2 = Guid.Parse("77777777-7777-7777-7777-777777777712");
    private static readonly Guid Detail3 = Guid.Parse("77777777-7777-7777-7777-777777777713");

    private static readonly DateTimeOffset Now = new(2026, 12, 26, 11, 14, 42, TimeSpan.FromHours(8));

    private string _directory = string.Empty;
    private string _connectionString = string.Empty;

    private Guid _stationId;
    private Guid _tableId;
    private string _tableCode = string.Empty;
    private Guid _templateId;
    private Guid _printerId;

    public async Task InitializeAsync()
    {
        _directory = Path.Combine(Path.GetTempPath(), "kds-print-sink-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        var databasePath = Path.Combine(_directory, "kds.db");
        _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString();

        await using var db = NewDb();
        await db.Database.MigrateAsync();
        await SeedData.SeedAsync(db, StoreId);

        var station = await db.Stations.FirstAsync(s => s.StationCode == "ST-HTC01");
        var table = await db.DiningTables.OrderBy(t => t.SortOrder).ThenBy(t => t.Uid).FirstAsync();
        var template = await db.PrintTemplates.FirstAsync(t => t.TemplateKind == "ItemSlip" && t.IsDefault && !t.IsDeleted);
        _stationId = station.Uid;
        _tableId = table.Uid;
        _tableCode = table.TableCode;
        _templateId = template.Uid;

        var printer = new PrinterConfig
        {
            Uid = Guid.NewGuid(),
            StoreId = StoreId,
            PrinterName = "热菜打印机",
            ConnectionType = "Network",
            PrinterHost = "127.0.0.1",
            PrinterPort = 9100,
            OwnerStationId = _stationId,
            PaperWidth = "Mm58",
            Encoding = "GB18030",
            RenderMode = "EscPos",
            IsEnabled = true,
            CreatedAt = Now,
            CreatedBy = "Test",
            UpdatedAt = Now,
            UpdatedBy = "Test",
        };
        db.PrinterConfigs.Add(printer);
        _printerId = printer.Uid;

        db.PrintRules.Add(new PrintRule
        {
            Uid = Guid.NewGuid(),
            StoreId = StoreId,
            StationId = _stationId,
            Stage = "Cook",
            Trigger = "OnStageComplete",
            TemplateId = _templateId,
            PrinterId = _printerId,
            Copies = 1,
            IsEnabled = true,
            CreatedAt = Now,
            CreatedBy = "Test",
            UpdatedAt = Now,
            UpdatedBy = "Test",
        });

        await db.SaveChangesAsync();

        db.OrderHeaders.Add(NewOrder(OrderA, "SINK-A"));
        db.OrderHeaders.Add(NewOrder(OrderB, "SINK-B"));
        db.OrderTableRels.Add(NewRel(OrderA));
        db.OrderTableRels.Add(NewRel(OrderB));
        db.OrderDetails.Add(NewDetail(Detail1, OrderA, lineNo: 1, qty: 2m, dishName: """{"zh-CN":"宫保鸡丁"}"""));
        db.OrderDetails.Add(NewDetail(Detail2, OrderA, lineNo: 2, qty: 1m, dishName: """{"zh-CN":"莴苣炒蛋"}"""));
        db.OrderDetails.Add(NewDetail(Detail3, OrderB, lineNo: 1, qty: 3m, dishName: """{"zh-CN":"鱼香肉丝"}"""));
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_directory))
                Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return Task.CompletedTask;
    }

    [Fact]
    public async Task Enqueue_inserts_one_pending_job_and_replay_is_idempotent()
    {
        var hint = Hint(Detail1, qty: 2m);

        await using (var db = NewDb())
            await Sink(db).EnqueueAsync([hint]);

        // 重放（同一划单请求重发 / 双击）：命中 UX_PrintJob_Idempotency → 静默跳过，不抛异常、不多出一行
        await using (var db = NewDb())
            await Sink(db).EnqueueAsync([hint]);

        await using var verify = NewDb();
        var job = Assert.Single(await verify.PrintJobs.ToListAsync());

        Assert.Equal($"IS:{Detail1:N}:Cook:OnStageComplete", job.IdempotencyKey);
        Assert.Equal(1, job.PrintIndex);
        Assert.Equal(PrintJobStatuses.Pending, job.Status);
        Assert.Equal(80, job.Priority);
        Assert.Equal(StoreId, job.StoreId);
        Assert.Equal(OrderA, job.OrderId);
        Assert.Equal(Detail1, job.DetailId);
        Assert.Equal(_stationId, job.StationId);
        Assert.Equal(Stage.Cook, job.Stage);
        Assert.Equal("OnStageComplete", job.Trigger);
        Assert.Equal(_printerId, job.PrinterId);
        Assert.Null(job.ExecutorTerminalId);                // MasterDirect：队列归属为空
        Assert.Equal(_templateId, job.TemplateId);
        Assert.Equal(1, job.TemplateVersion);
        Assert.Null(job.SourceJobId);
        Assert.Equal(_tableId, job.TableId);
        Assert.Equal("A 区 1 号桌", job.TableCodeSnapshot);   // 桌名显示优先级 TableName → TableCode（种子 ka001）
        Assert.Equal("宫保鸡丁", job.ItemNameSnapshot);
        Assert.Equal(Now, job.CreatedAt);

        var snapshot = ContentSnapshotJson.Deserialize(job.ContentSnapshot)!;
        Assert.Equal("ItemSlip", snapshot.TemplateKind);
        Assert.Equal(_templateId, snapshot.Template.Uid);
        var item = Assert.Single(snapshot.Items);
        Assert.Equal(Detail1, item.DetailId);
        Assert.Equal(2m, item.Qty);                         // 快照份数取触发当次 hint.Qty
        Assert.Equal("宫保鸡丁", item.DishName["zh-CN"]);
        Assert.Equal("kkn", snapshot.Meta.OperatorName);
        Assert.Equal(JsonValueKind.Object, snapshot.Template.BodyJson.ValueKind);
    }

    [Fact]
    public async Task Render_mode_decision_is_persisted_forced_by_font_then_printer_when_builtin()
    {
        // 反例（默认绑定 {} → zh-CN 默认 SimHei ≠ Builtin）：EscPos 打印机降级 Image / ForcedByFont 落库
        await using (var db = NewDb())
            await Sink(db).EnqueueAsync([Hint(Detail1)]);

        await using (var verify = NewDb())
        {
            var job = await verify.PrintJobs.SingleAsync(j => j.IdempotencyKey.StartsWith("IS:" + Detail1.ToString("N")));
            Assert.Equal("Image", job.RenderMode);
            Assert.Equal("ForcedByFont", job.RenderModeSource);
            var snapshot = ContentSnapshotJson.Deserialize(job.ContentSnapshot)!;
            Assert.Equal("Image", snapshot.RenderMode);
            Assert.Equal("ForcedByFont", snapshot.RenderModeSource);
            Assert.Equal("SimHei", snapshot.Fonts.Primary);
            Assert.Equal(["SimHei", "NotoSansSC", "NotoSansLatin"], snapshot.Fonts.PrimaryChain);
        }

        // 正例：模板显式绑 Builtin（{"*":"Builtin"}）+ Single + zh-CN → 原生 EscPos / Printer 落库
        await using (var db = NewDb())
        {
            var template = await db.PrintTemplates.FirstAsync(t => t.Uid == _templateId);
            template.FontBindingsJson = """{"*":"Builtin"}""";
            await db.SaveChangesAsync();

            await Sink(db).EnqueueAsync([Hint(Detail2)]);
        }

        await using (var verify = NewDb())
        {
            var job = await verify.PrintJobs.SingleAsync(j => j.IdempotencyKey.StartsWith("IS:" + Detail2.ToString("N")));
            Assert.Equal("EscPos", job.RenderMode);
            Assert.Equal("Printer", job.RenderModeSource);
            var snapshot = ContentSnapshotJson.Deserialize(job.ContentSnapshot)!;
            Assert.Equal("EscPos", snapshot.RenderMode);
            Assert.Equal("Builtin", snapshot.Fonts.Primary);
            Assert.Equal(["NotoSansSC", "NotoSansLatin"], snapshot.Fonts.PrimaryChain);   // Builtin 不进 Image 链
        }
    }

    [Fact]
    public async Task Dual_language_snapshot_freezes_both_languages_and_warns_when_secondary_missing()
    {
        await using (var db = NewDb())
        {
            var template = await db.PrintTemplates.FirstAsync(t => t.Uid == _templateId);
            template.LangMode = "Dual";
            var rule = await db.PrintRules.FirstAsync(r => r.TemplateId == _templateId);
            rule.PrimaryLang = null;
            rule.SecondaryLang = "en-US";
            await db.SaveChangesAsync();

            var detail = await db.OrderDetails.FirstAsync(d => d.DetailId == Detail1);
            detail.DishName = """{"zh-CN":"宫保鸡丁","en-US":"Kung Pao Chicken"}""";
            detail.Taste = """{"zh-CN":"微辣","en-US":"Mild"}""";
            await db.SaveChangesAsync();

            await Sink(db).EnqueueAsync([Hint(Detail1)]);
        }

        await using (var verify = NewDb())
        {
            // 正例：双语字段两语言值都冻结进持久化的 ContentSnapshot；副语言与主语言不同 → 不告警
            var job = await verify.PrintJobs.SingleAsync(j => j.IdempotencyKey.StartsWith("IS:" + Detail1.ToString("N")));
            Assert.Contains("\"en-US\":\"Kung Pao Chicken\"", job.ContentSnapshot, StringComparison.Ordinal);
            Assert.Contains("\"en-US\":\"Mild\"", job.ContentSnapshot, StringComparison.Ordinal);

            var snapshot = ContentSnapshotJson.Deserialize(job.ContentSnapshot)!;
            Assert.Equal("Dual", snapshot.Lang.Mode);
            Assert.Equal("zh-CN", snapshot.Lang.Primary);
            Assert.Equal("en-US", snapshot.Lang.Secondary);
            Assert.Equal("Arial", snapshot.Fonts.Secondary);
            Assert.Equal("Kung Pao Chicken", Assert.Single(snapshot.Items).DishName["en-US"]);
            Assert.DoesNotContain(snapshot.Warnings, w => w.StartsWith("SecondaryMissing:", StringComparison.Ordinal));

            // 双语落库后 EscPos 打印机必被拦成 Image；默认绑定 {} 走 SimHei → 裁决顺序字体优先（ForcedByFont 先于 ForcedByLang）
            Assert.Equal("Image", job.RenderMode);
            Assert.Equal("ForcedByFont", job.RenderModeSource);
        }

        // 反例：只有 zh-CN 译文（Detail2 无 en-US）→ 快照记一次 SecondaryMissing:en-US，不把空值写进副语言键
        await using (var db = NewDb())
            await Sink(db).EnqueueAsync([Hint(Detail2)]);

        await using (var verify = NewDb())
        {
            var job = await verify.PrintJobs.SingleAsync(j => j.IdempotencyKey.StartsWith("IS:" + Detail2.ToString("N")));
            var snapshot = ContentSnapshotJson.Deserialize(job.ContentSnapshot)!;
            Assert.Contains("SecondaryMissing:en-US", snapshot.Warnings);
            Assert.Equal(1, snapshot.Warnings.Count(w => w == "SecondaryMissing:en-US"));
            Assert.Single(Assert.Single(snapshot.Items).DishName);
        }
    }

    [Fact]
    public async Task Cancel_hint_cancels_pending_job_and_leaves_success_job_untouched()
    {
        // 两条明细各出一条任务；把 Detail2 的任务改成已 Success（已打印不动）
        await using (var db = NewDb())
            await Sink(db).EnqueueAsync([Hint(Detail1), Hint(Detail2)]);

        await using (var db = NewDb())
        {
            var printed = await db.PrintJobs.SingleAsync(j => j.DetailId == Detail2);
            printed.Status = PrintJobStatuses.Success;
            printed.CompletedAt = Now;
            await db.SaveChangesAsync();
        }

        // 撤销 / 退菜：Kind=Cancel → Pending/Failed 置 Cancelled + SOURCE_REVOKED
        await using (var db = NewDb())
        {
            await Sink(db).EnqueueAsync(
            [
                CancelHint(Detail1),
                CancelHint(Detail2),
            ]);
        }

        await using (var verify = NewDb())
        {
            var cancelled = await verify.PrintJobs.SingleAsync(j => j.DetailId == Detail1);
            Assert.Equal(PrintJobStatuses.Cancelled, cancelled.Status);
            Assert.Equal(PrintJobErrorCodes.SourceRevoked, cancelled.ErrorCode);
            Assert.Equal(Now, cancelled.UpdatedAt);

            var printed = await verify.PrintJobs.SingleAsync(j => j.DetailId == Detail2);
            Assert.Equal(PrintJobStatuses.Success, printed.Status);
            Assert.Null(printed.ErrorCode);
        }
    }

    [Fact]
    public async Task Enqueue_runs_inside_caller_write_transaction_and_rolls_back_with_it()
    {
        // 划单写事务内调用：Dapper 批量读挂同一事务 + EF INSERT 同事务 → 回滚后无 PrintJob 行
        await using (var db = NewDb())
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await Sink(db).EnqueueAsync([Hint(Detail1)]);
            Assert.Equal(1, await db.PrintJobs.CountAsync(j => j.DetailId == Detail1));   // 事务内可见
            await transaction.RollbackAsync();
        }

        await using (var verify = NewDb())
            Assert.Equal(0, await verify.PrintJobs.CountAsync());
    }

    [Fact]
    public async Task Batch_hints_spanning_two_orders_create_jobs_in_one_enqueue()
    {
        // 一次 EnqueueAsync（一次批量读）覆盖两张订单 → 内存分组各出一条任务
        await using (var db = NewDb())
            await Sink(db).EnqueueAsync([Hint(Detail1), Hint(Detail3)]);

        await using var verify = NewDb();
        var jobs = await verify.PrintJobs.OrderBy(j => j.IdempotencyKey).ToListAsync();
        Assert.Equal(2, jobs.Count);
        Assert.Contains(jobs, j => j.OrderId == OrderA && j.DetailId == Detail1);
        Assert.Contains(jobs, j => j.OrderId == OrderB && j.DetailId == Detail3);
        Assert.All(jobs, j => Assert.Equal(PrintJobStatuses.Pending, j.Status));

        // 幂等键带各自 OrderId/DetailId，互不冲突
        Assert.Contains($"IS:{Detail3:N}:Cook:OnStageComplete", jobs.Select(j => j.IdempotencyKey));
    }

    private PrintTaskSink Sink(KdsDbContext db)
        => new(db, PrintTestData.Factory(), new FixedTimeProvider(Now));

    private KdsDbContext NewDb()
        => new(new DbContextOptionsBuilder<KdsDbContext>().UseSqlite(_connectionString).Options);

    private OrderHeader NewOrder(Guid orderId, string posOrderNo) => new()
    {
        OrderId = orderId,
        StoreId = StoreId,
        PosOrderNo = posOrderNo,
        OrderType = OrderType.DineIn,
        OrderCreateTime = Now.AddMinutes(-5),
        ReceivedAt = Now.AddMinutes(-5),
        BusinessDate = new DateOnly(2026, 12, 26),
        OrderStatus = OrderStatus.Normal,
        Version = 1,
        CreatedAt = Now,
        CreatedBy = "Test",
        UpdatedAt = Now,
        UpdatedBy = "Test",
    };

    private OrderTableRel NewRel(Guid orderId) => new()
    {
        Uid = Guid.NewGuid(),
        OrderId = orderId,
        TableId = _tableId,
        TableCodeSnapshot = _tableCode,
        SortOrderSnapshot = 0,
        Status = "Active",
        OpenedAt = Now.AddMinutes(-5),
        CreatedAt = Now,
        CreatedBy = "Test",
        UpdatedAt = Now,
        UpdatedBy = "Test",
    };

    private OrderDetail NewDetail(Guid detailId, Guid orderId, int lineNo, decimal qty, string dishName) => new()
    {
        DetailId = detailId,
        OrderId = orderId,
        TableId = _tableId,
        LineNo = lineNo,
        DishName = dishName,
        Qty = qty,
        CompletedQty = 0m,
        CancelledQty = 0m,
        QtyStepSnapshot = 1m,
        Unit = "份",
        TableNo = _tableCode,
        TableSortOrder = 0,
        WorkflowStage = WorkflowStage.Cook,
        StageStatus = StageStatus.Waiting,
        StagePathSnapshot = "Prep,Cook,Expo",
        StatusUpdatedAt = Now,
        TotalWaitBeginTime = Now.AddMinutes(-5),
        TotalTimeoutSeconds = 1200,
        TotalTimeoutSource = TimeoutSource.Store,
        BusinessDate = new DateOnly(2026, 12, 26),
        Version = 0,
        CreatedAt = Now,
        CreatedBy = "Test",
        UpdatedAt = Now,
        UpdatedBy = "Test",
    };

    private PrintTaskHint Hint(Guid detailId, decimal qty = 1m) => new()
    {
        Kind = PrintHintKind.Print,
        OrderId = detailId == Detail3 ? OrderB : OrderA,
        DetailId = detailId,
        StationId = _stationId,
        MatchedStationIds = [],
        Stage = "Cook",
        Trigger = "OnStageComplete",
        Qty = qty,
        OperatorName = "kkn",
        OccurredAt = Now,
    };

    private static PrintTaskHint CancelHint(Guid detailId) => new()
    {
        Kind = PrintHintKind.Cancel,
        OrderId = detailId == Detail3 ? OrderB : OrderA,
        DetailId = detailId,
        Stage = "Cook",
        Trigger = "OnStageComplete",
        OccurredAt = Now,
    };

    /// <summary>固定时钟（Master 本地时区 +08:00）。</summary>
    private sealed class FixedTimeProvider : TimeProvider
    {
        private static readonly TimeZoneInfo Zone =
            TimeZoneInfo.CreateCustomTimeZone("Test+08", TimeSpan.FromHours(8), "Test+08", "Test+08");

        private readonly DateTimeOffset _now;

        public FixedTimeProvider(DateTimeOffset now) => _now = now;

        public override TimeZoneInfo LocalTimeZone => Zone;

        public override DateTimeOffset GetUtcNow() => _now.ToUniversalTime();
    }
}
