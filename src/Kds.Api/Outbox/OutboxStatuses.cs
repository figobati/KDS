namespace Kds.Api.Outbox;

/// <summary>
/// <c>OutboxMessage.Status</c> 的取值（PRD 07 §9.14 四状态，**只增不改**：线上取值固定，禁止改名）。
/// </summary>
public static class OutboxStatuses
{
    /// <summary>待发送 / 等待重试之外的新建态。</summary>
    public const string Pending = "Pending";

    /// <summary>已成功送达（保留 7 天后由定时任务物理删除，§9.14.1）。</summary>
    public const string Sent = "Sent";

    /// <summary>一次失败、已排下次重试（随 <c>NextRetryAt</c> 指数退避推进）。</summary>
    public const string Failed = "Failed";

    /// <summary>重试超限，需人工处置（§9.14.1 死信闭环）。</summary>
    public const string DeadLetter = "DeadLetter";
}
