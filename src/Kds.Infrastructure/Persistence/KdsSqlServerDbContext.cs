namespace Kds.Infrastructure.Persistence;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

/// <summary>
/// SQL Server provider 专用上下文（PRD 07 §8.6.2 第 6 项「同一模型、两个 provider 各生成一套迁移」）：
/// 模型与 <see cref="KdsDbContext"/> 完全一致（继承同一模型与 Fluent 配置），
/// 仅用于承载 <c>Persistence/Migrations/SqlServer</c> 迁移集——EF 按迁移上的 <c>[DbContext]</c> 特性隔离两套迁移。
/// </summary>
/// <remarks>
/// SQLite 路径继续用 <see cref="KdsDbContext"/>（<c>Migrations/Sqlite</c>）；SQL Server 的建库/迁移路径
/// （<c>DbBootstrapService</c> 步骤⑤⑥）用本上下文，避免把 SQLite 方言的列类型（<c>TEXT</c>/<c>INTEGER</c>）刷到 SQL Server。
/// </remarks>
public sealed class KdsSqlServerDbContext : KdsDbContext
{
    /// <summary>以 SQL Server provider 选项构造。</summary>
    /// <param name="options">上下文选项（由调用方 <c>UseSqlServer(connString)</c> 构造）。</param>
    public KdsSqlServerDbContext(DbContextOptions options)
        : base(options)
    {
    }
}

/// <summary>
/// SQL Server 迁移集的设计时工厂（<c>dotnet ef migrations add ... --context KdsSqlServerDbContext --output-dir Persistence/Migrations/SqlServer</c>）：
/// 只用假连接串，不连真库。
/// </summary>
public sealed class KdsSqlServerDbContextFactory : IDesignTimeDbContextFactory<KdsSqlServerDbContext>
{
    /// <inheritdoc />
    public KdsSqlServerDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<KdsSqlServerDbContext>()
            .UseSqlServer("Server=design-time;Database=KdsDesignTime;Trusted_Connection=True;TrustServerCertificate=True")
            .Options;

        return new KdsSqlServerDbContext(options);
    }
}
