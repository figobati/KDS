namespace Kds.Infrastructure.Tests.Voice;

using Kds.Infrastructure.Voice;
using Microsoft.Extensions.Logging;
using Xunit;

/// <summary>
/// <see cref="VoiceCallQueue"/>（设计 §5.4）：有界 Channel（容量 <c>Kds:Voice:QueueCapacity</c>，缺省 64），DropWrite + Warning，不阻塞。
/// </summary>
public sealed class VoiceCallQueueTests
{
    [Fact]
    public void DefaultOptions_CapacityIs64_CountIs0()
    {
        var queue = Create(new VoiceOptions());

        Assert.Equal(64, queue.Capacity);
        Assert.Equal(VoiceOptions.DefaultQueueCapacity, queue.Capacity);
        Assert.Equal(0, queue.Count);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(0, 1)]
    [InlineData(-5, 1)]
    public void Capacity_ComesFromOptions_AtLeastOne(int configured, int expected)
    {
        var queue = Create(new VoiceOptions { QueueCapacity = configured });

        Assert.Equal(expected, queue.Capacity);
    }

    [Fact]
    public async Task TryEnqueue_ThenRead_KeepsOrder_AndTracksCount()
    {
        var queue = Create(new VoiceOptions { QueueCapacity = 4 });
        var jobs = Enumerable.Range(0, 3).Select(index => VoiceTestData.Job(Guid.NewGuid(), text: $"第{index}句")).ToArray();

        foreach (var job in jobs)
        {
            Assert.True(queue.TryEnqueue(job));
        }

        Assert.Equal(3, queue.Count);

        var read = new List<VoiceJob>();
        using var cts = new CancellationTokenSource();
        await foreach (var job in queue.ReadAllAsync(cts.Token))
        {
            read.Add(job);
            if (read.Count == 3)
            {
                break;
            }
        }

        Assert.Equal(jobs, read);
        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public async Task Full_DropsNewJob_ReturnsFalse_LogsSingleWarning_AndKeepsExistingItems()
    {
        var logger = new ListLogger<VoiceCallQueue>();
        var queue = new VoiceCallQueue(new VoiceOptions { QueueCapacity = 2 }, logger);
        var first = VoiceTestData.Job(Guid.NewGuid(), text: "一");
        var second = VoiceTestData.Job(Guid.NewGuid(), text: "二");
        var overflow = VoiceTestData.Job(Guid.NewGuid(), text: "三");

        Assert.True(queue.TryEnqueue(first));
        Assert.True(queue.TryEnqueue(second));
        Assert.False(queue.TryEnqueue(overflow));

        Assert.Equal(2, queue.Count);
        var warning = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("队列已满", warning.Message);
        Assert.Contains($"Capacity=2", warning.Message);
        Assert.Contains($"CallLog={overflow.CallLogUid}", warning.Message);

        var read = new List<VoiceJob>();
        await foreach (var job in queue.ReadAllAsync(new CancellationTokenSource().Token))
        {
            read.Add(job);
            if (read.Count == 2)
            {
                break;
            }
        }

        // 丢弃的是新任务（DropWrite），已有两项保留且顺序不变
        Assert.Equal([first, second], read);
        Assert.DoesNotContain(overflow, read);
    }

    [Fact]
    public async Task AfterConsumerTakesOne_EnqueueSucceedsAgain()
    {
        var logger = new ListLogger<VoiceCallQueue>();
        var queue = new VoiceCallQueue(new VoiceOptions { QueueCapacity = 1 }, logger);
        var first = VoiceTestData.Job(Guid.NewGuid(), text: "一");
        var second = VoiceTestData.Job(Guid.NewGuid(), text: "二");
        var third = VoiceTestData.Job(Guid.NewGuid(), text: "三");

        Assert.True(queue.TryEnqueue(first));
        Assert.False(queue.TryEnqueue(second));
        Assert.Equal(1, queue.Count);

        using var cts = new CancellationTokenSource();
        await using (var enumerator = queue.ReadAllAsync(cts.Token).GetAsyncEnumerator(cts.Token))
        {
            Assert.True(await enumerator.MoveNextAsync());
            Assert.Equal(first, enumerator.Current);
            Assert.Equal(0, queue.Count);

            // 消费者取走后槽位释放
            Assert.True(queue.TryEnqueue(third));
            Assert.True(await enumerator.MoveNextAsync());
            Assert.Equal(third, enumerator.Current);
        }
    }

    [Fact]
    public async Task ReadAllAsync_Cancelled_ThrowsOperationCanceledException()
    {
        var queue = Create(new VoiceOptions());
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in queue.ReadAllAsync(cts.Token))
            {
            }
        });
    }

    [Fact]
    public void TryEnqueue_NullJob_ThrowsArgumentNullException()
    {
        var queue = Create(new VoiceOptions());

        Assert.Throws<ArgumentNullException>(() => queue.TryEnqueue(null!));
    }

    private static VoiceCallQueue Create(VoiceOptions options) => new(options, new ListLogger<VoiceCallQueue>());
}
