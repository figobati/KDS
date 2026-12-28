namespace Kds.Core.Domain;

/// <summary>
/// 归档卷 <c>ArchiveMeta.SchemaVersion</c> 兼容口径（设计 <c>docs/Design/archive-businessday-logs.md</c> §6.4）。
/// <para>
/// 写：建卷时 <c>SchemaVersion = Current</c>；读：<c>SchemaVersion &lt;= Current</c> 按固定投影列集读，
/// <c>SchemaVersion &gt; Current</c> 报错误码 <see cref="UnsupportedErrorCode"/>（409），
/// <c>SchemaVersion &lt; 1</c> / 缺失按 <c>ArchiveMeta</c> 缺失（<c>Corrupted</c>）处理。
/// </para>
/// </summary>
public static class ArchiveSchemaVersion
{
    /// <summary>当前版本（V1 起点 = 1；主库 schema 里程碑加列时随迁移递增）。</summary>
    public const int Current = 1;

    /// <summary>卷版本高于程序支持时的错误码（卡 4 落 ErrorCode 枚举，本文件只出常量口径）。</summary>
    public const string UnsupportedErrorCode = "ARCHIVE_SCHEMA_UNSUPPORTED";

    /// <summary>该版本号是否可被当前程序读取（<c>1 &lt;= version &lt;= Current</c>）。</summary>
    /// <param name="version">卷内 <c>ArchiveMeta.SchemaVersion</c>。</param>
    /// <returns>可读返回 <see langword="true"/>。</returns>
    public static bool IsSupported(int version) => version >= 1 && version <= Current;

    /// <summary>该版本号是否可被当前程序读取（null = 缺失 → 不支持，按 <c>Corrupted</c> 处理）。</summary>
    /// <param name="version">卷内 <c>ArchiveMeta.SchemaVersion</c>（可能为空）。</param>
    /// <returns>可读返回 <see langword="true"/>。</returns>
    public static bool IsSupported(int? version) => version is { } v && IsSupported(v);

    /// <summary>是否「版本高于当前程序」（<c>&gt; Current</c> → <see cref="UnsupportedErrorCode"/>）。</summary>
    /// <param name="version">卷内 <c>ArchiveMeta.SchemaVersion</c>。</param>
    /// <returns>高于当前返回 <see langword="true"/>。</returns>
    public static bool IsTooNew(int version) => version > Current;

    /// <summary>版本过高时的统一报错文案（含错误码、卷版本、程序版本）。</summary>
    /// <param name="version">卷内 <c>ArchiveMeta.SchemaVersion</c>。</param>
    /// <returns>可读错误信息。</returns>
    public static string FormatUnsupportedMessage(int version)
        => $"{UnsupportedErrorCode}: volume SchemaVersion {version} is newer than supported {Current}";
}
