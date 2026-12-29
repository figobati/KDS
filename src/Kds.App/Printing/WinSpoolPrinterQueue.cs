namespace Kds.App.Printing;

using System.Diagnostics;
using System.Runtime.InteropServices;
using Kds.App.Core;

/// <summary>
/// 负载分块纯函数（设计 §4.5.2 步骤 3 / §8.2 T12）：按 <c>SuggestedChunkBytes</c> 顺序切块，最后一块为余数。
/// </summary>
public static class WinSpoolChunking
{
    /// <summary>把 <paramref name="payload"/> 按 <paramref name="chunkBytes"/> 顺序切块（空载荷返回空列表）。</summary>
    public static IReadOnlyList<byte[]> Split(byte[] payload, int chunkBytes)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (chunkBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkBytes), chunkBytes, "chunkBytes 必须 > 0");
        }

        var chunks = new List<byte[]>((payload.Length + chunkBytes - 1) / chunkBytes);
        for (var offset = 0; offset < payload.Length; offset += chunkBytes)
        {
            var length = Math.Min(chunkBytes, payload.Length - offset);
            var chunk = new byte[length];
            Buffer.BlockCopy(payload, offset, chunk, 0, length);
            chunks.Add(chunk);
        }

        return chunks;
    }
}

#if WINDOWS
/// <summary>
/// 本地 Windows 打印队列 RAW 传输（设计 §4.5.2）：<c>winspool.drv</c> P/Invoke，零 NuGet、不改字节。
/// 唯一生产实现；真机验收留给卡6，单测只需 <see cref="WinSpoolChunking"/>。
/// </summary>
public sealed class WinSpoolPrinterQueue : IPrinterQueueTransport
{
    private const uint JobControlDelete = 5;
    private const int ErrorInsufficientBuffer = 122;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DocInfo1
    {
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pDocName;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pDatatype;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pOutputFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemTime
    {
        public ushort wYear;
        public ushort wMonth;
        public ushort wDayOfWeek;
        public ushort wDay;
        public ushort wHour;
        public ushort wMinute;
        public ushort wSecond;
        public ushort wMilliseconds;
    }

    /// <summary>JOB_INFO_1（Status 是第 7 个字段；布局简单，避免手抠 JOB_INFO_2 指针数组）。</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct JobInfo1
    {
        public uint JobId;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pPrinterName;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pMachineName;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pUserName;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pDocument;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pDatatype;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pStatus;

        public uint Status;
        public uint Priority;
        public uint Position;
        public uint TotalPages;
        public uint PagesPrinted;
        public SystemTime Submitted;
    }

    [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool OpenPrinter(string pPrinterName, out IntPtr phPrinter, IntPtr pDefault);

    [DllImport("winspool.drv", EntryPoint = "StartDocPrinterW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint StartDocPrinter(IntPtr hPrinter, uint level, ref DocInfo1 pDocInfo);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool StartPagePrinter(IntPtr hPrinter);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool WritePrinter(IntPtr hPrinter, [In] byte[] pBytes, uint count, out uint written);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool EndPagePrinter(IntPtr hPrinter);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool EndDocPrinter(IntPtr hPrinter);

    [DllImport("winspool.drv", EntryPoint = "GetJobW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetJob(IntPtr hPrinter, uint jobId, uint level, IntPtr pJob, uint cbBuf, out uint pcbNeeded);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool SetJob(IntPtr hPrinter, uint jobId, uint level, IntPtr pJob, uint command);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool ClosePrinter(IntPtr hPrinter);

    /// <inheritdoc />
    public async Task<PrintTransportResult> PrintAsync(PrintSubmitRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var sw = Stopwatch.StartNew();
        var queueName = (request.QueueName ?? string.Empty).Trim();
        if (queueName.Length == 0)
        {
            // 空队列名 = 缺打印机名：不调 Win32，直接按 PRINTER_OFFLINE 回执（设计 §4.5.2 步骤 1）
            return new PrintTransportResult(PrintJobOutcome.PrinterOffline, "PrinterName 为空，无法打开打印队列", sw.Elapsed);
        }

        var budget = request.Budget > TimeSpan.Zero ? request.Budget : TimeSpan.FromSeconds(15);
        var chunkBytes = request.ChunkBytes > 0 ? request.ChunkBytes : 1024;

        var hPrinter = IntPtr.Zero;
        uint spoolerJobId = 0;
        uint observedStatus = 0;
        try
        {
            // 1 OpenPrinter
            if (!OpenPrinter(queueName, out hPrinter, IntPtr.Zero))
            {
                var err = Marshal.GetLastWin32Error();
                return Win32Failure("OpenPrinter", err, queueName, sw);
            }

            // 2 StartDocPrinter(RAW, pDocName="Kds:{JobUid:N}")
            var doc = new DocInfo1 { pDocName = request.DocumentName, pDatatype = "RAW", pOutputFile = null };
            spoolerJobId = StartDocPrinter(hPrinter, 1, ref doc);
            if (spoolerJobId == 0)
            {
                var err = Marshal.GetLastWin32Error();
                return Win32Failure("StartDocPrinter", err, queueName, sw);
            }

            // 3 StartPagePrinter → WritePrinter 分块 → EndPagePrinter
            if (!StartPagePrinter(hPrinter))
            {
                var err = Marshal.GetLastWin32Error();
                return Win32Failure("StartPagePrinter", err, queueName, sw);
            }

            foreach (var chunk in WinSpoolChunking.Split(request.Payload, chunkBytes))
            {
                ct.ThrowIfCancellationRequested();
                var remaining = budget - sw.Elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    return CancelForTimeout(hPrinter, spoolerJobId, observedStatus, budget, sw);
                }

                var write = await WriteChunkWithBudgetAsync(hPrinter, chunk, remaining, ct).ConfigureAwait(false);
                if (write.TimedOut)
                {
                    return CancelForTimeout(hPrinter, spoolerJobId, observedStatus, budget, sw);
                }

                if (!write.Ok)
                {
                    return Win32Failure("WritePrinter", write.Error, queueName, sw);
                }

                if (write.Written != chunk.Length)
                {
                    return new PrintTransportResult(
                        PrintJobOutcome.IoError,
                        $"WritePrinter 短写: {write.Written}/{chunk.Length}",
                        sw.Elapsed);
                }
            }

            if (!EndPagePrinter(hPrinter))
            {
                var err = Marshal.GetLastWin32Error();
                return Win32Failure("EndPagePrinter", err, queueName, sw);
            }

            // 4 EndDocPrinter（提交 spooler）
            if (!EndDocPrinter(hPrinter))
            {
                var err = Marshal.GetLastWin32Error();
                return Win32Failure("EndDocPrinter", err, queueName, sw);
            }

            // 5 等完成：每 250ms GetJob(JOB_INFO_1) 读 Status
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var (gone, status, error) = QueryJobStatus(hPrinter, spoolerJobId);
                if (error != 0)
                {
                    return Win32Failure("GetJob", error, queueName, sw);
                }

                if (gone)
                {
                    PrintErrorMapper.TryMapJobStatus((PrintJobStatusFlags)observedStatus, jobGone: true, out var goneOutcome);
                    if (goneOutcome == PrintJobOutcome.Success)
                    {
                        return new PrintTransportResult(PrintJobOutcome.Success, null, sw.Elapsed);
                    }

                    return new PrintTransportResult(
                        goneOutcome,
                        $"{PrintErrorMapper.DescribeJobStatus(observedStatus)}; waited {sw.ElapsedMilliseconds}ms",
                        sw.Elapsed);
                }

                observedStatus = status;
                if (PrintErrorMapper.TryMapJobStatus((PrintJobStatusFlags)status, jobGone: false, out var mapped))
                {
                    if (mapped == PrintJobOutcome.Success)
                    {
                        return new PrintTransportResult(PrintJobOutcome.Success, null, sw.Elapsed);
                    }

                    return new PrintTransportResult(
                        mapped,
                        $"{PrintErrorMapper.DescribeJobStatus(status)}; waited {sw.ElapsedMilliseconds}ms",
                        sw.Elapsed);
                }

                var remaining = budget - sw.Elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    return CancelForTimeout(hPrinter, spoolerJobId, observedStatus, budget, sw);
                }

                await Task.Delay(remaining < PollInterval ? remaining : PollInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 应用退出：取消等待、不伪造失败（作业留给租约到期回收，设计 §4.2 停止语义）
            throw;
        }
        catch (OperationCanceledException)
        {
            return CancelForTimeout(hPrinter, spoolerJobId, observedStatus, budget, sw);
        }
        catch (Exception ex)
        {
            return new PrintTransportResult(PrintJobOutcome.Unknown, $"{ex.GetType().Name}: {ex.Message}", sw.Elapsed);
        }
        finally
        {
            if (hPrinter != IntPtr.Zero)
            {
                ClosePrinter(hPrinter);
            }
        }
    }

    private static PrintTransportResult Win32Failure(string api, int error, string queueName, Stopwatch sw)
    {
        // 1801 队列不存在 → PRINTER_OFFLINE；其余（权限/spooler 不可用/写失败）→ IO_ERROR
        var outcome = PrintErrorMapper.MapWin32Error(error);
        var name = PrintErrorMapper.Win32ErrorName(error);
        return new PrintTransportResult(outcome, $"{api}({name}({error})): 队列 \"{queueName}\" 失败", sw.Elapsed);
    }

    private static PrintTransportResult CancelForTimeout(
        IntPtr hPrinter,
        uint spoolerJobId,
        uint observedStatus,
        TimeSpan budget,
        Stopwatch sw)
    {
        if (hPrinter != IntPtr.Zero && spoolerJobId != 0 && !SetJob(hPrinter, spoolerJobId, 0, IntPtr.Zero, JobControlDelete))
        {
            // 取消失败不阻断回执（设计 §4.5.2 步骤 6）
            ShellLog.Warn($"SetJob 取消失败 job={spoolerJobId} win32={Marshal.GetLastWin32Error()}");
        }

        var detail = $"{PrintErrorMapper.DescribeJobStatus(observedStatus)}; waited {sw.ElapsedMilliseconds}ms (budget {budget.TotalMilliseconds:F0}ms)";
        return new PrintTransportResult(PrintJobOutcome.WriteTimeout, detail, sw.Elapsed);
    }

    private static async Task<WriteOutcome> WriteChunkWithBudgetAsync(
        IntPtr hPrinter,
        byte[] chunk,
        TimeSpan timeout,
        CancellationToken ct)
    {
        // 阻塞的 WritePrinter 用 Task.Run 包起来：预算到点只让本机停止等待，spooler 侧作业由 CancelForTimeout 兜底
        var writeTask = Task.Run(
            () =>
            {
                var ok = WritePrinter(hPrinter, chunk, (uint)chunk.Length, out var written);
                var error = ok ? 0 : Marshal.GetLastWin32Error();
                return (Ok: ok, Written: (int)written, Error: error);
            },
            CancellationToken.None);
        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delayTask = Task.Delay(timeout, delayCts.Token);
        var completed = await Task.WhenAny(writeTask, delayTask).ConfigureAwait(false);
        if (completed == writeTask)
        {
            delayCts.Cancel();
            var result = await writeTask.ConfigureAwait(false);
            return new WriteOutcome(result.Ok, result.Written, result.Error, TimedOut: false);
        }

        ct.ThrowIfCancellationRequested();
        return new WriteOutcome(false, 0, 0, TimedOut: true);
    }

    private static (bool Gone, uint Status, int Error) QueryJobStatus(IntPtr hPrinter, uint jobId)
    {
        var size = Marshal.SizeOf<JobInfo1>() + 1024;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (GetJob(hPrinter, jobId, 1, buffer, (uint)size, out var needed))
                {
                    var info = Marshal.PtrToStructure<JobInfo1>(buffer);
                    return (false, info.Status, 0);
                }

                var error = Marshal.GetLastWin32Error();
                if (error == PrintErrorMapper.ErrorInvalidParameter)
                {
                    // GetJob 返回 ERROR_INVALID_PARAMETER：作业已离开队列（打印完成后系统默认删除）
                    return (true, 0, 0);
                }

                if (error == ErrorInsufficientBuffer && needed > size && attempt == 0)
                {
                    Marshal.FreeHGlobal(buffer);
                    size = (int)needed;
                    buffer = Marshal.AllocHGlobal(size);
                    continue;
                }

                return (false, 0, error);
            }

            return (false, 0, PrintErrorMapper.ErrorInvalidParameter);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private readonly record struct WriteOutcome(bool Ok, int Written, int Error, bool TimedOut);
}
#endif
