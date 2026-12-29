namespace Kds.Infrastructure.Tests;

using Xunit;

/// <summary>
/// 语音播报落点卡 1（设计 <c>docs/Design/voice-screen-playback.md</c> §4.1）：两份 DDL 新库段 + 升级段
/// 逐列对齐（<c>StoreConfig.VoiceOutput</c> / <c>VoiceTerminalId</c> / <c>CallLog.PlayTerminalId</c>），表/索引数不变。
/// </summary>
public sealed partial class SchemaContractTests
{
    [Fact]
    public void Ddl_VoicePlayback_AddsThreeColumnsOnBothEngines()
    {
        var sqlite = ParseDdlTables(RepoFile("docs/Prd/KDS-DDL-SQLite.sql"), isSqlServer: false);
        var sqlServer = ParseDdlTables(RepoFile("docs/Prd/KDS-DDL-SqlServer.sql"), isSqlServer: true);

        Assert.Equal(29, sqlite.Count);
        Assert.Equal(29, sqlServer.Count);

        foreach (var (table, column, nullable) in new[]
        {
            ("StoreConfig", "VoiceOutput", false),
            ("StoreConfig", "VoiceTerminalId", true),
            ("CallLog", "PlayTerminalId", true),
        })
        {
            Assert.True(sqlite[table].ContainsKey(column), $"KDS-DDL-SQLite.sql 缺 {table}.{column}");
            Assert.True(sqlServer[table].ContainsKey(column), $"KDS-DDL-SqlServer.sql 缺 {table}.{column}");
            Assert.Equal(nullable, sqlite[table][column].Nullable);
            Assert.Equal(nullable, sqlServer[table][column].Nullable);
            Assert.Equal("text", sqlite[table][column].TypeClass);
            Assert.Equal("text", sqlServer[table][column].TypeClass);
        }
    }

    [Fact]
    public void Ddl_UpgradeScripts_ContainVoicePlaybackAlterStatements()
    {
        var sqliteLegacy = NormalizeUpgradeLines(RepoFile("docs/Prd/KDS-DDL-SQLite.sql"));
        var sqlServerLegacy = NormalizeUpgradeLines(RepoFile("docs/Prd/KDS-DDL-SqlServer.sql"));

        Assert.Contains("ALTER TABLE StoreConfig ADD COLUMN VoiceOutput TEXT NOT NULL DEFAULT 'Screen';", sqliteLegacy);
        Assert.Contains("ALTER TABLE StoreConfig ADD COLUMN VoiceTerminalId TEXT;", sqliteLegacy);
        Assert.Contains("ALTER TABLE CallLog ADD COLUMN PlayTerminalId TEXT;", sqliteLegacy);

        Assert.Contains("ALTER TABLE StoreConfig ADD VoiceOutput nvarchar(16) NOT NULL CONSTRAINT DF_StoreConfig_Vo DEFAULT N'Screen';", sqlServerLegacy);
        Assert.Contains("ALTER TABLE StoreConfig ADD VoiceTerminalId uniqueidentifier NULL;", sqlServerLegacy);
        Assert.Contains("ALTER TABLE CallLog ADD PlayTerminalId uniqueidentifier NULL;", sqlServerLegacy);
    }
}
