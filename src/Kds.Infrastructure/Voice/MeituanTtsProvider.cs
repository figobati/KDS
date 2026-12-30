namespace Kds.Infrastructure.Voice;

using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kds.Core.Ports.Voice;
using Microsoft.Extensions.Logging;

/// <summary>
/// 美团 TTS 提供者（<c>Name="Meituan"</c>，语音-美团 TTS 接入卡 t_ae0b8bc7；协议照 POS <c>TTSManager.cs</c> 类 <c>MeiTuanAPISound</c> L735–952）。
/// </summary>
/// <remarks>
/// <para><b>只实现 <see cref="ITtsSynthesizer"/></b>（S5：将来 HttpTtsProvider 只实现本接口）：Screen 模式由
/// <see cref="TtsProviderRegistry.FindSynthesizer"/> 找到并合成音频字节；<see cref="ITtsProvider"/> 的「本机出声」不出声不实现
/// → <c>VoiceOutput=Master</c> 时 <c>StoreConfig.TtsProvider=Meituan</c> 取不到声源，按 <c>Skipped/NoTts</c> 处理。</para>
/// <para><b>协议</b>：
/// <c>POST {BaseUrl}/speech/tts/v1/file</c>，<c>Content-Type: application/x-www-form-urlencoded</c>，
/// 表单 <c>charset=UTF-8</c> / <c>timestamp=&lt;unix 秒&gt;</c> / <c>version=2</c> / <c>developerId</c> / <c>businessId</c> /
/// <c>biz</c>（紧凑 JSON：<c>{"session_id":"&lt;32 位 hex guid&gt;","text":"&lt;播报原文，不做 URL 编码&gt;","voice_name":"..."}</c>）/
/// <c>sign</c>（<c>lower(hex(SHA1(secret + 按 key 字典序拼接的非空 k+v)))</c>，<c>sign</c> 不参与；见 <see cref="ComputeSign"/>）。</para>
/// <para><b>响应</b>：成功 → <c>Content-Type: audio/wav</c>，body 即 WAV 字节（时长按 <see cref="WavDuration"/> chunk 解析，缺则 0）；
/// 失败 → <c>Content-Type: application/json</c>（JSON 错误体，抛 <see cref="InvalidOperationException"/>，消息
/// <c>MeituanTtsError:{错误体首行}</c>，由派发层截断 200 记 <c>CallLog.ErrorMessage</c>）。</para>
/// <para><b>健壮性（POS 没有、KDS 加）</b>：① <see cref="System.Net.Http.HttpClient.Timeout"/> 可配（<see cref="MeituanTtsOptions.TimeoutSeconds"/>，默认 10s）；
/// ② 网络错误 / 5xx 重试 1 次（每次重试是重新签名的新请求：新 <c>session_id</c> / <c>timestamp</c>）；业务错误（JSON 错误体 / 4xx）不重试；
/// ③ <c>text</c> <b>原样进 <c>biz</c> 并原样参与签名（不得 URL 编码，照 POS）</b>：美团服务端按收到的原始 <c>biz</c> 字符串验签，
/// 把 <c>text</c> 编码会改变 biz → 验签失败（实测 <c>{"errcode":400100,"errMsg":"open platform uniauth failed"}</c>）；
/// 中文原文直接进 JSON（<see cref="JavaScriptEncoder.UnsafeRelaxedJsonEscaping"/>，不转 <c>\uXXXX</c>），UTF-8 字节进表单 body；
/// ④ <c>session_id</c> 每次新 <see cref="Guid.ToString("N")"/>。</para>
/// <para><b>D15 密钥红线</b>：密钥只从 <see cref="MeituanTtsOptions.Secret"/>（环境变量 <c>KDS_VOICE_MEITUAN_SECRET</c>）读，
/// <b>不写日志、不进异常消息、不进响应</b>；日志只记 <c>callLogUid / 字节数 / 时长 / 错误首行</c>。</para>
/// <para><b>不生效字段</b>：<see cref="TtsRequest.Lang"/> / <see cref="TtsRequest.Rate"/> / <see cref="TtsRequest.Volume"/> 不影响美团音色
/// （音色由 <see cref="MeituanTtsOptions.VoiceName"/> 固定；音量由屏端播放器施加）；S1–S5 契约不变（异常原样抛出、尊重 <c>ct</c>、不读 DB）。</para>
/// </remarks>
public sealed class MeituanTtsProvider : ITtsSynthesizer, IDisposable
{
    /// <summary>线上名（与 <c>StoreConfig.TtsProvider</c> 的值逐字相等）。</summary>
    public const string ProviderName = "Meituan";

