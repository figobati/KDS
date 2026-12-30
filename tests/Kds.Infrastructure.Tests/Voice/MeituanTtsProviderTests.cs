namespace Kds.Infrastructure.Tests.Voice;

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Kds.Core.Ports.Voice;
using Kds.Infrastructure.Voice;
using Microsoft.Extensions.Logging;
using Xunit;

/// <summary>
/// <see cref="MeituanTtsProvider"/>（语音-美团 TTS 接入卡 t_ae0b8bc7）：
/// 协议（POST 表单 + SHA1 签名 + 原文 biz：text 不得 URL 编码，编码会破签）、成功（audio/wav）/ 失败（JSON 错误体）两条路径、
/// 网络/5xx 重试 1 次、可配超时、密钥不进日志/异常、只实现 <see cref="ITtsSynthesizer"/>。
/// </summary>
public sealed class MeituanTtsProviderTests
{
    private const string GoldenSecret = "kds-test-secret";
    private const string TestText = "A05桌，菜品已好";

    // ── 类型/命名契约 ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Provider_is_synthesizer_only_named_Meituan()
    {
        Assert.True(typeof(ITtsSynthesizer).IsAssignableFrom(typeof(MeituanTtsProvider)));
        Assert.False(typeof(ITtsProvider).IsAssignableFrom(typeof(MeituanTtsProvider)));

        using var provider = CreateProvider(StubHttpMessageHandler.FromResponder(_ => WavResponse(SampleWav())));

        Assert.Equal("Meituan", provider.Name);
        Assert.Equal("Meituan", MeituanTtsProvider.ProviderName);
        Assert.Equal("audio/wav", MeituanTtsProvider.AudioContentType);
        Assert.Equal("/speech/tts/v1/file", MeituanTtsProvider.RequestPath);
    }

    // ── 签名算法黄金样例（期望值由外部 sha1sum 工具按协议公式实算，非手抄推算）────────────────────

    [Fact]
    public void ComputeSign_matches_golden_vector_for_ascii_biz()
    {
        var parameters = new Dictionary<string, string>
        {
            ["charset"] = "UTF-8",
            ["timestamp"] = "1700000000",
            ["version"] = "2",
            ["developerId"] = "105309",
            ["businessId"] = "29",
            ["biz"] = "{\"session_id\":\"0123456789abcdef0123456789abcdef\",\"text\":\"hello world\",\"voice_name\":\"meifanyu\"}",
        };

        // sha1("kds-test-secret" + "biz"+biz + "businessId29" + "charsetUTF-8" + "developerId105309" + "timestamp1700000000" + "version2")
        Assert.Equal("419984f202fb75d4074ea01c528555f3d8b609ea", MeituanTtsProvider.ComputeSign(GoldenSecret, parameters));
    }

    [Fact]
    public void BuildBizJson_keeps_chinese_text_verbatim_and_ComputeSign_matches_golden_vector()
    {
        var biz = MeituanTtsProvider.BuildBizJson("fedcba9876543210fedcba9876543210", TestText, MeituanTtsOptions.DefaultVoiceName);

        // text 原文进 biz（不 URL 编码、不转 \uXXXX）：编码会改变 biz → 服务端按原始 biz 验签失败（实测 400100）
        Assert.Equal(
            "{\"session_id\":\"fedcba9876543210fedcba9876543210\",\"text\":\"A05桌，菜品已好\",\"voice_name\":\"meifanyu\"}",
            biz);
        Assert.DoesNotContain("%", biz);
        Assert.DoesNotContain("\\u", biz);

        var parameters = new Dictionary<string, string>
        {
            ["charset"] = "UTF-8",
            ["timestamp"] = "1798600000",
            ["version"] = "2",
            ["developerId"] = "105309",
            ["businessId"] = "29",
            ["biz"] = biz,
        };

        // sha1("kds-test-secret" + "biz"+biz + "businessId29" + "charsetUTF-8" + "developerId105309" + "timestamp1798600000" + "version2")（原文 biz，实算）
        Assert.Equal("1d20c3df1fe7c4a5ab1a83151f90f44b8dcc8dfa", MeituanTtsProvider.ComputeSign(GoldenSecret, parameters));
    }

