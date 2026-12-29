namespace Kds.Infrastructure.Tests;

using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Kds.Core.Archive;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports;
using Kds.Infrastructure.Archive;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Xunit;

/// <summary>
/// <see cref="IArchiveStore"/> 合同测试数据集（设计 <c>docs/Design/archive-businessday-logs.md</c> §11.4 / §12 B44）：
/// 同一造数（3 单 / 8 明细 / 5 日志，固定 GUID，营业日落在卷月内）跑两套实现（SQLite 卷文件 / SQL Server 独立归档库）。
/// <para>值刻意覆盖：中文与转义字符（<c>|</c> 换行 反斜线）、可空列 null、bool true/false、decimal（二进制精确值，避免 SQLite REAL 文本误差）、
/// 取消/报损/催菜/超时/跨日/赠菜/删除等标记，确保 Checksum 与查询结果集逐字段可比。</para>
/// </summary>
public sealed class ArchiveContractDataset
{
    /// <summary>
    /// 主库 StoreId（GUID 形态文本：SQLite EF 模板库按 TEXT 原样存；SQL Server 主库 DDL 该列声明为 <c>uniqueidentifier</c>，
    /// 需合法 GUID 文本才能写入/读回一致 —— 见卡 11 报告关于 DDL 与 PRD 07 <c>string(32)</c> 漂移的说明）。
    /// </summary>
    public const string StoreId = "11111111-2222-3333-4444-555555555555";

    public required string VolumeMonth { get; init; }

    public required DateOnly DateA { get; init; }

    public required DateOnly DateB { get; init; }

    public required DateTimeOffset AtA { get; init; }

    public required DateTimeOffset AtB { get; init; }

    public required List<OrderHeader> Headers { get; init; }

    public required List<OrderDetail> Details { get; init; }

    public required List<OperationLog> Logs { get; init; }

    public Guid Order1Id => Headers[0].OrderId;

    public Guid Order2Id => Headers[1].OrderId;

    public Guid Order3Id => Headers[2].OrderId;

    public IReadOnlyList<Guid> OrderIds => Headers.Select(header => header.OrderId).ToList();

    public static ArchiveContractDataset Create(string volumeMonth)
    {
        var year = int.Parse(volumeMonth.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture);
        var month = int.Parse(volumeMonth.AsSpan(5, 2), NumberStyles.None, CultureInfo.InvariantCulture);
        var offset = TimeSpan.FromHours(8);
        var dateA = new DateOnly(year, month, 10);
        var dateB = new DateOnly(year, month, 11);
        var atA = new DateTimeOffset(year, month, 10, 18, 30, 5, offset);
        var atB = new DateTimeOffset(year, month, 11, 12, 15, 30, offset);

        var order1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var order2 = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var order3 = Guid.Parse("33333333-3333-3333-3333-333333333333");

        var details = new List<OrderDetail>
        {
            NewDetail(
                Guid.Parse("aaaaaaa1-0000-0000-0000-000000000001"), order1, lineNo: 1, "宫保鸡丁", dateA, atA,
                configure: detail =>
                {
                    detail.DishItemId = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
                    detail.Spec = "大份";
                    detail.Taste = "微辣";
                    detail.Method = "炒";
                    detail.Qty = 1.5m;
                    detail.CompletedQty = 1.5m;
                    detail.QtyStepSnapshot = 0.5m;
                    detail.TableNo = "A10";
                    detail.TableSortOrder = 1;
                    detail.IsFire = true;
                    detail.WaiterName = "小王";
                    detail.UnitPrice = 8.5m;
                    detail.Amount = 12.75m;
                    detail.StageElapsedSeconds = 300;
                    detail.NotifyState = 70;
                    detail.NotifyFlags = 3;
                    detail.ProducedAt = atA.AddMinutes(2);
                    detail.ProducedSeconds = 120;
                }),
            NewDetail(
                Guid.Parse("aaaaaaa1-0000-0000-0000-000000000002"), order1, lineNo: 2, "鱼香肉丝", dateA, atA,
                configure: detail =>
                {
                    detail.Qty = 2m;
                    detail.CompletedQty = 0m;
                    detail.CancelledQty = 2m;
                    detail.IsCancel = true;
                    detail.CancelAt = atA.AddMinutes(3);
                    detail.CancelBy = "服务员A";
                    detail.CancelReason = "客人退菜";
                    detail.UnitPrice = 9.5m;
                    detail.Amount = 19m;
                    detail.WorkflowStage = WorkflowStage.Cancelled;
                }),
            NewDetail(
                Guid.Parse("aaaaaaa1-0000-0000-0000-000000000003"), order1, lineNo: 3, "米饭", dateA, atA,
                configure: detail =>
                {
                    detail.Qty = 2m;
                    detail.CompletedQty = 2m;
                    detail.IsGift = true;
                    detail.GiftQty = 2m;
                    detail.IsRush = true;
                }),
            NewDetail(
                Guid.Parse("aaaaaaa1-0000-0000-0000-000000000004"), order2, lineNo: 1, "酸辣汤", dateA, atA,
                configure: detail =>
                {
                    detail.Qty = 1m;
                    detail.CompletedQty = 1m;
                    detail.IsRemind = true;
                    detail.RemindCount = 1;
                    detail.RemindAt = atA.AddMinutes(2);
                    detail.RemindBy = "店长";
                    detail.IsTimeout = true;
                    detail.TimeoutSeconds = 900;
                    detail.UnitPrice = 6.5m;
                    detail.Amount = 6.5m;
                    detail.MealPeriod = MealPeriod.Lunch;
                }),
            NewDetail(
                Guid.Parse("aaaaaaa1-0000-0000-0000-000000000005"), order2, lineNo: 2, "小笼包", dateA, atA,
                configure: detail =>
                {
                    detail.Qty = 2m;
                    detail.CompletedQty = 0m;
                    detail.VoidQty = 2m;
                    detail.VoidAt = atA.AddMinutes(4);
                    detail.VoidReasonCode = 3;
                    detail.VoidRemark = "沽清";
                    detail.VoidBy = "厨房";
                    detail.UnitPrice = 5.5m;
                    detail.Amount = 11m;
                    detail.WorkflowStage = WorkflowStage.Void;
                    detail.MealPeriod = MealPeriod.Lunch;
                }),
            NewDetail(
                Guid.Parse("aaaaaaa1-0000-0000-0000-000000000006"), order2, lineNo: 3, "可乐", dateA, atA,
                configure: detail =>
                {
                    detail.Qty = 1m;
                    detail.CompletedQty = 1m;
                    detail.IsCrossDay = true;
                    detail.CrossDayDays = 2;
                    detail.ClosedAt = atA.AddMinutes(6);
                    detail.ClosedReason = "CrossDayManual";
                    detail.WorkflowStage = WorkflowStage.Closed;
                    detail.TableNo = "A10";
                    detail.WaiterName = "小王";
                    detail.UnitPrice = 3.5m;
                    detail.Amount = 3.5m;
                    detail.MealPeriod = MealPeriod.Lunch;
                }),
            NewDetail(
                Guid.Parse("aaaaaaa1-0000-0000-0000-000000000007"), order3, lineNo: 1, "牛肉面", dateB, atB,
                configure: detail =>
                {
                    detail.DishItemId = Guid.Parse("cccccccc-0000-0000-0000-000000000002");
                    detail.Spec = "大份";
                    detail.Taste = "少辣";
                    detail.Method = "煮";
                    detail.Qty = 1.5m;
                    detail.CompletedQty = 1.5m;
                    detail.QtyStepSnapshot = 0.5m;
                    detail.Unit = "碗";
                    detail.UnitPrice = 10.5m;
                    detail.Amount = 15.75m;
                }),
            NewDetail(
                Guid.Parse("aaaaaaa1-0000-0000-0000-000000000008"), order3, lineNo: 2, "煎蛋", dateB, atB,
                configure: detail =>
                {
                    detail.Qty = 1m;
                    detail.CompletedQty = 1m;
                    detail.UnitPrice = 2.5m;
                    detail.Amount = 2.5m;
                    detail.IsDeleted = true;
                }),
        };

        var logs = new List<OperationLog>
        {
            NewLog(Guid.Parse("bbbbbbb1-0000-0000-0000-000000000001"), order1, details[0].DetailId, "StageComplete", dateA, atA.AddMinutes(1), log =>
            {
                log.Stage = WorkflowStage.Done;
                log.Qty = 1.5m;
                log.VersionAt = 1;
                log.FromStatus = "Waiting";
                log.ToStatus = "Completed";
                log.OperatorName = "厨师甲";
                log.AfterState = "Prep->Done";
            }),
            NewLog(Guid.Parse("bbbbbbb1-0000-0000-0000-000000000002"), order1, details[1].DetailId, "Item.Cancel", dateA, atA.AddMinutes(3), log =>
            {
                log.Stage = WorkflowStage.Cancelled;
                log.Qty = 2m;
                log.FromStatus = "Waiting";
                log.ToStatus = "Cancelled";
                log.OperatorName = "服务员A";
                log.Remark = "客人退菜";
            }),
            NewLog(Guid.Parse("bbbbbbb1-0000-0000-0000-000000000003"), order2, details[3].DetailId, "StageRemind", dateA, atA.AddMinutes(2), log =>
            {
                log.Stage = WorkflowStage.Done;
                log.OperatorName = "店长";
            }),
            NewLog(Guid.Parse("bbbbbbb1-0000-0000-0000-000000000004"), order2, details[4].DetailId, "Item.Void", dateA, atA.AddMinutes(4), log =>
            {
                log.Stage = WorkflowStage.Void;
                log.Qty = 2m;
                log.OperatorName = "厨房";
            }),
            NewLog(Guid.Parse("bbbbbbb1-0000-0000-0000-000000000005"), order3, null, "Order.Create", dateB, atB, log =>
            {
                log.Stage = null;
                log.OperatorName = "POS";
            }),
        };

        var headers = new List<OrderHeader>
        {
            new()
            {
                OrderId = order1,
                StoreId = StoreId,
                PosOrderNo = "P-0001",
                OrderType = OrderType.DineIn,
                GuestCount = 3,
                TableUids = "aaaaaaaa-0000-0000-0000-000000000001",
                PosSource = "POS-A",
                IsSharedTable = false,
                IsHeld = false,
                OrderCreateTime = atA.AddMinutes(-20),
                ReceivedAt = atA.AddMinutes(-19),
                CompletedAt = atA.AddMinutes(30),
                BusinessDate = dateA,
                MealPeriod = MealPeriod.Dinner,
                Remark = "备注|含竖线\n第二行 \\ 反斜线",
                NoticeName = "整桌催菜",
                NoticeAt = atA.AddMinutes(1),
                OrderStatus = OrderStatus.Normal,
                Version = 2,
                HqUploadedAt = null,
                CreatedAt = atA.AddMinutes(-20),
                CreatedBy = "Tests",
                UpdatedAt = atA,
                UpdatedBy = "Tests",
                IsDeleted = false,
            },
            new()
            {
                OrderId = order2,
                StoreId = StoreId,
                PosOrderNo = "P-0002",
                OrderType = OrderType.Takeaway,
                GuestCount = 1,
                TableUids = null,
                PosSource = "POS-B",
                IsSharedTable = true,
                IsHeld = true,
                OrderCreateTime = atA.AddMinutes(-10),
                ReceivedAt = atA.AddMinutes(-9),
                CompletedAt = atA.AddMinutes(40),
                BusinessDate = dateA,
                MealPeriod = MealPeriod.Lunch,
                Remark = null,
                NoticeName = null,
                NoticeAt = null,
                OrderStatus = OrderStatus.PartlyCancelled,
                Version = 1,
                HqUploadedAt = null,
                CreatedAt = atA.AddMinutes(-10),
                CreatedBy = "Tests",
                UpdatedAt = atA,
                UpdatedBy = "Tests",
                IsDeleted = false,
            },
            new()
            {
                OrderId = order3,
                StoreId = StoreId,
                PosOrderNo = "P-0003",
                OrderType = OrderType.Pickup,
                GuestCount = 2,
                TableUids = null,
                PosSource = null,
                IsSharedTable = false,
                IsHeld = false,
                OrderCreateTime = atB.AddMinutes(-5),
                ReceivedAt = atB.AddMinutes(-4),
                CompletedAt = atB.AddMinutes(25),
                BusinessDate = dateB,
                MealPeriod = MealPeriod.Dinner,
                Remark = null,
                NoticeName = null,
                NoticeAt = null,
                OrderStatus = OrderStatus.Normal,
                Version = 1,
                HqUploadedAt = null,
                CreatedAt = atB.AddMinutes(-5),
                CreatedBy = "Tests",
                UpdatedAt = atB,
                UpdatedBy = "Tests",
                IsDeleted = false,
            },
        };

        return new ArchiveContractDataset
        {
            VolumeMonth = volumeMonth,
            DateA = dateA,
            DateB = dateB,
            AtA = atA,
            AtB = atB,
            Headers = headers,
            Details = details,
            Logs = logs,
        };
    }