    /// <summary>合成音频 MIME（美团返回 WAV：实测 16 kHz / 16-bit / mono）。</summary>
    public const string AudioContentType = "audio/wav";

    /// <summary>接口路径（<c>POST {BaseUrl}/speech/tts/v1/file</c>）。</summary>
    public const string RequestPath = "/speech/tts/v1/file";

    /// <summary>协议版本（表单 <c>version=2</c>）。</summary>
    public const string ApiVersion = "2";

    /// <summary>表单字符集（表单 <c>charset=UTF-8</c>）。</summary>
    public const string Charset = "UTF-8";

    /// <summary>失败消息前缀（JSON 错误体 / 5xx 错误：<c>MeituanTtsError:{首行}</c> 或 <c>MeituanTtsError:HTTP {状态码}</c>）。</summary>
    public const string ErrorPrefix = "MeituanTtsError:";

    /// <summary>非 JSON 的 4xx 失败消息前缀（<c>MeituanTtsHttpError:{状态码}</c>）。</summary>
    public const string HttpErrorPrefix = "MeituanTtsHttpError:";

    /// <summary>缺密钥错误消息（环境变量 <c>KDS_VOICE_MEITUAN_SECRET</c> 未配置）。</summary>
    public const string SecretMissingError = "MeituanTtsSecretMissing";

    /// <summary>200 但音频 body 为空。</summary>
    public const string EmptyAudioError = "MeituanTtsEmptyAudio";

    /// <summary>错误体折叠后保留的最大字符数（保证派发层 <c>ErrorMessage</c> 200 字上限内仍有诊断信息）。</summary>
    public const int MaxErrorBodyLength = 300;

    /// <summary>最多尝试次数（首发 + 网络/5xx 重试 1 次）。</summary>
    public const int MaxAttempts = 2;

    private static readonly string[] FormFieldOrder = ["charset", "timestamp", "version", "developerId", "businessId", "biz"];

    /// <summary>
    /// <c>biz</c> 序列化选项：中文等非 ASCII 原样输出（不转 <c>\uXXXX</c>），只转 JSON 必须转的引号 / 反斜杠 / 控制符；
    /// 保证 <c>biz</c> 与服务端验签用的原始字符串一致（不是嵌 HTML，<see cref="JavaScriptEncoder.UnsafeRelaxedJsonEscaping"/> 适用）。
    /// </summary>
    private static readonly JsonSerializerOptions BizJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly HttpClient _http;
    private readonly ILogger<MeituanTtsProvider> _logger;
    private readonly string _developerId;
    private readonly string _businessId;
    private readonly string _voiceName;
    private readonly string _endpointUrl;
    private readonly string? _secret;

    /// <summary>构造美团 TTS 提供者（DI 用；自建并持有 <see cref="HttpClient"/>，<see cref="Timeout"/> 取 <see cref="MeituanTtsOptions.TimeoutSeconds"/>）。</summary>
    /// <param name="options">美团配置（<c>Kds:Voice:Meituan</c> + 环境变量密钥）。</param>
    /// <param name="logger">日志（不写密钥）。</param>
    public MeituanTtsProvider(MeituanTtsOptions options, ILogger<MeituanTtsProvider> logger)
        : this(options, logger, handler: null)
    {
    }

