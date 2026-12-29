namespace Kds.Infrastructure.Printing;

using System.Data.Common;
using Kds.Infrastructure.Persistence;
using Kds.Printing.Queue;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// 打印队列连接工厂（<see cref="IPrintQueueConnectionFactory"/> 实现）：按 <c>KdsDbContext</c> 注册的 provider / 连接串
/// 每次新开一条原生 ADO.NET 连接（SQLite = <see cref="SqliteConnection"/>，SQL Server = <see cref="SqlConnection"/>）。
/// <para>
/// 方言与连接串在首次使用时从容器内的 <see cref="KdsDbContext"/> 解析并缓存（同一宿主内不变）。
/// 队列 SQL 由 <c>Kds.Printing.Queue.PrintClaimSql</c> 按 <see cref="PrintQueueDialect"/> 择一执行。
/// </para>
/// </summary>
public sealed class PrintQueueConnectionFactory : IPrintQueueConnectionFactory
{
    private readonly IServiceScopeFactory _scopes;
    private readonly object _gate = new();
    private (PrintQueueDialect Dialect, string ConnectionString)? _resolved;

    /// <summary>构造连接工厂。</summary>
    /// <param name="scopes">作用域工厂（临时解析 <see cref="KdsDbContext"/> 读 provider 与连接串）。</param>
    public PrintQueueConnectionFactory(IServiceScopeFactory scopes)
    {
        _scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
    }

    /// <inheritdoc />
    public PrintQueueDialect Dialect => Resolve().Dialect;

    /// <inheritdoc />
    public async Task<DbConnection> OpenAsync(CancellationToken cancellationToken = default)
    {
        var (dialect, connectionString) = Resolve();
        DbConnection connection = dialect == PrintQueueDialect.SqlServer
            ? new SqlConnection(connectionString)
            : new SqliteConnection(connectionString);

        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private (PrintQueueDialect Dialect, string ConnectionString) Resolve()
    {
        lock (_gate)
        {
            if (_resolved is not null)
                return _resolved.Value;

            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<KdsDbContext>();
            var dialect = db.Database.IsSqlServer() ? PrintQueueDialect.SqlServer : PrintQueueDialect.Sqlite;
            var connectionString = db.Database.GetConnectionString()
                ?? throw new InvalidOperationException("KdsDbContext 未配置连接串，打印队列无法开连接。");
            _resolved = (dialect, connectionString);
            return _resolved.Value;
        }
    }
}
