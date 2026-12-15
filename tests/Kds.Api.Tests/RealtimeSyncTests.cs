namespace Kds.Api.Tests;

using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Kds.Api.Configuration;
using Kds.Api.Contracts;
using Kds.Api.Outbox;
using Kds.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// 实时同步三件套：<c>Poll</c> 增量 / WebSocket 推送 / Outbox 回执（PRD 02 §2.10、08 §10.5、07 §9.14）。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite + 真种子 + 真 SignalR），断言一律看**响应 / 库表 / 真实推送帧**，
/// 不用 mock 自证。Outbox 投递器不挂在测试宿主上（<c>RunOutboxPump=false</c>），
/// 用例显式调一次 <see cref="OutboxPump.DeliverPendingAsync"/>，保证结果与「等多少毫秒」无关。
/// </remarks>
public sealed class RealtimeSyncTests
{
    private const string CookScreenCode = "SCR-COOK-01";
    private const string PrepScreenCode = "SCR-PREP-01";

    [Fact]
    public async Task Poll_reports_no_change_when_client_is_already_current()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (terminalId, screen) = await ResolveScreenAsync(host, CookScreenCode);

        var poll = await host.GetAsync<PollResponse>(
            $"/api/Terminal/{terminalId}/Poll?sinceRevision={screen.Revision}");