    /// <summary>单测用：注入假 <see cref="HttpMessageHandler"/>（token 替换为可控响应）。</summary>
    /// <param name="options">美团配置。</param>
    /// <param name="logger">日志。</param>
    /// <param name="handler">假 HTTP 处理器（<see langword="null"/> = 真实网络）。</param>
    internal MeituanTtsProvider(MeituanTtsOptions options, ILogger<MeituanTtsProvider> logger, HttpMessageHandler? handler)
    {
        ArgumentNullException.ThrowIfNull(options);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _developerId = Normalize(options.DeveloperId, MeituanTtsOptions.DefaultDeveloperId);
        _businessId = Normalize(options.BusinessId, MeituanTtsOptions.DefaultBusinessId);
        _voiceName = Normalize(options.VoiceName, MeituanTtsOptions.DefaultVoiceName);
        _endpointUrl = CombineUrl(options.BaseUrl);
        _secret = string.IsNullOrWhiteSpace(options.Secret) ? null : options.Secret.Trim();

        var timeoutSeconds = options.TimeoutSeconds > 0 ? options.TimeoutSeconds : MeituanTtsOptions.DefaultTimeoutSeconds;
        Timeout = TimeSpan.FromSeconds(timeoutSeconds);
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: true);
        _http.Timeout = Timeout;
    }

    /// <inheritdoc />
    public string Name => ProviderName;

    /// <summary>实际生效的 HTTP 超时（= <see cref="System.Net.Http.HttpClient.Timeout"/>）。</summary>
    public TimeSpan Timeout { get; }

    /// <inheritdoc />
    /// <remarks>
    /// S1：失败抛异常（调用方记 <c>Failed</c>）；<paramref name="ct"/> 取消 → <see cref="OperationCanceledException"/>。
    /// 网络错误 / 5xx 重试 1 次；JSON 错误体 / 4xx / 空音频不重试。缺密钥在发请求前抛 <see cref="SecretMissingError"/>。
    /// </remarks>
    public async Task<TtsAudio> SynthesizeAsync(TtsRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        ct.ThrowIfCancellationRequested();

        if (_secret is null)
        {
            throw new InvalidOperationException(SecretMissingError);
        }

        Attempt? last = null;
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var outcome = await SendOnceAsync(req.Text, ct).ConfigureAwait(false);
            if (outcome.Audio is { } audio)
            {
                _logger.LogInformation(
                    "[TTS/Meituan] ok callLogUid={CallLogUid} bytes={Bytes} durationMs={DurationMs} attempt={Attempt}",
                    req.CallLogUid,
                    audio.Bytes.Length,
                    audio.DurationMs,
                    attempt);
                return audio;
            }

            last = outcome;
            if (!outcome.Retryable)
            {
                break;
            }
        }

        var error = last!.Error!;
        _logger.LogWarning(
            "[TTS/Meituan] failed callLogUid={CallLogUid} error={Error}",
            req.CallLogUid,
            error.Message);
        ExceptionDispatchInfo.Capture(error).Throw();
        throw error; // 不可达（ExceptionDispatchInfo.Throw 总是抛出）
    }

    /// <inheritdoc />
    public void Dispose() => _http.Dispose();

    /// <summary>
    /// 计算签名：<c>lower(hex(SHA1(secret + 按 key 字典序（<see cref="StringComparer.Ordinal"/>）拼接的非空 k+v)))</c>；
    /// <c>sign</c> 键自身与空值参数不参与（照 POS <c>GetSign</c>）。
    /// </summary>
    /// <param name="secret">密钥（<c>KDS_VOICE_MEITUAN_SECRET</c>）。</param>
    /// <param name="parameters">参与参数（<c>charset/timestamp/version/developerId/businessId/biz</c>）。</param>
    /// <returns>40 位小写十六进制 SHA1。</returns>
    internal static string ComputeSign(string secret, IReadOnlyDictionary<string, string> parameters)
    {
        ArgumentNullException.ThrowIfNull(secret);
        ArgumentNullException.ThrowIfNull(parameters);

        var builder = new StringBuilder(secret);
        foreach (var key in parameters.Keys.OrderBy(key => key, StringComparer.Ordinal))
        {
            if (string.Equals(key, "sign", StringComparison.Ordinal))
            {
                continue;
            }

            var value = parameters[key];
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            builder.Append(key).Append(value);
        }

        var hash = SHA1.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// 构造 <c>biz</c> 紧凑 JSON：<c>{"session_id":"...","text":"...","voice_name":"..."}</c>。
    /// <b><c>text</c> 原样进 JSON 并原样参与签名，<u>不得</u> URL 编码</b>：美团服务端拿原始 <c>biz</c> 字符串验签，
    /// 编码会改变 biz → <c>{"errcode":400100,"errmsg":"open platform uniauth failed"}</c>（真机联调实测）；
    /// 中文原文直出（不转 <c>\uXXXX</c>，见 <see cref="BizJsonOptions"/>），照 POS。
    /// </summary>
    /// <param name="sessionId">会话 id（每次新 <see cref="Guid.ToString("N")"/>）。</param>
    /// <param name="text">播报原文（不做 URL 编码）。</param>
    /// <param name="voiceName">音色名。</param>
    /// <returns>紧凑 JSON（无空格，中文原文）。</returns>
    internal static string BuildBizJson(string sessionId, string text, string voiceName)
        => JsonSerializer.Serialize(
            new BizPayload(sessionId, text ?? string.Empty, voiceName),
            BizJsonOptions);

    /// <summary>构造参与签名与表单的参数表（不含 <c>sign</c>）。</summary>
    /// <param name="developerId">developerId。</param>
    /// <param name="businessId">businessId。</param>
    /// <param name="bizJson">biz JSON（<c>text</c> 为原文、未 URL 编码）。</param>
    /// <param name="timestamp">Unix 秒。</param>
    /// <returns>参数表（<c>charset/timestamp/version/developerId/businessId/biz</c>）。</returns>
    internal static IReadOnlyDictionary<string, string> BuildParameters(string developerId, string businessId, string bizJson, long timestamp)
        => new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["charset"] = Charset,
            ["timestamp"] = timestamp.ToString(CultureInfo.InvariantCulture),
            ["version"] = ApiVersion,
            ["developerId"] = developerId,
            ["businessId"] = businessId,
            ["biz"] = bizJson,
        };

    /// <summary>按 POS 字段顺序拼表单体：<c>charset/timestamp/version/developerId/businessId/biz</c> 后接 <c>sign</c>（值不再二次编码，照 POS）。</summary>
    /// <param name="parameters">参数表（不含 sign）。</param>
    /// <param name="sign">签名。</param>
    /// <returns>表单体原文。</returns>
    internal static string BuildFormBody(IReadOnlyDictionary<string, string> parameters, string sign)
    {
        var builder = new StringBuilder();
        foreach (var key in FormFieldOrder)
        {
            if (!parameters.TryGetValue(key, out var value) || string.IsNullOrEmpty(value))
            {
                continue;
            }

            if (builder.Length > 0)
            {
                builder.Append('&');
            }

            builder.Append(key).Append('=').Append(value);
        }

        if (builder.Length > 0)
        {
            builder.Append('&');
        }

        builder.Append("sign=").Append(sign);
        return builder.ToString();
    }

    /// <summary>拼请求地址（裁剪 BaseUrl 末尾斜杠；空 → 缺省地址）。</summary>
    /// <param name="baseUrl">配置的根地址。</param>
    /// <returns>完整 URL。</returns>
    internal static string CombineUrl(string? baseUrl)
    {
        var root = string.IsNullOrWhiteSpace(baseUrl)
            ? MeituanTtsOptions.DefaultBaseUrl
            : baseUrl.Trim().TrimEnd('/');
        return root + RequestPath;
    }

    /// <summary>失败消息：折叠换行/连续空白并截断 <see cref="MaxErrorBodyLength"/>；错误体为空 → <c>MeituanTtsError:HTTP {statusCode}</c>。</summary>
    /// <param name="statusCode">HTTP 状态码。</param>
    /// <param name="body">JSON 错误体（可为 <see langword="null"/>）。</param>
    /// <returns>失败消息。</returns>
    internal static string FormatError(int statusCode, string? body)
    {
        var collapsed = Collapse(body);
        return collapsed.Length == 0
            ? $"{ErrorPrefix}HTTP {statusCode}"
            : ErrorPrefix + collapsed;
    }

    private async Task<Attempt> SendOnceAsync(string text, CancellationToken ct)
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var biz = BuildBizJson(Guid.NewGuid().ToString("N"), text, _voiceName);
        var parameters = BuildParameters(_developerId, _businessId, biz, timestamp);
        var sign = ComputeSign(_secret!, parameters);
        var formBody = BuildFormBody(parameters, sign);

        using var request = new HttpRequestMessage(HttpMethod.Post, _endpointUrl);
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(formBody));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");
        request.Content = content;

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 调用方取消（派发超时 / 停机）：直接抛 OperationCanceledException，不重试（S1）
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            // 网络错误 / HttpClient.Timeout 超时（ct 未取消）→ 重试 1 次
            return Attempt.RetryableError(ex);
        }

        using (response)
        {
            var statusCode = (int)response.StatusCode;
            var isJson = IsJsonMediaType(response.Content.Headers.ContentType?.MediaType);
            string? jsonBody = null;
            if (isJson)
            {
                jsonBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }

            if (statusCode >= 500)
            {
                // 5xx 一律重试 1 次；是否带 JSON 错误体只影响最终失败消息（错误体拼进消息便于诊断）
                return Attempt.RetryableError(new HttpRequestException(FormatError(statusCode, jsonBody)));
            }

            if (isJson)
            {
                // 失败 → JSON 错误体：业务错误，不重试
                return Attempt.Fatal(new InvalidOperationException(FormatError(statusCode, jsonBody)));
            }

            if (!response.IsSuccessStatusCode)
            {
                return Attempt.Fatal(new InvalidOperationException($"{HttpErrorPrefix}{statusCode}"));
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length == 0)
            {
                return Attempt.Fatal(new InvalidOperationException(EmptyAudioError));
            }

            var durationMs = WavDuration.ReadDurationMs(bytes);
            return Attempt.Success(new TtsAudio(AudioContentType, bytes, durationMs, ProviderName));
        }
    }

    private static bool IsJsonMediaType(string? mediaType)
        => string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase);

    private static string Collapse(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(Math.Min(body.Length, MaxErrorBodyLength));
        var previousWasSpace = false;
        foreach (var ch in body)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!previousWasSpace && builder.Length > 0)
                {
                    builder.Append(' ');
                }

                previousWasSpace = true;
                continue;
            }

            previousWasSpace = false;
            builder.Append(ch);
            if (builder.Length >= MaxErrorBodyLength)
            {
                break;
            }
        }

        return builder.ToString().Trim();
    }

    private static string Normalize(string? value, string fallback)
        => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private sealed record BizPayload(
        [property: JsonPropertyName("session_id")] string SessionId,
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("voice_name")] string VoiceName);

    private sealed record Attempt(TtsAudio? Audio, Exception? Error, bool Retryable)
    {
        public static Attempt Success(TtsAudio audio) => new(audio, null, false);

        public static Attempt RetryableError(Exception error) => new(null, error, true);

        public static Attempt Fatal(Exception error) => new(null, error, false);
    }
}
