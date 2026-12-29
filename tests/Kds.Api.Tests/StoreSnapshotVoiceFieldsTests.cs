namespace Kds.Api.Tests;

using Kds.Api.Snapshot;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 语音播报落点卡 1（设计 <c>docs/Design/voice-screen-playback.md</c> §4.1 ④）：<see cref="StoreState"/> 尾部 +2
/// （<c>VoiceOutput</c> 归一化 / <c>VoiceTerminalId</c>）与 <see cref="SnapshotLoader.LoadAsync"/> 投影（0 额外查询）。
/// </summary>
public sealed class StoreSnapshotVoiceFieldsTests
{
    [Fact]
    public async Task LoadAsync_projects_default_VoiceOutput_Screen_and_null_VoiceTerminalId()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        await using var db = host.CreateDbContext();
        var data = await SnapshotLoader.LoadAsync(db, DateTimeOffset.Now);

        Assert.Equal("Screen", data.Store.VoiceOutput);
        Assert.Null(data.Store.VoiceTerminalId);
    }

    [Fact]
    public async Task LoadAsync_projects_VoiceOutput_and_VoiceTerminalId_from_StoreConfig_row()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var target = Guid.NewGuid();

        await using var db = host.CreateDbContext();
        var store = await db.StoreConfigs.OrderBy(x => x.Uid).FirstAsync();
        store.VoiceOutput = "master";
        store.VoiceTerminalId = target;
        await db.SaveChangesAsync();

        var data = await SnapshotLoader.LoadAsync(db, DateTimeOffset.Now);

        Assert.Equal("Master", data.Store.VoiceOutput);
        Assert.Equal(target, data.Store.VoiceTerminalId);
    }

    [Theory]
    [InlineData("screen", "Screen")]
    [InlineData("SCREEN", "Screen")]
    [InlineData(" Screen ", "Screen")]
    [InlineData("Master", "Master")]
    [InlineData("both", "Screen")]
    [InlineData("garbage", "Screen")]
    public async Task LoadAsync_normalizes_VoiceOutput_case_insensitively_and_falls_back_to_Screen(string raw, string expected)
    {
        await using var host = await KdsApiTestHost.StartAsync();

        await using var db = host.CreateDbContext();
        var store = await db.StoreConfigs.OrderBy(x => x.Uid).FirstAsync();
        store.VoiceOutput = raw;
        await db.SaveChangesAsync();

        var data = await SnapshotLoader.LoadAsync(db, DateTimeOffset.Now);

        Assert.Equal(expected, data.Store.VoiceOutput);

        // 保留原值供自检判定（非法值不改写库里的脏数据）
        await using var verifyDb = host.CreateDbContext();
        var persisted = await verifyDb.StoreConfigs.AsNoTracking().OrderBy(x => x.Uid).FirstAsync();
        Assert.Equal(raw, persisted.VoiceOutput);
    }

    [Fact]
    public void Empty_store_state_and_empty_snapshot_default_VoiceOutput_to_Screen_and_VoiceTerminalId_null()
    {
        Assert.Equal("Screen", StoreState.Empty.VoiceOutput);
        Assert.Null(StoreState.Empty.VoiceTerminalId);
        Assert.Equal("Screen", MasterSnapshotData.Empty.Store.VoiceOutput);
        Assert.Null(MasterSnapshotData.Empty.Store.VoiceTerminalId);
    }
}
