namespace Kds.Api.Archive;

using Kds.Api.Configuration;
using Kds.Infrastructure.Archive;
using Microsoft.Data.Sqlite;

/// <summary>
/// 归档卷路径解析（设计 <c>docs/Design/archive-businessday-logs.md</c> §4.1 / C17）：
/// 卷根缺省 = <c>{主库目录}/archive</c>（即 PRD <c>{AppDir}/data/archive/</c>），
/// 卷文件 <c>{卷根}/{yyyy}/{yyyy-MM}/orders-{yyyy-MM}.db</c>；
/// <c>ArchiveVolume.FilePath</c> 存相对数据根 <c>archive/{yyyy}/{yyyy-MM}/orders-{yyyy-MM}.db</c>（不写绝对路径）。
/// </summary>
public sealed class ArchivePaths
{
    /// <summary>以卷根目录构造。</summary>
    /// <param name="rootPath">卷根目录（绝对路径或可解析为绝对路径的相对路径）。</param>
    public ArchivePaths(string rootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        RootPath = Path.GetFullPath(rootPath);
    }

    /// <summary>卷根绝对路径。</summary>
    public string RootPath { get; }

    /// <summary>
    /// 从宿主参数解析卷根：SQLite → <c>Path.Combine(主库文件目录, "archive")</c>；
    /// 非 SQLite（SQL Server）→ <c>&lt;DataRoot&gt;/archive</c>；再兜底 <c>&lt;exe 目录&gt;/archive</c>。
    /// </summary>
    /// <param name="options">宿主参数。</param>
    /// <returns>卷路径解析器。</returns>
    public static ArchivePaths Resolve(KdsApiOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (string.Equals(options.DatabaseProvider, KdsApiOptions.ProviderSqlite, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            var dataSource = new SqliteConnectionStringBuilder(options.ConnectionString).DataSource;
            if (!string.IsNullOrWhiteSpace(dataSource)
                && !dataSource.Equals(":memory:", StringComparison.OrdinalIgnoreCase)
                && !dataSource.StartsWith("file::memory:", StringComparison.OrdinalIgnoreCase))
            {
                var directory = Path.GetDirectoryName(Path.GetFullPath(dataSource));
                if (!string.IsNullOrEmpty(directory))
                {
                    return new ArchivePaths(Path.Combine(directory, ArchiveVolumeLayout.RootDirectoryName));
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(options.DataRoot))
        {
            return new ArchivePaths(Path.Combine(options.DataRoot, ArchiveVolumeLayout.RootDirectoryName));
        }

        return new ArchivePaths(Path.Combine(AppContext.BaseDirectory, ArchiveVolumeLayout.RootDirectoryName));
    }

    /// <summary>卷文件名 <c>orders-{yyyy-MM}.db</c>（写 <c>ArchiveVolume.FileName</c>）。</summary>
    /// <param name="volumeMonth">卷月份 <c>yyyy-MM</c>。</param>
    /// <returns>文件名。</returns>
    public string GetFileName(string volumeMonth) => ArchiveVolumeLayout.FileName(volumeMonth);

    /// <summary>卷相对数据根路径（写 <c>ArchiveVolume.FilePath</c>）。</summary>
    /// <param name="volumeMonth">卷月份 <c>yyyy-MM</c>。</param>
    /// <returns>相对路径 <c>archive/{yyyy}/{yyyy-MM}/orders-{yyyy-MM}.db</c>。</returns>
    public string GetRelativeFilePath(string volumeMonth) => ArchiveVolumeLayout.RelativeFilePath(volumeMonth);

    /// <summary>卷绝对路径（由卷根解析）。</summary>
    /// <param name="volumeMonth">卷月份 <c>yyyy-MM</c>。</param>
    /// <returns>卷文件绝对路径。</returns>
    public string GetAbsoluteFilePath(string volumeMonth) => ArchiveVolumeLayout.AbsoluteFilePath(RootPath, volumeMonth);
}
