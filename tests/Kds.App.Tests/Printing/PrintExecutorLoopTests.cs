namespace Kds.App.Tests.Printing;

using System.Net;
using System.Net.Http;
using Kds.App.Printing;
using Xunit;

/// <summary>执行器循环状态机单测（设计 §8.2 T1–T4 / T6 / T8–T11 / T13）。</summary>
public sealed class PrintExecutorLoopTests
{
    private static PrintExecutorLoop CreateLoop(
        FakePrintApiHandler handler,
        FakePrinterQueueTransport transport,
        FakeClock clock,
        List<(string Level, string Message)> logs)
    {
        var options = new PrintExecutorOptions
        {
            ServerBaseUrl = "http://localhost:5000",
            TerminalId = PrintWire.TerminalId,
        };
        var client = new PrintApiClient(new HttpClient(handler), options.ServerBaseUrl, options.DeviceKey);
        return new PrintExecutorLoop(
            options,
            client,
            transport,
            clock.Delay,
            () => clock.Now,
            (level, message) =>
            {
                lock (logs)
                {
                    logs.Add((level, message));
                }
            });
    }

    private static RecordedRequest SinglePost(FakePrintApiHandler handler)
    {
        var posts = handler.Requests.Where(r => r.Method == "POST").ToList();
        Assert.Single(posts);
        return posts[0];
    }

    // T1：空队列 → 等 1500ms 再 E1；E1 请求 max=1
    [Fact]
    public async Task T1_EmptyQueue_Waits1500msBetweenPollsAndRequestsMax1()
    {
        var clock = new FakeClock { AutoAdvance = true };
        var cts = new CancellationTokenSource();
        var timestamps = new List<TimeSpan>();
        var handler = new FakePrintApiHandler();
        handler.OnRequest = _ => timestamps.Add(clock.Now);
        handler.StepJson(HttpStatusCode.OK, PrintWire.EmptyClaim());
        handler.StepJson(HttpStatusCode.OK, PrintWire.EmptyClaim());
        handler.StepJson(HttpStatusCode.OK, PrintWire.EmptyClaim());
        handler.StepCancel(cts);

        var transport = new FakePrinterQueueTransport();
        var logs = new List<(string Level, string Message)>();
        var loop = CreateLoop(handler, transport, clock, logs);

        await loop.RunAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(timestamps.Count >= 3, "应至少轮询 3 次");
        Assert.Equal(TimeSpan.FromMilliseconds(1500), timestamps[1] - timestamps[0]);
        Assert.Equal(TimeSpan.FromMilliseconds(1500), timestamps[2] - timestamps[1]);
        Assert.All(clock.RequestedDelays, d => Assert.Equal(TimeSpan.FromMilliseconds(1500), d));
        Assert.All(handler.Requests, r => Assert.Contains("max=1", r.Url));
        Assert.All(handler.Requests, r => Assert.Contains("terminalId=" + PrintWire.TerminalId, r.Url));
    }

    // T2：领到 1 条 → E2 → 送打印 → E3 Success
    [Fact]
    public async Task T2_ClaimedJob_GoesE1ThenE2ThenPrintThenE3Success()
    {
        var clock = new FakeClock { AutoAdvance = true };
        var cts = new CancellationTokenSource();
        var handler = new FakePrintApiHandler()
            .StepJson(HttpStatusCode.OK, PrintWire.ClaimOneJob())
            .StepJson(HttpStatusCode.OK, PrintWire.Payload())
            .StepJson(HttpStatusCode.OK, PrintWire.ResultOk())
            .StepCancel(cts);
        var transport = new FakePrinterQueueTransport();
        var logs = new List<(string Level, string Message)>();
        var loop = CreateLoop(handler, transport, clock, logs);

        await loop.RunAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(handler.Requests.Count >= 3);
        Assert.Equal("GET", handler.Requests[0].Method);
        Assert.Contains("/api/Print/Jobs?terminalId=" + PrintWire.TerminalId, handler.Requests[0].Url);
        Assert.Equal("GET", handler.Requests[1].Method);
        Assert.Contains($"/api/Print/Jobs/{PrintWire.JobId:D}/Payload?terminalId={PrintWire.TerminalId}", handler.Requests[1].Url);
        Assert.Equal("POST", handler.Requests[2].Method);
        Assert.Contains($"/api/Print/Jobs/{PrintWire.JobId:D}/Result", handler.Requests[2].Url);

        var submit = Assert.Single(transport.Requests);
        Assert.Equal("XP-80C", submit.QueueName);
        Assert.Equal($"Kds:{PrintWire.JobId:N}", submit.DocumentName);
        Assert.Equal(PrintWire.PayloadBytes, submit.Payload);
        Assert.Equal(512, submit.ChunkBytes);
        Assert.Equal(TimeSpan.FromSeconds(90), submit.Budget);

        var body = FakePrintApiHandler.ParseBody(handler.Requests[2]);
        Assert.Equal(PrintWire.TerminalId, body.GetProperty("TerminalId").GetString());
        Assert.True(body.GetProperty("Success").GetBoolean());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, body.GetProperty("ErrorCode").ValueKind);
        Assert.True(body.GetProperty("ElapsedMs").GetInt32() >= 0);

