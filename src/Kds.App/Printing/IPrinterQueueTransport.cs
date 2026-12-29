namespace Kds.App.Printing;

/// <summary>打印作业结果分类（设计 §4.9，映射到 E3 白名单 ErrorCode）。</summary>
public enum PrintJobOutcome
{
    /// <summary>出纸成功。</summary>
    Success,

    /// <summary>打印机离线 / 队列不存在。</summary>
    PrinterOffline,

    /// <summary>缺纸。</summary>
    PaperOut,

    /// <summary>开盖 / 卡纸（保留枚举，V1 不主动产出）。</summary>
    CoverOpen,

    /// <summary>打印机忙。</summary>
    Busy,

    /// <summary>写队列 / 等待完成超出预算。</summary>
    WriteTimeout,

    /// <summary>本地 I/O 错误（权限 / spooler 不可用 / 写失败）。</summary>
    IoError,

    /// <summary>未知错误。</summary>
    Unknown,
}

/// <summary>提交到本地打印队列的请求（设计 §4.9）。</summary>
public sealed record PrintSubmitRequest(string QueueName, string DocumentName, byte[] Payload, int ChunkBytes, TimeSpan Budget);

/// <summary>本地打印队列执行结果（不抛异常，失败以 Outcome + Detail 表达）。</summary>
public sealed record PrintTransportResult(PrintJobOutcome Outcome, string? Detail, TimeSpan Elapsed);

/// <summary>
/// 本地打印队列端口抽象（生产 = <see cref="WinSpoolPrinterQueue"/>，测试 = Fake）。
/// </summary>
public interface IPrinterQueueTransport
{
    /// <summary>
    /// 提交并等待完成（内部完成分块写 + 等 spooler 作业结束 + 预算超时取消）。
    /// 不抛异常：失败一律 return outcome + detail。应用退出（<paramref name="ct"/> 取消）时抛 <see cref="OperationCanceledException"/>。
    /// </summary>
    Task<PrintTransportResult> PrintAsync(PrintSubmitRequest request, CancellationToken ct);
}
