namespace Kds.App.Tests.Printing;

using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Kds.App.Printing;

/// <summary>可注入延时 + 单调时钟替身（不新增 NuGet）。</summary>
internal sealed class FakeClock
{
    private readonly object _gate = new();
    private readonly List<(TimeSpan Deadline, TaskCompletionSource Tcs)> _waiters = [];
    private TimeSpan _now;

    /// <summary>true：每次延时立刻把时钟推进并把 Task 完成（驱动循环快速跑完）。</summary>
    public bool AutoAdvance { get; set; }

    public List<TimeSpan> RequestedDelays { get; } = [];

    public TimeSpan Now
    {
        get
        {
            lock (_gate)
            {
                return _now;
            }
        }
    }

    public Task Delay(TimeSpan delay, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            RequestedDelays.Add(delay);
            if (delay <= TimeSpan.Zero || AutoAdvance)
            {
                if (delay > TimeSpan.Zero)
                {
                    _now += delay;
                }

                return Task.CompletedTask;
            }

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((_now + delay, tcs));
            if (ct.CanBeCanceled)
            {
                ct.Register(() => tcs.TrySetCanceled(ct));
            }

            return tcs.Task;
        }
    }

    public void Advance(TimeSpan delta)
    {
        var due = new List<TaskCompletionSource>();
        lock (_gate)
        {
            _now += delta;
            for (var i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_waiters[i].Deadline <= _now)
                {
                    due.Add(_waiters[i].Tcs);
                    _waiters.RemoveAt(i);
                }
            }
        }

        foreach (var tcs in due)
        {
            tcs.TrySetResult();
        }
    }
}

internal sealed class RecordedRequest
{
    public required string Method { get; init; }

    public required string Url { get; init; }

    public required Dictionary<string, string> Headers { get; init; }

    public required string Body { get; init; }
}

/// <summary>按步骤脚本应答的 HttpMessageHandler 替身。</summary>
internal sealed class FakePrintApiHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, string, CancellationToken, Task<HttpResponseMessage>>> _steps = new();
    private readonly object _gate = new();

    public List<RecordedRequest> Requests { get; } = [];

    public Action<HttpRequestMessage>? OnRequest { get; set; }

    public FakePrintApiHandler Step(Func<HttpRequestMessage, string, CancellationToken, Task<HttpResponseMessage>> step)
    {
        _steps.Enqueue(step);
        return this;
    }

    public FakePrintApiHandler StepJson(HttpStatusCode status, string json) =>
        Step((_, _, _) => Task.FromResult(JsonResponse(status, json)));

    public FakePrintApiHandler StepThrow(Exception exception) =>
        Step((_, _, _) => Task.FromException<HttpResponseMessage>(exception));

    public FakePrintApiHandler StepCancel(CancellationTokenSource cts) =>
        Step((_, _, _) =>
        {
            cts.Cancel();
            return Task.FromException<HttpResponseMessage>(new OperationCanceledException(cts.Token));
        });

    public static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static string Body(RecordedRequest request) => request.Body;

    public static JsonElement ParseBody(RecordedRequest request) => JsonDocument.Parse(request.Body).RootElement;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var body = request.Content is null
            ? string.Empty
            : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            Requests.Add(new RecordedRequest
            {
                Method = request.Method.Method,
                Url = request.RequestUri?.ToString() ?? string.Empty,
                Headers = request.Headers.ToDictionary(
                    h => h.Key,
                    h => string.Join(",", h.Value),
                    StringComparer.OrdinalIgnoreCase),
                Body = body,
            });
        }

        OnRequest?.Invoke(request);

        Func<HttpRequestMessage, string, CancellationToken, Task<HttpResponseMessage>> step;
        lock (_gate)
        {
            step = _steps.Count > 0
                ? _steps.Dequeue()
                : throw new InvalidOperationException("FakePrintApiHandler：脚本步骤已耗尽");
        }

        return await step(request, body, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>打印队列传输替身（记录请求、测并发度、可自定义行为）。</summary>
internal sealed class FakePrinterQueueTransport : IPrinterQueueTransport
{
    private int _concurrency;

    public int MaxConcurrency { get; private set; }

    public List<PrintSubmitRequest> Requests { get; } = [];

    public Func<PrintSubmitRequest, CancellationToken, Task<PrintTransportResult>> Handler { get; set; } =
        (_, _) => Task.FromResult(new PrintTransportResult(PrintJobOutcome.Success, null, TimeSpan.FromMilliseconds(10)));

    public async Task<PrintTransportResult> PrintAsync(PrintSubmitRequest request, CancellationToken ct)
    {
        var concurrent = Interlocked.Increment(ref _concurrency);
        if (concurrent > MaxConcurrency)
        {
            MaxConcurrency = concurrent;
        }

        try
        {
            lock (Requests)
            {
                Requests.Add(request);
            }

            return await Handler(request, ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _concurrency);
        }
    }
}

/// <summary>E1/E2/E3 线格式 JSON 构造器（PascalCase，与后端契约一致）。</summary>
internal static class PrintWire
{
    public const string TerminalId = "2cc4e7cb-dc62-5a7b-80ee-d6242bca3f9a";
    public const string ServerNow = "2026-12-30T10:00:00+08:00";
    public const string LeaseUntil = "2026-12-30T10:02:00+08:00";
    public const string PayloadBase64 = "AQIDBA==";

    public static readonly Guid JobId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    public static readonly Guid PrinterId = Guid.Parse("66666666-7777-8888-9999-aaaaaaaaaaaa");

    public static readonly byte[] PayloadBytes = [1, 2, 3, 4];

    public static string EmptyClaim() =>
        $$"""{"ErrorCode":"OK","ServerNow":"{{ServerNow}}","Jobs":[]}""";

    public static string ClaimOneJob(string printerName = "XP-80C", int suggestedChunkBytes = 512, int totalBytes = 4) =>
        $$"""
        {"ErrorCode":"OK","ServerNow":"{{ServerNow}}","Jobs":[{"JobId":"{{JobId:D}}","PrinterId":"{{PrinterId:D}}","PrinterName":"{{printerName}}","PaperWidth":"Mm80","RenderMode":"Image","RenderModeSource":"Printer","ContentType":"RasterGsv0","TotalBytes":{{totalBytes}},"SuggestedChunkBytes":{{suggestedChunkBytes}},"LeaseUntil":"{{LeaseUntil}}","PrintIndex":1,"PayloadPath":"/api/Print/Jobs/{{JobId:D}}/Payload"}]}
        """;

    public static string Payload(string base64 = PayloadBase64, int totalBytes = 4, int suggestedChunkBytes = 512) =>
        $$"""{"ErrorCode":"OK","JobId":"{{JobId:D}}","RenderMode":"Image","ContentType":"RasterGsv0","WidthDots":576,"TotalRows":1,"TotalBytes":{{totalBytes}},"SuggestedChunkBytes":{{suggestedChunkBytes}},"PayloadBase64":"{{base64}}","Warnings":[]}""";

    public static string ResultOk() =>
        $$"""{"ErrorCode":"OK","JobId":"{{JobId:D}}","Status":"Success"}""";

    public static string ErrorBody(string errorCode, string? reason) =>
        $$"""{"ErrorCode":"{{errorCode}}","ErrorMessage":"test error","Reason":{{(reason is null ? "null" : "\"" + reason + "\"")}}}""";
}
