namespace Kds.Infrastructure.Archive;

/// <summary>
/// 归档卷存储错误分类码（设计 <c>docs/Design/archive-businessday-logs.md</c> §4.3）：<see cref="ArchiveStoreException.Code"/> 取值闭集。
/// <para>只进日志/异常；对外 HTTP 错误码由卡 4 的端点层映射（本卡不新增 <c>ErrorCode</c> 枚举）。</para>
/// </summary>
public static class ArchiveStoreErrorCodes
{
    /// <summary>卷文件 / 归档库不存在（<c>SQLITE_CANTOPEN</c>）。</summary>
    public const string VolumeMissing = "VolumeMissing";

    /// <summary>卷损坏（<c>SQLITE_CORRUPT</c>/<c>SQLITE_NOTADB</c>、integrity_check 失败、ArchiveMeta 缺失）。</summary>
    public const string Corrupted = "Corrupted";

    /// <summary>卷 <c>ArchiveMeta.SchemaVersion</c> 高于当前程序支持（<c>ARCHIVE_SCHEMA_UNSUPPORTED</c>）。</summary>
    public const string SchemaTooNew = "SchemaTooNew";

    /// <summary>写卷失败（IO / 磁盘满 / 其他 SQLite 写异常）。</summary>
    public const string WriteFailed = "WriteFailed";

    /// <summary>卷已封卷（<c>ArchiveMeta.SealedAt</c> 非空），禁止再写入。</summary>
    public const string Sealed = "Sealed";
}

/// <summary>
/// 归档卷存储异常（设计 §4.3）：包装为闭集错误码 + 原始异常，调用方据 <see cref="Code"/> 分类处置（不重试写 / 告警 / 显式报错）。
/// </summary>
public sealed class ArchiveStoreException : Exception
{
    /// <summary>以错误码 + 文案 + 原始异常构造。</summary>
    /// <param name="code">错误分类码（见 <see cref="ArchiveStoreErrorCodes"/>）。</param>
    /// <param name="message">人读信息。</param>
    /// <param name="innerException">原始异常（如有）。</param>
    public ArchiveStoreException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        Code = code;
    }

    /// <summary>错误分类码（<see cref="ArchiveStoreErrorCodes"/> 之一）。</summary>
    public string Code { get; }
}
