namespace Kds.Infrastructure.Archive;

using Kds.Core.Ports;

/// <summary>
/// 归档卷存储按主库 provider 选实现（设计 <c>docs/Design/archive-businessday-logs.md</c> §4 / §5.4；卡 11）：
/// <c>Sqlite</c> → <see cref="SqliteArchiveStore"/>；<c>SqlServer</c> → <see cref="SqlServerArchiveStore"/>。
/// <para>宿主（<c>KdsApiHost</c>）只按 <c>KdsApiOptions.DatabaseProvider</c> 调本工厂，业务层只认 <see cref="IArchiveStore"/>。</para>
/// </summary>
public static class ArchiveStoreFactory
{
    /// <summary>按 provider 名创建卷存储（不区分大小写；未知 provider 按 SQLite 处理，与 EF provider 解析口径一致）。</summary>
    /// <param name="provider">主库 provider（<c>Sqlite</c> / <c>SqlServer</c>）。</param>
    /// <param name="archiveRootPath">SQLite 卷根目录（SQL Server 归档库不用卷文件，参数忽略）。</param>
    /// <param name="mainConnectionString">主库连接串。</param>
    /// <param name="vacuumOnSeal">SQLite 封卷是否 <c>VACUUM</c>（<c>Kds:Archive:VacuumOnSeal</c>，缺省 true）。</param>
    /// <param name="kdsVersion">写 <c>ArchiveMeta.KdsVersion</c> 的程序版本（缺省取程序集信息版本）。</param>
    /// <returns>卷存储实现。</returns>
    public static IArchiveStore Create(
        string? provider,
        string archiveRootPath,
        string mainConnectionString,
        bool vacuumOnSeal = true,
        string? kdsVersion = null)
    {
        if (string.Equals(provider, SqlServerArchiveStore.EngineSqlServer, StringComparison.OrdinalIgnoreCase))
        {
            return new SqlServerArchiveStore(mainConnectionString, kdsVersion);
        }

        return new SqliteArchiveStore(archiveRootPath, mainConnectionString, vacuumOnSeal, kdsVersion);
    }
}
