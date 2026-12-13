using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kds.Infrastructure.Persistence.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ArchiveVolume",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreId = table.Column<Guid>(type: "TEXT", nullable: false),
                    VolumeMonth = table.Column<string>(type: "TEXT", maxLength: 7, nullable: false),
                    BusinessDateFrom = table.Column<DateOnly>(type: "TEXT", nullable: true),
                    BusinessDateTo = table.Column<DateOnly>(type: "TEXT", nullable: true),
                    FileName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    FilePath = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    Engine = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "Sqlite"),
                    RowCount = table.Column<int>(type: "INTEGER", nullable: true),
                    SizeBytes = table.Column<long>(type: "INTEGER", nullable: true),
                    Checksum = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    Status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "Writing"),
                    LastMovedBusinessDate = table.Column<DateOnly>(type: "TEXT", nullable: true),
                    SealedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    HqUploadedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    HqRecordCount = table.Column<int>(type: "INTEGER", nullable: true),
                    DeletedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ArchiveVolume", x => x.Uid);
                });

            migrationBuilder.CreateTable(
                name: "CallLog",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreId = table.Column<Guid>(type: "TEXT", nullable: false),
                    OrderId = table.Column<Guid>(type: "TEXT", nullable: true),
                    TableId = table.Column<Guid>(type: "TEXT", nullable: true),
                    TableCodeSnapshot = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    TerminalId = table.Column<Guid>(type: "TEXT", nullable: true),
                    OperatorName = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    TriggerSource = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "Manual"),
                    RenderedText = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    TemplateKind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    Lang = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    TtsProvider = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    SpeakResult = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "Skipped"),
                    ErrorMessage = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    BusinessDate = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CallLog", x => x.Uid);
                });

            migrationBuilder.CreateTable(
                name: "DailyDimStat",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreId = table.Column<Guid>(type: "TEXT", nullable: false),
                    StatDate = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    Dimension = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    DimKey = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false),
                    DimNameSnapshot = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    OrderCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    DetailCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    TotalQty = table.Column<decimal>(type: "TEXT", precision: 18, scale: 3, nullable: false, defaultValue: 0m),
                    OutputQty = table.Column<decimal>(type: "TEXT", precision: 18, scale: 3, nullable: false, defaultValue: 0m),
                    CancelledQty = table.Column<decimal>(type: "TEXT", precision: 18, scale: 3, nullable: false, defaultValue: 0m),
                    CancelledAmount = table.Column<decimal>(type: "TEXT", precision: 18, scale: 4, nullable: false, defaultValue: 0m),
                    RemindCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    RemindQty = table.Column<decimal>(type: "TEXT", precision: 18, scale: 3, nullable: false, defaultValue: 0m),
                    TimeoutQty = table.Column<decimal>(type: "TEXT", precision: 18, scale: 3, nullable: false, defaultValue: 0m),
                    VoidQty = table.Column<decimal>(type: "TEXT", precision: 18, scale: 3, nullable: false, defaultValue: 0m),
                    VoidAmount = table.Column<decimal>(type: "TEXT", precision: 18, scale: 4, nullable: false, defaultValue: 0m),
                    AvgElapsedSeconds = table.Column<int>(type: "INTEGER", nullable: true),
                    SumElapsedSeconds = table.Column<long>(type: "INTEGER", nullable: false, defaultValue: 0L),
                    ElapsedCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    P90ElapsedSeconds = table.Column<int>(type: "INTEGER", nullable: true),
                    TimeoutCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    CancelledCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    GiftCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    GiftQty = table.Column<decimal>(type: "TEXT", precision: 18, scale: 3, nullable: false, defaultValue: 0m),
                    HqUploadedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CalcVersion = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 1)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DailyDimStat", x => x.Uid);
                });

            migrationBuilder.CreateTable(
                name: "DailyStoreStat",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreId = table.Column<Guid>(type: "TEXT", nullable: false),
                    StatDate = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    OrderCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    DetailCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    TotalQty = table.Column<decimal>(type: "TEXT", precision: 18, scale: 3, nullable: false, defaultValue: 0m),
                    OutputQty = table.Column<decimal>(type: "TEXT", precision: 18, scale: 3, nullable: false, defaultValue: 0m),
                    CancelledCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    CancelledQty = table.Column<decimal>(type: "TEXT", precision: 18, scale: 3, nullable: false, defaultValue: 0m),
                    CancelledAmount = table.Column<decimal>(type: "TEXT", precision: 18, scale: 4, nullable: false, defaultValue: 0m),
                    RemindCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    RemindQty = table.Column<decimal>(type: "TEXT", precision: 18, scale: 3, nullable: false, defaultValue: 0m),
                    GiftCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    GiftQty = table.Column<decimal>(type: "TEXT", precision: 18, scale: 3, nullable: false, defaultValue: 0m),
                    GuestCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    TableCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    AvgElapsedSeconds = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    SumElapsedSeconds = table.Column<long>(type: "INTEGER", nullable: false, defaultValue: 0L),
                    ElapsedCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    P50ElapsedSeconds = table.Column<int>(type: "INTEGER", nullable: true),
                    P90ElapsedSeconds = table.Column<int>(type: "INTEGER", nullable: true),
                    MaxElapsedSeconds = table.Column<int>(type: "INTEGER", nullable: true),
                    ElapsedBuckets = table.Column<string>(type: "TEXT", nullable: true),
                    TimeoutCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    TimeoutQty = table.Column<decimal>(type: "TEXT", precision: 18, scale: 3, nullable: false, defaultValue: 0m),
                    TimeoutRate = table.Column<decimal>(type: "TEXT", precision: 5, scale: 4, nullable: false, defaultValue: 0m),
                    SumWaitBeforeBumpSeconds = table.Column<long>(type: "INTEGER", nullable: true),
                    SkipDoneCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    VoidCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    VoidQty = table.Column<decimal>(type: "TEXT", precision: 18, scale: 3, nullable: false, defaultValue: 0m),
                    VoidAmount = table.Column<decimal>(type: "TEXT", precision: 18, scale: 4, nullable: false, defaultValue: 0m),
                    UndoCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    UndoRate = table.Column<decimal>(type: "TEXT", precision: 5, scale: 4, nullable: false, defaultValue: 0m),
                    CrossDayOpenCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    CrossDayClosedCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    HqUploadedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CalcVersion = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 1)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DailyStoreStat", x => x.Uid);
                });

            migrationBuilder.CreateTable(
                name: "DiningTable",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ExternalTableId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    TableCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    TableName = table.Column<string>(type: "TEXT", nullable: true),
                    AreaName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    SeatCount = table.Column<int>(type: "INTEGER", nullable: true),
                    SortOrder = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    IsEnabled = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    IsAutoCreated = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DiningTable", x => x.Uid);
                });

            migrationBuilder.CreateTable(
                name: "DishItem",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ItemCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    ItemName = table.Column<string>(type: "TEXT", nullable: false),
                    SearchIndex = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    DishTypeId = table.Column<Guid>(type: "TEXT", nullable: true),
                    SaleMode = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "ByPiece"),
                    QtyStep = table.Column<decimal>(type: "TEXT", precision: 18, scale: 3, nullable: false, defaultValue: 1m),
                    Unit = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    TotalTimeoutSeconds = table.Column<int>(type: "INTEGER", nullable: true),
                    StageStandardSeconds = table.Column<string>(type: "TEXT", nullable: true),
                    IsEnabled = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    SortOrder = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    DefaultSpec = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    Price = table.Column<decimal>(type: "TEXT", precision: 18, scale: 3, nullable: true),
                    IsSoldOut = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DishItem", x => x.Uid);
                });

            migrationBuilder.CreateTable(
                name: "DishType",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreId = table.Column<Guid>(type: "TEXT", nullable: false),
                    TypeCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    TypeName = table.Column<string>(type: "TEXT", nullable: false),
                    ParentTypeId = table.Column<Guid>(type: "TEXT", nullable: true),
                    SortOrder = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    DefaultStagePath = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true),
                    DefaultStageStandardSeconds = table.Column<string>(type: "TEXT", nullable: true),
                    DefaultTotalTimeoutSeconds = table.Column<int>(type: "INTEGER", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DishType", x => x.Uid);
                });

            migrationBuilder.CreateTable(
                name: "EventLog",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreId = table.Column<Guid>(type: "TEXT", nullable: false),
                    EventId = table.Column<Guid>(type: "TEXT", nullable: false),
                    EventType = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    PosSource = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    Payload = table.Column<string>(type: "TEXT", nullable: false),
                    ProtocolVersion = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    SourceTimestamp = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    TraceId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    ProcessStatus = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "Pending"),
                    ErrorCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    ErrorMessage = table.Column<string>(type: "TEXT", nullable: true),
                    ReceivedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    ProcessedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EventLog", x => x.Uid);
                });

            migrationBuilder.CreateTable(
                name: "LoginLog",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreId = table.Column<Guid>(type: "TEXT", nullable: false),
                    UserName = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    UserId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Success = table.Column<bool>(type: "INTEGER", nullable: false),
                    FailReason = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    IpAddress = table.Column<string>(type: "TEXT", maxLength: 45, nullable: true),
                    UserAgent = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                    SessionId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    OccurredAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LoginLog", x => x.Uid);
                });

            migrationBuilder.CreateTable(
                name: "OperationLog",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreId = table.Column<Guid>(type: "TEXT", nullable: false),
                    TerminalId = table.Column<Guid>(type: "TEXT", nullable: true),
                    OperatorName = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    Action = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    OrderId = table.Column<Guid>(type: "TEXT", nullable: true),
                    DetailId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Stage = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    FromStage = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    ToStage = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    FromStatus = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    ToStatus = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    Qty = table.Column<decimal>(type: "TEXT", precision: 18, scale: 3, nullable: true),
                    VersionAt = table.Column<int>(type: "INTEGER", nullable: true),
                    IsUndoable = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    RevertedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    RevertedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    BatchUid = table.Column<Guid>(type: "TEXT", nullable: true),
                    RedoOfOperationUid = table.Column<Guid>(type: "TEXT", nullable: true),
                    RedoAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    ClientEventId = table.Column<Guid>(type: "TEXT", nullable: true),
                    BeforeState = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    AfterState = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    Result = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "Success"),
                    Remark = table.Column<string>(type: "TEXT", nullable: true),
                    BusinessDate = table.Column<DateOnly>(type: "TEXT", nullable: true),
                    OccurredAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OperationLog", x => x.Uid);
                });

            migrationBuilder.CreateTable(
                name: "OrderHeader",
                columns: table => new
                {
                    OrderId = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PosOrderNo = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    OrderType = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "DineIn"),
                    GuestCount = table.Column<int>(type: "INTEGER", nullable: true),
                    TableUids = table.Column<string>(type: "TEXT", nullable: true),
                    PosSource = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    IsSharedTable = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    IsHeld = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    OrderCreateTime = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    ReceivedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    BusinessDate = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    MealPeriod = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    Remark = table.Column<string>(type: "TEXT", nullable: true),
                    OrderStatus = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false, defaultValue: "Normal"),
                    Version = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    HqUploadedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrderHeader", x => x.OrderId);
                });

            migrationBuilder.CreateTable(
                name: "OutboxMessage",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreId = table.Column<Guid>(type: "TEXT", nullable: false),
                    TargetKind = table.Column<string>(type: "TEXT", maxLength: 8, nullable: false, defaultValue: "Pos"),
                    EventType = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Payload = table.Column<string>(type: "TEXT", nullable: false),
                    IdempotencyKey = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "Pending"),
                    RetryCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    NextRetryAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    LastError = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    SentAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OutboxMessage", x => x.Uid);
                });

            migrationBuilder.CreateTable(
                name: "PrinterConfig",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PrinterName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Model = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    ConnectionType = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "Network"),
                    PrinterHost = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    PrinterPort = table.Column<int>(type: "INTEGER", nullable: true, defaultValue: 9100),
                    ExecutorTerminalId = table.Column<Guid>(type: "TEXT", nullable: true),
                    OwnerStationId = table.Column<Guid>(type: "TEXT", nullable: true),
                    PaperWidth = table.Column<string>(type: "TEXT", maxLength: 8, nullable: false, defaultValue: "Mm58"),
                    Encoding = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false, defaultValue: "GB18030"),
                    RenderMode = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "Image"),
                    IsEnabled = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    LastSeenAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrinterConfig", x => x.Uid);
                });

            migrationBuilder.CreateTable(
                name: "PrintJob",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreId = table.Column<Guid>(type: "TEXT", nullable: false),
                    DetailId = table.Column<Guid>(type: "TEXT", nullable: true),
                    OrderId = table.Column<Guid>(type: "TEXT", nullable: true),
                    StationId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Stage = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    Trigger = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    PrinterId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ExecutorTerminalId = table.Column<Guid>(type: "TEXT", nullable: true),
                    TemplateId = table.Column<Guid>(type: "TEXT", nullable: true),
                    TemplateVersion = table.Column<int>(type: "INTEGER", nullable: true),
                    RenderMode = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "Image"),
                    ContentSnapshot = table.Column<string>(type: "TEXT", nullable: false),
                    PrintIndex = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 1),
                    IdempotencyKey = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "Pending"),
                    Priority = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    RetryCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    LeaseUntil = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    ErrorMessage = table.Column<string>(type: "TEXT", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrintJob", x => x.Uid);
                });

            migrationBuilder.CreateTable(
                name: "PrintRule",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreId = table.Column<Guid>(type: "TEXT", nullable: false),
                    StationId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Stage = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Trigger = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false, defaultValue: "OnStageComplete"),
                    TemplateId = table.Column<Guid>(type: "TEXT", nullable: true),
                    PrinterId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Copies = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 1),
                    IsEnabled = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrintRule", x => x.Uid);
                });

            migrationBuilder.CreateTable(
                name: "PrintTemplate",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreId = table.Column<Guid>(type: "TEXT", nullable: false),
                    TemplateName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    TemplateKind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false, defaultValue: "ItemSlip"),
                    TasteLayout = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "OwnLine"),
                    Lang = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "zh-CN"),
                    BodyHtml = table.Column<string>(type: "TEXT", nullable: false),
                    Variables = table.Column<string>(type: "TEXT", nullable: true),
                    Version = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 1),
                    IsDefault = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrintTemplate", x => x.Uid);
                });

            migrationBuilder.CreateTable(
                name: "ScreenLangPack",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreId = table.Column<Guid>(type: "TEXT", nullable: false),
                    TerminalId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Lang = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    PackJson = table.Column<string>(type: "TEXT", nullable: false),
                    Version = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 1),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ScreenLangPack", x => x.Uid);
                });

            migrationBuilder.CreateTable(
                name: "SoldOutLog",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreId = table.Column<Guid>(type: "TEXT", nullable: false),
                    DishItemId = table.Column<Guid>(type: "TEXT", nullable: false),
                    DishTypeId = table.Column<Guid>(type: "TEXT", nullable: true),
                    DishNameSnapshot = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    SoldOutType = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "UntilManual"),
                    LimitQty = table.Column<decimal>(type: "TEXT", precision: 18, scale: 3, nullable: true),
                    SoldQty = table.Column<decimal>(type: "TEXT", precision: 18, scale: 3, nullable: false, defaultValue: 0m),
                    ReasonCode = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    Remark = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    StartAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    EndAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    EndReason = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    Status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "Requested"),
                    RequestedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    RequestedFrom = table.Column<string>(type: "TEXT", maxLength: 8, nullable: false, defaultValue: "Kds"),
                    ApprovedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    ApprovedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    BusinessDate = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SoldOutLog", x => x.Uid);
                });

            migrationBuilder.CreateTable(
                name: "Station",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreId = table.Column<Guid>(type: "TEXT", nullable: false),
                    StationCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    SortOrder = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    IncludeTypeIds = table.Column<string>(type: "TEXT", nullable: true),
                    ExcludeItemIds = table.Column<string>(type: "TEXT", nullable: true),
                    IncludeItemIds = table.Column<string>(type: "TEXT", nullable: true),
                    IsEnabled = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    EnableVoice = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Station", x => x.Uid);
                });

            migrationBuilder.CreateTable(
                name: "StoreConfig",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreId = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    StoreName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    EnableWorkflowState = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    FlowMode = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "Auto"),
                    DefaultTotalTimeoutSeconds = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 1200),
                    WarnRatio = table.Column<decimal>(type: "TEXT", precision: 5, scale: 2, nullable: false, defaultValue: 0.8m),
                    TreatPlacedAsFired = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    HoldPauseCounting = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    AllowKitchenCancel = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    SoldOutMode = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false, defaultValue: "PosConfirm"),
                    EnableUndo = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    UndoWindowSeconds = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 120),
                    UndoScope = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false, defaultValue: "PerDetail"),
                    UndoRequireSameOperator = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    UndoPrintVoidSlip = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    EnableManageUndo = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    DefaultLang = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "zh-CN"),
                    MainLang = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "zh-CN"),
                    BusinessDayStartHour = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 6),
                    MealPeriods = table.Column<string>(type: "TEXT", nullable: true),
                    FirstBusinessDate = table.Column<DateOnly>(type: "TEXT", nullable: true),
                    MaintenanceWindowStartMinute = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 30),
                    CrossDayHandleMode = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false, defaultValue: "MarkOnly"),
                    CrossDayAutoCloseDays = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 1),
                    CrossDayPromptOnSwitch = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    OrderRetentionDays = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 90),
                    OrderHeaderRetentionDays = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 365),
                    AutoCleanupEnabled = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    ArchiveEnabled = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    StatAggregateHour = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 3),
                    LocalHistoryMode = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false, defaultValue: "MoveToArchive"),
                    LocalBufferDaysAfterUpload = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 30),
                    CleanupHour = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 4),
                    DbSizeWarnMb = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 2048),
                    LogRetentionDays = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 30),
                    LogMaxTotalMb = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 2048),
                    LogCompressAfterDays = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 7),
                    CrashLogRetentionDays = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 90),
                    LogLevel = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "Information"),
                    SlowQueryThresholdMs = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 200),
                    DbLogWarnMb = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 2048),
                    SqlServerRecoveryMode = table.Column<string>(type: "TEXT", maxLength: 8, nullable: false, defaultValue: "SIMPLE"),
                    ScreenSessionDays = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 30),
                    ScreenTokenRotation = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    AdminSessionIdleMinutes = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 30),
                    AdminSessionAbsoluteHours = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 12),
                    AllowScreenPinLogin = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    LoginLockoutCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 5),
                    LoginLockoutMinutes = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 15),
                    PasswordMinLength = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 8),
                    PasswordRequireComplex = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    StaffSource = table.Column<string>(type: "TEXT", maxLength: 24, nullable: false, defaultValue: "Local"),
                    PosRoleMapJson = table.Column<string>(type: "TEXT", nullable: true),
                    PosStaffSyncIntervalMinutes = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 60),
                    HqUploadEnabled = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    HqUploadScope = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false, defaultValue: "StatOnly"),
                    HqEndpoint = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    HqStoreToken = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    HqApiVersion = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 1),
                    HqBatchSize = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 500),
                    HqTimeoutSeconds = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 30),
                    HqCompress = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    HqRetryMaxCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 10),
                    HqUploadIntervalMinutes = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 5),
                    HqInsecureTransportAllowed = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    PollingIntervalSeconds = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 15),
                    PushSilenceSeconds = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 30),
                    DataStaleSeconds = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 90),
                    HeartbeatThresholdSeconds = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 60),
                    RevisionHistorySize = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 300),
                    CompareDivisorMode = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false, defaultValue: "EffectiveDays"),
                    TtsProvider = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false, defaultValue: "Console"),
                    CallCooldownSeconds = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 30),
                    CallQuietHours = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true),
                    CallAutoOnAllExpo = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    TtsVolume = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 100),
                    TtsRate = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StoreConfig", x => x.Uid);
                });

            migrationBuilder.CreateTable(
                name: "TerminalConfig",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreId = table.Column<Guid>(type: "TEXT", nullable: false),
                    TerminalCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    TerminalName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    TerminalType = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false, defaultValue: "Station"),
                    Role = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    VisibleStages = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true),
                    StationIds = table.Column<string>(type: "TEXT", nullable: true),
                    TableIds = table.Column<string>(type: "TEXT", nullable: true),
                    TableAreaIds = table.Column<string>(type: "TEXT", nullable: true),
                    BaseGroupMode = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false, defaultValue: "TableMode"),
                    DefaultView = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false, defaultValue: "BaseGroupView"),
                    LastActiveView = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    CurrentLang = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "zh-CN"),
                    PageSize = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 20),
                    ItemView_DetailMode = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false, defaultValue: "SinglePortion"),
                    ItemView_SortMode = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false, defaultValue: "TableFirst"),
                    SingleView_SortMode = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false, defaultValue: "WaitDuration"),
                    SingleView_HideCancelled = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    TableView_SortMode = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false, defaultValue: "TableOrder"),
                    FixDishPosition = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    CardSize = table.Column<string>(type: "TEXT", maxLength: 4, nullable: false, defaultValue: "S"),
                    DishSortMode = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "OrderSeq"),
                    ShowCompleted = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    ConfirmWholeTable = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    HoldFireCountdown = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    SearchBumpWholeTable = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    CallRepeatCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 1),
                    SndNewOrder = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    SndFire = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    SndRemind = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    SndBumpSuccess = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    SndCall = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    PrintItemSlipOnBump = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    Merge_DiffOrder = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    Merge_DiffFlavor = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    Merge_DineInTakeaway = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    Merge_ComboAndNormal = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    Merge_Timeout = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    Merge_Rush = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    Merge_Hold = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    Merge_Topping_Prep = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    Merge_Topping_Cook = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    Merge_Topping_Expo = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    MergeRuleByStageJson = table.Column<string>(type: "TEXT", nullable: true),
                    Merge_LinkedTable = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    Merge_LinkedTable_CrossArea = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    EnableOperate = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    IsEnabled = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    EnablePrint = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    EnableReprint = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    PrintPriority = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    StaffName = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    PaneLayout = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "Single"),
                    EnableVoice = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    EnableCall = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    DeviceKey = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    AppliedConfigVersion = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    ConfigVersion = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 1),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TerminalConfig", x => x.Uid);
                });

            migrationBuilder.CreateTable(
                name: "TerminalPane",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    TerminalId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PaneIndex = table.Column<int>(type: "INTEGER", nullable: false),
                    StationIds = table.Column<string>(type: "TEXT", nullable: false),
                    PaneTitle = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    SortMode = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false, defaultValue: "WaitDuration"),
                    WidthWeight = table.Column<decimal>(type: "TEXT", precision: 5, scale: 2, nullable: false, defaultValue: 1.0m),
                    DefaultFilter = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TerminalPane", x => x.Uid);
                });

            migrationBuilder.CreateTable(
                name: "UserAccount",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreId = table.Column<Guid>(type: "TEXT", nullable: false),
                    UserName = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    DisplayName = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    AccountType = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "Admin"),
                    Role = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    PasswordHash = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    PasswordSalt = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    PasswordIterations = table.Column<int>(type: "INTEGER", nullable: true),
                    MustChangePassword = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    PasswordUpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    IsEnabled = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    IsRosterVisible = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    Phone = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    FailedLoginCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    LockedUntil = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    LastLoginAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    Remark = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    Position = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    Source = table.Column<string>(type: "TEXT", maxLength: 8, nullable: false, defaultValue: "Local"),
                    ExternalId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    SyncedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    RoleOverriddenByAdmin = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserAccount", x => x.Uid);
                });

            migrationBuilder.CreateTable(
                name: "VoiceTemplate",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreId = table.Column<Guid>(type: "TEXT", nullable: false),
                    TemplateKind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Lang = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "zh-CN"),
                    Body = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    Variables = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    Version = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 1),
                    IsEnabled = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VoiceTemplate", x => x.Uid);
                });

            migrationBuilder.CreateTable(
                name: "Workflow",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Scope = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "Item"),
                    ScopeId = table.Column<Guid>(type: "TEXT", nullable: false),
                    StagePath = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false, defaultValue: "Prep,Cook,Expo"),
                    StageStandardSeconds = table.Column<string>(type: "TEXT", nullable: true),
                    IsEnabled = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Workflow", x => x.Uid);
                });

            migrationBuilder.CreateTable(
                name: "OrderDetail",
                columns: table => new
                {
                    DetailId = table.Column<Guid>(type: "TEXT", nullable: false),
                    OrderId = table.Column<Guid>(type: "TEXT", nullable: false),
                    TableId = table.Column<Guid>(type: "TEXT", nullable: false),
                    LineNo = table.Column<int>(type: "INTEGER", nullable: false),
                    DishItemId = table.Column<Guid>(type: "TEXT", nullable: true),
                    DishName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Spec = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    Taste = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    Method = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    Qty = table.Column<decimal>(type: "TEXT", precision: 18, scale: 3, nullable: false, defaultValue: 1m),
                    CompletedQty = table.Column<decimal>(type: "TEXT", precision: 18, scale: 3, nullable: false, defaultValue: 0m),
                    CancelledQty = table.Column<decimal>(type: "TEXT", precision: 18, scale: 3, nullable: false, defaultValue: 0m),
                    QtyStepSnapshot = table.Column<decimal>(type: "TEXT", precision: 18, scale: 3, nullable: false, defaultValue: 1m),
                    Unit = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "份"),
                    TableNo = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    TableSortOrder = table.Column<int>(type: "INTEGER", nullable: true),
                    IsGift = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    GiftQty = table.Column<decimal>(type: "TEXT", precision: 18, scale: 3, nullable: false, defaultValue: 0m),
                    IsCancel = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    IsRush = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    IsRemind = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    IsAdded = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    IsHold = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    IsFire = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    SpecialFlags = table.Column<string>(type: "TEXT", nullable: true),
                    IsComboItem = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    ComboNo = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    ComboName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    ComboSeq = table.Column<int>(type: "INTEGER", nullable: true),
                    ComboItemTotal = table.Column<int>(type: "INTEGER", nullable: true),
                    WaiterName = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    UnitPrice = table.Column<decimal>(type: "TEXT", precision: 18, scale: 4, nullable: true),
                    Amount = table.Column<decimal>(type: "TEXT", precision: 18, scale: 4, nullable: true),
                    RemindCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    RemindAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    RemindBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    CancelAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    CancelBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    CancelReason = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    VoidQty = table.Column<decimal>(type: "TEXT", precision: 18, scale: 3, nullable: false, defaultValue: 0m),
                    VoidReasonCode = table.Column<int>(type: "INTEGER", nullable: true),
                    VoidRemark = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    VoidAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    VoidBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    WorkflowStage = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "Pending"),
                    StageStatus = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "Waiting"),
                    StagePathSnapshot = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false, defaultValue: "Prep,Cook,Expo"),
                    StageStandardSeconds = table.Column<string>(type: "TEXT", nullable: true),
                    StageBeginTime = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    StageCompleteTime = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    StageElapsedSeconds = table.Column<int>(type: "INTEGER", nullable: true),
                    StatusUpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    LastBumpStage = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    LastBumpTerminalId = table.Column<Guid>(type: "TEXT", nullable: true),
                    LastBumpOperator = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    LastBumpAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    CurrentStationId = table.Column<Guid>(type: "TEXT", nullable: true),
                    SkippedStages = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true),
                    NotifyState = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    NotifyFlags = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    FirstFireAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    LastFireAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    HoldCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    HoldAccumSeconds = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    TotalWaitBeginTime = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    TotalTimeoutSeconds = table.Column<int>(type: "INTEGER", nullable: false),
                    TotalTimeoutSource = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "Store"),
                    ProducedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    ProducedSeconds = table.Column<int>(type: "INTEGER", nullable: true),
                    IsTimeout = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    TimeoutSeconds = table.Column<int>(type: "INTEGER", nullable: true),
                    BusinessDate = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    MealPeriod = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    IsCrossDay = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    CrossDayDays = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    ClosedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    ClosedReason = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    Version = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrderDetail", x => x.DetailId);
                    table.ForeignKey(
                        name: "FK_OrderDetail_Order",
                        column: x => x.OrderId,
                        principalTable: "OrderHeader",
                        principalColumn: "OrderId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "OrderTableRel",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    OrderId = table.Column<Guid>(type: "TEXT", nullable: false),
                    TableId = table.Column<Guid>(type: "TEXT", nullable: false),
                    TableCodeSnapshot = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    SortOrderSnapshot = table.Column<int>(type: "INTEGER", nullable: true),
                    AreaNameSnapshot = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    Status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "Active"),
                    OpenedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrderTableRel", x => x.Uid);
                    table.ForeignKey(
                        name: "FK_OrderTableRel_Order",
                        column: x => x.OrderId,
                        principalTable: "OrderHeader",
                        principalColumn: "OrderId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "UserSession",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    StoreId = table.Column<Guid>(type: "TEXT", nullable: false),
                    UserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    TokenHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    SessionType = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "Admin"),
                    TerminalId = table.Column<Guid>(type: "TEXT", nullable: true),
                    DeviceKey = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    LastSeenAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    RevokedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    RevokedReason = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    RotationCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    IpAddress = table.Column<string>(type: "TEXT", maxLength: 45, nullable: true),
                    UserAgent = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserSession", x => x.Uid);
                    table.ForeignKey(
                        name: "FK_UserSession_User",
                        column: x => x.UserId,
                        principalTable: "UserAccount",
                        principalColumn: "Uid",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "OrderDetailStageLog",
                columns: table => new
                {
                    Uid = table.Column<Guid>(type: "TEXT", nullable: false),
                    DetailId = table.Column<Guid>(type: "TEXT", nullable: false),
                    OrderId = table.Column<Guid>(type: "TEXT", nullable: false),
                    BusinessDate = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    Stage = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    EnterAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    ExitAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    ElapsedSeconds = table.Column<int>(type: "INTEGER", nullable: true),
                    WaitSeconds = table.Column<int>(type: "INTEGER", nullable: true),
                    StationId = table.Column<Guid>(type: "TEXT", nullable: true),
                    OperatorName = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    EnterSource = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "Auto"),
                    ExitReason = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    IsReverted = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrderDetailStageLog", x => x.Uid);
                    table.ForeignKey(
                        name: "FK_StageLog_Detail",
                        column: x => x.DetailId,
                        principalTable: "OrderDetail",
                        principalColumn: "DetailId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "UX_ArchiveVolume_Month",
                table: "ArchiveVolume",
                columns: new[] { "StoreId", "VolumeMonth" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CallLog_Biz",
                table: "CallLog",
                columns: new[] { "StoreId", "BusinessDate" });

            migrationBuilder.CreateIndex(
                name: "IX_CallLog_Cooldown",
                table: "CallLog",
                columns: new[] { "StoreId", "TableId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_DailyDimStat_Dim",
                table: "DailyDimStat",
                columns: new[] { "Dimension", "DimKey", "StatDate" });

            migrationBuilder.CreateIndex(
                name: "UX_DailyDimStat",
                table: "DailyDimStat",
                columns: new[] { "StoreId", "StatDate", "Dimension", "DimKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_DailyStoreStat_Date",
                table: "DailyStoreStat",
                columns: new[] { "StoreId", "StatDate" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DiningTable_Sort",
                table: "DiningTable",
                columns: new[] { "StoreId", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "UX_DiningTable_Code",
                table: "DiningTable",
                columns: new[] { "StoreId", "TableCode" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_DiningTable_External",
                table: "DiningTable",
                columns: new[] { "StoreId", "ExternalTableId" },
                unique: true,
                filter: "\"ExternalTableId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_DishItem_Type",
                table: "DishItem",
                columns: new[] { "StoreId", "DishTypeId" });

            migrationBuilder.CreateIndex(
                name: "UX_DishItem_Code",
                table: "DishItem",
                columns: new[] { "StoreId", "ItemCode" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_DishType_Code",
                table: "DishType",
                columns: new[] { "StoreId", "TypeCode" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_EventLog_Type_Time",
                table: "EventLog",
                columns: new[] { "EventType", "ReceivedAt" });

            migrationBuilder.CreateIndex(
                name: "UX_EventLog_EventId",
                table: "EventLog",
                column: "EventId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LoginLog_Fail",
                table: "LoginLog",
                columns: new[] { "StoreId", "Success", "OccurredAt" });

            migrationBuilder.CreateIndex(
                name: "IX_LoginLog_User_Time",
                table: "LoginLog",
                columns: new[] { "StoreId", "UserName", "OccurredAt" });

            migrationBuilder.CreateIndex(
                name: "IX_OperationLog_Batch",
                table: "OperationLog",
                column: "BatchUid");

            migrationBuilder.CreateIndex(
                name: "IX_OperationLog_Biz",
                table: "OperationLog",
                columns: new[] { "TerminalId", "BusinessDate", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_OperationLog_Order",
                table: "OperationLog",
                columns: new[] { "OrderId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_OperationLog_Terminal",
                table: "OperationLog",
                columns: new[] { "TerminalId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_OperationLog_Undo",
                table: "OperationLog",
                columns: new[] { "TerminalId", "BusinessDate", "IsUndoable", "RevertedAt" });

            migrationBuilder.CreateIndex(
                name: "UX_OperationLog_ClientEventId",
                table: "OperationLog",
                column: "ClientEventId",
                unique: true,
                filter: "\"ClientEventId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_OrderDetail_Biz",
                table: "OrderDetail",
                column: "BusinessDate");

            migrationBuilder.CreateIndex(
                name: "IX_OrderDetail_Biz_Cancel",
                table: "OrderDetail",
                columns: new[] { "BusinessDate", "CancelAt" });

            migrationBuilder.CreateIndex(
                name: "IX_OrderDetail_Biz_Item",
                table: "OrderDetail",
                columns: new[] { "BusinessDate", "DishItemId" });

            migrationBuilder.CreateIndex(
                name: "IX_OrderDetail_Biz_Remind",
                table: "OrderDetail",
                columns: new[] { "BusinessDate", "RemindAt" });

            migrationBuilder.CreateIndex(
                name: "IX_OrderDetail_Biz_Timeout",
                table: "OrderDetail",
                columns: new[] { "BusinessDate", "TimeoutSeconds" });

            migrationBuilder.CreateIndex(
                name: "IX_OrderDetail_Biz_Void",
                table: "OrderDetail",
                columns: new[] { "BusinessDate", "VoidAt" });

            migrationBuilder.CreateIndex(
                name: "IX_OrderDetail_Biz_Waiter",
                table: "OrderDetail",
                columns: new[] { "BusinessDate", "WaiterName" });

            migrationBuilder.CreateIndex(
                name: "IX_OrderDetail_Combo",
                table: "OrderDetail",
                columns: new[] { "OrderId", "ComboNo" });

            migrationBuilder.CreateIndex(
                name: "IX_OrderDetail_CrossDay",
                table: "OrderDetail",
                columns: new[] { "IsCrossDay", "BusinessDate" });

            migrationBuilder.CreateIndex(
                name: "IX_OrderDetail_Stage",
                table: "OrderDetail",
                columns: new[] { "WorkflowStage", "StageStatus" });

            migrationBuilder.CreateIndex(
                name: "IX_OrderDetail_Station",
                table: "OrderDetail",
                columns: new[] { "CurrentStationId", "WorkflowStage" });

            migrationBuilder.CreateIndex(
                name: "IX_OrderDetail_Table",
                table: "OrderDetail",
                column: "TableId");

            migrationBuilder.CreateIndex(
                name: "UX_OrderDetail_LineNo",
                table: "OrderDetail",
                columns: new[] { "OrderId", "LineNo" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StageLog_Biz_Stage",
                table: "OrderDetailStageLog",
                columns: new[] { "BusinessDate", "Stage" });

            migrationBuilder.CreateIndex(
                name: "IX_StageLog_Station",
                table: "OrderDetailStageLog",
                columns: new[] { "BusinessDate", "StationId", "Stage" });

            migrationBuilder.CreateIndex(
                name: "UX_StageLog_Detail_Stage",
                table: "OrderDetailStageLog",
                columns: new[] { "DetailId", "Stage" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OrderHeader_BusinessDate",
                table: "OrderHeader",
                column: "BusinessDate");

            migrationBuilder.CreateIndex(
                name: "IX_OrderHeader_HqPending",
                table: "OrderHeader",
                column: "HqUploadedAt",
                filter: "\"HqUploadedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "UX_OrderHeader_Store_PosNo",
                table: "OrderHeader",
                columns: new[] { "StoreId", "PosOrderNo" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OrderTableRel_Order",
                table: "OrderTableRel",
                column: "OrderId");

            migrationBuilder.CreateIndex(
                name: "IX_OrderTableRel_Table",
                table: "OrderTableRel",
                columns: new[] { "TableId", "Status" });

            migrationBuilder.CreateIndex(
                name: "UX_OrderTableRel_Order_Table",
                table: "OrderTableRel",
                columns: new[] { "OrderId", "TableId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Outbox_DeadLetter",
                table: "OutboxMessage",
                columns: new[] { "Status", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Outbox_Status",
                table: "OutboxMessage",
                columns: new[] { "Status", "NextRetryAt" });

            migrationBuilder.CreateIndex(
                name: "UX_Outbox_IdempotencyKey",
                table: "OutboxMessage",
                column: "IdempotencyKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PrinterConfig_Executor",
                table: "PrinterConfig",
                column: "ExecutorTerminalId");

            migrationBuilder.CreateIndex(
                name: "IX_PrinterConfig_Station",
                table: "PrinterConfig",
                columns: new[] { "StoreId", "OwnerStationId" });

            migrationBuilder.CreateIndex(
                name: "IX_PrintJob_Created",
                table: "PrintJob",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_PrintJob_Printer",
                table: "PrintJob",
                columns: new[] { "PrinterId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_PrintJob_Queue",
                table: "PrintJob",
                columns: new[] { "ExecutorTerminalId", "Status", "Priority", "CreatedAt" },
                descending: new[] { false, false, true, false });

            migrationBuilder.CreateIndex(
                name: "UX_PrintJob_Idempotency",
                table: "PrintJob",
                columns: new[] { "IdempotencyKey", "PrintIndex" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_PrintRule_Station_Stage",
                table: "PrintRule",
                columns: new[] { "StationId", "Stage" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PrintTemplate_Kind",
                table: "PrintTemplate",
                columns: new[] { "StoreId", "TemplateKind", "Lang" });

            migrationBuilder.CreateIndex(
                name: "UX_ScreenLangPack",
                table: "ScreenLangPack",
                columns: new[] { "StoreId", "TerminalId", "Lang" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SoldOutLog_Biz",
                table: "SoldOutLog",
                columns: new[] { "StoreId", "BusinessDate" });

            migrationBuilder.CreateIndex(
                name: "IX_SoldOutLog_Item_Active",
                table: "SoldOutLog",
                columns: new[] { "StoreId", "DishItemId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_SoldOutLog_Status_End",
                table: "SoldOutLog",
                columns: new[] { "Status", "EndAt" });

            migrationBuilder.CreateIndex(
                name: "UX_Station_Code",
                table: "Station",
                columns: new[] { "StoreId", "StationCode" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_StoreConfig_Store",
                table: "StoreConfig",
                column: "StoreId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_TerminalConfig_Code",
                table: "TerminalConfig",
                columns: new[] { "StoreId", "TerminalCode" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_TerminalPane_Index",
                table: "TerminalPane",
                columns: new[] { "TerminalId", "PaneIndex" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_UserAccount_Role",
                table: "UserAccount",
                columns: new[] { "StoreId", "Role" });

            migrationBuilder.CreateIndex(
                name: "IX_UserAccount_Type",
                table: "UserAccount",
                columns: new[] { "StoreId", "AccountType", "IsEnabled" });

            migrationBuilder.CreateIndex(
                name: "UX_UserAccount_External",
                table: "UserAccount",
                columns: new[] { "StoreId", "ExternalId" },
                unique: true,
                filter: "\"ExternalId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_UserAccount_Name",
                table: "UserAccount",
                columns: new[] { "StoreId", "UserName" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_UserSession_Terminal",
                table: "UserSession",
                columns: new[] { "TerminalId", "RevokedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_UserSession_User",
                table: "UserSession",
                columns: new[] { "UserId", "RevokedAt" });

            migrationBuilder.CreateIndex(
                name: "UX_UserSession_TokenHash",
                table: "UserSession",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_VoiceTemplate",
                table: "VoiceTemplate",
                columns: new[] { "StoreId", "TemplateKind", "Lang" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_Workflow_Scope",
                table: "Workflow",
                columns: new[] { "StoreId", "Scope", "ScopeId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ArchiveVolume");

            migrationBuilder.DropTable(
                name: "CallLog");

            migrationBuilder.DropTable(
                name: "DailyDimStat");

            migrationBuilder.DropTable(
                name: "DailyStoreStat");

            migrationBuilder.DropTable(
                name: "DiningTable");

            migrationBuilder.DropTable(
                name: "DishItem");

            migrationBuilder.DropTable(
                name: "DishType");

            migrationBuilder.DropTable(
                name: "EventLog");

            migrationBuilder.DropTable(
                name: "LoginLog");

            migrationBuilder.DropTable(
                name: "OperationLog");

            migrationBuilder.DropTable(
                name: "OrderDetailStageLog");

            migrationBuilder.DropTable(
                name: "OrderTableRel");

            migrationBuilder.DropTable(
                name: "OutboxMessage");

            migrationBuilder.DropTable(
                name: "PrinterConfig");

            migrationBuilder.DropTable(
                name: "PrintJob");

            migrationBuilder.DropTable(
                name: "PrintRule");

            migrationBuilder.DropTable(
                name: "PrintTemplate");

            migrationBuilder.DropTable(
                name: "ScreenLangPack");

            migrationBuilder.DropTable(
                name: "SoldOutLog");

            migrationBuilder.DropTable(
                name: "Station");

            migrationBuilder.DropTable(
                name: "StoreConfig");

            migrationBuilder.DropTable(
                name: "TerminalConfig");

            migrationBuilder.DropTable(
                name: "TerminalPane");

            migrationBuilder.DropTable(
                name: "UserSession");

            migrationBuilder.DropTable(
                name: "VoiceTemplate");

            migrationBuilder.DropTable(
                name: "Workflow");

            migrationBuilder.DropTable(
                name: "OrderDetail");

            migrationBuilder.DropTable(
                name: "UserAccount");

            migrationBuilder.DropTable(
                name: "OrderHeader");
        }
    }
}
