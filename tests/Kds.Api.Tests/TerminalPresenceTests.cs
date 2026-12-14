namespace Kds.Api.Tests;

using System.Net.WebSockets;
using Kds.Api.Contracts;
using Kds.Api.Realtime;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// 终端在线状态跟踪：<c>TerminalPresenceService</c> + Hub 连接生命周期 + <c>GET /api/Admin/terminals</c> 的 <c>IsOnline</c>。
/// </summary>
/// <remarks>
/// <para>
/// 在线口径写死一条：**SignalR 连接存在即在线，全部断开即离线**（本卡红线，不引入心跳）。
/// 因此这里既测真连接（真 Kestrel + 真 SignalR 握手 / 关闭），也测服务本身的计数边界——
/// 「多连接不误判」和「未登记连接不减计数」是这条口径最容易出错的两处，各配一正一反。
/// </para>
/// <para>
/// 断开是服务端异步回调，用例一律用「轮询到期望状态、超时即失败」而不是睡固定毫秒，
/// 避免机器慢时偶发红。
/// </para>
/// </remarks>
public sealed class TerminalPresenceTests
{
    private const string CookScreenCode = "SCR-COOK-01";
    private const string PrepScreenCode = "SCR-PREP-01";

    [Fact]
    public async Task Screen_is_online_while_the_hub_connection_is_open_and_offline_after_it_closes()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminalId = await ResolveTerminalIdAsync(host, CookScreenCode);

        // 连接前：配置里的屏一律离线（不拿终端存在冒充在线）
        Assert.False(await IsOnlineAsync(host, terminalId));

