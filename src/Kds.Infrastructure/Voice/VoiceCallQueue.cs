namespace Kds.Infrastructure.Voice;

using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

/// <summary>
/// 语音派发队列（设计 <c>docs/Design/voice-call.md</c> §5.4）：有界 <see cref="Channel{T}"/>（容量 <c>Kds:Voice:QueueCapacity</c>，缺省 64），
/// <see cref="BoundedChannelFullMode.DropWrite"/>：满则丢弃新任务 + <c>Warning</c>，<b>不阻塞端点</b>。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="TryEnqueue"/> 的返回值是确定的：<see langword="true"/> = 已进队列；<see langword="false"/> = 队列已满被丢弃（并记一条 Warning）。
/// </para>
/// <para>
/// 实现说明：Channel 在 <c>DropWrite</c> 满时 <c>TryWrite</c> 仍返回 <see langword="true"/>（运行时语义），
/// 故用原子计数 <c>_pending</c> 先「预留槽位」再写入（Channel 的 DropWrite 仅作最后一道保险，正常不会触发）。
/// 队列只持有「已入队未被 <see cref="ReadAllAsync"/> 取走」的数。
/// </para>
/// </remarks>
public sealed class VoiceCallQueue
{
    private readonly Channel<VoiceJob> _channel;
    private readonly ILogger<VoiceCallQueue> _logger;
    private int _pending;

    /// <summary>构造队列。</summary>
    /// <param name="options">语音配置（读 <see cref="VoiceOptions.QueueCapacity"/>，至少按 1 生效）。</param>
    /// <param name="logger">日志（满/丢弃记 Warning）。</param>
    public VoiceCallQueue(VoiceOptions options, ILogger<VoiceCallQueue> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        Capacity = Math.Max(1, options.QueueCapacity);
        _channel = Channel.CreateBounded<VoiceJob>(
            new BoundedChannelOptions(Capacity)
            {
                FullMode = BoundedChannelFullMode.DropWrite,
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            },
            itemDropped: job => _logger.LogWarning(
                "[TTS/Queue] 队列已满（Capacity={Capacity}），丢弃新任务 CallLog={CallLogUid}",
                Capacity,
                job.CallLogUid));
    }

    /// <summary>队列容量（≥1）。</summary>
    public int Capacity { get; }

    /// <summary>当前积压数（已入队、尚未被消费者取走）。</summary>
    public int Count => Volatile.Read(ref _pending);

    /// <summary>非阻塞入队（<see cref="VoiceDispatchService"/> 之外的调用方 = <c>CallService</c>）。</summary>
    /// <param name="job">播报任务。</param>
    /// <returns><see langword="true"/> = 已入队；<see langword="false"/> = 队列已满被丢弃（已记 Warning）。</returns>
    public bool TryEnqueue(VoiceJob job)
    {
        ArgumentNullException.ThrowIfNull(job);

        // 原子预留一个槽位：预留成功则 Channel 必有空位（DropWrite 只是保险）
        while (true)
        {
            var current = Volatile.Read(ref _pending);
            if (current >= Capacity)
            {
                _logger.LogWarning(
                    "[TTS/Queue] 队列已满（Capacity={Capacity}，Pending={Pending}），丢弃新任务 CallLog={CallLogUid}",
                    Capacity,
                    current,
                    job.CallLogUid);
                return false;
            }

            if (Interlocked.CompareExchange(ref _pending, current + 1, current) == current)
            {
                break;
            }
        }

        if (_channel.Writer.TryWrite(job))
        {
            return true;
        }

        // 理论上到不了这里（已预留槽位）；保守回滚计数并告警
        Interlocked.Decrement(ref _pending);
        _logger.LogWarning("[TTS/Queue] 入队失败，丢弃任务 CallLog={CallLogUid}", job.CallLogUid);
        return false;
    }

    /// <summary>单消费者读取流（<see cref="VoiceDispatchService"/> 用；每取走一条，<see cref="Count"/> 减 1）。</summary>
    /// <param name="cancellationToken">取消令牌（宿主停机）。</param>
    /// <returns>任务流。</returns>
    public async IAsyncEnumerable<VoiceJob> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var job in _channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            Interlocked.Decrement(ref _pending);
            yield return job;
        }
    }
}
