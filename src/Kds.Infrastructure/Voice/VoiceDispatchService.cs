namespace Kds.Infrastructure.Voice;

using Kds.Core.Ports.Voice;
using Kds.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// TTS 派发后台服务（设计 <c>docs/Design/voice-call.md</c> §5.4）：<b>单消费者</b>串行播报（不会两段语音叠音）。
/// </summary>
/// <remarks>
/// <para>循环（每个 <see cref="VoiceJob"/>）：</para>
/// <list type="number">
/// <item><description><c>for i in 1..clamp(RepeatCount, 1, 5)</c>，任一失败即停（不「失败还继续念」）；次数之间无额外间隔。</description></item>
/// <item><description>每次 <c>cts = CreateLinkedTokenSource(stoppingToken)</c> + <c>cts.CancelAfter(SpeakTimeoutSeconds)</c>（超时由调用方控制，T4）。</description></item>
/// <item><description><c>SpeakAsync</c> 返回 <see langword="false"/> → <c>ErrorMessage="ProviderReturnedFalse"</c>；
/// 异常 → <c>FirstLine(ex.Message)</c>；取消（cts 触发）→ <c>"Timeout"</c>。</description></item>
/// <item><description><b>条件 UPDATE 回填</b>：<c>WHERE Uid=@uid AND SpeakResult='Skipped' AND SkipReason IS NULL</c>
/// （静音/无 TTS 等已跳过的行永不被覆盖）；回填 <c>SpeakResult</c> / <c>ErrorMessage</c> / <c>TtsProvider</c>。</description></item>
/// <item><description>失败只记 Warning；UPDATE 自身异常也只记 Warning（不重试、不抛出循环）。</description></item>
/// </list>
/// <para>
/// <b>崩溃语义</b>：回填前退出 → 该行永远停在「待播」（<c>Skipped</c> + <c>SkipReason NULL</c>），重启不补播；
/// 宿主优雅停机打断在播任务时同样<b>不回填</b>（保留待播），不把「停机」误记成 <c>Timeout</c>。
/// </para>
/// </remarks>
public sealed class VoiceDispatchService : BackgroundService
{
    /// <summary>重复次数下限。</summary>
    public const int MinRepeatCount = 1;

    /// <summary>重复次数上限。</summary>
    public const int MaxRepeatCount = 5;

    private readonly IServiceScopeFactory _scopes;
    private readonly TtsProviderRegistry _registry;
    private readonly VoiceCallQueue _queue;
    private readonly VoiceOptions _options;
    private readonly ILogger<VoiceDispatchService> _logger;

    /// <summary>构造派发服务。</summary>
    /// <param name="scopes">作用域工厂（每条任务新建 scope 取 scoped 的 <see cref="KdsDbContext"/> 做条件 UPDATE）。</param>
    /// <param name="registry">TTS 提供者注册表。</param>
    /// <param name="queue">派发队列（单消费者读取流）。</param>
    /// <param name="options">语音配置（<c>SpeakTimeoutSeconds</c>）。</param>
    /// <param name="logger">日志。</param>
    public VoiceDispatchService(
        IServiceScopeFactory scopes,
        TtsProviderRegistry registry,
        VoiceCallQueue queue,
        VoiceOptions options,
        ILogger<VoiceDispatchService> logger)
    {
        _scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>生效的单次播报超时（>0 秒，至少 1 秒）。</summary>
    public TimeSpan SpeakTimeout => TimeSpan.FromSeconds(Math.Max(1, _options.SpeakTimeoutSeconds));

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var job in _queue.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                await ProcessJobAsync(job, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // 宿主停机：未回填的行保持「待播」（§5.4 崩溃语义：不补播）
        }
    }

    /// <summary>
    /// 处理一条播报任务：按 <see cref="VoiceJob.ProviderName"/> 找实现 → 重复播报 → 条件 UPDATE 回填（定时循环与单测共用）。
    /// </summary>
    /// <param name="job">播报任务。</param>
    /// <param name="stoppingToken">宿主停机令牌（默认 <see cref="CancellationToken.None"/>：单测直接调）。</param>
    /// <returns>处理完成（不抛出：失败只记 Warning 并回填 <c>Failed</c>）。</returns>
    public async Task ProcessJobAsync(VoiceJob job, CancellationToken stoppingToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);

