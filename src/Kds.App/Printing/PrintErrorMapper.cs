namespace Kds.App.Printing;

/// <summary>winspool.h 的 <c>JOB_STATUS_*</c> 位（只需执行器判定的这些，值按 Win32 定义）。</summary>
[Flags]
public enum PrintJobStatusFlags : uint
{
    None = 0,
    Paused = 0x00000001,
    Error = 0x00000002,
    Deleting = 0x00000004,
    Spooling = 0x00000008,
    Printing = 0x00000010,
    Offline = 0x00000020,
    PaperOut = 0x00000040,
    Printed = 0x00000080,
    Deleted = 0x00000100,
    BlockedDevQ = 0x00000200,
    UserIntervention = 0x00000400,
    Restart = 0x00000800,
    Complete = 0x00001000,
}

/// <summary>
/// 纯函数映射：Win32 错误码 / JobStatus 位 → <c>PrintJob.ErrorCode</c> 白名单（设计 §4.6 / §8.2 T5）。
/// </summary>
public static class PrintErrorMapper
{
    public const int ErrorAccessDenied = 5;
    public const int ErrorInsufficientBuffer = 122;
    public const int ErrorInvalidParameter = 87;
    public const int RpcServerUnavailable = 1722;
    public const int ErrorInvalidPrinterName = 1801;

    /// <summary>E3 白名单（任务级 ErrorCode；不新增）。</summary>
    public static bool IsErrorCodeWhitelisted(string? errorCode) =>
        errorCode is "PRINTER_OFFLINE" or "PAPER_OUT" or "COVER_OPEN" or "BUSY" or "WRITE_TIMEOUT" or "IO_ERROR" or "UNKNOWN";

    /// <summary>Win32 错误码 → 结局（1801 队列不存在 → PRINTER_OFFLINE；其余本地调用失败 → IO_ERROR）。</summary>
    public static PrintJobOutcome MapWin32Error(int errorCode) => errorCode switch
    {
        ErrorInvalidPrinterName => PrintJobOutcome.PrinterOffline,
        _ => PrintJobOutcome.IoError,
    };

    /// <summary>
    /// 判定作业状态位（按优先级：缺纸 → 离线 → 错误/阻塞/用户干预 → 已打印 → 作业消失且无错误位 = 成功）。
    /// 返回 <see langword="false"/> 表示作业仍在队列中、无终态（继续等）。
    /// </summary>
    public static bool TryMapJobStatus(PrintJobStatusFlags status, bool jobGone, out PrintJobOutcome outcome)
    {
        if ((status & PrintJobStatusFlags.PaperOut) != 0)
        {
            outcome = PrintJobOutcome.PaperOut;
            return true;
        }

        if ((status & PrintJobStatusFlags.Offline) != 0)
        {
            outcome = PrintJobOutcome.PrinterOffline;
            return true;
        }

        if ((status & (PrintJobStatusFlags.Error | PrintJobStatusFlags.BlockedDevQ | PrintJobStatusFlags.UserIntervention)) != 0)
        {
            outcome = PrintJobOutcome.IoError;
            return true;
        }

        if ((status & PrintJobStatusFlags.Printed) != 0)
        {
            outcome = PrintJobOutcome.Success;
            return true;
        }

        if (jobGone)
        {
            // Windows 打印完成后默认删除作业：作业消失且此前未观察到任何错误位 → 成功
            outcome = PrintJobOutcome.Success;
            return true;
        }

        outcome = PrintJobOutcome.Unknown;
        return false;
    }

    /// <summary>状态位 → 结局；仍无终态时返回 <see cref="PrintJobOutcome.Unknown"/>。</summary>
    public static PrintJobOutcome MapJobStatus(PrintJobStatusFlags status, bool jobGone) =>
        TryMapJobStatus(status, jobGone, out var outcome) ? outcome : PrintJobOutcome.Unknown;

    /// <summary>结局 → E3 白名单 ErrorCode（Success → null；未知 → UNKNOWN）。</summary>
    public static string? ToErrorCode(PrintJobOutcome outcome) => outcome switch
    {
        PrintJobOutcome.Success => null,
        PrintJobOutcome.PrinterOffline => "PRINTER_OFFLINE",
        PrintJobOutcome.PaperOut => "PAPER_OUT",
        PrintJobOutcome.CoverOpen => "COVER_OPEN",
        PrintJobOutcome.Busy => "BUSY",
        PrintJobOutcome.WriteTimeout => "WRITE_TIMEOUT",
        PrintJobOutcome.IoError => "IO_ERROR",
        _ => "UNKNOWN",
    };

    /// <summary>Win32 错误码名（写进 Detail / ErrorMessage，便于现场定位）。</summary>
    public static string Win32ErrorName(int errorCode) => errorCode switch
    {
        ErrorAccessDenied => "ERROR_ACCESS_DENIED",
        ErrorInvalidParameter => "ERROR_INVALID_PARAMETER",
        ErrorInsufficientBuffer => "ERROR_INSUFFICIENT_BUFFER",
        RpcServerUnavailable => "RPC_S_SERVER_UNAVAILABLE",
        ErrorInvalidPrinterName => "ERROR_INVALID_PRINTER_NAME",
        _ => $"Win32Error({errorCode})",
    };

    /// <summary>状态位名（多个位用 | 连接；无位 → JOB_STATUS_NONE）。</summary>
    public static string DescribeJobStatus(uint status)
    {
        if (status == 0)
        {
            return "JOB_STATUS_NONE";
        }

        var flags = (PrintJobStatusFlags)status;
        var names = new List<string>();
        AddIf(flags, PrintJobStatusFlags.Paused, "JOB_STATUS_PAUSED", names);
        AddIf(flags, PrintJobStatusFlags.Error, "JOB_STATUS_ERROR", names);
        AddIf(flags, PrintJobStatusFlags.Deleting, "JOB_STATUS_DELETING", names);
        AddIf(flags, PrintJobStatusFlags.Spooling, "JOB_STATUS_SPOOLING", names);
        AddIf(flags, PrintJobStatusFlags.Printing, "JOB_STATUS_PRINTING", names);
        AddIf(flags, PrintJobStatusFlags.Offline, "JOB_STATUS_OFFLINE", names);
        AddIf(flags, PrintJobStatusFlags.PaperOut, "JOB_STATUS_PAPEROUT", names);
        AddIf(flags, PrintJobStatusFlags.Printed, "JOB_STATUS_PRINTED", names);
        AddIf(flags, PrintJobStatusFlags.Deleted, "JOB_STATUS_DELETED", names);
        AddIf(flags, PrintJobStatusFlags.BlockedDevQ, "JOB_STATUS_BLOCKED_DEVQ", names);
        AddIf(flags, PrintJobStatusFlags.UserIntervention, "JOB_STATUS_USER_INTERVENTION", names);
        AddIf(flags, PrintJobStatusFlags.Restart, "JOB_STATUS_RESTART", names);
        AddIf(flags, PrintJobStatusFlags.Complete, "JOB_STATUS_COMPLETE", names);
        return names.Count == 0 ? $"JOB_STATUS(0x{status:X})" : string.Join('|', names);
    }

    private static void AddIf(PrintJobStatusFlags flags, PrintJobStatusFlags flag, string name, List<string> names)
    {
        if ((flags & flag) != 0)
        {
            names.Add(name);
        }
    }
}
