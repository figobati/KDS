namespace Kds.Infrastructure.Persistence;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

/// <summary>
/// 设计时上下文工厂（PRD 07 §8.6.2 第 7 项）：给 <c>dotnet ef</c> 一个能构造 <see cref="KdsDbContext"/> 的入口。
/// <para>
/// 只用**假连接串**（设计时文件落在临时目录），迁移命令<b>不连真库</b>、不读写门店数据目录；
/// 运行期连接串由组合根（Master 服务）从 <c>connection.json</c> 读出后注入，不经过这里。
/// </para>
/// <para>生成命令：<c>dotnet ef migrations add InitialCreate --project src/Kds.Infrastructure --output-dir Persistence/Migrations/Sqlite</c>。</para>
/// </summary>
public sealed class KdsDbContextFactory : IDesignTimeDbContextFactory<KdsDbContext>
{
    /// <inheritdoc />
    public KdsDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<KdsDbContext>()
            .UseSqlite("Data Source=design-time-kds.db")
            .Options;

        return new KdsDbContext(options);
    }
}
