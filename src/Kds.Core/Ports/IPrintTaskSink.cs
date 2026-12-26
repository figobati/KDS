namespace Kds.Core.Ports;

/// <summary>
/// 打印任务入队端口（设计 §9.1 / §D10）：在划单写事务内被调用，<b>只做内存路由 + 一次批量读 + INSERT</b>，
/// 零渲染、零网络（渲染与发送在队列执行卡）。
/// <para>
/// 实现见 <c>Kds.Infrastructure.Printing.PrintTaskSink</c>：与调用方共用同一个 <c>KdsDbContext</c>，
/// 因而落在同一个写事务里；幂等由 <c>UX_PrintJob_Idempotency (IdempotencyKey, PrintIndex)</c>
/// 唯一索引兜底（重复 INSERT 命中冲突 → 静默跳过）。
/// </para>
/// </summary>
public interface IPrintTaskSink
{
    /// <summary>把本批提示落成 <c>PrintJob</c> 行（幂等）。</summary>
    /// <param name="hints">本批打印提示（顺序敏感：同一聚合键按首条 hint 的规则路由）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task EnqueueAsync(IReadOnlyList<PrintTaskHint> hints, CancellationToken cancellationToken = default);
}