        var ok = true;
        string? error = null;
        var provider = _registry.Find(job.ProviderName);
        if (provider is null)
        {
            // 防御分支：正常链路不会入队未注册的 Provider（§5.3 第 4 档已判 Skipped/NoTts）
            ok = false;
            error = VoiceErrorMessages.ProviderNotImplementedPrefix + job.ProviderName;
            _logger.LogWarning(
                "[TTS/Dispatch] 未注册的 TTS Provider：{Provider}（CallLog={CallLogUid}）",
                job.ProviderName,
                job.CallLogUid);
        }
        else
        {
            var repeatCount = Math.Clamp(job.RepeatCount, MinRepeatCount, MaxRepeatCount);
            var timeout = SpeakTimeout;
            for (var attempt = 1; attempt <= repeatCount; attempt++)
            {
                if (!ok)
                {
                    break;
                }

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                cts.CancelAfter(timeout);
                try
                {
                    var request = new TtsRequest(job.Text, job.Lang, job.Volume, job.Rate, job.OutputDevice, job.CallLogUid);
                    ok = await provider.SpeakAsync(request, cts.Token).ConfigureAwait(false);
                    if (!ok)
                    {
                        error = VoiceErrorMessages.ProviderReturnedFalse;
                    }
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    ok = false;
                    error = VoiceErrorMessages.Timeout;
                }
                catch (Exception ex)
                {
                    ok = false;
                    error = FirstLine(ex.Message);
                }
            }
        }

        if (stoppingToken.IsCancellationRequested)
        {
            // 停机打断：不回填 → 行保持「待播」（重启不补播，§5.4）
            _logger.LogInformation(
                "[TTS/Dispatch] 停机中断，CallLog={CallLogUid} 保留待播（不回填）",
                job.CallLogUid);
            return;
        }

        await WriteBackAsync(job, ok, error).ConfigureAwait(false);
    }

    /// <summary>取异常消息首行（去首尾空白；空 → <c>UnknownError</c>）。</summary>
    /// <param name="message">异常消息。</param>
    /// <returns>首行。</returns>
    internal static string FirstLine(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "UnknownError";
        }

        var trimmed = message.Trim();
        var lineBreak = trimmed.IndexOfAny(['\r', '\n']);
        var line = (lineBreak < 0 ? trimmed : trimmed[..lineBreak]).Trim();
        return line.Length == 0 ? "UnknownError" : line;
    }

    /// <summary>截断到列宽（默认 200 字）。</summary>
    /// <param name="value">原文。</param>
    /// <param name="maxLength">上限。</param>
    /// <returns>截断结果。</returns>
    internal static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];

    private async Task WriteBackAsync(VoiceJob job, bool ok, string? error)
    {
        var speakResult = ok ? VoiceSpeakResults.Success : VoiceSpeakResults.Failed;
        var errorMessage = ok ? null : Truncate(error ?? "UnknownError", VoiceErrorMessages.MaxLength);

        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<KdsDbContext>();

            // 条件 UPDATE（设计 §5.4，单条 ExecuteUpdate）：只回填「待播」行；静音/无 TTS 行永不被覆盖
            var affected = await db.CallLogs
                .Where(log => log.Uid == job.CallLogUid
                              && log.SpeakResult == VoiceSpeakResults.Skipped
                              && log.SkipReason == null)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(log => log.SpeakResult, speakResult)
                        .SetProperty(log => log.ErrorMessage, errorMessage)
                        .SetProperty(log => log.TtsProvider, job.ProviderName),
                    CancellationToken.None)
                .ConfigureAwait(false);

            if (!ok)
            {
                _logger.LogWarning(
                    "[TTS/Dispatch] 播报失败 CallLog={CallLogUid} Provider={Provider} Error={Error}",
                    job.CallLogUid,
                    job.ProviderName,
                    errorMessage);
            }

            if (affected == 0)
            {
                _logger.LogWarning(
                    "[TTS/Dispatch] CallLog={CallLogUid} 非待播行或不存在，未回填（{SpeakResult}）",
                    job.CallLogUid,
                    speakResult);
            }
        }
        catch (Exception ex)
        {
            // UPDATE 自身异常只记 Warning（不重试、不抛出循环，§5.4）
            _logger.LogWarning(ex, "[TTS/Dispatch] 回填 CallLog={CallLogUid} 失败（不重试）", job.CallLogUid);
        }
    }
}
