namespace Kds.Infrastructure.Voice;

using Kds.Core.Ports.Voice;
using Kds.Core.Voice;
using Kds.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// TTS 派发后台服务（设计 <c>docs/Design/voice-call.md</c> §5.4 + <c>docs/Design/voice-screen-playback.md</c> §4.6）：
/// <b>单消费者</b>串行派发（不会两段语音叠音；单消费者 → 合成/播报天然串行）。
/// </summary>
/// <remarks>
/// <para><b>Master 分支</b>（<see cref="VoiceJob.Output"/> 不是 <c>"Screen"</c>，缺省 <c>"Master"</c>）：旧路径原样——本机出声
/// （<c>SpeakAsync</c> × 重复次数）→ 条件 UPDATE 回填 <c>Success</c>/<c>Failed</c>。</para>
/// <para><b>Screen 分支</b>（<see cref="VoiceJob.Output"/> = <c>"Screen"</c>，设计 §4.6 S1–S7）：</para>
/// <list type="number">
/// <item><description>S1 提供者未注册 / 不实现 <see cref="ITtsSynthesizer"/> → 回填 <c>Failed</c> + <c>NoTts</c>（防御分支；正常被 §4.5 第 5 档挡住）。</description></item>
/// <item><description>S2 合成（<c>Volume: 0</c> 不参与；<c>Rate</c> 透传；<c>CancelAfter(SpeakTimeout)</c>）→ 超时 <c>Timeout</c> / 异常首行。</description></item>
/// <item><description>S3 单条超 <c>AudioCacheMaxBytes</c> → <c>Failed</c> + <c>AudioTooLarge</c>（不缓存、不推）。</description></item>
/// <item><description>S4 入 <see cref="VoiceAudioCache"/>（<c>ExpireAt = now + AudioTtlSeconds</c>）。</description></item>
/// <item><description>S5 目标屏离线 → <c>Failed</c> + <c>ScreenOffline</c>（不推）。</description></item>
/// <item><description>S6 只推目标屏组 <c>VoicePlay</c>（<see cref="IVoicePlayPublisher"/>）；失败 → <c>Failed</c> + <c>ScreenPushFailed</c>。</description></item>
/// <item><description>S7 <see cref="VoiceAckTracker.Register"/>（<c>deadline = now + AckTimeout(...)</c>；不等回执，本 job 处理完毕）。</description></item>
/// </list>
/// <para><b>回执超时扫描</b>（同一服务第二个循环，1 s 周期）：<c>_ackTracker.Expire(now)</c> → 条件 UPDATE
/// <c>Failed</c> + <c>ScreenAckTimeout</c>。</para>
/// <para>
/// <b>条件 UPDATE（唯一终值写法，与既有实现同 SQL 形状）</b>：<c>WHERE Uid=@uid AND SpeakResult='Skipped' AND SkipReason IS NULL</c>
/// （静音/无 TTS 等已跳过的行永不被覆盖）；<c>@Error</c> 截断 200。
/// </para>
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

    /// <summary>回执超时上限（秒；设计 §4.6 公式 <c>min(120, …)</c>）。</summary>
    public const int MaxAckTimeoutSeconds = 120;

    /// <summary>回执超时保底基准（秒；<c>DurationMs=0</c> 时按 <c>15 × RepeatCount</c>，设计 §4.6）。</summary>
    public const int DefaultAckBaseSeconds = 15;

    /// <summary>回执超时扫描周期（设计 §4.6：1 s）。</summary>
    public static readonly TimeSpan AckScanInterval = TimeSpan.FromSeconds(1);

    private readonly IServiceScopeFactory _scopes;
    private readonly TtsProviderRegistry _registry;
    private readonly VoiceCallQueue _queue;
    private readonly VoiceOptions _options;
    private readonly ILogger<VoiceDispatchService> _logger;
    private readonly TimeProvider _clock;
    private readonly VoiceAudioCache _audioCache;
    private readonly VoiceAckTracker _ackTracker;
    private readonly IVoiceScreenPresence _presence;
    private readonly IVoicePlayPublisher _publisher;

    /// <summary>构造派发服务。</summary>
    /// <param name="scopes">作用域工厂（每条任务新建 scope 取 scoped 的 <see cref="KdsDbContext"/> 做条件 UPDATE）。</param>
    /// <param name="registry">TTS 提供者注册表。</param>
    /// <param name="queue">派发队列（单消费者读取流）。</param>
    /// <param name="options">语音配置（<c>SpeakTimeoutSeconds</c> 及 §4.15 屏端播放 4 键）。</param>
    /// <param name="logger">日志。</param>
    /// <param name="audioCache">屏端音频内存缓存（缺省按 <paramref name="options"/> + <paramref name="clock"/> 新建）。</param>
    /// <param name="ackTracker">屏端回执跟踪器（缺省按 <paramref name="clock"/> 新建）。</param>
    /// <param name="presence">屏在线查询端口（缺省恒离线兜底）。</param>
    /// <param name="publisher">VoicePlay 推送端口（缺省空操作兜底）。</param>
    /// <param name="clock">时钟（缺省 <see cref="TimeProvider.System"/>）。</param>
    public VoiceDispatchService(
        IServiceScopeFactory scopes,
        TtsProviderRegistry registry,
        VoiceCallQueue queue,
        VoiceOptions options,
        ILogger<VoiceDispatchService> logger,
        VoiceAudioCache? audioCache = null,
        VoiceAckTracker? ackTracker = null,
        IVoiceScreenPresence? presence = null,
        IVoicePlayPublisher? publisher = null,
        TimeProvider? clock = null)
    {
        _scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _clock = clock ?? TimeProvider.System;
        _audioCache = audioCache ?? new VoiceAudioCache(_options, _clock);
        _ackTracker = ackTracker ?? new VoiceAckTracker(_clock);
        _presence = presence ?? new NullVoiceScreenPresence();
        _publisher = publisher ?? new NullVoicePlayPublisher();
    }

    /// <summary>生效的单次播报超时（>0 秒，至少 1 秒）。</summary>
    public TimeSpan SpeakTimeout => TimeSpan.FromSeconds(Math.Max(1, _options.SpeakTimeoutSeconds));

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 两个循环：① 单消费者派发（Master 出声 / Screen 合成+推送）；② 1 s 回执超时扫描（§4.6）
        var dispatch = DispatchLoopAsync(stoppingToken);
        var scan = AckScanLoopAsync(stoppingToken);
        await Task.WhenAll(dispatch, scan).ConfigureAwait(false);
    }

    private async Task DispatchLoopAsync(CancellationToken stoppingToken)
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

    private async Task AckScanLoopAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(AckScanInterval, _clock);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await ScanAckTimeoutsAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // 宿主停机：停止扫描（已到期的行保持「待播」，重启不补播）
        }
    }

    /// <summary>
    /// 处理一条播报任务：Master = 本机出声（旧路径原样）；Screen = 合成 → 缓存 → 推送 → 登记回执（定时循环与单测共用）。
    /// </summary>
    /// <param name="job">播报任务。</param>
    /// <param name="stoppingToken">宿主停机令牌（默认 <see cref="CancellationToken.None"/>：单测直接调）。</param>
    /// <returns>处理完成（不抛出：失败只记 Warning 并回填 <c>Failed</c>）。</returns>
    public async Task ProcessJobAsync(VoiceJob job, CancellationToken stoppingToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);

        if (IsScreenOutput(job.Output))
        {
            await ProcessScreenJobAsync(job, stoppingToken).ConfigureAwait(false);
            return;
        }

        // ===== Master 分支（原样不动：本机出声）=====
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

    /// <summary>该落点是否为屏端播放分支（<c>Output == "Screen"</c> 忽略大小写；其它值一律走 Master 旧路径）。</summary>
    /// <param name="output">任务落点模式。</param>
    /// <returns><see langword="true"/> = Screen 分支。</returns>
    internal static bool IsScreenOutput(string? output)
        => string.Equals(output, "Screen", StringComparison.OrdinalIgnoreCase);

    /// <summary>构造 <c>VoicePlay</c> 载荷（§4.7：字段名 PascalCase；<c>Volume</c> 夹紧 0~100、<c>RepeatCount</c> 夹紧 1~5）。</summary>
    /// <param name="job">播报任务。</param>
    /// <param name="target">目标屏 Uid。</param>
    /// <param name="entry">音频缓存条目（提供 <c>ContentType</c> / <c>DurationMs</c> / <c>ExpireAt</c>）。</param>
    /// <returns>载荷。</returns>
    internal static VoicePlayDto BuildVoicePlayDto(VoiceJob job, Guid target, VoiceAudioEntry entry)
        => new(
            job.CallLogUid,
            job.Text,
            job.Lang,
            BuildAudioUrl(target, job.CallLogUid),
            entry.ContentType,
            entry.DurationMs,
            Math.Clamp(job.Volume, 0, 100),
            Math.Clamp(job.RepeatCount, MinRepeatCount, MaxRepeatCount),
            entry.ExpireAt,
            VoiceConflictPolicies.Normalize(job.ConflictPolicy));

    /// <summary>拉取音频的站内绝对路径（§4.7 / §4.8：<c>/api/Terminal/{terminalId}/Voice/Audio/{callLogUid}</c>）。</summary>
    /// <param name="terminalId">目标屏 Uid。</param>
    /// <param name="callLogUid">叫号记录 Uid。</param>
    /// <returns>站内绝对路径。</returns>
    internal static string BuildAudioUrl(Guid terminalId, Guid callLogUid)
        => $"/api/Terminal/{terminalId:D}/Voice/Audio/{callLogUid:D}";

    /// <summary>
    /// 回执超时（设计 §4.6）：
    /// <c>min(120, max(ScreenAckTimeoutSeconds, RepeatCount × (ceil(DurationMs / 1000) + 5)))</c>；
    /// <c>DurationMs &lt;= 0</c> → 保底 <c>15 × RepeatCount</c>（上限 120）。
    /// </summary>
    /// <param name="repeatCount">重复次数（按 1~5 夹紧）。</param>
    /// <param name="durationMs">音频时长（毫秒；0 = 未知）。</param>
    /// <returns>回执超时。</returns>
    internal TimeSpan ComputeAckTimeout(int repeatCount, int durationMs)
    {
        var repeat = Math.Clamp(repeatCount, MinRepeatCount, MaxRepeatCount);
        var floorSeconds = Math.Max(1, _options.ScreenAckTimeoutSeconds);
        double seconds;
        if (durationMs <= 0)
        {
            // 解析失败/时长为 0：保底 15 × RepeatCount（缺省基准 = ScreenAckTimeoutSeconds，默认 15）
            seconds = (double)floorSeconds * repeat;
        }
        else
        {
            seconds = Math.Max(floorSeconds, repeat * (Math.Ceiling(durationMs / 1000.0) + 5));
        }

        return TimeSpan.FromSeconds(Math.Min(MaxAckTimeoutSeconds, seconds));
    }

    /// <summary>
    /// 扫描到期的屏端回执并回填 <c>Failed</c> + <c>ScreenAckTimeout</c>（1 s 周期循环与单测共用）。
    /// </summary>
    /// <param name="stoppingToken">宿主停机令牌。</param>
    /// <returns>实际命中并回填的行数。</returns>
    public async Task<int> ScanAckTimeoutsAsync(CancellationToken stoppingToken = default)
    {
        var expired = _ackTracker.Expire(_clock.GetUtcNow());
        var updated = 0;
        foreach (var entry in expired)
        {
            if (await WriteBackAckTimeoutAsync(entry, stoppingToken).ConfigureAwait(false))
            {
                updated++;
            }
        }

        return updated;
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

    private async Task ProcessScreenJobAsync(VoiceJob job, CancellationToken stoppingToken)
    {
        // S1：提供者必须是已注册且实现 ITtsSynthesizer 的实现（防御分支；§4.5 第 5 档已判 Skipped/NoTts）；
        // 语音-美团卡：合成器索引含仅合成实现（Meituan，不实现 ITtsProvider）
        var synthesizer = _registry.FindSynthesizer(job.ProviderName);
        if (synthesizer is null)
        {
            await WriteBackAsync(job, ok: false, VoiceErrorMessages.NoTts, stoppingToken).ConfigureAwait(false);
            return;
        }

        if (job.TargetTerminalId is not { } target)
        {
            // 防御分支：§4.5 第 3 档已判 Skipped/VoiceTargetInvalid（不播、不改投别屏）
            await WriteBackAsync(job, ok: false, VoiceErrorMessages.ScreenTargetMissing, stoppingToken).ConfigureAwait(false);
            return;
        }

        // S2：合成（Volume 恒 0 不参与合成；Rate 透传；超时由 SpeakTimeoutSeconds 控制）
        TtsAudio audio;
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
        {
            cts.CancelAfter(SpeakTimeout);
            try
            {
                var request = new TtsRequest(job.Text, job.Lang, Volume: 0, job.Rate, OutputDevice: null, job.CallLogUid);
                audio = await synthesizer.SynthesizeAsync(request, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                await WriteBackAsync(job, ok: false, VoiceErrorMessages.Timeout, stoppingToken).ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                await WriteBackAsync(job, ok: false, FirstLine(ex.Message), stoppingToken).ConfigureAwait(false);
                return;
            }
        }

        // S3：单条上限 → AudioTooLarge（不缓存、不推；防长模板把内存打满）
        if (audio.Bytes.LongLength > _audioCache.MaxBytes)
        {
            await WriteBackAsync(job, ok: false, VoiceErrorMessages.AudioTooLarge, stoppingToken).ConfigureAwait(false);
            return;
        }

        // S4：入内存缓存（ExpireAt = now + AudioTtlSeconds；VoicePlay.ExpireAt 同源）
        var now = _clock.GetUtcNow();
        var expiresAt = now + TimeSpan.FromSeconds(Math.Max(0, _options.AudioTtlSeconds));
        var entry = _audioCache.Add(job.CallLogUid, target, audio, expiresAt);
        if (entry is null)
        {
            await WriteBackAsync(job, ok: false, VoiceErrorMessages.AudioTooLarge, stoppingToken).ConfigureAwait(false);
            return;
        }

        // S5：目标屏离线 → Failed/ScreenOffline（不推、不补播、不改投别屏）
        if (!_presence.IsOnline(target))
        {
            await WriteBackAsync(job, ok: false, VoiceErrorMessages.ScreenOffline, stoppingToken).ConfigureAwait(false);
            return;
        }

        // S6：只推目标屏组 VoicePlay（不广播其它屏；不重试、不重推）
        var dto = BuildVoicePlayDto(job, target, entry);
        try
        {
            await _publisher.PublishAsync(target, dto, stoppingToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (stoppingToken.IsCancellationRequested)
            {
                _logger.LogInformation(
                    "[TTS/Dispatch] 停机中断，CallLog={CallLogUid} 保留待播（不回填）",
                    job.CallLogUid);
                return;
            }

            _logger.LogWarning(
                ex,
                "[TTS/Dispatch] VoicePlay 推送失败 CallLog={CallLogUid} Terminal={TerminalId}",
                job.CallLogUid,
                target);
            await WriteBackAsync(job, ok: false, VoiceErrorMessages.ScreenPushFailed, stoppingToken).ConfigureAwait(false);
            return;
        }

        // S7：登记待回执（deadline = now + AckTimeout(...)；不 await 回执，本 job 处理完毕）
        var deadline = _clock.GetUtcNow() + ComputeAckTimeout(job.RepeatCount, entry.DurationMs);
        _ackTracker.Register(job.CallLogUid, target, deadline);
    }

    private async Task WriteBackAsync(VoiceJob job, bool ok, string? error, CancellationToken stoppingToken = default)
    {
        if (stoppingToken.IsCancellationRequested)
        {
            // 停机打断：不回填 → 行保持「待播」（重启不补播，§5.4）
            _logger.LogInformation(
                "[TTS/Dispatch] 停机中断，CallLog={CallLogUid} 保留待播（不回填）",
                job.CallLogUid);
            return;
        }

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

    private async Task<bool> WriteBackAckTimeoutAsync(VoiceAckEntry entry, CancellationToken stoppingToken)
    {
        if (stoppingToken.IsCancellationRequested)
        {
            // 停机打断：不回填 → 行保持「待播」（重启不补播）
            _logger.LogInformation(
                "[TTS/Dispatch] 停机中断，CallLog={CallLogUid} 保留待播（不回填）",
                entry.CallLogUid);
            return false;
        }

        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<KdsDbContext>();

            // 条件 UPDATE（同 §4.6：WHERE Uid=@uid AND SpeakResult='Skipped' AND SkipReason IS NULL）
            // TtsProvider 列在 INSERT 时已填，不枚举回填
            var affected = await db.CallLogs
                .Where(log => log.Uid == entry.CallLogUid
                              && log.SpeakResult == VoiceSpeakResults.Skipped
                              && log.SkipReason == null)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(log => log.SpeakResult, VoiceSpeakResults.Failed)
                        .SetProperty(log => log.ErrorMessage, VoiceErrorMessages.ScreenAckTimeout),
                    CancellationToken.None)
                .ConfigureAwait(false);

            _logger.LogWarning(
                "[TTS/Dispatch] 屏端回执超时 CallLog={CallLogUid} Terminal={TerminalId} 回填={Affected}（{Error}）",
                entry.CallLogUid,
                entry.TerminalId,
                affected,
                VoiceErrorMessages.ScreenAckTimeout);

            if (affected == 0)
            {
                _logger.LogWarning(
                    "[TTS/Dispatch] CallLog={CallLogUid} 非待播行或不存在，未回填（{SpeakResult}）",
                    entry.CallLogUid,
                    VoiceSpeakResults.Failed);
            }

            return affected > 0;
        }
        catch (Exception ex)
        {
            // UPDATE 自身异常只记 Warning（不重试、不抛出循环，§5.4）
            _logger.LogWarning(ex, "[TTS/Dispatch] 回填回执超时 CallLog={CallLogUid} 失败（不重试）", entry.CallLogUid);
            return false;
        }
    }
}