    /// <summary>随机卷月（2080–2099）：SQL Server 契约测试在本实例建 <c>KdsArchive_yyyy_MM</c>，避开真实归档库。</summary>
    public static string NewRandomMonth()
        => $"{Random.Shared.Next(2080, 2100)}-{Random.Shared.Next(1, 13):00}";

    private static OrderDetail NewDetail(Guid detailId, Guid orderId, int lineNo, string dishName, DateOnly businessDate, DateTimeOffset at, Action<OrderDetail>? configure = null)
    {
        var detail = new OrderDetail
        {
            DetailId = detailId,
            OrderId = orderId,
            TableId = Guid.Parse("dddddddd-0000-0000-0000-000000000001"),
            LineNo = lineNo,
            DishName = dishName,
            Qty = 1m,
            CompletedQty = 1m,
            CancelledQty = 0m,
            QtyStepSnapshot = 1m,
            Unit = "份",
            IsGift = false,
            GiftQty = 0m,
            IsCancel = false,
            IsRush = false,
            IsRemind = false,
            IsAdded = false,
            IsHold = false,
            IsFire = false,
            IsComboItem = false,
            RemindCount = 0,
            VoidQty = 0m,
            WorkflowStage = WorkflowStage.Done,
            StageStatus = StageStatus.Completed,
            StagePathSnapshot = "Prep,Cook,Expo",
            StatusUpdatedAt = at,
            NotifyState = 0,
            NotifyFlags = 0,
            HoldCount = 0,
            HoldAccumSeconds = 0,
            TotalWaitBeginTime = at.AddMinutes(-5),
            TotalTimeoutSeconds = 900,
            TotalTimeoutSource = TimeoutSource.Store,
            IsTimeout = false,
            BusinessDate = businessDate,
            MealPeriod = MealPeriod.Dinner,
            IsCrossDay = false,
            CrossDayDays = 0,
            Version = 1,
            CreatedAt = at,
            CreatedBy = "Tests",
            UpdatedAt = at,
            UpdatedBy = "Tests",
            IsDeleted = false,
        };
        configure?.Invoke(detail);
        return detail;
    }

    private static OperationLog NewLog(Guid uid, Guid orderId, Guid? detailId, string action, DateOnly businessDate, DateTimeOffset at, Action<OperationLog>? configure = null)
    {
        var log = new OperationLog
        {
            Uid = uid,
            StoreId = StoreId,
            TerminalId = null,
            OperatorName = null,
            Action = action,
            OrderId = orderId,
            DetailId = detailId,
            Stage = null,
            FromStage = null,
            ToStage = null,
            FromStatus = null,
            ToStatus = null,
            Qty = null,
            VersionAt = null,
            IsUndoable = false,
            RevertedAt = null,
            RevertedBy = null,
            BatchUid = null,
            RedoOfOperationUid = null,
            RedoAt = null,
            ClientEventId = null,
            BeforeState = null,
            AfterState = null,
            Result = "Success",
            Remark = null,
            BusinessDate = businessDate,
            OccurredAt = at,
            CreatedAt = at,
        };
        configure?.Invoke(log);
        return log;
    }
}

/// <summary>
/// 「需要可用 SQL Server 实例」的 Fact（xunit v2 静态 Skip 口径，设计 §11.4 / B44）：
/// 发现期探测本机/环境变量 <c>KDS_ARCHIVE_SQLSERVER</c> 指定的实例；不可达则 <see cref="FactAttribute.Skip"/> 置原因 → 用例显示「已跳过」而非失败。
/// </summary>
public sealed class SqlServerFactAttribute : FactAttribute
{
    public SqlServerFactAttribute()
    {
        if (!SqlServerArchiveProbe.IsAvailable)
        {
            Skip = SqlServerArchiveProbe.SkipReason;
        }
    }
}

/// <summary>SQL Server 实例可达性探测（进程级缓存一次，2 秒超时）。</summary>
public static class SqlServerArchiveProbe
{
    /// <summary>无实例时的 Skip 原因（写进测试输出，便于卡报告注明）。</summary>
    public const string SkipReason =
        "未检测到可用 SQL Server 实例（默认 Server=localhost，或设置环境变量 KDS_ARCHIVE_SQLSERVER）→ SQL Server 侧合同测试/B44 双引擎结果集对比 Skip（SQLite 侧合同测试已跑全量）";

