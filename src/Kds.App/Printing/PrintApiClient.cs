namespace Kds.App.Printing;

using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Kds.App.Core;

/// <summary>HTTP 调用结果分类（设计 §4.9）。</summary>
public enum PrintApiResultKind
{
    /// <summary>2xx 且载荷可反序列化。</summary>
    Success,

    /// <summary>非 2xx HTTP 状态（带 ErrorCode / Reason / ErrorMessage）。</summary>
    HttpError,

    /// <summary>网络异常 / 超时 / 无响应。</summary>
    NetworkError,
}

/// <summary>E1/E2/E3 统一返回：200 载荷 / HTTP 状态 + ErrorCode + Reason / 网络异常。</summary>
public sealed class PrintApiOutcome<T>
{
    public required PrintApiResultKind Kind { get; init; }

    public int? HttpStatus { get; init; }

    public T? Value { get; init; }

    public string? ErrorCode { get; init; }

    public string? Reason { get; init; }

    public string? ErrorMessage { get; init; }

    public bool IsSuccess => Kind == PrintApiResultKind.Success;

    public bool IsNetworkError => Kind == PrintApiResultKind.NetworkError;
}

/// <summary>
/// E1 / E2 / E3 的 HttpClient 封装（本地 DTO，PascalCase；超时 E1/E3 10s、E2 30s）。
/// 有 deviceKey 才带 <c>X-Kds-DeviceKey</c> 头，URL 永不带 <c>deviceKey=</c>。
/// </summary>
public sealed class PrintApiClient
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly TimeSpan E1Timeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan E3Timeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan E2Timeout = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly string _deviceKey;

    /// <summary>构造：注入 <see cref="HttpClient"/>（测试可替 <see cref="HttpMessageHandler"/>）、Master 基地址与可选 DeviceKey。</summary>
    public PrintApiClient(HttpClient httpClient, string serverBaseUrl, string? deviceKey)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _http = httpClient;
        _baseUrl = ServerUrl.EnsureNormalized(serverBaseUrl).TrimEnd('/');
        _deviceKey = deviceKey ?? string.Empty;
    }

    /// <summary>生产默认构造：进程内单 HttpClient（超时由每次请求的 CTS 控制）。</summary>
    public static PrintApiClient CreateDefault(PrintExecutorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        return new PrintApiClient(http, options.ServerBaseUrl, options.DeviceKey);
    }

    /// <summary>E1 <c>GET /api/Print/Jobs?terminalId={tid}&amp;max={max}</c>。</summary>
    public async Task<PrintApiOutcome<PrintClaimResponse>> ClaimAsync(Guid terminalId, int max = 1, CancellationToken ct = default)
    {
        var url = $"{_baseUrl}/api/Print/Jobs?terminalId={terminalId:D}&max={max}";
        using var request = CreateRequest(HttpMethod.Get, url);
        return await SendAsync<PrintClaimResponse>(request, E1Timeout, ct).ConfigureAwait(false);
    }

    /// <summary>E2 <c>GET /api/Print/Jobs/{jobId}/Payload?terminalId={tid}</c>（URL 自拼，忽略 E1 的 PayloadPath）。</summary>
    public async Task<PrintApiOutcome<PrintPayloadResponse>> GetPayloadAsync(Guid jobId, Guid terminalId, CancellationToken ct = default)
    {
        var url = $"{_baseUrl}/api/Print/Jobs/{jobId:D}/Payload?terminalId={terminalId:D}";
        using var request = CreateRequest(HttpMethod.Get, url);
        return await SendAsync<PrintPayloadResponse>(request, E2Timeout, ct).ConfigureAwait(false);
    }

    /// <summary>E3 <c>POST /api/Print/Jobs/{jobId}/Result</c>。</summary>
    public async Task<PrintApiOutcome<PrintResultResponse>> SubmitResultAsync(
        Guid jobId,
        PrintResultRequest body,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        var url = $"{_baseUrl}/api/Print/Jobs/{jobId:D}/Result";
        using var request = CreateRequest(HttpMethod.Post, url);
        request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");
        return await SendAsync<PrintResultResponse>(request, E3Timeout, ct).ConfigureAwait(false);
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        if (!string.IsNullOrEmpty(_deviceKey))
        {
            request.Headers.TryAddWithoutValidation("X-Kds-DeviceKey", _deviceKey);
        }

        return request;
    }

    private async Task<PrintApiOutcome<T>> SendAsync<T>(HttpRequestMessage request, TimeSpan timeout, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token)
                .ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                T? value;
                try
                {
                    value = JsonSerializer.Deserialize<T>(body, JsonOptions);
                }
                catch (JsonException ex)
                {
                    return new PrintApiOutcome<T>
                    {
                        Kind = PrintApiResultKind.HttpError,
                        HttpStatus = status,
                        ErrorMessage = "响应解析失败：" + ex.Message,
                    };
                }

                if (value is null)
                {
                    return new PrintApiOutcome<T>
                    {
                        Kind = PrintApiResultKind.HttpError,
                        HttpStatus = status,
                        ErrorMessage = "响应为空",
                    };
                }

                return new PrintApiOutcome<T> { Kind = PrintApiResultKind.Success, HttpStatus = status, Value = value };
            }

            PrintApiError? error = null;
            try
            {
                error = JsonSerializer.Deserialize<PrintApiError>(body, JsonOptions);
            }
            catch (JsonException)
            {
                // 非 JSON 错误体：保留状态码，不抛
            }

            return new PrintApiOutcome<T>
            {
                Kind = PrintApiResultKind.HttpError,
                HttpStatus = status,
                ErrorCode = error?.ErrorCode,
                Reason = error?.Reason,
                ErrorMessage = error?.ErrorMessage ?? (body.Length > 200 ? body[..200] : body),
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new PrintApiOutcome<T>
            {
                Kind = PrintApiResultKind.NetworkError,
                ErrorMessage = $"timeout after {(int)timeout.TotalMilliseconds}ms",
            };
        }
        catch (HttpRequestException ex)
        {
            return new PrintApiOutcome<T> { Kind = PrintApiResultKind.NetworkError, ErrorMessage = ex.Message };
        }
        catch (IOException ex)
        {
            return new PrintApiOutcome<T> { Kind = PrintApiResultKind.NetworkError, ErrorMessage = ex.Message };
        }
    }
}
