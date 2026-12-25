namespace Kds.Printing.Delivery;

using System.Diagnostics;
using System.Net.Sockets;

/// <summary>TCP 9100 发送参数（设计 §3.1 / §9.5：网络打印机直出）。</summary>
public sealed record Tcp9100Options
{
    /// <summary>连接超时（缺省 3s）。</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>单块写入超时（缺省 5s）。</summary>
    public TimeSpan ChunkTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>整单超时（缺省 30s，含连接 + 全部分块写入）。</summary>
    public TimeSpan TotalTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>分块字节数（缺省 4096，与 <c>Network → SuggestedChunkBytes</c> 一致）。</summary>
    public int ChunkBytes { get; init; } = 4096;

    /// <summary>发送缓冲区大小（0 = 系统默认；测试可调小以让写入尽早阻塞，验证单块/整单超时）。</summary>
    public int SendBufferSize { get; init; }
}

/// <summary>发送结果（任务级错误码白名单见 §9.8：<c>PRINTER_OFFLINE</c> / <c>WRITE_TIMEOUT</c> / <c>IO_ERROR</c> / <c>UNKNOWN</c>）。</summary>
/// <param name="Success">是否全部字节写入成功。</param>
/// <param name="ErrorCode">失败错误码（成功为 null）。</param>
/// <param name="ErrorMessage">失败信息（成功为 null；调用方截断 ≤500）。</param>
/// <param name="ElapsedMs">总耗时（毫秒）。</param>
/// <param name="BytesSent">已写入字节数。</param>
/// <param name="ChunksWritten">已写完的分块数。</param>
public sealed record Tcp9100SendResult(
    bool Success,
    string? ErrorCode,
    string? ErrorMessage,
    int ElapsedMs,
    int BytesSent,
    int ChunksWritten);

/// <summary>打印字节流发送端口（MasterDirect 实现 = <see cref="Tcp9100Sender"/>；测试可替换）。</summary>
public interface IPrintPayloadSender
{
    /// <summary>把字节流发送到打印机（分块写 + 三级超时）。</summary>
    /// <param name="host">打印机主机。</param>
    /// <param name="port">打印机端口（9100）。</param>
    /// <param name="payload">已渲染字节流。</param>
    /// <param name="cancellationToken">外部取消（宿主停机）——触发时抛 <see cref="OperationCanceledException"/>，不产出失败回执。</param>
    Task<Tcp9100SendResult> SendAsync(
        string host,
        int port,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// TCP 9100 发送器（设计 §3.1 <c>Delivery/Tcp9100Sender.cs</c>）：连接 → 分块写 → 关闭。
/// <para>
/// <b>超时</b>（写死默认值，测试可注入更短值）：连接 3s / 单块 5s / 整单 30s。
/// 超时归一：连接超时或连不上 → <c>PRINTER_OFFLINE</c>；单块或整单写入超时 → <c>WRITE_TIMEOUT</c>；
/// 其它 socket/IO 异常 → <c>IO_ERROR</c>。外部取消（宿主停机）原样抛出，由调用方按「未回执」处理。
/// </para>
/// <para>
/// <b>离线</b>：只连门店 LAN 内的打印机，不经外网/云。
/// </para>
/// </summary>
public sealed class Tcp9100Sender : IPrintPayloadSender
{
    /// <summary>错误码：打印机离线（连接失败 / 连接超时）。</summary>
    public const string ErrorPrinterOffline = "PRINTER_OFFLINE";

    /// <summary>错误码：写入超时（单块 / 整单）。</summary>
    public const string ErrorWriteTimeout = "WRITE_TIMEOUT";

    /// <summary>错误码：IO 错误。</summary>
    public const string ErrorIo = "IO_ERROR";

    /// <summary>错误码：未知错误（兜底）。</summary>
    public const string ErrorUnknown = "UNKNOWN";

    private readonly Tcp9100Options _options;

    /// <summary>构造发送器。</summary>
    /// <param name="options">超时与分块参数（缺省：连接 3s / 单块 5s / 整单 30s / 4096 字节一块）。</param>
    public Tcp9100Sender(Tcp9100Options? options = null)
    {
        _options = options ?? new Tcp9100Options();
        if (_options.ChunkBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), _options.ChunkBytes, "ChunkBytes 必须为正数。");
    }

    /// <inheritdoc />
    public async Task<Tcp9100SendResult> SendAsync(
        string host,
        int port,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        var startedAt = Stopwatch.GetTimestamp();
        if (string.IsNullOrWhiteSpace(host))
            return Fail(ErrorPrinterOffline, "打印机主机为空。", startedAt, 0, 0);

        var sent = 0;
        var chunks = 0;

        using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        totalCts.CancelAfter(_options.TotalTimeout);

        using var client = new TcpClient();
        if (_options.SendBufferSize > 0)
            client.SendBufferSize = _options.SendBufferSize;

        // ① 连接（3s）
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(totalCts.Token);
            connectCts.CancelAfter(_options.ConnectTimeout);
            await client.ConnectAsync(host, port, connectCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Fail(ErrorPrinterOffline, $"连接打印机 {host}:{port} 超时。", startedAt, sent, chunks);
        }
        catch (SocketException exception)
        {
            return Fail(ErrorPrinterOffline, $"连接打印机 {host}:{port} 失败：{exception.Message}", startedAt, sent, chunks);
        }
        catch (ArgumentException exception)
        {
            return Fail(ErrorPrinterOffline, $"打印机地址非法 {host}:{port}：{exception.Message}", startedAt, sent, chunks);
        }

        // ② 分块写（单块 5s / 整单 30s）
        try
        {
            await using var stream = client.GetStream();
            while (sent < payload.Length)
            {
                var count = Math.Min(_options.ChunkBytes, payload.Length - sent);
                using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(totalCts.Token);
                chunkCts.CancelAfter(_options.ChunkTimeout);
                await stream.WriteAsync(payload.Slice(sent, count), chunkCts.Token).ConfigureAwait(false);
                sent += count;
                chunks++;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Fail(ErrorWriteTimeout, $"写入打印机 {host}:{port} 超时（已写 {sent}/{payload.Length} 字节）。", startedAt, sent, chunks);
        }
        catch (IOException exception)
        {
            return Fail(ErrorIo, $"写入打印机 {host}:{port} 失败：{exception.Message}", startedAt, sent, chunks);
        }
        catch (SocketException exception)
        {
            return Fail(ErrorIo, $"写入打印机 {host}:{port} 失败：{exception.Message}", startedAt, sent, chunks);
        }
        catch (Exception exception)
        {
            return Fail(ErrorUnknown, $"发送异常：{exception.Message}", startedAt, sent, chunks);
        }

        return new Tcp9100SendResult(true, null, null, ElapsedMs(startedAt), sent, chunks);
    }

    private static Tcp9100SendResult Fail(string errorCode, string message, long startedAt, int sent, int chunks)
        => new(false, errorCode, message, ElapsedMs(startedAt), sent, chunks);

    private static int ElapsedMs(long startedAt)
    {
        var elapsed = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
        return (int)Math.Clamp(elapsed, 0, int.MaxValue);
    }
}
