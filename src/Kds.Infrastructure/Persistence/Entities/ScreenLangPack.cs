namespace Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// 终端语言包覆盖（可选）（§9.15）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class ScreenLangPack
{
    public Guid Uid { get; set; }
    public string StoreId { get; set; } = null!;
    public Guid? TerminalId { get; set; }
    public string Lang { get; set; } = null!;
    public string PackJson { get; set; } = null!;
    public int Version { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