    [Fact]
    public void ComputeSign_concatenates_sorted_key_value_pairs_after_secret()
    {
        var parameters = new Dictionary<string, string>
        {
            ["b"] = "2",
            ["a"] = "1",
        };

        // sha1("secret" + "a1" + "b2")
        Assert.Equal("99b89f43169e00b61706e3c78e62e5055bdbd841", MeituanTtsProvider.ComputeSign("secret", parameters));
    }

    [Fact]
    public void ComputeSign_excludes_sign_and_empty_values_and_is_key_order_independent()
    {
        var ordered = new Dictionary<string, string>
        {
            ["charset"] = "UTF-8",
            ["timestamp"] = "1700000000",
            ["version"] = "2",
            ["developerId"] = "105309",
            ["businessId"] = "29",
            ["biz"] = "{}",
        };
        var shuffledWithNoise = new Dictionary<string, string>
        {
            ["biz"] = "{}",
            ["empty"] = string.Empty,
            ["businessId"] = "29",
            ["sign"] = "deadbeefdeadbeefdeadbeefdeadbeefdeadbeef",
            ["developerId"] = "105309",
            ["version"] = "2",
            ["timestamp"] = "1700000000",
            ["charset"] = "UTF-8",
        };

        var expected = MeituanTtsProvider.ComputeSign(GoldenSecret, ordered);
        Assert.Equal(expected, MeituanTtsProvider.ComputeSign(GoldenSecret, shuffledWithNoise));
        Assert.Matches("^[0-9a-f]{40}$", expected);
    }

    [Fact]
    public void BuildBizJson_keeps_text_verbatim_without_url_encoding_and_is_compact()
    {
        var biz = MeituanTtsProvider.BuildBizJson("0123456789abcdef0123456789abcdef", "a&b=c+d 桌", "meifanyu");

        Assert.Equal(
            "{\"session_id\":\"0123456789abcdef0123456789abcdef\",\"text\":\"a&b=c+d 桌\",\"voice_name\":\"meifanyu\"}",
            biz);
        Assert.DoesNotContain("%26", biz);
        Assert.DoesNotContain("%E6", biz);
        Assert.DoesNotContain("\\u", biz);
        Assert.DoesNotContain(": ", biz);
        Assert.DoesNotContain(", ", biz);
    }

    [Fact]
    public void BuildFormBody_joins_params_in_pos_order_then_sign()
    {
        var parameters = new Dictionary<string, string>
        {
            ["charset"] = "UTF-8",
            ["timestamp"] = "1700000000",
            ["version"] = "2",
            ["developerId"] = "105309",
            ["businessId"] = "29",
            ["biz"] = "{}",
        };

        Assert.Equal(
            "charset=UTF-8&timestamp=1700000000&version=2&developerId=105309&businessId=29&biz={}&sign=abc",
            MeituanTtsProvider.BuildFormBody(parameters, "abc"));
    }