        Assert.Equal("OK", poll.ErrorCode);
        Assert.False(poll.RevChanged);
        Assert.False(poll.RequiredFullSync);
        Assert.Equal(screen.Revision, poll.ServerRevision);
        Assert.Empty(poll.UpsertDetails);
        Assert.Empty(poll.DeletedDetails);
        Assert.True(poll.PollIntervalSeconds > 0, "轮询间隔必须由服务端下发（PRD 02 §2.10.4 ⑤）");
    }

    [Fact]
    public async Task Poll_returns_only_the_changes_after_since_revision()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (terminalId, screen) = await ResolveScreenAsync(host, CookScreenCode);

        var first = screen.Details.First(row => row.Qty > 1m);

        var (_, firstBody) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Bump",
            new BumpRequest(first.DetailId, first.Stage, 1m, first.Version, null, "tester", null));
        var firstBump = KdsApiTestHost.Parse<BumpResponse>(firstBody);
        Assert.Equal("OK", firstBump.ErrorCode);

        // 同一条明细在窗口内变两次（划单 → 撤销）：第二变必须能把第一变覆盖回原状。
        // 用「撤回」而不是再划一次，是因为该行 Qty=2，连划两次会把剩余划到 0 并推进到下一工序
        // （那时它对该屏就是「消失」，属于下面最后一段的删除场景，不是 upsert 场景）。
        var (_, undoBody) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Undo",
            new UndoRequest(firstBump.OperationUid, firstBump.Version, null, "tester", null));
        var undone = KdsApiTestHost.Parse<UndoResponse>(undoBody);
        Assert.Equal("OK", undone.ErrorCode);

        // 同一条明细变了两次：窗口里只应出现一条 upsert，且是**当前**状态（撤销后回原份数 / 版本 +2）
        var poll = await host.GetAsync<PollResponse>(
            $"/api/Terminal/{terminalId}/Poll?sinceRevision={screen.Revision}");

        Assert.True(poll.RevChanged);
        Assert.False(poll.RequiredFullSync);
        Assert.Equal(undone.Revision, poll.ServerRevision);
        var firstRow = Assert.Single(poll.UpsertDetails);
        Assert.Equal(first.DetailId, firstRow.DetailId);
        Assert.Equal(first.RemainingQty, firstRow.RemainingQty);
        Assert.Equal(undone.Version, firstRow.Version);
        Assert.Equal(first.Stage, firstRow.Stage);
        Assert.Empty(poll.DeletedDetails);

        // 已经应用过的 Revision 再拉一次：不许重复下发（sinceRevision 之后只返回新变化）
        var idle = await host.GetAsync<PollResponse>(
            $"/api/Terminal/{terminalId}/Poll?sinceRevision={poll.ServerRevision}");
        Assert.False(idle.RevChanged);
        Assert.Empty(idle.UpsertDetails);
        Assert.Empty(idle.DeletedDetails);

        // 整段划完 → 该行推进到 Expo，离开制作屏：增量里必须是「删除该行」而不是「再 upsert 一遍」
        var leaving = screen.Details.First(row => row.DetailId != first.DetailId);
        var (_, leavingBody) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Bump",
            new BumpRequest(leaving.DetailId, leaving.Stage, leaving.RemainingQty, leaving.Version, null, "tester", null));
        Assert.Equal("OK", KdsApiTestHost.Parse<BumpResponse>(leavingBody).ErrorCode);

        var afterLeave = await host.GetAsync<PollResponse>(
            $"/api/Terminal/{terminalId}/Poll?sinceRevision={poll.ServerRevision}");
        Assert.Contains(leaving.DetailId, afterLeave.DeletedDetails);
        Assert.DoesNotContain(afterLeave.UpsertDetails, row => row.DetailId == leaving.DetailId);
    }

    [Fact]
    public async Task Poll_requires_full_sync_when_revision_is_missing_or_out_of_range()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (terminalId, screen) = await ResolveScreenAsync(host, CookScreenCode);

        // 本地 Revision 缺失（客户端刚启动 / 本地缓存在清理中）→ 必须全量
        var missing = await host.GetAsync<PollResponse>($"/api/Terminal/{terminalId}/Poll");
        Assert.True(missing.RequiredFullSync);
        Assert.Empty(missing.UpsertDetails);

        // 早于服务端基线（0 = 比投影加载还早）→ 必须全量
        var tooOld = await host.GetAsync<PollResponse>($"/api/Terminal/{terminalId}/Poll?sinceRevision=0");
        Assert.True(tooOld.RequiredFullSync);

        // 本地版本超前（换库 / 换店）→ 必须全量，不许当成「无变化」静默放过
        var fromFuture = await host.GetAsync<PollResponse>(
            $"/api/Terminal/{terminalId}/Poll?sinceRevision={screen.Revision + 9999}");
        Assert.True(fromFuture.RequiredFullSync);
    }

    [Fact]
    public async Task Poll_is_scoped_to_the_screen_and_does_not_leak_other_stations_rows()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (cookTerminalId, _) = await ResolveScreenAsync(host, CookScreenCode);
        var (prepTerminalId, prepScreen) = await ResolveScreenAsync(host, PrepScreenCode);

        var prepRow = prepScreen.Details.Single();

        // 在切配屏划单：制作屏看不到这条明细，增量里不许出现它的主键
        var (_, body) = await host.PostAsync(
            $"/api/Terminal/{prepTerminalId}/Bump",
            new BumpRequest(prepRow.DetailId, prepRow.Stage, 1m, prepRow.Version, null, "tester", null));
        Assert.Equal("OK", KdsApiTestHost.Parse<BumpResponse>(body).ErrorCode);

        var cookPoll = await host.GetAsync<PollResponse>(
            $"/api/Terminal/{cookTerminalId}/Poll?sinceRevision=0");

        Assert.True(cookPoll.RevChanged, "全局 Revision 对所有屏都在动");
        Assert.True(cookPoll.RequiredFullSync || cookPoll.UpsertDetails.Count == 0, "无关屏不该收到别的档口的增量");
        Assert.DoesNotContain(cookPoll.UpsertDetails, row => row.DetailId == prepRow.DetailId);
        Assert.DoesNotContain(prepRow.DetailId, cookPoll.DeletedDetails);

        // 切配屏自己拉：能拿到这一条
        var prepPoll = await host.GetAsync<PollResponse>(
            $"/api/Terminal/{prepTerminalId}/Poll?sinceRevision={prepScreen.Revision}");
        Assert.Contains(prepPoll.UpsertDetails, row => row.DetailId == prepRow.DetailId);
    }

    [Fact]
    public async Task Revision_increases_monotonically_across_writes()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (terminalId, screen) = await ResolveScreenAsync(host, CookScreenCode);

        var first = screen.Details[0];
        var second = screen.Details[1];

        var (_, firstBody) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Bump",
            new BumpRequest(first.DetailId, first.Stage, 1m, first.Version, null, "tester", null));
        var firstBump = KdsApiTestHost.Parse<BumpResponse>(firstBody);

        var (_, secondBody) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Bump",
            new BumpRequest(second.DetailId, second.Stage, 1m, second.Version, null, "tester", null));
        var secondBump = KdsApiTestHost.Parse<BumpResponse>(secondBody);

        Assert.True(firstBump.Revision > screen.Revision, "划单必须推进全局 Revision");
        Assert.True(secondBump.Revision > firstBump.Revision, "Revision 必须严格单调递增");

        // 撤单同样推进 Revision，且 Poll 的 ServerRevision 与响应里的 Revision 同源
        var (_, undoBody) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Undo",
            new UndoRequest(secondBump.OperationUid, secondBump.Version, null, "tester", null));
        var undone = KdsApiTestHost.Parse<UndoResponse>(undoBody);
        Assert.Equal("OK", undone.ErrorCode);
        Assert.True(undone.Revision > secondBump.Revision);

        var poll = await host.GetAsync<PollResponse>($"/api/Terminal/{terminalId}/Poll?sinceRevision={secondBump.Revision}");
        Assert.Equal(undone.Revision, poll.ServerRevision);
        Assert.True(poll.RevChanged);
        Assert.Equal(second.DetailId, poll.UpsertDetails.Single().DetailId);
        Assert.Equal(second.RemainingQty, poll.UpsertDetails.Single().RemainingQty);
    }

    [Fact]
    public async Task Bump_writes_a_pending_outbox_receipt_and_the_pump_marks_it_sent()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (terminalId, screen) = await ResolveScreenAsync(host, CookScreenCode);

        var target = screen.Details.First(row => row.Qty > 1m);
        var (_, body) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Bump",
            new BumpRequest(target.DetailId, target.Stage, 1m, target.Version, null, "tester", null));
        Assert.Equal("OK", KdsApiTestHost.Parse<BumpResponse>(body).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var message = await db.OutboxMessages.AsNoTracking().SingleAsync();
            Assert.Equal("Item.Complete", message.EventType);
            Assert.Equal("Pos", message.TargetKind);
            Assert.Equal(OutboxStatuses.Pending, message.Status);
            Assert.Equal(0, message.RetryCount);
            Assert.Null(message.SentAt);
            Assert.Contains(target.DetailId.ToString("N"), message.IdempotencyKey, StringComparison.OrdinalIgnoreCase);

            // 回执 payload 按 PRD 08 §10.4 的 required 字段给全（否则接真 POS 时才发现缺字段）
            using var payload = JsonDocument.Parse(message.Payload);
            var root = payload.RootElement;
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("PosOrderNo").GetString()));
            Assert.Equal(target.LineNo, root.GetProperty("LineNo").GetInt32());
            Assert.Equal("Cook", root.GetProperty("Stage").GetString());
            Assert.Equal(1m, root.GetProperty("CompletedQty").GetDecimal());
            Assert.Equal(target.RemainingQty - 1m, root.GetProperty("RemainingQty").GetDecimal());
            Assert.False(root.GetProperty("IsFullComplete").GetBoolean());
        }

        // 投递器跑一轮：Pending → Sent + SentAt（DDL 无 ProcessedAt 列，SentAt 即「已投递」时刻）
        await using var provider = BuildPumpProvider(host.Options);
        var report = await provider.GetRequiredService<OutboxPump>().DeliverPendingAsync();
        Assert.Equal(1, report.Scanned);
        Assert.Equal(1, report.Delivered);

        await using (var db = host.CreateDbContext())
        {
            var message = await db.OutboxMessages.AsNoTracking().SingleAsync();
            Assert.Equal(OutboxStatuses.Sent, message.Status);
            Assert.NotNull(message.SentAt);
            Assert.Null(message.LastError);
        }

        // 再跑一轮：已发送的不再重复投递（Sent 不被二次消费）
        var again = await provider.GetRequiredService<OutboxPump>().DeliverPendingAsync();
        Assert.Equal(0, again.Scanned);
    }

    [Fact]
    public async Task Undo_writes_an_item_undo_receipt()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (terminalId, screen) = await ResolveScreenAsync(host, CookScreenCode);

        var target = screen.Details.First(row => row.Qty > 1m);
        var (_, bumpBody) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Bump",
            new BumpRequest(target.DetailId, target.Stage, 1m, target.Version, null, "tester", null));
        var bumped = KdsApiTestHost.Parse<BumpResponse>(bumpBody);

        var (_, undoBody) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Undo",
            new UndoRequest(bumped.OperationUid, bumped.Version, null, "tester", null));
        Assert.Equal("OK", KdsApiTestHost.Parse<UndoResponse>(undoBody).ErrorCode);

        await using var db = host.CreateDbContext();
        var undo = await db.OutboxMessages
            .AsNoTracking()
            .SingleAsync(message => message.EventType == "Item.Undo");

        Assert.Equal(OutboxStatuses.Pending, undo.Status);
        using var payload = JsonDocument.Parse(undo.Payload);
        var root = payload.RootElement;
        Assert.Equal("Cook", root.GetProperty("UndoStage").GetString());
        Assert.Equal("Cook", root.GetProperty("RestoredStage").GetString());
        Assert.Equal(1m, root.GetProperty("Qty").GetDecimal());
        Assert.True(root.TryGetProperty("OccurredAt", out _));
    }

    [Fact]
    public async Task Failed_delivery_is_backed_off_and_eventually_dead_lettered()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (terminalId, screen) = await ResolveScreenAsync(host, CookScreenCode);

        var target = screen.Details[0];
        await host.PostAsync(
            $"/api/Terminal/{terminalId}/Bump",
            new BumpRequest(target.DetailId, target.Stage, 1m, target.Version, null, "tester", null));

        // 固定时钟：退避窗口断言（NextRetryAt > now）不能依赖真实时钟是否跨秒
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using var provider = BuildPumpProvider(host.Options, new AlwaysFailingTransport(), clock);
        var pump = provider.GetRequiredService<OutboxPump>();

        var first = await pump.DeliverPendingAsync();
        Assert.Equal(1, first.Retried);
        Assert.Equal(0, first.Delivered);

        await using (var db = host.CreateDbContext())
        {
            var message = await db.OutboxMessages.AsNoTracking().SingleAsync();
            Assert.Equal(OutboxStatuses.Failed, message.Status);
            Assert.Equal(1, message.RetryCount);
            Assert.False(string.IsNullOrWhiteSpace(message.LastError));
            Assert.NotNull(message.NextRetryAt);
            Assert.Null(message.SentAt);
        }

        // 退避窗口内不再被取走（NextRetryAt 未到）
        var withinWindow = await pump.DeliverPendingAsync();
        Assert.Equal(0, withinWindow.Scanned);

        // 把退避时间清零重试到上限：第 10 次失败必须转死信（PRD 07 §9.14：最多 10 次）
        for (var attempt = 2; attempt <= OutboxPump.MaxAttempts; attempt++)
        {
            await using var db = host.CreateDbContext();
            await db.OutboxMessages.ExecuteUpdateAsync(setters => setters.SetProperty(m => m.NextRetryAt, _ => (DateTimeOffset?)null));
            await pump.DeliverPendingAsync();
        }

        await using (var db = host.CreateDbContext())
        {
            var message = await db.OutboxMessages.AsNoTracking().SingleAsync();
            Assert.Equal(OutboxStatuses.DeadLetter, message.Status);
            Assert.Equal(OutboxPump.MaxAttempts, message.RetryCount);
            Assert.Null(message.NextRetryAt);
        }
    }

    [Fact]
    public async Task WebSocket_push_delivers_the_bump_increment_to_the_connected_screen()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (terminalId, screen) = await ResolveScreenAsync(host, CookScreenCode);

        await using var client = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, terminalId);

        // 用「还剩多份」的行：部分划单后这一行仍留在本屏，推送里必须是 upsert（不是删除）
        var target = screen.Details.First(row => row.RemainingQty > 1m);
        var (_, body) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Bump",
            new BumpRequest(target.DetailId, target.Stage, 1m, target.Version, null, "tester", null));
        var bumped = KdsApiTestHost.Parse<BumpResponse>(body);
        Assert.Equal("OK", bumped.ErrorCode);

        var frame = await client.WaitForInvocationAsync("LineCompleted", TimeSpan.FromSeconds(20));
        Assert.NotNull(frame);

        using var document = JsonDocument.Parse(frame!);
        var arguments = document.RootElement.GetProperty("arguments");
        Assert.Equal(1, arguments.GetArrayLength());

        var increment = arguments[0].Deserialize<TerminalIncrementDto>(ApiJson.Options);
        Assert.NotNull(increment);
        Assert.Equal(bumped.Revision, increment!.Revision);
        var row = Assert.Single(increment.UpsertDetails);
        Assert.Equal(target.DetailId, row.DetailId);
        Assert.Equal(target.RemainingQty - 1m, row.RemainingQty);
        Assert.Equal(target.Version + 1, row.Version);
        Assert.Empty(increment.DeletedDetails);
    }

    [Fact]
    public async Task WebSocket_push_reports_a_line_leaving_the_screen_as_deleted()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (terminalId, screen) = await ResolveScreenAsync(host, CookScreenCode);

        await using var client = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, terminalId);

        // 整份划完 → 该行推进到 Expo，离开制作屏：增量里必须是「删除」，不是「再 upsert 一遍」
        var target = screen.Details.First(row => row.RemainingQty == 1m);
        var (_, body) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Bump",
            new BumpRequest(target.DetailId, target.Stage, target.RemainingQty, target.Version, null, "tester", null));
        var bumped = KdsApiTestHost.Parse<BumpResponse>(body);
        Assert.Equal("OK", bumped.ErrorCode);

        var frame = await client.WaitForInvocationAsync("LineCompleted", TimeSpan.FromSeconds(20));
        Assert.NotNull(frame);

        using var document = JsonDocument.Parse(frame!);
        var increment = document.RootElement.GetProperty("arguments")[0]
            .Deserialize<TerminalIncrementDto>(ApiJson.Options);
        Assert.NotNull(increment);
        Assert.Equal(bumped.Revision, increment!.Revision);
        Assert.Contains(target.DetailId, increment.DeletedDetails);
        Assert.DoesNotContain(increment.UpsertDetails, row => row.DetailId == target.DetailId);
    }

    [Fact]
    public async Task WebSocket_rejects_an_unknown_terminal_instead_of_streaming_to_it()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        // 握手阶段就该 401（不是「连上了再被踢」）：屏端据此提示「重新绑定终端」
        var error = await Assert.ThrowsAnyAsync<WebSocketException>(
            () => SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, Guid.NewGuid()));

        Assert.Contains("401", error.Message, StringComparison.Ordinal);
    }

    private static async Task<(Guid TerminalId, ActiveItemsResponse Screen)> ResolveScreenAsync(
        KdsApiTestHost host,
        string terminalCode)
    {
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        var terminal = terminals.Items.Single(item => item.TerminalCode == terminalCode);
        Assert.True(terminal.IsEnabled);

        var screen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminal.Uid}/ActiveItems");
        return (terminal.Uid, screen);
    }

    private static ServiceProvider BuildPumpProvider(
        KdsApiOptions options,
        IOutboxTransport? transport = null,
        TimeProvider? clock = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton(options);
        services.AddSingleton(clock ?? TimeProvider.System);
        services.AddSingleton(transport ?? new LoggedOutboxTransport(NullLogger<LoggedOutboxTransport>.Instance));
        services.AddDbContext<KdsDbContext>(db => db.UseSqlite(options.ConnectionString));
        services.AddSingleton<OutboxPump>();

        return services.BuildServiceProvider();
    }

    /// <summary>固定时刻时钟（测试项目未引 Microsoft.Extensions.TimeProvider.Testing，手写极简实现）。</summary>
    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>永远失败的投递通道（验证退避 → 死信闭环）。</summary>
    private sealed class AlwaysFailingTransport : IOutboxTransport
    {
        public Task<string?> DeliverAsync(Kds.Infrastructure.Persistence.Entities.OutboxMessage message, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>("POS 不可达（测试用）");
    }
}

