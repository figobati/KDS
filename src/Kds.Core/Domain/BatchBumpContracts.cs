namespace Kds.Core.Domain;

using Kds.Core.Domain.Enums;

/// <summary>划单范围（设计 §5.4）：整卡 / 选中若干行。</summary>
public enum BumpScope
{
    /// <summary>整卡：由服务端展开该卡该工序全部 <c>RemainingQty &gt; 0</c> 的行（不受分页影响）。</summary>
    Card = 0,

    /// <summary>选中：只划命令里列出的行。</summary>
    Selection = 1,
}

/// <summary>批量划单的一条明细（设计 §5.4）。</summary>
/// <param name="DetailId">明细行标识。</param>
/// <param name="Qty">本次份数；整卡范围由服务端展开时填成该行 <c>RemainingQty</c>。</param>
/// <param name="ExpectedVersion">该行的乐观锁版本。</param>
public readonly record struct BatchItem(Guid DetailId, decimal Qty, int ExpectedVersion);

/// <summary>批量划单命令（设计 §5.4，08 §10.5.4）。</summary>
/// <param name="Scope">范围。</param>
/// <param name="CardKey">卡键；<see cref="BumpScope.Card"/> 必填（业务键 <c>(OrderId, TableId)</c>，D10）。</param>
/// <param name="Items">选中行；<see cref="BumpScope.Selection"/> 必填。</param>
/// <param name="Stage">请求工序；二态模式为 <see langword="null"/>。</param>
/// <param name="TerminalId">发起终端。</param>
/// <param name="OperatorName">操作员。</param>
/// <param name="ClientEventId">整批幂等键（也是 <see cref="BatchBumpResult.BatchUid"/> 的来源）。</param>
/// <param name="OccurredAt">命令发生时刻。</param>
public sealed record BatchBumpCommand(
    BumpScope Scope,
    string? CardKey,
    IReadOnlyList<BatchItem> Items,
    Stage? Stage,
    Guid TerminalId,
    string? OperatorName,
    Guid ClientEventId,
    DateTimeOffset OccurredAt);

/// <summary>批量划单判定的一行输入：条目 + 行快照 + 该行上下文（设计 §5.4 + §5.1）。</summary>
/// <param name="Item">条目（份数 / 版本）。</param>
/// <param name="Line">行快照。</param>
/// <param name="Context">划单上下文。</param>
public readonly record struct BatchLine(BatchItem Item, LineSnapshot Line, BumpContext Context);

/// <summary>批量划单的单行结果（设计 §5.4）。</summary>
/// <param name="DetailId">明细行标识。</param>
/// <param name="Qty">本次份数。</param>
/// <param name="Success">该行是否成功（幂等命中不算成功写入）。</param>
/// <param name="ErrorCode">失败错误码；成功为 <see langword="null"/>。</param>
/// <param name="ErrorMessage">机器可读补充原因。</param>
/// <param name="Warnings">
/// 该行的运行期告警 / 降级码（设计 stage-no-station-degradation §4.4）：空数组 = 正常；
/// 降级不算失败（<see cref="Success"/> 仍为 <see langword="true"/>、<see cref="ErrorCode"/> 仍为 <see langword="null"/>）。
/// </param>
public readonly record struct BatchItemResult(
    Guid DetailId,
    decimal Qty,
    bool Success,
    ErrorCode? ErrorCode,
    string? ErrorMessage,
    string[] Warnings);

/// <summary>
/// 批量划单结果（设计 §5.4）。
/// </summary>
/// <remarks>
/// 设计签名只有 <c>BatchUid</c> + <c>Results</c>，无批次级错误码落点；
/// 「全部无可划行 → <c>NOTHING_TO_BUMP</c>（静默刷新）」需要一个出口，故补
/// <see cref="ErrorCode"/>（批次级；混合成败时为 <see langword="null"/>，逐行码在 <see cref="Results"/> 里）。
/// </remarks>
public sealed record BatchBumpResult
{
    /// <summary>批次号（幂等键同源，重复投递同一批次号）。</summary>
    public required Guid BatchUid { get; init; }

    /// <summary>逐行结果（顺序 = 入参 <see cref="BatchLine"/> 顺序）。</summary>
    public IReadOnlyList<BatchItemResult> Results { get; init; } = [];

    /// <summary>批次级错误码；<see langword="null"/> = 至少一行成功或混合成败。</summary>
    public ErrorCode? ErrorCode { get; init; }
}