    // ── 成功路径（audio/wav）─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SynthesizeAsync_posts_signed_form_and_returns_wav_audio()
    {
        var wav = SampleWav();
        var handler = StubHttpMessageHandler.FromResponder(_ => WavResponse(wav));
        using var provider = CreateProvider(handler);

        var audio = await provider.SynthesizeAsync(new TtsRequest(TestText, "zh-CN"), CancellationToken.None);

        Assert.Equal("audio/wav", audio.ContentType);
        Assert.Equal("Meituan", audio.ProviderName);
        Assert.Equal(wav, audio.Bytes);
        Assert.Equal(1000, audio.DurationMs);
        Assert.Equal(1, handler.CallCount);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal("https://api-open-cater.meituan.com/speech/tts/v1/file", request.Url);
        Assert.Equal("application/x-www-form-urlencoded", request.ContentType);

        var form = ParseForm(request.Body!);
        Assert.Equal(["charset", "timestamp", "version", "developerId", "businessId", "biz", "sign"], form.Select(pair => pair.Key));
        var map = form.ToDictionary(pair => pair.Key, pair => pair.Value);
        Assert.Equal("UTF-8", map["charset"]);
        Assert.Equal("2", map["version"]);
        Assert.Equal("105309", map["developerId"]);
        Assert.Equal("29", map["businessId"]);

        var timestamp = long.Parse(map["timestamp"], CultureInfo.InvariantCulture);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Assert.InRange(timestamp, now - 60, now + 60);

        // biz：紧凑 JSON，text 为原文（不 URL 编码，编码会破签），session_id 每次新 32 位 hex，voice_name=voiceName 配置
        using (var bizDoc = JsonDocument.Parse(map["biz"]))
        {
            var root = bizDoc.RootElement;
            var sessionId = root.GetProperty("session_id").GetString()!;
            Assert.Matches("^[0-9a-f]{32}$", sessionId);
            Assert.Equal(TestText, root.GetProperty("text").GetString());
            Assert.Equal("meifanyu", root.GetProperty("voice_name").GetString());
            Assert.Equal(
                $"{{\"session_id\":\"{sessionId}\",\"text\":\"{TestText}\",\"voice_name\":\"meifanyu\"}}",
                map["biz"]);
            Assert.DoesNotContain("%E6", map["biz"]);
        }

        // 表单体按 UTF-8 原样携带中文 biz（不编码），签名就是对该原始 biz 字符串算的
        Assert.Contains("biz={\"session_id\":", request.Body);
        Assert.Contains(TestText, request.Body);

        // sign 与收到的表单值重算一致（sha1 lower hex）
        var signParameters = map.Where(pair => pair.Key != "sign").ToDictionary(pair => pair.Key, pair => pair.Value);
        Assert.Equal(MeituanTtsProvider.ComputeSign(GoldenSecret, signParameters), map["sign"]);
        Assert.Matches("^[0-9a-f]{40}$", map["sign"]);
    }