/// <summary>
/// 极简 SignalR 客户端（JSON 协议 + WebSocket 传输 + SkipNegotiation），只够断言「屏端真的收到推送」。
/// </summary>
/// <remarks>
/// 不用 SignalR 客户端包：本仓测试项目不引额外 NuGet（AGENTS：不擅自改依赖），
/// 而握手帧 <c>{"protocol":"json","version":1}\u001e</c> 与推送帧 <c>{"type":1,"target":...,"arguments":[...]}</c>
/// 都是协议公开格式，手写 20 行即可验证真实推送路径，比 mock <c>IHubContext</c> 有说服力。
/// </remarks>
internal sealed class SignalRWebSocketClient : IAsyncDisposable
{
    private const char RecordSeparator = '\u001e';

    private readonly ClientWebSocket _socket;
    private readonly List<byte> _pending = [];

    private SignalRWebSocketClient(ClientWebSocket socket) => _socket = socket;

    public static async Task<SignalRWebSocketClient> ConnectAsync(
        Uri httpBase,
        Guid terminalId,
        string? deviceKey = null)
    {
        var socket = new ClientWebSocket();

        // SkipNegotiation：**不能**带 id 查询参数。SignalR 把 id 当作「已协商连接」的句柄，
        // 跳过协商还带 id 会被 HttpConnectionDispatcher 回 404 "No Connection with that ID"。
        var query = $"?terminalId={terminalId}";
        if (!string.IsNullOrWhiteSpace(deviceKey))
        {
            query += "&deviceKey=" + Uri.EscapeDataString(deviceKey);
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await socket.ConnectAsync(new Uri($"ws://{httpBase.Authority}/hub/KdsHub{query}"), timeout.Token);

        var client = new SignalRWebSocketClient(socket);
        await client.SendAsync("{\"protocol\":\"json\",\"version\":1}\u001e", timeout.Token);

        var ack = await client.ReceiveFrameAsync(timeout.Token);
        if (ack is null || ack.Contains("\"error\"", StringComparison.Ordinal))
        {
            await client.DisposeAsync();
            throw new InvalidOperationException("SignalR 握手失败：" + (ack ?? "<连接已关闭>"));
        }

        return client;
    }

    /// <summary>读到指定 Hub 方法名为止（跳过 ping / 握手帧）。</summary>
    public async Task<string?> WaitForInvocationAsync(string target, TimeSpan timeout)
    {
        using var timeoutSource = new CancellationTokenSource(timeout);
        var deadline = DateTimeOffset.UtcNow + timeout;

        while (DateTimeOffset.UtcNow < deadline)
        {
            var frame = await ReceiveFrameAsync(timeoutSource.Token);
            if (frame is null)
            {
                return null;
            }

            if (frame.Contains($"\"target\":\"{target}\"", StringComparison.Ordinal))
            {
                return frame;
            }
        }

        return null;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", timeout.Token);
            }
        }
        catch (WebSocketException)
        {
            // 服务端先关也没关系
        }
        finally
        {
            _socket.Dispose();
        }
    }

    private async Task SendAsync(string text, CancellationToken cancellationToken)
        => await _socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, cancellationToken);

    private async Task<string?> ReceiveFrameAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        while (true)
        {
            var separatorIndex = _pending.IndexOf((byte)RecordSeparator);
            if (separatorIndex >= 0)
            {
                var frame = Encoding.UTF8.GetString([.. _pending.GetRange(0, separatorIndex)]);
                _pending.RemoveRange(0, separatorIndex + 1);
                return frame;
            }

            WebSocketReceiveResult result;
            try
            {
                result = await _socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
            }
            catch (WebSocketException)
            {
                return null;
            }
            catch (OperationCanceledException)
            {
                return null;
            }

            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            _pending.AddRange(buffer.AsSpan(0, result.Count).ToArray());
        }
    }
}