        Assert.Contains(logs, l => l.Level == "INFO" && l.Message.StartsWith("打印认领 job=", StringComparison.Ordinal));
        Assert.Contains(logs, l => l.Level == "INFO" && l.Message.StartsWith("打印完成 job=", StringComparison.Ordinal));
        Assert.Contains(logs, l => l.Level == "INFO" && l.Message.StartsWith("打印执行器启动 terminal=", StringComparison.Ordinal));
    }

    // T3：E2 404 / 409 → 不调用 PrintAsync、不发 E3，回 E1
    [Fact]
    public async Task T3_E2NotFoundOrConflict_SkipsPrintAndDoesNotSendE3()
    {
        await AssertE2DroppedAsync(HttpStatusCode.NotFound, PrintWire.ErrorBody("PRINT_JOB_NOT_FOUND", null));
        await AssertE2DroppedAsync(HttpStatusCode.Conflict, PrintWire.ErrorBody("PRINT_JOB_STATE_INVALID", "NotClaimedByTerminal"));
        await AssertE2DroppedAsync(HttpStatusCode.Conflict, PrintWire.ErrorBody("PRINT_JOB_STATE_INVALID", "LeaseExpired"));
    }

    private static async Task AssertE2DroppedAsync(HttpStatusCode e2Status, string e2Body)
    {
        var clock = new FakeClock { AutoAdvance = true };
        var cts = new CancellationTokenSource();
        var handler = new FakePrintApiHandler()
            .StepJson(HttpStatusCode.OK, PrintWire.ClaimOneJob())
            .StepJson(e2Status, e2Body)
            .StepCancel(cts);
        var transport = new FakePrinterQueueTransport();
        var logs = new List<(string Level, string Message)>();
        var loop = CreateLoop(handler, transport, clock, logs);

        await loop.RunAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(transport.Requests);
        Assert.DoesNotContain(handler.Requests, r => r.Method == "POST");
        Assert.Equal(2, handler.Requests.Count(r => r.Method == "GET" && r.Url.Contains("/api/Print/Jobs?terminalId=")));
    }

    // T4：E2 5xx → 不打印；E3 Success=false EXACT UNKNOWN，ErrorMessage 含 HTTP 5xx
    [Fact]
    public async Task T4_E2ServerError_SendsE3UnknownWithoutPrinting()
    {
        var clock = new FakeClock { AutoAdvance = true };
        var cts = new CancellationTokenSource();
        var handler = new FakePrintApiHandler()
            .StepJson(HttpStatusCode.OK, PrintWire.ClaimOneJob())
            .StepJson(HttpStatusCode.InternalServerError, PrintWire.ErrorBody("INTERNAL_ERROR", null))
            .StepJson(HttpStatusCode.OK, PrintWire.ResultOk())
            .StepCancel(cts);
        var transport = new FakePrinterQueueTransport();
        var logs = new List<(string Level, string Message)>();
        var loop = CreateLoop(handler, transport, clock, logs);

        await loop.RunAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(transport.Requests);
        var post = SinglePost(handler);
        var body = FakePrintApiHandler.ParseBody(post);
        Assert.False(body.GetProperty("Success").GetBoolean());
        Assert.Equal("UNKNOWN", body.GetProperty("ErrorCode").GetString());
        Assert.Contains("HTTP 500", body.GetProperty("ErrorMessage").GetString());
    }

    // T6：预算耗尽 → cancel 1 次 → E3 WRITE_TIMEOUT，ElapsedMs ≈ B
    [Fact]
    public async Task T6_BudgetExhausted_CancelsOnceAndReportsWriteTimeout()
    {
        var clock = new FakeClock { AutoAdvance = true };
        var cts = new CancellationTokenSource();
        var handler = new FakePrintApiHandler()
            .StepJson(HttpStatusCode.OK, PrintWire.ClaimOneJob())
            .StepJson(HttpStatusCode.OK, PrintWire.Payload())
            .StepJson(HttpStatusCode.OK, PrintWire.ResultOk())
            .StepCancel(cts);
        var cancelCount = 0;
        var transport = new FakePrinterQueueTransport();
        transport.Handler = async (request, ct) =>
        {
            await clock.Delay(request.Budget, ct);
            cancelCount++;
            return new PrintTransportResult(PrintJobOutcome.WriteTimeout, "JOB_STATUS_NONE; waited 90000ms", request.Budget);
        };
        var logs = new List<(string Level, string Message)>();
        var loop = CreateLoop(handler, transport, clock, logs);

        await loop.RunAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5));

        var submit = Assert.Single(transport.Requests);
        Assert.Equal(TimeSpan.FromSeconds(90), submit.Budget);
        Assert.Equal(1, cancelCount);

        var body = FakePrintApiHandler.ParseBody(SinglePost(handler));
        Assert.False(body.GetProperty("Success").GetBoolean());
        Assert.Equal("WRITE_TIMEOUT", body.GetProperty("ErrorCode").GetString());
        var elapsedMs = body.GetProperty("ElapsedMs").GetInt32();
        Assert.InRange(elapsedMs, 85000, 90000);
        Assert.Contains(logs, l => l.Level == "WARN" && l.Message.Contains("code=WRITE_TIMEOUT"));
    }

    // T8：E1 403 EnablePrintDisabled → 间隔 10s + WARN 状态切换只 1 行；恢复 200 后回 1500ms
    [Fact]
    public async Task T8_EnablePrintDisabled_Throttles10sAndWarnsOnlyOnStateChange()
    {
        var clock = new FakeClock { AutoAdvance = true };
        var cts = new CancellationTokenSource();
        var denied = PrintWire.ErrorBody("TERMINAL_NOT_ALLOWED", "EnablePrintDisabled");
        var handler = new FakePrintApiHandler()
            .StepJson(HttpStatusCode.Forbidden, denied)
            .StepJson(HttpStatusCode.Forbidden, denied)
            .StepJson(HttpStatusCode.OK, PrintWire.EmptyClaim())
            .StepCancel(cts);
        var transport = new FakePrinterQueueTransport();
        var logs = new List<(string Level, string Message)>();
        var loop = CreateLoop(handler, transport, clock, logs);

        await loop.RunAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(
            [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(1500)],
            clock.RequestedDelays);
        var warns = logs.Where(l => l.Level == "WARN" && l.Message.Contains("EnablePrintDisabled", StringComparison.Ordinal)).ToList();
        Assert.Single(warns);
        Assert.Equal("打印执行器被拒：EnablePrintDisabled（降频 10s）", warns[0].Message);
    }

    // T9：E1 网络异常序列 → 1.5/3/5/10/10s；成功后归零 1500ms
    [Fact]
    public async Task T9_NetworkErrors_BackOffThenResetAfterSuccess()
    {
        var clock = new FakeClock { AutoAdvance = true };
        var cts = new CancellationTokenSource();
        var handler = new FakePrintApiHandler();
        for (var i = 0; i < 5; i++)
        {
            handler.StepThrow(new HttpRequestException("network down"));
        }

        handler.StepJson(HttpStatusCode.OK, PrintWire.EmptyClaim());
        handler.StepCancel(cts);
        var transport = new FakePrinterQueueTransport();
        var logs = new List<(string Level, string Message)>();
        var loop = CreateLoop(handler, transport, clock, logs);

        await loop.RunAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(
            [
                TimeSpan.FromMilliseconds(1500),
                TimeSpan.FromSeconds(3),
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(10),
                TimeSpan.FromSeconds(10),
                TimeSpan.FromMilliseconds(1500),
            ],
            clock.RequestedDelays);
    }

    // T10：E3 网络失败 → 重试 3 次（1s/2s/4s）后放弃；不抛异常；循环继续
    [Fact]
    public async Task T10_E3NetworkFailure_RetriesThenAbandonsAndContinuesLoop()
    {
        var clock = new FakeClock { AutoAdvance = true };
        var cts = new CancellationTokenSource();
        var handler = new FakePrintApiHandler()
            .StepJson(HttpStatusCode.OK, PrintWire.ClaimOneJob())
            .StepJson(HttpStatusCode.OK, PrintWire.Payload());
        for (var i = 0; i < 4; i++)
        {
            handler.StepThrow(new HttpRequestException("result post failed"));
        }

        handler.StepCancel(cts);
        var transport = new FakePrinterQueueTransport();
        var logs = new List<(string Level, string Message)>();
        var loop = CreateLoop(handler, transport, clock, logs);

        await loop.RunAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(
            [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)],
            clock.RequestedDelays);
        Assert.Equal(4, handler.Requests.Count(r => r.Method == "POST"));
        Assert.Contains(logs, l => l.Level == "ERROR" && l.Message.Contains("打印回执放弃"));
        // 放弃后循环继续：还发了后续 E1
        Assert.True(handler.Requests.Count(r => r.Url.Contains("/api/Print/Jobs?terminalId=")) >= 2);
    }

    // T11：退出取消 → 循环 ≤2s 退出，在途单不发 E3
    [Fact]
    public async Task T11_ExitCancellation_ExitsPromptlyWithoutSendingE3()
    {
        var clock = new FakeClock();
        var cts = new CancellationTokenSource();
        var handler = new FakePrintApiHandler()
            .StepJson(HttpStatusCode.OK, PrintWire.ClaimOneJob())
            .StepJson(HttpStatusCode.OK, PrintWire.Payload());
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new FakePrinterQueueTransport();
        transport.Handler = async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return new PrintTransportResult(PrintJobOutcome.Success, null, TimeSpan.Zero);
        };
        var logs = new List<(string Level, string Message)>();
        var loop = CreateLoop(handler, transport, clock, logs);

        var runTask = loop.RunAsync(cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        await runTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Single(transport.Requests);
        Assert.Equal(2, handler.Requests.Count);
        Assert.DoesNotContain(handler.Requests, r => r.Method == "POST");
    }

    // T13：单并发不变量 ≤1；E3 未返回前不会发下一个 E1
    [Fact]
    public async Task T13_SingleConcurrency_NoNextE1UntilE3Returns()
    {
        var clock = new FakeClock { AutoAdvance = true };
        var cts = new CancellationTokenSource();
        var handler = new FakePrintApiHandler()
            .StepJson(HttpStatusCode.OK, PrintWire.ClaimOneJob())
            .StepJson(HttpStatusCode.OK, PrintWire.Payload())
            .StepJson(HttpStatusCode.OK, PrintWire.ResultOk())
            .StepJson(HttpStatusCode.OK, PrintWire.EmptyClaim())
            .StepCancel(cts);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new FakePrinterQueueTransport();
        transport.Handler = async (_, _) =>
        {
            started.TrySetResult();
            await gate.Task;
            return new PrintTransportResult(PrintJobOutcome.Success, null, TimeSpan.FromMilliseconds(10));
        };
        var logs = new List<(string Level, string Message)>();
        var loop = CreateLoop(handler, transport, clock, logs);

        var runTask = loop.RunAsync(cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 打印在途：只发了 E1 + E2，没有 E3，也没有下一个 E1
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal("GET", r.Method));

        gate.SetResult();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, transport.MaxConcurrency);
        Assert.Equal("GET", handler.Requests[0].Method);
        Assert.Equal("GET", handler.Requests[1].Method);
        Assert.Equal("POST", handler.Requests[2].Method);
        Assert.Equal("GET", handler.Requests[3].Method);
    }
}
