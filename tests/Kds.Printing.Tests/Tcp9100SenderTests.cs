namespace Kds.Printing.Tests;

using System.Net;
using System.Net.Sockets;
using Kds.Printing.Delivery;
using Xunit;

/// <summary>
/// <see cref="Tcp9100Sender"/> 单测（真 loopback TCP；设计 §3.1：连接 3s / 单块 5s / 整单 30s、分块写）。
/// 本地回环，不经外网。
/// </summary>
public sealed class Tcp9100SenderTests
{
    private static (TcpListener Listener, int Port) StartListener()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return (listener, port);
    }

    private static byte[] Payload(int length)
    {
        var payload = new byte[length];
        for (var i = 0; i < payload.Length; i++)
            payload[i] = (byte)((i * 31) % 251);
        return payload;
    }

    [Fact]
    public void Default_options_match_design_timeouts()
    {
        var options = new Tcp9100Options();
        Assert.Equal(TimeSpan.FromSeconds(3), options.ConnectTimeout);
        Assert.Equal(TimeSpan.FromSeconds(5), options.ChunkTimeout);
        Assert.Equal(TimeSpan.FromSeconds(30), options.TotalTimeout);
        Assert.Equal(4096, options.ChunkBytes);
    }

    [Fact]
    public async Task Send_writes_payload_in_chunks_and_reports_success()
    {
        var payload = Payload(10_000);   // > 4096 → 3 块
        var (listener, port) = StartListener();
        try
        {
            var acceptTask = listener.AcceptTcpClientAsync();
            var sender = new Tcp9100Sender();
            var sendTask = sender.SendAsync("127.0.0.1", port, payload);

            using var server = await acceptTask;
            await using var stream = server.GetStream();
            var received = new byte[payload.Length];
            var read = 0;
            while (read < received.Length)
            {
                var count = await stream.ReadAsync(received.AsMemory(read));
                if (count == 0)
                    break;
                read += count;
            }

            var result = await sendTask;
            Assert.True(result.Success);
            Assert.Null(result.ErrorCode);
            Assert.Null(result.ErrorMessage);
            Assert.Equal(payload.Length, read);
            Assert.Equal(payload, received);
            Assert.Equal(payload.Length, result.BytesSent);
            Assert.Equal(3, result.ChunksWritten);
            Assert.True(result.ElapsedMs >= 0);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task Connection_refused_reports_printer_offline()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var sender = new Tcp9100Sender();
        var result = await sender.SendAsync("127.0.0.1", port, Payload(128));

        Assert.False(result.Success);
        Assert.Equal(Tcp9100Sender.ErrorPrinterOffline, result.ErrorCode);
        Assert.Equal(0, result.BytesSent);
        Assert.Equal(0, result.ChunksWritten);
        Assert.NotNull(result.ErrorMessage);
    }

    [Fact]
    public async Task Empty_host_reports_printer_offline()
    {
        var sender = new Tcp9100Sender();
        var result = await sender.SendAsync("  ", 9100, Payload(10));

        Assert.False(result.Success);
        Assert.Equal(Tcp9100Sender.ErrorPrinterOffline, result.ErrorCode);
    }

    [Fact]
    public async Task Chunk_write_timeout_reports_write_timeout()
    {
        var (listener, port) = StartListener();
        TcpClient? server = null;
        try
        {
            var acceptTask = listener.AcceptTcpClientAsync();
            var sender = new Tcp9100Sender(new Tcp9100Options
            {
                ChunkBytes = 4096,
                ConnectTimeout = TimeSpan.FromSeconds(3),
                ChunkTimeout = TimeSpan.FromMilliseconds(200),
                TotalTimeout = TimeSpan.FromSeconds(20),
                SendBufferSize = 1024,
            });

            var sendTask = sender.SendAsync("127.0.0.1", port, Payload(4 * 1024 * 1024));
            server = await acceptTask;   // 连上但永不读取 → 写阻塞 → 单块超时

            var result = await sendTask;
            Assert.False(result.Success);
            Assert.Equal(Tcp9100Sender.ErrorWriteTimeout, result.ErrorCode);
            Assert.True(result.BytesSent < 4 * 1024 * 1024);
        }
        finally
        {
            server?.Dispose();
            listener.Stop();
        }
    }

    [Fact]
    public async Task Total_timeout_reports_write_timeout_even_with_long_chunk_timeout()
    {
        var (listener, port) = StartListener();
        TcpClient? server = null;
        try
        {
            var acceptTask = listener.AcceptTcpClientAsync();
            var sender = new Tcp9100Sender(new Tcp9100Options
            {
                ChunkBytes = 4096,
                ConnectTimeout = TimeSpan.FromSeconds(3),
                ChunkTimeout = TimeSpan.FromSeconds(10),
                TotalTimeout = TimeSpan.FromMilliseconds(250),
                SendBufferSize = 1024,
            });

            var sendTask = sender.SendAsync("127.0.0.1", port, Payload(4 * 1024 * 1024));
            server = await acceptTask;

            var result = await sendTask;
            Assert.False(result.Success);
            Assert.Equal(Tcp9100Sender.ErrorWriteTimeout, result.ErrorCode);
        }
        finally
        {
            server?.Dispose();
            listener.Stop();
        }
    }

    [Fact]
    public async Task External_cancellation_propagates_without_failure_result()
    {
        var (listener, port) = StartListener();
        TcpClient? server = null;
        try
        {
            var acceptTask = listener.AcceptTcpClientAsync();
            var sender = new Tcp9100Sender(new Tcp9100Options
            {
                ChunkBytes = 4096,
                ConnectTimeout = TimeSpan.FromSeconds(3),
                ChunkTimeout = TimeSpan.FromSeconds(10),
                TotalTimeout = TimeSpan.FromSeconds(30),
                SendBufferSize = 1024,
            });

            using var cts = new CancellationTokenSource();
            var sendTask = sender.SendAsync("127.0.0.1", port, Payload(4 * 1024 * 1024), cts.Token);
            server = await acceptTask;
            await Task.Delay(100);
            await cts.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sendTask);
        }
        finally
        {
            server?.Dispose();
            listener.Stop();
        }
    }
}