    private const string DefaultServerConnectionString =
        "Server=localhost;Integrated Security=True;TrustServerCertificate=True;";

    private static readonly Lazy<bool> Available = new(Detect, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>本机是否可达 SQL Server（能连上 <c>master</c>）。</summary>
    public static bool IsAvailable => Available.Value;

    /// <summary>探测用服务端连接串（环境变量优先）。</summary>
    public static string ServerConnectionString
        => Environment.GetEnvironmentVariable("KDS_ARCHIVE_SQLSERVER") ?? DefaultServerConnectionString;

    private static bool Detect()
    {
        try
        {
            var builder = new SqlConnectionStringBuilder(ServerConnectionString)
            {
                InitialCatalog = "master",
                ConnectTimeout = 2,
                Pooling = false,
            };
            using var connection = new SqlConnection(builder.ToString());
            connection.Open();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

/// <summary>合同测试夹具（同一组断言跑 SQLite 卷文件与 SQL Server 独立归档库）。</summary>
public interface IArchiveContractFixture : IAsyncDisposable
{
    ArchiveContractDataset Dataset { get; }

    string ExpectedEngine { get; }

    string ExpectedLocation { get; }

    /// <summary>MoveBatchAsync 是否在同一事务内删除主库明细（SQL Server = true；SQLite = false，主库删除由 ArchiveMoveService 走 EF）。</summary>
    bool DeletesMainDetailsOnMove { get; }

    Task PrepareAsync();

    IArchiveStore CreateStore();

    Task TamperAsync(string volumeMonth);

    Task<IReadOnlyList<string>> ReadIndexNamesAsync(string volumeMonth);

    Task<int> ReadCountAsync(string volumeMonth, string table);
}

/// <summary>SQLite 契约夹具：模板迁移库副本（主库）+ 独立卷根。</summary>
public sealed class SqliteArchiveContractFixture : IArchiveContractFixture
{
    private readonly ArchiveTestEnvironment _environment;

    private SqliteArchiveContractFixture(ArchiveContractDataset dataset, ArchiveTestEnvironment environment)
    {
        Dataset = dataset;
        _environment = environment;
    }

    public ArchiveContractDataset Dataset { get; }

    public string ExpectedEngine => "Sqlite";

    public string ExpectedLocation => ArchiveVolumeLayout.RelativeFilePath(Dataset.VolumeMonth);

    public bool DeletesMainDetailsOnMove => false;

    public static Task<SqliteArchiveContractFixture> CreateAsync(ArchiveContractDataset dataset)
    {
        ArgumentNullException.ThrowIfNull(dataset);
        var environment = ArchiveTestEnvironment.Create();
        var fixture = new SqliteArchiveContractFixture(dataset, environment);
        return Task.FromResult(fixture);
    }

    public async Task PrepareAsync()
    {
        await using var db = _environment.CreateContext();
        db.OrderHeaders.AddRange(Dataset.Headers);
        db.OrderDetails.AddRange(Dataset.Details);
        db.OperationLogs.AddRange(Dataset.Logs);
        await db.SaveChangesAsync();
    }

    public IArchiveStore CreateStore() => _environment.CreateStore(vacuumOnSeal: false, kdsVersion: "tests");

    public async Task TamperAsync(string volumeMonth)
    {
        await using var connection = new SqliteConnection(ReadOnlyConnectionString(volumeMonth));
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE \"OrderDetail\" SET \"DishName\" = '篡改' WHERE \"DetailId\" = $id;";
        command.Parameters.AddWithValue("$id", Dataset.Details[0].DetailId.ToString("D").ToUpperInvariant());
        await command.ExecuteNonQueryAsync();
    }

    public async Task<IReadOnlyList<string>> ReadIndexNamesAsync(string volumeMonth)
    {
        await using var connection = new SqliteConnection(ReadOnlyConnectionString(volumeMonth));
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'index' AND name NOT LIKE 'sqlite_%' ORDER BY name;";
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    public async Task<int> ReadCountAsync(string volumeMonth, string table)
    {
        await using var connection = new SqliteConnection(ReadOnlyConnectionString(volumeMonth));
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM \"{table}\";";
        return Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    public ValueTask DisposeAsync() => _environment.DisposeAsync();

    private string ReadOnlyConnectionString(string volumeMonth)
        => new SqliteConnectionStringBuilder
        {
            DataSource = ArchiveVolumeLayout.AbsoluteFilePath(_environment.ArchiveRootPath, volumeMonth),
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString();
}

/// <summary>
/// SQL Server 契约夹具：本机/指定实例建临时主库（三表 DDL 取 <c>docs/Prd/KDS-DDL-SqlServer.sql</c>）+ 同实例归档库
/// （<c>KdsArchive_yyyy_MM</c>，由 <see cref="SqlServerArchiveStore"/> 自己建），用完 DROP。
/// 实例不可达时 <see cref="TryCreateAsync"/> 返 null → 用例 Skip（设计 §11.4 / B44）。
/// </summary>
public sealed class SqlServerArchiveContractFixture : IArchiveContractFixture
{
    private readonly string _serverConnectionString;
    private readonly string _mainDatabaseName;

    private SqlServerArchiveContractFixture(ArchiveContractDataset dataset, string serverConnectionString, string mainDatabaseName)
    {
        Dataset = dataset;
        _serverConnectionString = serverConnectionString;
        _mainDatabaseName = mainDatabaseName;
    }

    public ArchiveContractDataset Dataset { get; }

    public string ExpectedEngine => "SqlServer";

    public string ExpectedLocation => SqlServerArchiveStore.DatabaseName(Dataset.VolumeMonth);

    public bool DeletesMainDetailsOnMove => true;

    public string MainConnectionString
        => new SqlConnectionStringBuilder(_serverConnectionString) { InitialCatalog = _mainDatabaseName, Pooling = false }.ToString();

    public static async Task<SqlServerArchiveContractFixture?> TryCreateAsync(ArchiveContractDataset dataset)
    {
        ArgumentNullException.ThrowIfNull(dataset);
        var serverConnection = ResolveServerConnectionString();
        if (!await IsServerAvailableAsync(serverConnection).ConfigureAwait(false))
        {
            return null;
        }

        var mainDatabase = "KdsContractMain_" + Guid.NewGuid().ToString("N");
        return new SqlServerArchiveContractFixture(dataset, serverConnection, mainDatabase);
    }

    public async Task PrepareAsync()
    {
        await ExecuteOnServerAsync($"CREATE DATABASE {SqlServerArchiveStore.QuoteIdentifier(_mainDatabaseName)};").ConfigureAwait(false);

        await using var connection = new SqlConnection(MainConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);

        // 主库测试三表直接用卷内建表 SQL（列定义 = KDS-DDL-SqlServer.sql 三表原样，标识符已 [] 转义；
        // 注意主库 DDL 脚本文本里 LineNo 未加括号在 SQL Server 上是语法错误，见卡 11 报告）。
        await using (var schema = connection.CreateCommand())
        {
            schema.CommandText = SqlServerArchiveStore.SchemaSql;
            await schema.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        foreach (var header in Dataset.Headers)
        {
            await InsertEntityAsync(connection, "OrderHeader", ArchiveChecksum.OrderHeaderColumns, header).ConfigureAwait(false);
        }

        foreach (var detail in Dataset.Details)
        {
            await InsertEntityAsync(connection, "OrderDetail", ArchiveChecksum.OrderDetailColumns, detail).ConfigureAwait(false);
        }

        foreach (var log in Dataset.Logs)
        {
            await InsertEntityAsync(connection, "OperationLog", SqlServerArchiveStore.OperationLogColumns, log).ConfigureAwait(false);
        }
    }

    public IArchiveStore CreateStore() => new SqlServerArchiveStore(MainConnectionString, kdsVersion: "tests");

    public async Task TamperAsync(string volumeMonth)
    {
        var archiveConnectionString = SqlServerArchiveStore.BuildArchiveConnectionString(
            MainConnectionString, SqlServerArchiveStore.DatabaseName(volumeMonth), readOnly: false);
        await using var connection = new SqlConnection(archiveConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE [dbo].[OrderDetail] SET [DishName] = N'篡改' WHERE [DetailId] = @id;";
        command.Parameters.Add(SqlServerArchiveStore.CreateParameter("@id", Dataset.Details[0].DetailId));
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> ReadIndexNamesAsync(string volumeMonth)
    {
        var archiveConnectionString = SqlServerArchiveStore.BuildArchiveConnectionString(
            MainConnectionString, SqlServerArchiveStore.DatabaseName(volumeMonth), readOnly: true);
        await using var connection = new SqlConnection(archiveConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT i.name FROM sys.indexes i WHERE i.name IS NOT NULL AND i.is_primary_key = 0 AND ("
            + "i.object_id = OBJECT_ID(N'[dbo].[OrderHeader]') OR i.object_id = OBJECT_ID(N'[dbo].[OrderDetail]')) ORDER BY i.name;";
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    public async Task<int> ReadCountAsync(string volumeMonth, string table)
    {
        var archiveConnectionString = SqlServerArchiveStore.BuildArchiveConnectionString(
            MainConnectionString, SqlServerArchiveStore.DatabaseName(volumeMonth), readOnly: true);
        await using var connection = new SqlConnection(archiveConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM [dbo].[{table}];";
        return Convert.ToInt32(await command.ExecuteScalarAsync().ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    public async Task<int> ReadMainDetailCountAsync(CancellationToken ct)
    {
        await using var connection = new SqlConnection(MainConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM [dbo].[OrderDetail];";
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    public async ValueTask DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        await TryDropDatabaseAsync(_mainDatabaseName).ConfigureAwait(false);
        await TryDropDatabaseAsync(SqlServerArchiveStore.DatabaseName(Dataset.VolumeMonth)).ConfigureAwait(false);
    }

    private static string ResolveServerConnectionString()
        => Environment.GetEnvironmentVariable("KDS_ARCHIVE_SQLSERVER")
            ?? "Server=localhost;Integrated Security=True;TrustServerCertificate=True;";

    private static async Task<bool> IsServerAvailableAsync(string serverConnectionString)
    {
        try
        {
            var builder = new SqlConnectionStringBuilder(serverConnectionString)
            {
                InitialCatalog = "master",
                ConnectTimeout = 3,
                Pooling = false,
            };
            await using var connection = new SqlConnection(builder.ToString());
            await connection.OpenAsync().ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1;";
            await command.ExecuteScalarAsync().ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task ExecuteOnServerAsync(string sql)
    {
        var masterConnectionString = new SqlConnectionStringBuilder(_serverConnectionString)
        {
            InitialCatalog = "master",
            Pooling = false,
        }.ToString();
        await using var connection = new SqlConnection(masterConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private async Task TryDropDatabaseAsync(string databaseName)
    {
        try
        {
            var quoted = SqlServerArchiveStore.QuoteIdentifier(databaseName);
            await ExecuteOnServerAsync(
                $"IF DB_ID(N'{databaseName}') IS NOT NULL BEGIN "
                + $"ALTER DATABASE {quoted} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; "
                + $"DROP DATABASE {quoted}; END").ConfigureAwait(false);
        }
        catch (SqlException)
        {
        }
    }

    private static async Task InsertEntityAsync(SqlConnection connection, string table, IReadOnlyList<string> columns, object entity)
    {
        await using var command = connection.CreateCommand();
        var columnSql = string.Join(", ", columns.Select(SqlServerArchiveStore.QuoteIdentifier));
        var parameterSql = string.Join(", ", columns.Select((_, index) => $"@p{index}"));
        command.CommandText = $"INSERT INTO [dbo].{SqlServerArchiveStore.QuoteIdentifier(table)} ({columnSql}) VALUES ({parameterSql});";
        var entityType = entity.GetType();
        for (var index = 0; index < columns.Count; index++)
        {
            var property = entityType.GetProperty(columns[index], BindingFlags.Public | BindingFlags.Instance)
                ?? throw new InvalidOperationException($"{entityType.Name} 缺少属性 {columns[index]}");
            command.Parameters.Add(SqlServerArchiveStore.CreateParameter($"@p{index}", property.GetValue(entity), property.PropertyType));
        }

        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// <see cref="IArchiveStore"/> 合同场景（设计 §11.4 / §12 B44）：同一组断言跑双实现 ——
/// <see cref="SqliteArchiveStoreContractTests"/>（SQLite 卷文件，必跑）与 <see cref="SqlServerArchiveStoreContractTests"/>
/// （SQL Server 独立归档库；无实例时由 <see cref="SqlServerFactAttribute"/> 静态 Skip 并在卡报告注明）。
/// <para>本基类不放 <c>[Fact]</c>；派生类各声明 [Fact]/[SqlServerFact] 转发到对应 <c>*ScenarioAsync</c>。</para>
/// </summary>
public abstract class ArchiveStoreContractTestsBase : IAsyncLifetime
{
    private static readonly TimeSpan Offset = TimeSpan.FromHours(8);
    private IArchiveContractFixture? _fixture;

    /// <summary>创建夹具；外部实例（SQL Server）不可达时返回 null。</summary>
    protected abstract Task<IArchiveContractFixture?> CreateFixtureAsync();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_fixture is not null)
        {
            await _fixture.DisposeAsync().ConfigureAwait(false);
            _fixture = null;
        }
    }

    // ── ① 建卷（幂等 + Engine/位置 C17）────────────────────────────────────────

    protected async Task OpenOrCreateScenarioAsync()
    {
        var fixture = await GetFixtureAsync();
        var store = fixture.CreateStore();
        var month = fixture.Dataset.VolumeMonth;

        var first = await store.OpenOrCreateAsync(month, CancellationToken.None);
        Assert.True(first.Created);
        Assert.Equal(month, first.VolumeMonth);
        Assert.Equal(fixture.ExpectedEngine, first.Engine);
        Assert.Equal(fixture.ExpectedLocation, first.FilePath);

        var second = await store.OpenOrCreateAsync(month, CancellationToken.None);
        Assert.False(second.Created);
        Assert.Equal(fixture.ExpectedLocation, second.FilePath);

        // 建卷后卷内三表为空、ArchiveMeta 空行未封卷。
        Assert.Equal(0, await fixture.ReadCountAsync(month, "OrderHeader"));
        Assert.Equal(0, await fixture.ReadCountAsync(month, "OrderDetail"));
        Assert.Equal(0, await fixture.ReadCountAsync(month, "OperationLog"));

        // 未建卷的月：OpenReadSessionAsync / MoveBatchAsync / CountBatchAsync → 明确 VolumeMissing（不静默建空卷）。
        var missingMonth = "2001-01";
        var missing = await Assert.ThrowsAsync<ArchiveStoreException>(() => store.OpenReadSessionAsync([missingMonth], CancellationToken.None));
        Assert.Equal(ArchiveStoreErrorCodes.VolumeMissing, missing.Code);

        var moveMissing = await Assert.ThrowsAsync<ArchiveStoreException>(() =>
            store.MoveBatchAsync(new MoveBatchRequest(missingMonth, ArchiveContractDataset.StoreId, fixture.Dataset.OrderIds, fixture.Dataset.DateA, fixture.Dataset.DateB, fixture.Dataset.AtA), CancellationToken.None));
        Assert.Equal(ArchiveStoreErrorCodes.VolumeMissing, moveMissing.Code);

        var countMissing = await Assert.ThrowsAsync<ArchiveStoreException>(() => store.CountBatchAsync(missingMonth, fixture.Dataset.OrderIds, CancellationToken.None));
        Assert.Equal(ArchiveStoreErrorCodes.VolumeMissing, countMissing.Code);
    }

    // ── ② 写卷幂等（同批重跑行数不变）+ 行数校验 ──────────────────────────────

    protected async Task MoveBatchScenarioAsync()
    {
        var fixture = await GetFixtureAsync();
        var store = fixture.CreateStore();
        var dataset = fixture.Dataset;
        var month = dataset.VolumeMonth;
        await store.OpenOrCreateAsync(month, CancellationToken.None);

        var request = new MoveBatchRequest(month, ArchiveContractDataset.StoreId, dataset.OrderIds, dataset.DateA, dataset.DateB, dataset.AtA);
        var first = await store.MoveBatchAsync(request, CancellationToken.None);
        Assert.Equal(month, first.VolumeMonth);
        Assert.Equal(3, first.HeaderRowsInserted);
        Assert.Equal(0, first.HeaderRowsAlreadyPresent);
        Assert.Equal(8, first.DetailRowsInserted);
        Assert.Equal(0, first.DetailRowsAlreadyPresent);
        Assert.Equal(5, first.OperationLogRowsInserted);

        // 卷内计数 + 校验原语（头 3 / 明细 8）。
        Assert.Equal(new ArchiveCounts(3, 8), await store.CountBatchAsync(month, dataset.OrderIds, CancellationToken.None));
        Assert.Equal(3, await fixture.ReadCountAsync(month, "OrderHeader"));
        Assert.Equal(8, await fixture.ReadCountAsync(month, "OrderDetail"));
        Assert.Equal(5, await fixture.ReadCountAsync(month, "OperationLog"));

        // 同批第二次：主键幂等（头 0 新增），卷内 COUNT(*) 不变。
        // 明细的「已存在」计数按引擎语义分：SQLite 主库明细仍在（由 ArchiveMoveService 走 EF 删）→ 8 行已存在；
        // SQL Server MoveBatchAsync 同一事务内已删主库明细 → 第二次读不到主库明细（0 行）。
        var second = await store.MoveBatchAsync(request, CancellationToken.None);
        Assert.Equal(0, second.HeaderRowsInserted);
        Assert.Equal(3, second.HeaderRowsAlreadyPresent);
        Assert.Equal(0, second.DetailRowsInserted);
        Assert.Equal(fixture.DeletesMainDetailsOnMove ? 0 : 8, second.DetailRowsAlreadyPresent);
        Assert.Equal(0, second.OperationLogRowsInserted);
        Assert.Equal(3, await fixture.ReadCountAsync(month, "OrderHeader"));
        Assert.Equal(8, await fixture.ReadCountAsync(month, "OrderDetail"));
        Assert.Equal(5, await fixture.ReadCountAsync(month, "OperationLog"));

        // 空批次：不报错、0 行。
        var empty = await store.MoveBatchAsync(
            new MoveBatchRequest(month, ArchiveContractDataset.StoreId, [], dataset.DateA, dataset.DateB, dataset.AtA),
            CancellationToken.None);
        Assert.Equal(new MoveBatchResult(month, 0, 0, 0, 0, 0), empty);
    }

    // ── ③ 封卷六步 + 校验 + 封卷后禁止写入（B11/B13 口径）─────────────────────

    protected async Task SealScenarioAsync()
    {
        var fixture = await GetFixtureAsync();
        var store = fixture.CreateStore();
        var dataset = fixture.Dataset;
        var month = dataset.VolumeMonth;
        await store.OpenOrCreateAsync(month, CancellationToken.None);
        await store.MoveBatchAsync(new MoveBatchRequest(month, ArchiveContractDataset.StoreId, dataset.OrderIds, dataset.DateA, dataset.DateB, dataset.AtA), CancellationToken.None);

        var sealedAt = new DateTimeOffset(dataset.DateB.Year, dataset.DateB.Month, 20, 7, 0, 0, Offset).AddMilliseconds(789);
        var expectedSealedAt = new DateTimeOffset(dataset.DateB.Year, dataset.DateB.Month, 20, 7, 0, 0, Offset);
        var descriptor = new ArchiveVolumeDescriptor(month, ArchiveContractDataset.StoreId, fixture.ExpectedLocation, fixture.ExpectedEngine);
        var probe = Assert.IsAssignableFrom<IArchiveVolumeStoreProbe>(store);
        var sealResult = await probe.SealAsync(descriptor, sealedAt, CancellationToken.None);

        Assert.Equal(month, sealResult.VolumeMonth);
        Assert.Equal(3, sealResult.RowCountOrder);
        Assert.Equal(8, sealResult.RowCountDetail);
        Assert.True(sealResult.SizeBytes > 0);
        Assert.Equal(64, sealResult.Checksum.Length);
        Assert.Equal(sealResult.Checksum.ToLowerInvariant(), sealResult.Checksum);
        Assert.True(sealResult.Checksum.All(Uri.IsHexDigit));
        Assert.Equal(expectedSealedAt, sealResult.SealedAt);

        // 4 个 IX_Archive_* 索引建齐（与 SQLite 同名，B45）。
        var indexNames = await fixture.ReadIndexNamesAsync(month);
        foreach (var expectedIndex in SqlServerArchiveStore.SealIndexNames)
        {
            Assert.Contains(expectedIndex, indexNames);
        }

        // VerifyAsync：DBCC/integrity + Checksum + 行数一致。
        var verify = await store.VerifyAsync(descriptor, CancellationToken.None);
        Assert.True(verify.Ok, verify.Detail);
        Assert.Null(verify.FailureCode);

        // 封卷幂等（S5/S6 重跑）：重封 Checksum 与行数一致、索引不报错。
        var reseal = await probe.SealAsync(descriptor, sealedAt.AddMinutes(5), CancellationToken.None);
        Assert.Equal(sealResult.Checksum, reseal.Checksum);
        Assert.Equal(sealResult.RowCountOrder, reseal.RowCountOrder);
        Assert.Equal(sealResult.RowCountDetail, reseal.RowCountDetail);
        Assert.Equal(4, SqlServerArchiveStore.SealIndexNames.Count(indexNames.Contains));

        // 封卷后禁止写入（B13）：MoveBatch / OpenOrCreate 写入路径拒绝，卷内行数不变。
        var sealedError = await Assert.ThrowsAsync<ArchiveStoreException>(() =>
            store.MoveBatchAsync(new MoveBatchRequest(month, ArchiveContractDataset.StoreId, dataset.OrderIds, dataset.DateA, dataset.DateB, dataset.AtA), CancellationToken.None));
        Assert.Equal(ArchiveStoreErrorCodes.Sealed, sealedError.Code);

        var reopenError = await Assert.ThrowsAsync<ArchiveStoreException>(() => store.OpenOrCreateAsync(month, CancellationToken.None));
        Assert.Equal(ArchiveStoreErrorCodes.Sealed, reopenError.Code);
        Assert.Equal(3, await fixture.ReadCountAsync(month, "OrderHeader"));
        Assert.Equal(8, await fixture.ReadCountAsync(month, "OrderDetail"));

        // 只读会话仍可用。
        await using var session = await store.OpenReadSessionAsync([month], CancellationToken.None);
        var orders = await session.QueryOrdersAsync(new ArchiveQueryRequest(month, dataset.DateA, dataset.DateB, "P-0001", null, 10), CancellationToken.None);
        Assert.Single(orders);

        // 营业日边界（封卷回填 BusinessDateFrom/To 用）。
        var bounds = await probe.ReadBusinessDateBoundsAsync(month, CancellationToken.None);
        Assert.Equal(new ArchiveBusinessDateBounds(dataset.DateA, dataset.DateB), bounds);
    }

    // ── ④ 只读会话：查询 / 筛选 / 分页 / 汇总 / IArchiveReadExtras ─────────────

    protected async Task ReadSessionScenarioAsync()
    {
        var fixture = await GetFixtureAsync();
        var store = fixture.CreateStore();
        var dataset = fixture.Dataset;
        var month = dataset.VolumeMonth;
        await store.OpenOrCreateAsync(month, CancellationToken.None);
        await store.MoveBatchAsync(new MoveBatchRequest(month, ArchiveContractDataset.StoreId, dataset.OrderIds, dataset.DateA, dataset.DateB, dataset.AtA), CancellationToken.None);

        await using var session = await store.OpenReadSessionAsync([month], CancellationToken.None);
        Assert.Equal([month], session.Months);

        // QueryOrders：按单号（可不带日期区间，走 IX_Archive_Order_No）。
        var byNo = await session.QueryOrdersAsync(new ArchiveQueryRequest(month, default, default, "P-0002", null, 10), CancellationToken.None);
        var order2 = Assert.Single(byNo);
        Assert.Equal(dataset.Order2Id, order2.OrderId);
        Assert.Equal("P-0002", order2.PosOrderNo);
        Assert.Equal("Takeaway", order2.OrderType);
        Assert.Equal(1, order2.GuestCount);
        Assert.Null(order2.TableUids);
        Assert.Equal(dataset.AtA.AddMinutes(-10), order2.OrderCreateTime);
        Assert.Equal(dataset.AtA.AddMinutes(40), order2.CompletedAt);
        Assert.Equal(dataset.DateA, order2.BusinessDate);
        Assert.Equal("Lunch", order2.MealPeriod);
        Assert.Equal("PartlyCancelled", order2.OrderStatus);
        Assert.Equal(1, order2.Version);
        Assert.Null(order2.Remark);
        Assert.Null(order2.NoticeName);
        Assert.Null(order2.NoticeAt);
        Assert.Equal(3, order2.TotalLines);
        Assert.Equal(4m, order2.TotalQty);

        // QueryOrders：按营业日区间（走 IX_Archive_Order_Time），排序 BusinessDate ASC, PosOrderNo ASC, OrderId ASC + LIMIT。
        var byDate = await session.QueryOrdersAsync(new ArchiveQueryRequest(month, dataset.DateA, dataset.DateB, null, null, 10), CancellationToken.None);
        Assert.Equal(3, byDate.Count);
        Assert.Equal(["P-0001", "P-0002", "P-0003"], byDate.Select(row => row.PosOrderNo).ToArray());
        var order1 = byDate[0];
        Assert.Equal("备注|含竖线\n第二行 \\ 反斜线", order1.Remark);
        Assert.Equal("整桌催菜", order1.NoticeName);
        Assert.Equal(dataset.AtA.AddMinutes(1), order1.NoticeAt);
        Assert.Equal("DineIn", order1.OrderType);
        Assert.Equal(3, order1.GuestCount);
        Assert.Equal(3, order1.TotalLines);
        Assert.Equal(5.5m, order1.TotalQty);
        var order3 = byDate[2];
        Assert.Equal(dataset.DateB, order3.BusinessDate);
        Assert.Equal("Pickup", order3.OrderType);
        Assert.Null(order3.TableUids);
        Assert.Equal(2, order3.TotalLines);

        // 带 LIMIT：只返前 2 单。
        var limited = await session.QueryOrdersAsync(new ArchiveQueryRequest(month, dataset.DateA, dataset.DateB, null, null, 2), CancellationToken.None);
        Assert.Equal(2, limited.Count);
        Assert.Equal(["P-0001", "P-0002"], limited.Select(row => row.PosOrderNo).ToArray());

        // 禁全卷扫描（B23）：既无单号又无日期区间 → ArgumentException。
        await Assert.ThrowsAsync<ArgumentException>(() =>
            session.QueryOrdersAsync(new ArchiveQueryRequest(month, default, default, null, null, 10), CancellationToken.None));

        // QueryDetails：营业日区间分页（BusinessDate DESC, PosOrderNo, LineNo, DetailId）。
        var allDetails = await session.QueryDetailsAsync(new ArchiveDetailQuery(dataset.DateA, dataset.DateB, new ArchiveDetailFilter("All"), 0, 50), CancellationToken.None);
        Assert.Equal(8, allDetails.Count);
        Assert.Equal(dataset.Order3Id, allDetails[0].OrderId);
        Assert.Equal(dataset.DateB, allDetails[0].BusinessDate);
        Assert.Equal("牛肉面", allDetails[0].DishName);
        Assert.Equal(1.5m, allDetails[0].Qty);
        Assert.Equal(15.75m, allDetails[0].Amount);
        // 归档保真：OrderDetail.IsDeleted=true 的行（煎蛋）同样迁入卷内（8 行含 1 行 IsDeleted）。
        var deletedDetail = Assert.Single(allDetails, row => row.IsDeleted);
        Assert.Equal("煎蛋", deletedDetail.DishName);
        Assert.Equal(dataset.Order3Id, deletedDetail.OrderId);
        Assert.Equal(12m, allDetails.Sum(row => row.Qty));

        // 分页：Skip 1 / Take 2 与全量切片一致。
        var page = await session.QueryDetailsAsync(new ArchiveDetailQuery(dataset.DateA, dataset.DateB, new ArchiveDetailFilter("All"), 1, 2), CancellationToken.None);
        Assert.Equal(2, page.Count);
        Assert.Equal(allDetails[1].DetailId, page[0].DetailId);
        Assert.Equal(allDetails[2].DetailId, page[1].DetailId);

        // 筛选：Cancel / Void / Remind / Timeout 各 1 行；MealPeriod=Lunch 3 行；关键字 1 行。
        var cancel = await session.QueryDetailsAsync(new ArchiveDetailQuery(dataset.DateA, dataset.DateB, new ArchiveDetailFilter("Cancel"), 0, 50), CancellationToken.None);
        var cancelled = Assert.Single(cancel);
        Assert.Equal("鱼香肉丝", cancelled.DishName);
        Assert.Equal(2m, cancelled.CancelledQty);
        Assert.Equal(dataset.AtA.AddMinutes(3), cancelled.CancelAt);
        Assert.Equal("服务员A", cancelled.CancelBy);
        Assert.Equal("客人退菜", cancelled.CancelReason);

        var voidRows = await session.QueryDetailsAsync(new ArchiveDetailQuery(dataset.DateA, dataset.DateB, new ArchiveDetailFilter("Void"), 0, 50), CancellationToken.None);
        var voided = Assert.Single(voidRows);
        Assert.Equal("小笼包", voided.DishName);
        Assert.Equal(3, voided.VoidReasonCode);
        Assert.Equal("沽清", voided.VoidRemark);

        var remind = await session.QueryDetailsAsync(new ArchiveDetailQuery(dataset.DateA, dataset.DateB, new ArchiveDetailFilter("Remind"), 0, 50), CancellationToken.None);
        Assert.Single(remind);
        var timeout = await session.QueryDetailsAsync(new ArchiveDetailQuery(dataset.DateA, dataset.DateB, new ArchiveDetailFilter("Timeout"), 0, 50), CancellationToken.None);
        Assert.Equal(remind[0].DetailId, timeout[0].DetailId);
        Assert.True(timeout[0].IsTimeout);

        var lunch = await session.QueryDetailsAsync(new ArchiveDetailQuery(dataset.DateA, dataset.DateB, new ArchiveDetailFilter("All", "Lunch", null), 0, 50), CancellationToken.None);
        Assert.Equal(3, lunch.Count);
        var keyword = await session.QueryDetailsAsync(new ArchiveDetailQuery(dataset.DateA, dataset.DateB, new ArchiveDetailFilter("All", null, "宫保"), 0, 50), CancellationToken.None);
        Assert.Equal("宫保鸡丁", Assert.Single(keyword).DishName);

        // CountByBusinessDate / SumByBusinessDate。
        Assert.Equal(new ArchiveCounts(3, 8), await session.CountByBusinessDateAsync(dataset.DateA, dataset.DateB, new ArchiveDetailFilter("All"), CancellationToken.None));
        Assert.Equal(new ArchiveCounts(2, 6), await session.CountByBusinessDateAsync(dataset.DateA, dataset.DateA, new ArchiveDetailFilter("All"), CancellationToken.None));
        Assert.Equal(new ArchiveCounts(1, 1), await session.CountByBusinessDateAsync(dataset.DateA, dataset.DateB, new ArchiveDetailFilter("Cancel"), CancellationToken.None));

        var sumAll = await session.SumByBusinessDateAsync(dataset.DateA, dataset.DateB, new ArchiveDetailFilter("All"), CancellationToken.None);
        Assert.Equal(8, sumAll.Count);
        Assert.Equal(12m, sumAll.Qty);
        Assert.Equal(71m, sumAll.Amount);
        Assert.Equal(7, sumAll.AmountCount);
        var sumCancel = await session.SumByBusinessDateAsync(dataset.DateA, dataset.DateB, new ArchiveDetailFilter("Cancel"), CancellationToken.None);
        Assert.Equal(1, sumCancel.Count);
        Assert.Equal(2m, sumCancel.Qty);
        var sumVoid = await session.SumByBusinessDateAsync(dataset.DateA, dataset.DateB, new ArchiveDetailFilter("Void"), CancellationToken.None);
        Assert.Equal(2m, sumVoid.Qty);

        // IArchiveReadExtras：按单明细 / 导出流式（升序）/ 订单头流式。
        var extras = Assert.IsAssignableFrom<IArchiveReadExtras>(session);
        var order1Details = await extras.QueryDetailsByOrderIdAsync(month, dataset.Order1Id, CancellationToken.None);
        Assert.Equal([1, 2, 3], order1Details.Select(row => row.LineNo).ToArray());
        Assert.All(order1Details, row => Assert.Equal(dataset.Order1Id, row.OrderId));
        Assert.Equal(dataset.DateA, order1Details[0].BusinessDate);
        Assert.Equal("Dinner", order1Details[0].MealPeriod);
        Assert.Equal(dataset.AtA.AddMinutes(-20), order1Details[0].OrderCreateTime);

        var streamedDetails = new List<ArchiveDetailRow>();
        await foreach (var row in extras.StreamDetailsAscAsync(month, dataset.DateA, dataset.DateB, CancellationToken.None))
        {
            streamedDetails.Add(row);
        }

        Assert.Equal(8, streamedDetails.Count);
        for (var index = 1; index < streamedDetails.Count; index++)
        {
            var previous = streamedDetails[index - 1];
            var current = streamedDetails[index];
            var ordered = previous.BusinessDate < current.BusinessDate
                || (previous.BusinessDate == current.BusinessDate
                    && string.CompareOrdinal(previous.PosOrderNo, current.PosOrderNo) <= 0);
            Assert.True(ordered, $"明细导出流未按 BusinessDate/PosOrderNo 升序：{previous.PosOrderNo}@{previous.BusinessDate} → {current.PosOrderNo}@{current.BusinessDate}");
        }

        var streamedHeaders = new List<IReadOnlyDictionary<string, object?>>();
        await foreach (var header in extras.StreamOrderHeadersAsync(month, dataset.DateA, dataset.DateB, CancellationToken.None))
        {
            streamedHeaders.Add(header);
        }

        Assert.Equal(3, streamedHeaders.Count);
        Assert.Equal(["P-0001", "P-0002", "P-0003"], streamedHeaders.Select(header => (string)header["PosOrderNo"]!).ToArray());
        Assert.Equal("备注|含竖线\n第二行 \\ 反斜线", streamedHeaders[0]["Remark"]);
        Assert.Equal(25, streamedHeaders[0].Count);
        Assert.Equal(dataset.Order1Id, streamedHeaders[0]["OrderId"]);

        // 会话关闭后不可再用；参数边界。
        await session.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.CountByBusinessDateAsync(dataset.DateA, dataset.DateB, new ArchiveDetailFilter("All"), CancellationToken.None));

        await Assert.ThrowsAsync<ArgumentException>(() => store.OpenReadSessionAsync([], CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => store.OpenReadSessionAsync(["2026-07", "2026-08", "2026-09", "2026-10"], CancellationToken.None));
    }

    // ── ⑤ 校验：篡改 1 字段 → ChecksumMismatch ────────────────────────────────

    protected async Task VerifyTamperScenarioAsync()
    {
        var fixture = await GetFixtureAsync();
        var store = fixture.CreateStore();
        var dataset = fixture.Dataset;
        var month = dataset.VolumeMonth;
        await store.OpenOrCreateAsync(month, CancellationToken.None);
        await store.MoveBatchAsync(new MoveBatchRequest(month, ArchiveContractDataset.StoreId, dataset.OrderIds, dataset.DateA, dataset.DateB, dataset.AtA), CancellationToken.None);
        var descriptor = new ArchiveVolumeDescriptor(month, ArchiveContractDataset.StoreId, fixture.ExpectedLocation, fixture.ExpectedEngine);
        var probe = Assert.IsAssignableFrom<IArchiveVolumeStoreProbe>(store);
        await probe.SealAsync(descriptor, dataset.AtB.AddHours(1), CancellationToken.None);

        // 封卷前校验通过。
        Assert.True((await store.VerifyAsync(descriptor, CancellationToken.None)).Ok);

        // 篡改卷内 1 行明细的 DishName → Checksum 不一致。
        await fixture.TamperAsync(month);
        var verify = await store.VerifyAsync(descriptor, CancellationToken.None);
        Assert.False(verify.Ok);
        Assert.Equal(ArchiveVerifyFailureCodes.ChecksumMismatch, verify.FailureCode);
        Assert.NotNull(verify.Detail);
    }

    protected virtual async Task<IArchiveContractFixture> GetFixtureAsync()
    {
        if (_fixture is not null)
        {
            return _fixture;
        }

        var fixture = await CreateFixtureAsync();
        if (fixture is null)
        {
            throw new InvalidOperationException("夹具创建失败：SQL Server 不可达（[SqlServerFact] 应已在发现期 Skip）");
        }

        await fixture.PrepareAsync();
        _fixture = fixture;
        return _fixture;
    }
}

/// <summary>SQLite 实现合同测试（必跑）：<see cref="SqliteArchiveStore"/>。</summary>
public sealed class SqliteArchiveStoreContractTests : ArchiveStoreContractTestsBase
{
    protected override async Task<IArchiveContractFixture?> CreateFixtureAsync()
    {
        var dataset = ArchiveContractDataset.Create(ArchiveContractDataset.NewRandomMonth());
        return await SqliteArchiveContractFixture.CreateAsync(dataset);
    }

    [Fact]
    public Task OpenOrCreate_IsIdempotent_ReportsEngineAndLocation() => OpenOrCreateScenarioAsync();

    [Fact]
    public Task MoveBatch_IsIdempotent_AndCountBatchMatches() => MoveBatchScenarioAsync();

    [Fact]
    public Task Seal_WritesMetaAndFourIndexes_VerifyOk_AndRejectsFurtherWrites() => SealScenarioAsync();

    [Fact]
    public Task ReadSession_QueriesFiltersPagingSummaryAndExtras_ReturnExpectedRows() => ReadSessionScenarioAsync();

    [Fact]
    public Task Verify_DetectsTamperedRow_AsChecksumMismatch() => VerifyTamperScenarioAsync();
}

/// <summary>
/// SQL Server 实现合同测试（<see cref="SqlServerArchiveStore"/>，真实例 <c>KdsArchive_yyyy_MM</c>）：
/// 本机/环境变量 <c>KDS_ARCHIVE_SQLSERVER</c> 无可达 SQL Server 实例时整类用例 Skip（设计 §11.4 / B44）。
/// </summary>
public sealed class SqlServerArchiveStoreContractTests : ArchiveStoreContractTestsBase
{
    protected override async Task<IArchiveContractFixture?> CreateFixtureAsync()
    {
        var dataset = ArchiveContractDataset.Create(ArchiveContractDataset.NewRandomMonth());
        return await SqlServerArchiveContractFixture.TryCreateAsync(dataset);
    }

    [SqlServerFact]
    public Task OpenOrCreate_IsIdempotent_ReportsEngineAndLocation() => OpenOrCreateScenarioAsync();

    [SqlServerFact]
    public Task MoveBatch_IsIdempotent_AndCountBatchMatches() => MoveBatchScenarioAsync();

    [SqlServerFact]
    public Task Seal_WritesMetaAndFourIndexes_VerifyOk_AndRejectsFurtherWrites() => SealScenarioAsync();

    [SqlServerFact]
    public Task ReadSession_QueriesFiltersPagingSummaryAndExtras_ReturnExpectedRows() => ReadSessionScenarioAsync();

    [SqlServerFact]
    public Task Verify_DetectsTamperedRow_AsChecksumMismatch() => VerifyTamperScenarioAsync();
}

/// <summary>
/// <c>B44</c> 双引擎结果集逐字段相同（设计 §12 / §11.4）：同一造数（3 单 8 明细 5 日志）分别写入 SQLite 卷文件与 SQL Server 归档库，
/// 比较封卷 Checksum / 行数、订单头查询、明细查询（全量 + 分页 + 筛选）、汇总与校验结果逐字段相同。无 SQL Server 实例 → Skip。
/// </summary>
public sealed class ArchiveStoreDualEngineContractTests : IAsyncLifetime
{
    private ArchiveContractDataset? _dataset;
    private SqliteArchiveContractFixture? _sqlite;
    private SqlServerArchiveContractFixture? _sqlServer;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_sqlite is not null)
        {
            await _sqlite.DisposeAsync().ConfigureAwait(false);
        }

        if (_sqlServer is not null)
        {
            await _sqlServer.DisposeAsync().ConfigureAwait(false);
        }
    }

    [SqlServerFact]
    public async Task B44_DualEngine_SealChecksum_And_QueryResultSets_AreFieldByFieldEqual()
    {
        await EnsureFixturesAsync();
        var dataset = _dataset!;
        var month = dataset.VolumeMonth;
        var sqliteFixture = _sqlite!;
        var sqlServerFixture = _sqlServer!;

        var sqliteStore = sqliteFixture.CreateStore();
        var sqlServerStore = sqlServerFixture.CreateStore();
        var request = new MoveBatchRequest(month, ArchiveContractDataset.StoreId, dataset.OrderIds, dataset.DateA, dataset.DateB, dataset.AtA);
        var sealedAt = dataset.AtB.AddHours(2);
        var descriptor = new ArchiveVolumeDescriptor(month, ArchiveContractDataset.StoreId, sqliteFixture.ExpectedLocation, sqliteFixture.ExpectedEngine);

        await sqliteStore.OpenOrCreateAsync(month, CancellationToken.None);
        await sqlServerStore.OpenOrCreateAsync(month, CancellationToken.None);

        var sqliteMove = await sqliteStore.MoveBatchAsync(request, CancellationToken.None);
        var sqlServerMove = await sqlServerStore.MoveBatchAsync(request, CancellationToken.None);
        Assert.Equal(sqliteMove, sqlServerMove);

        // SQL Server 同实例跨库单事务：MoveBatchAsync 内已删主库明细（SQLite 留给 ArchiveMoveService 走 EF）。
        Assert.Equal(0, await sqlServerFixture.ReadMainDetailCountAsync(CancellationToken.None));

        Assert.Equal(
            await sqliteStore.CountBatchAsync(month, dataset.OrderIds, CancellationToken.None),
            await sqlServerStore.CountBatchAsync(month, dataset.OrderIds, CancellationToken.None));

        var sqliteSeal = await ((IArchiveVolumeStoreProbe)sqliteStore).SealAsync(descriptor, sealedAt, CancellationToken.None);
        var sqlServerSeal = await ((IArchiveVolumeStoreProbe)sqlServerStore).SealAsync(
            descriptor with { FilePath = sqlServerFixture.ExpectedLocation, Engine = sqlServerFixture.ExpectedEngine },
            sealedAt,
            CancellationToken.None);

        // 封卷结果逐字段相同（SizeBytes 按引擎口径不同：SQLite 文件字节 / SQL Server 数据文件字节）。
        Assert.Equal(sqliteSeal.VolumeMonth, sqlServerSeal.VolumeMonth);
        Assert.Equal(sqliteSeal.RowCountOrder, sqlServerSeal.RowCountOrder);
        Assert.Equal(sqliteSeal.RowCountDetail, sqlServerSeal.RowCountDetail);
        Assert.Equal(sqliteSeal.Checksum, sqlServerSeal.Checksum);
        Assert.Equal(sqliteSeal.SealedAt, sqlServerSeal.SealedAt);
        Assert.Equal(3, sqlServerSeal.RowCountOrder);
        Assert.Equal(8, sqlServerSeal.RowCountDetail);
        Assert.True(sqliteSeal.SizeBytes > 0);
        Assert.True(sqlServerSeal.SizeBytes > 0);

        Assert.Equal(
            await sqliteStore.VerifyAsync(descriptor, CancellationToken.None),
            await sqlServerStore.VerifyAsync(
                descriptor with { FilePath = sqlServerFixture.ExpectedLocation, Engine = sqlServerFixture.ExpectedEngine },
                CancellationToken.None));

        await using var sqliteSession = await sqliteStore.OpenReadSessionAsync([month], CancellationToken.None);
        await using var sqlServerSession = await sqlServerStore.OpenReadSessionAsync([month], CancellationToken.None);

        // 订单头结果集逐字段相同（按单号 / 按日期区间 / 带 Limit）。
        var sqliteByNo = await sqliteSession.QueryOrdersAsync(new ArchiveQueryRequest(month, default, default, "P-0002", null, 10), CancellationToken.None);
        var sqlServerByNo = await sqlServerSession.QueryOrdersAsync(new ArchiveQueryRequest(month, default, default, "P-0002", null, 10), CancellationToken.None);
        Assert.Equal(sqliteByNo, sqlServerByNo);

        var sqliteByDate = await sqliteSession.QueryOrdersAsync(new ArchiveQueryRequest(month, dataset.DateA, dataset.DateB, null, null, 10), CancellationToken.None);
        var sqlServerByDate = await sqlServerSession.QueryOrdersAsync(new ArchiveQueryRequest(month, dataset.DateA, dataset.DateB, null, null, 10), CancellationToken.None);
        Assert.Equal(3, sqliteByDate.Count);
        Assert.Equal(sqliteByDate, sqlServerByDate);

        var sqliteLimited = await sqliteSession.QueryOrdersAsync(new ArchiveQueryRequest(month, dataset.DateA, dataset.DateB, null, null, 2), CancellationToken.None);
        var sqlServerLimited = await sqlServerSession.QueryOrdersAsync(new ArchiveQueryRequest(month, dataset.DateA, dataset.DateB, null, null, 2), CancellationToken.None);
        Assert.Equal(sqliteLimited, sqlServerLimited);

        // 明细结果集逐字段相同（全量 / 分页 / 各筛选）。
        foreach (var filter in new[]
        {
            new ArchiveDetailFilter("All"),
            new ArchiveDetailFilter("Cancel"),
            new ArchiveDetailFilter("Void"),
            new ArchiveDetailFilter("Remind"),
            new ArchiveDetailFilter("Timeout"),
            new ArchiveDetailFilter("All", "Lunch", null),
            new ArchiveDetailFilter("All", null, "宫保"),
        })
        {
            var query = new ArchiveDetailQuery(dataset.DateA, dataset.DateB, filter, 0, 50);
            var sqliteRows = await sqliteSession.QueryDetailsAsync(query, CancellationToken.None);
            var sqlServerRows = await sqlServerSession.QueryDetailsAsync(query, CancellationToken.None);
            Assert.Equal(sqliteRows, sqlServerRows);
        }

        var sqlitePage = await sqliteSession.QueryDetailsAsync(new ArchiveDetailQuery(dataset.DateA, dataset.DateB, new ArchiveDetailFilter("All"), 1, 2), CancellationToken.None);
        var sqlServerPage = await sqlServerSession.QueryDetailsAsync(new ArchiveDetailQuery(dataset.DateA, dataset.DateB, new ArchiveDetailFilter("All"), 1, 2), CancellationToken.None);
        Assert.Equal(sqlitePage, sqlServerPage);

        // 计数 / 汇总逐字段相同。
        foreach (var filter in new[] { new ArchiveDetailFilter("All"), new ArchiveDetailFilter("Cancel"), new ArchiveDetailFilter("Void") })
        {
            Assert.Equal(
                await sqliteSession.CountByBusinessDateAsync(dataset.DateA, dataset.DateB, filter, CancellationToken.None),
                await sqlServerSession.CountByBusinessDateAsync(dataset.DateA, dataset.DateB, filter, CancellationToken.None));
            Assert.Equal(
                await sqliteSession.SumByBusinessDateAsync(dataset.DateA, dataset.DateB, filter, CancellationToken.None),
                await sqlServerSession.SumByBusinessDateAsync(dataset.DateA, dataset.DateB, filter, CancellationToken.None));
        }

        // 导出流式（IArchiveReadExtras）逐字段相同。
        var sqliteExtras = Assert.IsAssignableFrom<IArchiveReadExtras>(sqliteSession);
        var sqlServerExtras = Assert.IsAssignableFrom<IArchiveReadExtras>(sqlServerSession);

        Assert.Equal(
            await sqliteExtras.QueryDetailsByOrderIdAsync(month, dataset.Order1Id, CancellationToken.None),
            await sqlServerExtras.QueryDetailsByOrderIdAsync(month, dataset.Order1Id, CancellationToken.None));

        Assert.Equal(
            await NormalizeAsync(sqliteExtras.StreamDetailsAscAsync(month, dataset.DateA, dataset.DateB, CancellationToken.None)),
            await NormalizeAsync(sqlServerExtras.StreamDetailsAscAsync(month, dataset.DateA, dataset.DateB, CancellationToken.None)));

        Assert.Equal(
            await NormalizeHeadersAsync(sqliteExtras.StreamOrderHeadersAsync(month, dataset.DateA, dataset.DateB, CancellationToken.None)),
            await NormalizeHeadersAsync(sqlServerExtras.StreamOrderHeadersAsync(month, dataset.DateA, dataset.DateB, CancellationToken.None)));
    }

    private async Task EnsureFixturesAsync()
    {
        if (_sqlite is not null && _sqlServer is not null)
        {
            return;
        }

        var dataset = ArchiveContractDataset.Create(ArchiveContractDataset.NewRandomMonth());
        var sqlServer = await SqlServerArchiveContractFixture.TryCreateAsync(dataset);
        if (sqlServer is null)
        {
            throw new InvalidOperationException("夹具创建失败：SQL Server 不可达（[SqlServerFact] 应已在发现期 Skip）");
        }

        _dataset = dataset;
        _sqlite = await SqliteArchiveContractFixture.CreateAsync(dataset);
        _sqlServer = sqlServer;
        await _sqlite.PrepareAsync();
        await _sqlServer.PrepareAsync();
    }

    private static async Task<List<string>> NormalizeAsync(IAsyncEnumerable<ArchiveDetailRow> rows)
    {
        var lines = new List<string>();
        await foreach (var row in rows)
        {
            lines.Add(string.Join(
                "|",
                row.DetailId,
                row.OrderId,
                row.PosOrderNo,
                row.LineNo,
                ArchiveChecksum.Normalize(row.DishName),
                ArchiveChecksum.Normalize(row.Qty),
                ArchiveChecksum.Normalize(row.Amount),
                ArchiveChecksum.Normalize(row.BusinessDate),
                ArchiveChecksum.Normalize(row.MealPeriod),
                ArchiveChecksum.Normalize(row.OrderCreateTime)));
        }

        return lines;
    }

    private static async Task<List<string>> NormalizeHeadersAsync(IAsyncEnumerable<IReadOnlyDictionary<string, object?>> headers)
    {
        var lines = new List<string>();
        await foreach (var header in headers)
        {
            lines.Add(string.Join(
                "|",
                header.Select(pair => pair.Key + "=" + ArchiveChecksum.Normalize(pair.Value))));
        }

        return lines;
    }
}
