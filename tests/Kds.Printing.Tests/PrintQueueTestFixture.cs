namespace Kds.Printing.Tests;

using System.Data.Common;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Kds.Printing.Queue;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

/// <summary>可手动拨动时刻的 <see cref="TimeProvider"/>（租约 / 退避 / 清理测试用；不依赖真实时间流逝）。</summary>
internal sealed class ManualClock : TimeProvider
{
    private static readonly TimeZoneInfo FixedZone =
        TimeZoneInfo.CreateCustomTimeZone("Test+08", TimeSpan.FromHours(8), "Test+08", "Test+08");

    private DateTimeOffset _now;

    public ManualClock(DateTimeOffset now) => _now = now;

    public override TimeZoneInfo LocalTimeZone => FixedZone;

    public override DateTimeOffset GetUtcNow() => _now.ToUniversalTime();

    public void Set(DateTimeOffset now) => _now = now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>测试用 SQLite 连接工厂（与 <c>PrintQueueConnectionFactory</c> 同语义：每调用新开一条连接）。</summary>
internal sealed class SqliteQueueConnectionFactory : IPrintQueueConnectionFactory
{
    private readonly string _connectionString;

    public SqliteQueueConnectionFactory(string connectionString) => _connectionString = connectionString;

    public PrintQueueDialect Dialect => PrintQueueDialect.Sqlite;

    public async Task<DbConnection> OpenAsync(CancellationToken cancellationToken = default)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }
}

/// <summary>
/// 临时 SQLite 库夹具（真迁移 + 真种子；AGENTS.md：测试隔离，禁止连真实/生产库）。
/// <para>
/// 打印机与任务行一律经 EF 写入（与生产入队路径同格式），队列执行器经 Dapper 读写 —— 跨写入方的时间文本格式一致性由此验证。
/// </para>
/// </summary>
internal sealed class PrintQueueTestDb : IAsyncDisposable
{
    public const string StoreId = "123";

    public static readonly DateTimeOffset BaseTime = new(2026, 12, 26, 11, 14, 42, TimeSpan.FromHours(8));

    private readonly string _directory;

    private PrintQueueTestDb(string directory, string connectionString)
    {
        _directory = directory;
        ConnectionString = connectionString;
    }

    public string ConnectionString { get; }

    public static async Task<PrintQueueTestDb> CreateAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "kds-print-queue-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var databasePath = Path.Combine(directory, "kds.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString();

        await using var db = NewDb(connectionString);
        await db.Database.MigrateAsync();
        await SeedData.SeedAsync(db, StoreId);

        return new PrintQueueTestDb(directory, connectionString);
    }

    public static KdsDbContext NewDb(string connectionString)
        => new(new DbContextOptionsBuilder<KdsDbContext>().UseSqlite(connectionString).Options);

    public KdsDbContext NewDb() => NewDb(ConnectionString);

    public IPrintQueueStore CreateStore() => new PrintQueueStore(new SqliteQueueConnectionFactory(ConnectionString));

    public async Task<PrinterConfig> AddPrinterAsync(
        Guid uid,
        string name = "热菜打印机",
        string? host = "127.0.0.1",
        int? port = 9100,
        bool isEnabled = true,
        bool isDeleted = false,
        Guid? fallbackPrinterId = null,
        DateTimeOffset? queueClearedAt = null,
        string connectionType = "Network",
        string renderMode = "Image",
        string paperWidth = "Mm58",
        Guid? executorTerminalId = null)
    {
        await using var db = NewDb();
        var printer = BuildPrinter(uid, name, host, port, isEnabled, isDeleted, fallbackPrinterId, queueClearedAt, connectionType, renderMode, paperWidth, executorTerminalId);
        db.PrinterConfigs.Add(printer);
        await db.SaveChangesAsync();
        return printer;
    }

    public static PrinterConfig BuildPrinter(
        Guid uid,
        string name = "热菜打印机",
        string? host = "127.0.0.1",
        int? port = 9100,
        bool isEnabled = true,
        bool isDeleted = false,
        Guid? fallbackPrinterId = null,
        DateTimeOffset? queueClearedAt = null,
        string connectionType = "Network",
        string renderMode = "Image",
        string paperWidth = "Mm58",
        Guid? executorTerminalId = null)
        => new()
        {
            Uid = uid,
            StoreId = StoreId,
            PrinterName = name,
            ConnectionType = connectionType,
            PrinterHost = host,
            PrinterPort = port,
            ExecutorTerminalId = executorTerminalId,
            FallbackPrinterId = fallbackPrinterId,
            PaperWidth = paperWidth,
            Encoding = "GB18030",
            RenderMode = renderMode,
            IsEnabled = isEnabled,
            QueueClearedAt = queueClearedAt,
            CreatedAt = BaseTime,
            CreatedBy = "Tests",
            UpdatedAt = BaseTime,
            UpdatedBy = "Tests",
            IsDeleted = isDeleted,
        };

    public static PrintJob BuildJob(
        Guid uid,
        Guid printerId,
        string status = PrintJobStatuses.Pending,
        int priority = 0,
        int retryCount = 0,
        DateTimeOffset? createdAt = null,
        DateTimeOffset? updatedAt = null,
        DateTimeOffset? leaseUntil = null,
        Guid? lastPrinterId = null,
        string? errorCode = null,
        string? errorMessage = null,
        string contentSnapshot = "{}",
        string renderMode = "Image",
        int printIndex = 1,
        string trigger = "OnStageComplete",
        Guid? executorTerminalId = null,
        DateTimeOffset? completedAt = null,
        int? elapsedMs = null,
        string? idempotencyKey = null)
    {
        var created = createdAt ?? BaseTime;
        return new PrintJob
        {
            Uid = uid,
            StoreId = StoreId,
            Trigger = trigger,
            PrinterId = printerId,
            ExecutorTerminalId = executorTerminalId,
            RenderMode = renderMode,
            RenderModeSource = "Printer",
            ContentSnapshot = contentSnapshot,
            PrintIndex = printIndex,
            IdempotencyKey = idempotencyKey ?? $"TEST:{uid:N}",
            Status = status,
            Priority = priority,
            RetryCount = retryCount,
            LeaseUntil = leaseUntil,
            ErrorCode = errorCode,
            ErrorMessage = errorMessage,
            LastPrinterId = lastPrinterId,
            ElapsedMs = elapsedMs,
            CompletedAt = completedAt,
            CreatedAt = created,
            UpdatedAt = updatedAt ?? created,
        };
    }

    public async Task AddJobAsync(PrintJob job)
    {
        await using var db = NewDb();
        db.PrintJobs.Add(job);
        await db.SaveChangesAsync();
    }

    public async Task AddJobsAsync(IEnumerable<PrintJob> jobs)
    {
        await using var db = NewDb();
        db.PrintJobs.AddRange(jobs);
        await db.SaveChangesAsync();
    }

    public async Task<PrintJob?> FindJobAsync(Guid uid)
    {
        await using var db = NewDb();
        return await db.PrintJobs.AsNoTracking().SingleOrDefaultAsync(j => j.Uid == uid);
    }

    public async Task SetPrinterQueueClearedAtAsync(Guid printerId, DateTimeOffset? clearedAt)
    {
        await using var db = NewDb();
        await db.PrinterConfigs
            .Where(p => p.Uid == printerId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.QueueClearedAt, clearedAt));
    }

    public async ValueTask DisposeAsync()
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

        await Task.CompletedTask;
    }
}
