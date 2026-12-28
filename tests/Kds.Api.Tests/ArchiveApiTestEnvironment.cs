namespace Kds.Api.Tests;

using Kds.Core.Domain.Enums;
using Kds.Core.Ports;
using Kds.Infrastructure.Archive;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// 归档 MOVE / Phase B 测试隔离环境：进程级缓存一份「迁移 + 种子」模板库，每用例拷贝独立副本 + 独立卷根（AGENTS.md：测试隔离，禁连真实库）。
/// 卷根与 <c>ArchivePaths.Resolve</c> 口径一致 = <c>{主库目录}/archive</c>。
/// </summary>
internal sealed class ArchiveApiTestEnvironment : IAsyncDisposable
{
    public const string StoreIdFallback = "123";

    private static readonly Lazy<string> TemplatePath = new(CreateTemplate, LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly string _rootDirectory;

    private ArchiveApiTestEnvironment(string rootDirectory)
    {
        _rootDirectory = rootDirectory;
        DatabasePath = Path.Combine(rootDirectory, "kds.db");
        ArchiveRootPath = Path.Combine(rootDirectory, "archive");
    }

    public string DatabasePath { get; }

    public string ArchiveRootPath { get; }

    public string MainConnectionString => new SqliteConnectionStringBuilder { DataSource = DatabasePath, Pooling = false }.ToString();

    public static ArchiveApiTestEnvironment Create()
    {
        var root = Path.Combine(Path.GetTempPath(), "kds-archive-api-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var environment = new ArchiveApiTestEnvironment(root);
        File.Copy(TemplatePath.Value, environment.DatabasePath);
        return environment;
    }

    public KdsDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<KdsDbContext>()
            .UseSqlite(MainConnectionString)
            .Options;
        return new KdsDbContext(options);
    }

    public SqliteArchiveStore CreateStore(bool vacuumOnSeal = false)
        => new(ArchiveRootPath, MainConnectionString, vacuumOnSeal, "tests");

    public string ArchiveFilePath(string volumeMonth)
        => ArchiveVolumeLayout.AbsoluteFilePath(ArchiveRootPath, volumeMonth);

    public async Task<string> GetStoreIdAsync()
    {
        await using var db = CreateContext();
        return await db.StoreConfigs.AsNoTracking().Select(config => config.StoreId).FirstAsync();
    }

    public async Task ConfigureStoreAsync(
        bool archiveEnabled = true,
        int orderRetentionDays = ArchiveMoveDefaults.OrderRetentionDays,
        int orderHeaderRetentionDays = ArchiveMoveDefaults.OrderHeaderRetentionDays,
        int businessDayStartHour = 6)
    {
        await using var db = CreateContext();
        var config = await db.StoreConfigs.OrderBy(row => row.Uid).FirstAsync();
        config.ArchiveEnabled = archiveEnabled;
        config.OrderRetentionDays = orderRetentionDays;
        config.OrderHeaderRetentionDays = orderHeaderRetentionDays;
        config.BusinessDayStartHour = businessDayStartHour;
        await db.SaveChangesAsync();
    }

    public async Task SeedHeaderOnlyAsync(string storeId, string posOrderNo, DateOnly businessDate, DateTimeOffset at)
    {
        await using var db = CreateContext();
        db.OrderHeaders.Add(new OrderHeader
        {
            OrderId = Guid.NewGuid(),
            StoreId = storeId,
            PosOrderNo = posOrderNo,
            OrderType = OrderType.DineIn,
            GuestCount = 2,
            TableUids = Guid.NewGuid().ToString("D"),
            PosSource = "Tests",
            IsSharedTable = false,
            IsHeld = false,
            OrderCreateTime = at,
            ReceivedAt = at,
            CompletedAt = at,
            BusinessDate = businessDate,
            MealPeriod = MealPeriod.Dinner,
            OrderStatus = OrderStatus.Normal,
            Version = 1,
            CreatedAt = at,
            CreatedBy = "Tests",
            UpdatedAt = at,
            UpdatedBy = "Tests",
            IsDeleted = false,
        });
        await db.SaveChangesAsync();
    }

    public async Task<(Guid OrderId, List<Guid> DetailIds)> SeedOrderAsync(
        string storeId,
        string posOrderNo,
        DateOnly businessDate,
        DateTimeOffset at,
        params WorkflowStage[] stages)
    {
        IReadOnlyList<WorkflowStage> stageList = stages.Length == 0 ? [WorkflowStage.Done] : stages;
        var orderId = Guid.NewGuid();
        var detailIds = new List<Guid>();
        await using var db = CreateContext();
        db.OrderHeaders.Add(new OrderHeader
        {
            OrderId = orderId,
            StoreId = storeId,
            PosOrderNo = posOrderNo,
            OrderType = OrderType.DineIn,
            GuestCount = 2,
            TableUids = Guid.NewGuid().ToString("D"),
            PosSource = "Tests",
            IsSharedTable = false,
            IsHeld = false,
            OrderCreateTime = at,
            ReceivedAt = at,
            CompletedAt = at,
            BusinessDate = businessDate,
            MealPeriod = MealPeriod.Dinner,
            OrderStatus = OrderStatus.Normal,
            Version = 1,
            CreatedAt = at,
            CreatedBy = "Tests",
            UpdatedAt = at,
            UpdatedBy = "Tests",
            IsDeleted = false,
        });

        for (var index = 0; index < stageList.Count; index++)
        {
            var detailId = Guid.NewGuid();
            detailIds.Add(detailId);
            db.OrderDetails.Add(new OrderDetail
            {
                DetailId = detailId,
                OrderId = orderId,
                TableId = Guid.NewGuid(),
                LineNo = index + 1,
                DishName = "宫保鸡丁",
                Qty = 2m,
                CompletedQty = stageList[index] == WorkflowStage.Done ? 2m : 0m,
                CancelledQty = 0m,
                QtyStepSnapshot = 1m,
                Unit = "份",
                StagePathSnapshot = "Prep,Cook,Expo",
                StageStatus = StageStatus.Completed,
                WorkflowStage = stageList[index],
                StatusUpdatedAt = at,
                TotalWaitBeginTime = at,
                TotalTimeoutSeconds = 900,
                TotalTimeoutSource = TimeoutSource.Store,
                BusinessDate = businessDate,
                MealPeriod = MealPeriod.Dinner,
                Version = 1,
                CreatedAt = at,
                CreatedBy = "Tests",
                UpdatedAt = at,
                UpdatedBy = "Tests",
                IsDeleted = false,
            });
        }

        if (detailIds.Count > 0)
        {
            db.OperationLogs.Add(new OperationLog
            {
                Uid = Guid.NewGuid(),
                StoreId = storeId,
                OperatorName = "测试员",
                Action = "StageComplete",
                OrderId = orderId,
                DetailId = detailIds[0],
                Stage = WorkflowStage.Done,
                IsUndoable = false,
                Result = "Success",
                BusinessDate = businessDate,
                OccurredAt = at,
                CreatedAt = at,
            });
        }

        await db.SaveChangesAsync();
        return (orderId, detailIds);
    }

    public async Task SeedVolumeRowAsync(
        string storeId,
        string volumeMonth,
        string status = "Writing",
        DateOnly? lastMovedBusinessDate = null,
        int? rowCount = null)
    {
        await using var db = CreateContext();
        db.ArchiveVolumes.Add(new ArchiveVolume
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            VolumeMonth = volumeMonth,
            Engine = "Sqlite",
            FileName = ArchiveVolumeLayout.FileName(volumeMonth),
            FilePath = ArchiveVolumeLayout.RelativeFilePath(volumeMonth),
            Status = status,
            RowCount = rowCount,
            LastMovedBusinessDate = lastMovedBusinessDate,
            CreatedAt = new DateTimeOffset(2026, 10, 1, 7, 0, 0, TimeSpan.FromHours(8)),
            UpdatedAt = new DateTimeOffset(2026, 10, 1, 7, 0, 0, TimeSpan.FromHours(8)),
        });
        await db.SaveChangesAsync();
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_rootDirectory))
            {
                Directory.Delete(_rootDirectory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return ValueTask.CompletedTask;
    }

    private static string CreateTemplate()
    {
        var directory = Path.Combine(Path.GetTempPath(), "kds-archive-api-template-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var databasePath = Path.Combine(directory, "kds.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString();
        var options = new DbContextOptionsBuilder<KdsDbContext>().UseSqlite(connectionString).Options;
        using var context = new KdsDbContext(options);
        new KdsDatabaseInitializer(context, StoreIdFallback).InitializeAsync().GetAwaiter().GetResult();
        SqliteConnection.ClearAllPools();
        return databasePath;
    }
}

/// <summary>测试用默认值（与设计 §4.1 兜底一致；避免测试里散写字面量）。</summary>
internal static class ArchiveMoveDefaults
{
    public const int OrderRetentionDays = 90;
    public const int OrderHeaderRetentionDays = 365;
}

/// <summary>记录日志文本的测试 logger（断言告警码 <c>ARCHIVE_ROW_MISMATCH</c> / <c>ARCHIVE_WRITE_FAILED</c> / <c>ARCHIVE_LATE_ROWS</c>）。</summary>
internal sealed class CapturingLogger<T> : ILogger<T>
{
    public List<string> Messages { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull
        => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var message = formatter(state, exception);
        if (exception is not null)
        {
            message += " | " + exception.GetType().Name + ": " + exception.Message;
        }

        Messages.Add(message);
    }

    public bool Contains(string fragment) => Messages.Any(message => message.Contains(fragment, StringComparison.Ordinal));
}

/// <summary>转发式 <see cref="IArchiveStore"/> 测试桩：默认全部委托真存储，子类按需覆写注入故障。</summary>
internal class DelegatingArchiveStore(IArchiveStore inner) : IArchiveStore
{
    protected IArchiveStore Inner { get; } = inner;

    public virtual string Engine => Inner.Engine;

    public virtual Task<ArchiveVolumeInfo> OpenOrCreateAsync(string volumeMonth, CancellationToken ct)
        => Inner.OpenOrCreateAsync(volumeMonth, ct);

    public virtual Task<MoveBatchResult> MoveBatchAsync(MoveBatchRequest req, CancellationToken ct)
        => Inner.MoveBatchAsync(req, ct);

    public virtual Task<ArchiveCounts> CountBatchAsync(string volumeMonth, IReadOnlyList<Guid> orderIds, CancellationToken ct)
        => Inner.CountBatchAsync(volumeMonth, orderIds, ct);

    public virtual Task<int> DeleteBatchAsync(MoveBatchRequest req, CancellationToken ct)
        => Inner.DeleteBatchAsync(req, ct);

    public virtual Task<SealResult> SealAsync(ArchiveVolumeDescriptor volume, CancellationToken ct)
        => Inner.SealAsync(volume, ct);

    public virtual Task<ArchiveVerifyResult> VerifyAsync(ArchiveVolumeDescriptor volume, CancellationToken ct)
        => Inner.VerifyAsync(volume, ct);

    public virtual Task<ArchiveQuerySession> OpenReadSessionAsync(IReadOnlyList<string> months, CancellationToken ct)
        => Inner.OpenReadSessionAsync(months, ct);

    public virtual IAsyncEnumerable<T> QueryAsync<T>(ArchiveQueryRequest request, CancellationToken ct)
        => Inner.QueryAsync<T>(request, ct);
}

/// <summary>B8 注入：写卷抛 <see cref="IOException"/>（模拟磁盘满/IO 故障）；<see cref="FailMoves"/> 置 false 后恢复正常。</summary>
internal sealed class FailingMoveArchiveStore(IArchiveStore inner) : DelegatingArchiveStore(inner)
{
    public bool FailMoves { get; set; } = true;

    public override Task<MoveBatchResult> MoveBatchAsync(MoveBatchRequest req, CancellationToken ct)
        => FailMoves ? Task.FromException<MoveBatchResult>(new IOException("模拟磁盘满")) : base.MoveBatchAsync(req, ct);
}

/// <summary>B9 注入：<c>CountBatchAsync</c> 返回少 1 条明细（模拟卷内漏行）。</summary>
internal sealed class ShortCountArchiveStore(IArchiveStore inner) : DelegatingArchiveStore(inner)
{
    public override async Task<ArchiveCounts> CountBatchAsync(string volumeMonth, IReadOnlyList<Guid> orderIds, CancellationToken ct)
    {
        var actual = await base.CountBatchAsync(volumeMonth, orderIds, ct).ConfigureAwait(false);
        return actual with { DetailCount = Math.Max(0, actual.DetailCount - 1) };
    }
}
