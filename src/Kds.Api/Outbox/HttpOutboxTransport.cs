namespace Kds.Api.Outbox;

using System.Net.Http;
using System.Text;
using System.Text.Json;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.Extensions.Logging;

/// <summary>
/// 真实 HTTP 出站投递：把 <c>EventType + Payload + IdempotencyKey</c> 以 JSON POST 到 POS 回执地址
/// （<c>PosReceipts:EndpointUrl</c>）。
/// </summary>
/// <remarks>
/// <para>
/// 契约（<see cref="IOutboxTransport"/>）：HTTP 2xx → 返回 <see langword="null"/>（Outbox 标 <c>Sent</c> + 写 <c>SentAt</c>）；
/// 非 2xx / 网络异常 / 超时 → 返回**非空**错误原因字符串（进 <c>LastError</c>，由 <c>OutboxPump</c> 按 §9.14 退避重试）。
/// 失败一律返回原因、不吞异常、不假成功。
/// </para>
/// <para>
/// 幂等：请求头 <c>X-Idempotency-Key</c> 与请求体 <c>IdempotencyKey</c> 双份带出，POS 侧据此去重。
/// 载荷 <c>Payload</c> 是 <see cref="PosReceipts"/> 落库的 JSON 文本，这里按 JSON 对象原样嵌入（不二次转义），
/// 非 JSON 文本才降级为字符串带出。
/// </para>
/// </remarks>
public sealed class HttpOutboxTransport : IOutboxTransport, IDisposable
{
    /// <summary>幂等键请求头名（POS 侧按此去重）。</summary>
    public const string IdempotencyKeyHeader = "X-Idempotency-Key";

    /// <summary>失败原因里附带的响应体摘要上限（避免 LastError 无限长）。</summary>
    private const int MaxErrorBodyLength = 500;

    private readonly PosReceiptsOptions _options;
    private readonly ILogger<HttpOutboxTransport> _logger;
    private readonly HttpClient _httpClient;
    private readonly Uri _endpoint;

    /// <summary>按配置构造真实 HTTP 投递通道。</summary>
    /// <param name="options">投递参数（<see cref="PosReceiptsOptions.EndpointUrl"/> 必填）。</param>
    /// <param name="logger">日志。</param>
    public HttpOutboxTransport(PosReceiptsOptions options, ILogger<HttpOutboxTransport> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        if (string.IsNullOrWhiteSpace(options.EndpointUrl) ||
            !Uri.TryCreate(options.EndpointUrl, UriKind.Absolute, out var endpoint) ||
            (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException(
                $"PosReceipts:EndpointUrl 必须是绝对 http/https 地址（当前值：\"{options.EndpointUrl}\"）。");
        }

        _options = options;
        _logger = logger;
        _endpoint = endpoint;

        // 超时由每次投递的 CancellationTokenSource 控制（配置项 TimeoutSeconds）；
        // HttpClient.Timeout 设无限，避免两层超时叠加导致原因难以区分。
        _httpClient = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    /// <inheritdoc />
    public async Task<string?> DeliverAsync(OutboxMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        var body = BuildBody(message);
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation(IdempotencyKeyHeader, message.IdempotencyKey);
        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            request.Headers.TryAddWithoutValidation(PosReceiptsOptions.ApiKeyHeader, _options.ApiKey);
        }

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));

        try
        {
            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutSource.Token)
                .ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                _logger.LogInformation(
                    "回执已投递：EventType={EventType} IdempotencyKey={IdempotencyKey} status={StatusCode} url={Url}",
                    message.EventType,
                    message.IdempotencyKey,
                    (int)response.StatusCode,
                    _endpoint);
                return null;
            }

            var errorBody = await ReadBodySnippetAsync(response, timeoutSource.Token).ConfigureAwait(false);
            var reason = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}".TrimEnd();
            if (!string.IsNullOrEmpty(errorBody))
            {
                reason = $"{reason} :: {errorBody}";
            }

            _logger.LogWarning(
                "回执投递失败：EventType={EventType} IdempotencyKey={IdempotencyKey} reason={Reason}",
                message.EventType,
                message.IdempotencyKey,
                reason);
            return reason;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 宿主停机 / 调用方主动取消：不是投递失败，按取消向上传递（OutboxPump 不会误记为失败重试）
            throw;
        }
        catch (OperationCanceledException)
        {
            var reason = $"投递超时：超过 {_options.TimeoutSeconds}s 未收到 POS 响应（{_endpoint}）";
            _logger.LogWarning(
                "回执投递失败：EventType={EventType} IdempotencyKey={IdempotencyKey} reason={Reason}",
                message.EventType,
                message.IdempotencyKey,
                reason);
            return reason;
        }
        catch (Exception exception)
        {
            // 网络异常 / DNS / 连接被拒等：返回非空错误原因，由 OutboxPump 退避重试
            var reason = $"投递异常（{_endpoint}）：{exception.GetType().Name}: {exception.Message}";
            _logger.LogWarning(
                exception,
                "回执投递失败：EventType={EventType} IdempotencyKey={IdempotencyKey} reason={Reason}",
                message.EventType,
                message.IdempotencyKey,
                reason);
            return reason;
        }
    }

    /// <inheritdoc />
    public void Dispose() => _httpClient.Dispose();

    /// <summary>拼请求体：<c>{ EventType, IdempotencyKey, Payload }</c>（PascalCase，Payload 按 JSON 原样嵌入）。</summary>
    private static string BuildBody(OutboxMessage message)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString(nameof(OutboxMessage.EventType), message.EventType);
            writer.WriteString(nameof(OutboxMessage.IdempotencyKey), message.IdempotencyKey);
            writer.WritePropertyName(nameof(OutboxMessage.Payload));
            WritePayload(writer, message.Payload);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>把落库的 <c>Payload</c> JSON 文本原样写入；解析失败时降级为字符串，保证内容不丢。</summary>
    private static void WritePayload(Utf8JsonWriter writer, string payload)
    {
        if (!string.IsNullOrWhiteSpace(payload))
        {
            try
            {
                using var document = JsonDocument.Parse(payload);
                document.RootElement.WriteTo(writer);
                return;
            }
            catch (JsonException)
            {
                // 非 JSON 文本：按字符串带出
            }
        }

        writer.WriteStringValue(payload ?? string.Empty);
    }

    /// <summary>读非 2xx 响应体摘要（截断，读失败不影响错误原因返回）。</summary>
    private static async Task<string> ReadBodySnippetAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text))
            {
                return string.Empty;
            }

            var trimmed = text.Trim();
            return trimmed.Length <= MaxErrorBodyLength ? trimmed : trimmed[..MaxErrorBodyLength];
        }
        catch (Exception)
        {
            // 响应体读取失败只是少了细节，不影响「非 2xx 即失败」的结论
            return string.Empty;
        }
    }
}