        var client = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, terminalId);
        try
        {
            Assert.True(
                await WaitForOnlineStateAsync(host, terminalId, expected: true),
                "Hub 连上后 /api/Admin/terminals 必须下发 IsOnline=true");
        }
        finally
        {
            await client.DisposeAsync();
        }

        Assert.True(
            await WaitForOnlineStateAsync(host, terminalId, expected: false),
            "屏端关闭连接后 /api/Admin/terminals 必须回到 IsOnline=false");
    }

    [Fact]
    public async Task Two_connections_on_the_same_screen_keep_it_online_until_the_last_one_closes()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminalId = await ResolveTerminalIdAsync(host, CookScreenCode);

        var first = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, terminalId);
        var second = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, terminalId);

        try
        {
            Assert.True(
                await WaitForOnlineStateAsync(host, terminalId, expected: true),
                "同一屏两个 tab 都连上后应在线");

            // 关掉其中一个 tab：屏还在，不能判离线
            await first.DisposeAsync();

            // 先给断开回调一点时间落定，再断言「仍然是 true」——否则这条断言可能读到关闭前的状态而假通过
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            Assert.True(
                await IsOnlineAsync(host, terminalId),
                "还有一个连接活着时，不能因为关掉一个 tab 就把整块屏判离线（连接计数口径）");
        }
        finally
        {
            await second.DisposeAsync();
        }

        Assert.True(
            await WaitForOnlineStateAsync(host, terminalId, expected: false),
            "最后一个连接断开后该屏才算离线");
    }

    [Fact]
    public async Task Two_screens_connected_at_the_same_time_are_both_reported_online()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var cook = await ResolveTerminalIdAsync(host, CookScreenCode);
        var prep = await ResolveTerminalIdAsync(host, PrepScreenCode);

        var cookClient = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, cook);
        var prepClient = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, prep);

        try
        {
            Assert.True(await WaitForOnlineStateAsync(host, cook, expected: true), "制作屏应在线");
            Assert.True(await WaitForOnlineStateAsync(host, prep, expected: true), "备菜屏应在线");

            var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
            Assert.Equal(2, terminals.Items.Count(item => item.IsOnline));
        }
        finally
        {
            await cookClient.DisposeAsync();
            await prepClient.DisposeAsync();
        }

        Assert.True(await WaitForOnlineStateAsync(host, cook, expected: false), "制作屏断开后应离线");
        Assert.True(await WaitForOnlineStateAsync(host, prep, expected: false), "备菜屏断开后应离线");
    }

    [Fact]
    public async Task A_rejected_connection_does_not_mark_any_screen_online()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        // 握手阶段就被拒（屏不存在 → 401）：这种连接从没上线，不能凭「连过」留下在线痕迹
        await Assert.ThrowsAnyAsync<WebSocketException>(
            () => SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, Guid.NewGuid()));

        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        Assert.DoesNotContain(terminals.Items, item => item.IsOnline);
    }

    [Fact]
    public void Service_counts_connections_and_ignores_unknown_connections()
    {
        var service = NewService();
        var terminalId = Guid.NewGuid();
        var otherTerminalId = Guid.NewGuid();

        Assert.False(service.IsOnline(terminalId));
        Assert.Equal(0, service.OnlineTerminalCount);

        // 未登记过的连接断开：不计数、不抛、不产生离线事件（握手被拒的连接会走到这里）
        Assert.Null(service.Unregister("never-registered"));
        Assert.False(service.IsOnline(terminalId));

        var first = service.Register("conn-1", terminalId);
        Assert.True(first.Online);
        Assert.Equal(1, first.ConnectionCount);
        Assert.True(service.IsOnline(terminalId));

        // 同一屏第二个连接：计数 +1，仍在线
        var second = service.Register("conn-2", terminalId);
        Assert.Equal(2, second.ConnectionCount);
        Assert.True(service.IsOnline(terminalId));

        // 另一个屏独立计数
        service.Register("conn-3", otherTerminalId);
        Assert.Equal(2, service.OnlineTerminalCount);

        // 关掉一个连接：屏仍在线
        var afterFirstClose = service.Unregister("conn-1");
        Assert.NotNull(afterFirstClose);
        Assert.Equal(1, afterFirstClose!.Value.ConnectionCount);
        Assert.True(service.IsOnline(terminalId));

        // 关掉最后一个连接：归零即离线
        Assert.Null(service.Unregister("conn-2"));
        Assert.False(service.IsOnline(terminalId));
        Assert.Null(service.GetPresence(terminalId));

        // 再断一次（重复断开 / 已离线）：仍然是 no-op，计数不会被压到负数
        Assert.Null(service.Unregister("conn-2"));
        Assert.False(service.IsOnline(terminalId));

        // 还是在线的那块屏不受影响
        Assert.True(service.IsOnline(otherTerminalId));
        Assert.Equal(1, service.OnlineTerminalCount);
    }

    [Fact]
    public void Registering_the_same_connection_id_twice_keeps_the_count_at_one()
    {
        var service = NewService();
        var terminalId = Guid.NewGuid();

        service.Register("conn-1", terminalId);
        var again = service.Register("conn-1", terminalId);

        Assert.Equal(1, again.ConnectionCount);
        Assert.Equal(1, service.OnlineTerminalCount);
    }

    private static TerminalPresenceService NewService()
        => new(TimeProvider.System, NullLogger<TerminalPresenceService>.Instance);

    private static async Task<Guid> ResolveTerminalIdAsync(KdsApiTestHost host, string terminalCode)
    {
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        return terminals.Items.Single(item => item.TerminalCode == terminalCode).Uid;
    }

    private static async Task<bool> IsOnlineAsync(KdsApiTestHost host, Guid terminalId)
    {
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        return terminals.Items.Single(item => item.Uid == terminalId).IsOnline;
    }

    /// <summary>轮询到期望的在线状态（断开回调是异步的，睡固定时间会偶发红）。</summary>
    private static async Task<bool> WaitForOnlineStateAsync(KdsApiTestHost host, Guid terminalId, bool expected)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await IsOnlineAsync(host, terminalId) == expected)
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }

        return false;
    }
}
