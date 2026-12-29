namespace Kds.Infrastructure.Setup;

using Microsoft.Data.SqlClient;

/// <summary>
/// 按 <see cref="ConnectionFile"/> 构造 ADO.NET 连接串（设计 §10.5 优先级 2 / §10.7）。
/// </summary>
/// <remarks>
/// SQL Server 串<b>只用</b> <see cref="SqlConnectionStringBuilder"/> 构造（不手拼字符串，防止注入/转义错误）；
/// SQLite 串沿用现状 <c>Data Source=&lt;绝对路径&gt;</c>（与 <c>KdsApiOptions.BuildDefaultConnectionString</c> 同形）。
/// </remarks>
public static class DbConnectionStringFactory
{
    /// <summary>
    /// SqlServer 连接串：<c>Server=…;Database=…;</c> +（<c>User Id=…;Password=…;</c> 或 <c>Integrated Security=True;</c>）
    /// + <c>Encrypt=…;TrustServerCertificate=…;MultipleActiveResultSets=False;</c>。
    /// </summary>
    /// <param name="file">已校验的 <c>connection.json</c>（<c>provider=SqlServer</c>）。</param>
    /// <param name="plainPassword">DPAPI 解密后的明文密码；Windows 认证时忽略；空密码允许。</param>
    public static string BuildSqlServer(ConnectionFile file, string? plainPassword)
    {
        ArgumentNullException.ThrowIfNull(file);

        var builder = new SqlConnectionStringBuilder
        {
            DataSource = file.Server?.Trim() ?? string.Empty,
            InitialCatalog = file.Database?.Trim() ?? string.Empty,
            MultipleActiveResultSets = false,
            TrustServerCertificate = file.TrustServerCertificate,
        };

        if (string.Equals(file.AuthMode?.Trim(), DbAuthModes.Windows, StringComparison.OrdinalIgnoreCase))
        {
            builder.IntegratedSecurity = true;
        }
        else
        {
            builder.UserID = file.User?.Trim() ?? string.Empty;
            builder.Password = plainPassword ?? string.Empty;
        }

        builder.Encrypt = file.Encrypt ? SqlConnectionEncryptOption.Mandatory : SqlConnectionEncryptOption.Optional;
        return builder.ConnectionString;
    }

    /// <summary>SQLite 连接串：<c>Data Source=&lt;绝对路径&gt;</c>（路径由调用方解析/规范化）。</summary>
    /// <param name="databaseFullPath">SQLite 库文件绝对路径。</param>
    public static string BuildSqlite(string databaseFullPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseFullPath);
        return $"Data Source={databaseFullPath}";
    }
}
