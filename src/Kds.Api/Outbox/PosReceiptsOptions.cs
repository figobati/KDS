namespace Kds.Api.Outbox;

using Microsoft.Extensions.Configuration;

/// <summary>
/// 出站回执投递配置（<c>appsettings.json</c> 的 <c>PosReceipts</c> 节）。
/// </summary>
/// <remarks>
/// <c>EndpointUrl</c> 为空 / 空白 = 未配置真实 POS 回执地址，DI 回退 <see cref="LoggedOutboxTransport"/>；
/// 配了则走 <see cref="HttpOutboxTransport"/> 真实 HTTP 投递。
/// </remarks>
public sealed class PosReceiptsOptions
{
    /// <summary>配置节名。</summary>
    public const string SectionName = "PosReceipts";

    /// <summary>单次投递超时缺省值（秒）。</summary>
    public const int DefaultTimeoutSeconds = 5;

    /// <summary><c>ApiKey</c> 透传的请求头名。</summary>
    public const string ApiKeyHeader = "X-Api-Key";

    /// <summary>POS 回执接收地址（绝对 http/https URL）；空 = 未配置。</summary>
    public string? EndpointUrl { get; init; }

    /// <summary>单次投递超时（秒），缺省 5。</summary>
    public int TimeoutSeconds { get; init; } = DefaultTimeoutSeconds;

    /// <summary>可选 API Key，非空时随 <c>X-Api-Key</c> 请求头透传。</summary>
    public string? ApiKey { get; init; }

    /// <summary>是否配置了真实投递地址。</summary>
    public bool IsConfigured => !string.IsNullOrWhiteSpace(EndpointUrl);

    /// <summary>从配置节装配参数（空节 / 缺键一律取缺省值）。</summary>
    /// <param name="section">配置节（可为 <see langword="null"/>）。</param>
    /// <returns>投递参数。</returns>
    public static PosReceiptsOptions FromConfiguration(IConfiguration? section)
    {
        if (section is null)
        {
            return new PosReceiptsOptions();
        }

        var endpointUrl = section[nameof(EndpointUrl)];
        var apiKey = section[nameof(ApiKey)];
        var timeout = int.TryParse(section[nameof(TimeoutSeconds)], out var parsed) && parsed > 0
            ? parsed
            : DefaultTimeoutSeconds;

        return new PosReceiptsOptions
        {
            EndpointUrl = string.IsNullOrWhiteSpace(endpointUrl) ? null : endpointUrl.Trim(),
            TimeoutSeconds = timeout,
            ApiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim(),
        };
    }
}