    [Fact]
    public async Task SynthesizeAsync_uses_configured_ids_voice_and_base_url()
    {
        var handler = StubHttpMessageHandler.FromResponder(_ => WavResponse(SampleWav()));
        using var provider = CreateProvider(
            handler,
            developerId: "100107",
            businessId: "31",
            voiceName: "vivian",
            baseUrl: "https://api-open-cater.meituan.com/");

        await provider.SynthesizeAsync(new TtsRequest("hello", "zh-CN"), CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://api-open-cater.meituan.com/speech/tts/v1/file", request.Url);
        var map = ParseForm(request.Body!).ToDictionary(pair => pair.Key, pair => pair.Value);
        Assert.Equal("100107", map["developerId"]);
        Assert.Equal("31", map["businessId"]);

        using var bizDoc = JsonDocument.Parse(map["biz"]);
        Assert.Equal("vivian", bizDoc.RootElement.GetProperty("voice_name").GetString());
        Assert.Equal("hello", bizDoc.RootElement.GetProperty("text").GetString());
    }

    [Fact]
    public async Task SynthesizeAsync_generates_new_session_id_per_call()
    {
        var handler = StubHttpMessageHandler.FromResponder(_ => WavResponse(SampleWav()));
        using var provider = CreateProvider(handler);

        await provider.SynthesizeAsync(new TtsRequest(TestText, "zh-CN"), CancellationToken.None);
        await provider.SynthesizeAsync(new TtsRequest(TestText, "zh-CN"), CancellationToken.None);

        Assert.Equal(2, handler.CallCount);
        var ids = handler.Requests
            .Select(request => JsonDocument.Parse(ParseForm(request.Body!).ToDictionary(pair => pair.Key, pair => pair.Value)["biz"]))
            .Select(doc => doc.RootElement.GetProperty("session_id").GetString()!)
            .ToArray();
        Assert.All(ids, id => Assert.Matches("^[0-9a-f]{32}$", id));
        Assert.NotEqual(ids[0], ids[1]);
    }

    [Fact]
    public async Task SynthesizeAsync_non_wav_body_keeps_audio_but_duration_is_zero()
    {
        byte[] raw = [1, 2, 3, 4, 5];
        var handler = StubHttpMessageHandler.FromResponder(_ => WavResponse(raw));
        using var provider = CreateProvider(handler);

        var audio = await provider.SynthesizeAsync(new TtsRequest(TestText, "zh-CN"), CancellationToken.None);

        Assert.Equal(raw, audio.Bytes);
        Assert.Equal(0, audio.DurationMs);
        Assert.Equal("audio/wav", audio.ContentType);
    }

    // ── 失败路径（JSON 错误体）──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SynthesizeAsync_json_error_response_throws_ErrorMessage_without_retry()
    {
        const string json = "{\"code\":1001,\"msg\":\"invalid sign\"}";
        var handler = StubHttpMessageHandler.FromResponder(_ => JsonResponse(json, "application/json; charset=utf-8"));
        using var provider = CreateProvider(handler);

        var exception = await Record.ExceptionAsync(
            () => provider.SynthesizeAsync(new TtsRequest(TestText, "zh-CN"), CancellationToken.None));

        Assert.IsType<InvalidOperationException>(exception);
        Assert.StartsWith("MeituanTtsError:", exception!.Message);
        Assert.Contains("\"code\":1001", exception.Message);
        Assert.Contains("invalid sign", exception.Message);
        Assert.DoesNotContain(GoldenSecret, exception.Message);
        Assert.Equal(1, handler.CallCount); // 业务错误不重试
    }

    [Fact]
    public async Task SynthesizeAsync_json_error_body_is_collapsed_and_truncated_to_keep_ErrorMessage_first_line()
    {
        var json = "{\r\n  \"code\": 500,\r\n  \"msg\": \"server busy\"\r\n}";
        var handler = StubHttpMessageHandler.FromResponder(_ => JsonResponse(json, "application/json"));
        using var provider = CreateProvider(handler);

        var exception = await Record.ExceptionAsync(
            () => provider.SynthesizeAsync(new TtsRequest(TestText, "zh-CN"), CancellationToken.None));

        Assert.NotNull(exception);
        Assert.DoesNotContain('\n', exception!.Message);
        Assert.DoesNotContain('\r', exception.Message);
        Assert.Contains("server busy", exception.Message);
        Assert.True(exception.Message.Length <= MeituanTtsProvider.ErrorPrefix.Length + MeituanTtsProvider.MaxErrorBodyLength);
    }

    [Fact]
    public async Task SynthesizeAsync_4xx_without_json_throws_HttpError_without_retry()
    {
        var handler = StubHttpMessageHandler.FromResponder(_ => new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("not found", Encoding.UTF8, "text/plain"),
        });
        using var provider = CreateProvider(handler);

        var exception = await Record.ExceptionAsync(
            () => provider.SynthesizeAsync(new TtsRequest(TestText, "zh-CN"), CancellationToken.None));

        Assert.Equal("MeituanTtsHttpError:404", exception?.Message);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task SynthesizeAsync_empty_audio_body_throws_without_retry()
    {
        var handler = StubHttpMessageHandler.FromResponder(_ => WavResponse([]));
        using var provider = CreateProvider(handler);

        var exception = await Record.ExceptionAsync(
            () => provider.SynthesizeAsync(new TtsRequest(TestText, "zh-CN"), CancellationToken.None));

        Assert.Equal("MeituanTtsEmptyAudio", exception?.Message);
        Assert.Equal(1, handler.CallCount);
    }

    // ── 重试（网络 / 5xx 重试 1 次）─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SynthesizeAsync_retries_once_on_5xx_then_succeeds()
    {
        var wav = SampleWav();
        var handler = StubHttpMessageHandler.FromResponder(index =>
            index == 1 ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : WavResponse(wav));
        using var provider = CreateProvider(handler);

        var audio = await provider.SynthesizeAsync(new TtsRequest(TestText, "zh-CN"), CancellationToken.None);

        Assert.Equal(wav, audio.Bytes);
        Assert.Equal(2, handler.CallCount);
        Assert.NotEqual(handler.Requests[0].Body, handler.Requests[1].Body); // 重试是重新签名的独立请求（新 session_id/timestamp）
    }

    [Fact]
    public async Task SynthesizeAsync_5xx_twice_throws_after_exactly_one_retry()
    {
        var handler = StubHttpMessageHandler.FromResponder(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("upstream down", Encoding.UTF8, "text/plain"),
        });
        using var provider = CreateProvider(handler);

        var exception = await Record.ExceptionAsync(
            () => provider.SynthesizeAsync(new TtsRequest(TestText, "zh-CN"), CancellationToken.None));

        Assert.NotNull(exception);
        Assert.StartsWith("MeituanTtsError:HTTP 502", exception!.Message);
        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public async Task SynthesizeAsync_5xx_with_json_error_body_includes_body_after_retry()
    {
        const string json = "{\"code\":5001,\"msg\":\"tts engine busy\"}";
        var handler = StubHttpMessageHandler.FromResponder(_ =>
            JsonResponse(json, "application/json; charset=utf-8", HttpStatusCode.ServiceUnavailable));
        using var provider = CreateProvider(handler);

        var exception = await Record.ExceptionAsync(
            () => provider.SynthesizeAsync(new TtsRequest(TestText, "zh-CN"), CancellationToken.None));

        Assert.NotNull(exception);
        Assert.StartsWith("MeituanTtsError:", exception!.Message);
        Assert.Contains("tts engine busy", exception.Message);
        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public async Task SynthesizeAsync_retries_once_on_network_error_then_succeeds()
    {
        var wav = SampleWav();
        var handler = new StubHttpMessageHandler((_, index, _) => index == 1
            ? Task.FromException<HttpResponseMessage>(new HttpRequestException("connection refused"))
            : Task.FromResult(WavResponse(wav)));
        using var provider = CreateProvider(handler);

        var audio = await provider.SynthesizeAsync(new TtsRequest(TestText, "zh-CN"), CancellationToken.None);

        Assert.Equal(wav, audio.Bytes);
        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public async Task SynthesizeAsync_network_error_twice_throws_after_exactly_one_retry()
    {
        var handler = new StubHttpMessageHandler((_, _, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("connection refused")));
        using var provider = CreateProvider(handler);

        var exception = await Record.ExceptionAsync(
            () => provider.SynthesizeAsync(new TtsRequest(TestText, "zh-CN"), CancellationToken.None));

        Assert.IsType<HttpRequestException>(exception);
        Assert.Contains("connection refused", exception!.Message);
        Assert.Equal(2, handler.CallCount);
    }

    // ── 密钥 / 取消 / 超时 / 日志 ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SynthesizeAsync_without_secret_throws_before_any_http_call()
    {
        var handler = StubHttpMessageHandler.FromResponder(_ => WavResponse(SampleWav()));
        using var blankProvider = CreateProvider(handler, secret: "   ");
        using var nullProvider = CreateProvider(handler, secret: null);

        var blank = await Record.ExceptionAsync(
            () => blankProvider.SynthesizeAsync(new TtsRequest(TestText, "zh-CN"), CancellationToken.None));
        var missing = await Record.ExceptionAsync(
            () => nullProvider.SynthesizeAsync(new TtsRequest(TestText, "zh-CN"), CancellationToken.None));

        Assert.IsType<InvalidOperationException>(blank);
        Assert.Equal("MeituanTtsSecretMissing", blank!.Message);
        Assert.Equal("MeituanTtsSecretMissing", missing?.Message);
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task SynthesizeAsync_respects_pre_cancelled_token_without_http_call()
    {
        var handler = StubHttpMessageHandler.FromResponder(_ => WavResponse(SampleWav()));
        using var provider = CreateProvider(handler);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.SynthesizeAsync(new TtsRequest(TestText, "zh-CN"), cts.Token));

        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task SynthesizeAsync_caller_cancellation_during_request_propagates_without_retry()
    {
        using var cts = new CancellationTokenSource();
        var handler = new StubHttpMessageHandler(async (_, _, ct) =>
        {
            cts.Cancel();
            await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            return WavResponse(SampleWav());
        });
        using var provider = CreateProvider(handler);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.SynthesizeAsync(new TtsRequest(TestText, "zh-CN"), cts.Token));

        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task SynthesizeAsync_http_client_timeout_is_configurable_and_retried_once()
    {
        var handler = new StubHttpMessageHandler(async (_, _, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            return WavResponse(SampleWav());
        });
        using var provider = CreateProvider(handler, timeoutSeconds: 1);
        Assert.Equal(TimeSpan.FromSeconds(1), provider.Timeout);

        var stopwatch = Stopwatch.StartNew();
        var exception = await Record.ExceptionAsync(
            () => provider.SynthesizeAsync(new TtsRequest(TestText, "zh-CN"), CancellationToken.None));
        stopwatch.Stop();

        Assert.IsAssignableFrom<OperationCanceledException>(exception);
        Assert.Equal(2, handler.CallCount);
        Assert.InRange(stopwatch.Elapsed, TimeSpan.FromMilliseconds(1500), TimeSpan.FromSeconds(8));
    }

    [Fact]
    public async Task SynthesizeAsync_never_writes_secret_to_logs_or_error_messages()
    {
        var successLogger = new ListLogger<MeituanTtsProvider>();
        using (var okProvider = CreateProvider(
            StubHttpMessageHandler.FromResponder(_ => WavResponse(SampleWav())),
            logger: successLogger))
        {
            await okProvider.SynthesizeAsync(new TtsRequest(TestText, "zh-CN"), CancellationToken.None);
        }

        var failureLogger = new ListLogger<MeituanTtsProvider>();
        var errorException = await Record.ExceptionAsync(async () =>
        {
            using var failProvider = CreateProvider(
                StubHttpMessageHandler.FromResponder(_ => JsonResponse("{\"msg\":\"boom\"}", "application/json")),
                logger: failureLogger);
            await failProvider.SynthesizeAsync(new TtsRequest(TestText, "zh-CN"), CancellationToken.None);
        });

        Assert.NotEmpty(successLogger.Entries);
        Assert.DoesNotContain(successLogger.Entries, entry => entry.Message.Contains(GoldenSecret, StringComparison.Ordinal));
        Assert.NotEmpty(failureLogger.Entries);
        Assert.Contains(failureLogger.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.DoesNotContain(failureLogger.Entries, entry => entry.Message.Contains(GoldenSecret, StringComparison.Ordinal));
        Assert.NotNull(errorException);
        Assert.DoesNotContain(GoldenSecret, errorException!.Message);
    }

    // ── 夹具 ───────────────────────────────────────────────────────────────────────────────────────

    /// <summary>16 kHz / 16-bit / mono（美团实测输出形态），data 32000 B @ byteRate 32000 → 1000 ms。</summary>
    private static byte[] SampleWav()
        => WavTestSamples.BuildWave(
            byteRate: 32000,
            dataSize: 32000,
            fmtChunkSize: 16,
            sampleRate: 16000,
            channels: 1,
            bitsPerSample: 16);

    private static MeituanTtsProvider CreateProvider(
        StubHttpMessageHandler handler,
        string? secret = GoldenSecret,
        string developerId = MeituanTtsOptions.DefaultDeveloperId,
        string businessId = MeituanTtsOptions.DefaultBusinessId,
        string voiceName = MeituanTtsOptions.DefaultVoiceName,
        string baseUrl = MeituanTtsOptions.DefaultBaseUrl,
        int timeoutSeconds = MeituanTtsOptions.DefaultTimeoutSeconds,
        ListLogger<MeituanTtsProvider>? logger = null)
        => new(
            new MeituanTtsOptions
            {
                DeveloperId = developerId,
                BusinessId = businessId,
                VoiceName = voiceName,
                BaseUrl = baseUrl,
                TimeoutSeconds = timeoutSeconds,
                Secret = secret,
            },
            logger ?? new ListLogger<MeituanTtsProvider>(),
            handler);

    private static HttpResponseMessage WavResponse(byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static HttpResponseMessage JsonResponse(
        string json,
        string contentType,
        HttpStatusCode status = HttpStatusCode.OK)
    {
        var content = new StringContent(json, Encoding.UTF8);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        return new HttpResponseMessage(status) { Content = content };
    }

    private static IReadOnlyList<KeyValuePair<string, string>> ParseForm(string body)
    {
        var pairs = new List<KeyValuePair<string, string>>();
        foreach (var part in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=');
            Assert.True(separator > 0, $"表单项缺 '='：{part}");
            pairs.Add(new KeyValuePair<string, string>(part[..separator], part[(separator + 1)..]));
        }

        return pairs;
    }
}
