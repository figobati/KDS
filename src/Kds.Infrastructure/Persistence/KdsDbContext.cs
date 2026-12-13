namespace Kds.Infrastructure.Persistence;

using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// KDS 门店运行库上下文（主库，29 表 / 72 索引）。
/// <para>模型定义唯一真源：实体 + <c>Configurations/*.cs</c>（Fluent API，无数据注解）。</para>
/// <para>双引擎：SQLite（默认）/ SQL Server，provider 由组合根注入，模型不感知引擎差异。</para>
/// </summary>
public sealed class KdsDbContext : DbContext
{
    /// <summary>以外部注入的 provider 选项构造（组合根 / 设计时工厂）。</summary>
    /// <param name="options">上下文选项。</param>
    public KdsDbContext(DbContextOptions<KdsDbContext> options)
        : base(options)
    {
    }

    /// <summary><c>StoreConfig</c> 表。</summary>
    public DbSet<StoreConfig> StoreConfigs => Set<StoreConfig>();

    /// <summary><c>TerminalConfig</c> 表。</summary>
    public DbSet<TerminalConfig> TerminalConfigs => Set<TerminalConfig>();

    /// <summary><c>DishItem</c> 表。</summary>
    public DbSet<DishItem> DishItems => Set<DishItem>();

    /// <summary><c>DishType</c> 表。</summary>
    public DbSet<DishType> DishTypes => Set<DishType>();

    /// <summary><c>DiningTable</c> 表。</summary>
    public DbSet<DiningTable> DiningTables => Set<DiningTable>();

    /// <summary><c>Station</c> 表。</summary>
    public DbSet<Station> Stations => Set<Station>();

    /// <summary><c>Workflow</c> 表。</summary>
    public DbSet<Workflow> Workflows => Set<Workflow>();

    /// <summary><c>ScreenLangPack</c> 表。</summary>
    public DbSet<ScreenLangPack> ScreenLangPacks => Set<ScreenLangPack>();

    /// <summary><c>VoiceTemplate</c> 表。</summary>
    public DbSet<VoiceTemplate> VoiceTemplates => Set<VoiceTemplate>();

    /// <summary><c>PrinterConfig</c> 表。</summary>
    public DbSet<PrinterConfig> PrinterConfigs => Set<PrinterConfig>();

    /// <summary><c>PrintTemplate</c> 表。</summary>
    public DbSet<PrintTemplate> PrintTemplates => Set<PrintTemplate>();

    /// <summary><c>TerminalPane</c> 表。</summary>
    public DbSet<TerminalPane> TerminalPanes => Set<TerminalPane>();

    /// <summary><c>OrderHeader</c> 表。</summary>
    public DbSet<OrderHeader> OrderHeaders => Set<OrderHeader>();

    /// <summary><c>OrderDetail</c> 表。</summary>
    public DbSet<OrderDetail> OrderDetails => Set<OrderDetail>();

    /// <summary><c>OrderTableRel</c> 表。</summary>
    public DbSet<OrderTableRel> OrderTableRels => Set<OrderTableRel>();

    /// <summary><c>OrderDetailStageLog</c> 表。</summary>
    public DbSet<OrderDetailStageLog> OrderDetailStageLogs => Set<OrderDetailStageLog>();

    /// <summary><c>OperationLog</c> 表。</summary>
    public DbSet<OperationLog> OperationLogs => Set<OperationLog>();

    /// <summary><c>EventLog</c> 表。</summary>
    public DbSet<EventLog> EventLogs => Set<EventLog>();

    /// <summary><c>OutboxMessage</c> 表。</summary>
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    /// <summary><c>PrintRule</c> 表。</summary>
    public DbSet<PrintRule> PrintRules => Set<PrintRule>();

    /// <summary><c>PrintJob</c> 表。</summary>
    public DbSet<PrintJob> PrintJobs => Set<PrintJob>();

    /// <summary><c>SoldOutLog</c> 表。</summary>
    public DbSet<SoldOutLog> SoldOutLogs => Set<SoldOutLog>();

    /// <summary><c>CallLog</c> 表。</summary>
    public DbSet<CallLog> CallLogs => Set<CallLog>();

    /// <summary><c>UserAccount</c> 表。</summary>
    public DbSet<UserAccount> UserAccounts => Set<UserAccount>();

    /// <summary><c>LoginLog</c> 表。</summary>
    public DbSet<LoginLog> LoginLogs => Set<LoginLog>();

    /// <summary><c>UserSession</c> 表。</summary>
    public DbSet<UserSession> UserSessions => Set<UserSession>();

    /// <summary><c>DailyStoreStat</c> 表。</summary>
    public DbSet<DailyStoreStat> DailyStoreStats => Set<DailyStoreStat>();

    /// <summary><c>DailyDimStat</c> 表。</summary>
    public DbSet<DailyDimStat> DailyDimStats => Set<DailyDimStat>();

    /// <summary><c>ArchiveVolume</c> 表。</summary>
    public DbSet<ArchiveVolume> ArchiveVolumes => Set<ArchiveVolume>();

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(KdsDbContext).Assembly);
        base.OnModelCreating(modelBuilder);
    }
}
