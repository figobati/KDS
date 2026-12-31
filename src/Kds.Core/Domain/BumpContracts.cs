namespace Kds.Core.Domain;

using Kds.Core.Domain.Enums;
using Kds.Core.Reference;

/// <summary>
/// 划单命令（设计 §5.1）：一次「本行本工序划了 N 份」。
/// </summary>
/// <param name="DetailId">明细行标识（一行 = 一个 POS <c>LineNo</c>，D13）。</param>
/// <param name="Stage">请求工序；二态模式必须为 <see langword="null"/>（§7 待裁决 3）。</param>
/// <param name="Qty">本次份数；调用方未给时由服务端先补成 <c>RemainingQty</c> 再进本策略。</param>
/// <param name="ExpectedVersion">屏上看到的行版本（乐观锁）。</param>
/// <param name="TerminalId">发起划单的终端。</param>
/// <param name="OperatorName">操作员显示名（撤销归属判定用）。</param>
/// <param name="ClientEventId">幂等键（与 <c>OperationLog.ClientEventId</c> 唯一索引一一对应）。</param>
/// <param name="OccurredAt">命令发生时刻（Core 不读时钟）。</param>
public readonly record struct BumpCommand(
    Guid DetailId,
    Stage? Stage,
    decimal Qty,
    int ExpectedVersion,
    Guid TerminalId,
    string? OperatorName,
    Guid ClientEventId,
    DateTimeOffset OccurredAt);

/// <summary>
/// 划单判定上下文（设计 §5.1）：全部来自内存快照，热路径 0 查库（铁律 E2）。
/// </summary>
/// <remarks>
/// <para>
/// 与设计 §5.1 的 positional <c>record struct</c> 相比，这里用带 <c>init</c> 属性的 <c>record</c>：
/// 入参 9 项以上，位置式构造在调用点完全不可读，且后续补字段会打断所有调用方。
/// </para>
/// <para>
/// 两处**补充入参**（设计签名缺失，不加则判定不可实现，已在卡上登记）：
/// ① <see cref="SaleMode"/>——§5.2 第 9 步要判「称重菜不可分份」，但 <see cref="LineSnapshot"/> 没有售卖方式列；
/// ② <see cref="OrderCreateTime"/>——§5.2 的 <c>ProducedSeconds = ProducedAt - (LastFireAt ?? OrderCreateTime)</c> 需要它。
/// </para>
/// </remarks>
public sealed record BumpContext
{
    /// <summary>终端可划单（<c>TerminalConfig.EnableOperate</c>）；§5.2 第 1 步。</summary>
    public required bool EnableOperate { get; init; }

    /// <summary>是否开启三态流转（<c>EnableWorkflowState</c>）；关闭即二态模式（D4）。</summary>
    public bool EnableWorkflowState { get; init; } = true;

    /// <summary>流转模式配置值（V1 只跑自动，兜底见 <see cref="FlowModeRules"/>）。</summary>
    public FlowMode FlowMode { get; init; } = FlowMode.Auto;

    /// <summary>本屏有效可见工序集合（§5.2 第 3 步）。</summary>
    public EffectiveStageSet VisibleStages { get; init; } = EffectiveStageSet.Full;

    /// <summary>下单快照的工序序列（推进目标只认快照，不认当前配置）。</summary>
    public StagePathSnapshot Path { get; init; } = StagePathSnapshot.Default;

    /// <summary>该行档口反选命中的档口集合（推进时判「有没有屏承接」）。</summary>
    public IReadOnlySet<Guid> MatchedStationIds { get; init; } = new HashSet<Guid>();

    /// <summary>档口承接探针（内存拓扑）。</summary>
    public required Kds.Core.Ports.IServedStageProbe Served { get; init; }

    /// <summary>售卖方式：<see cref="SaleMode.ByWeight"/> 时不允许分份划单。</summary>
    public SaleMode SaleMode { get; init; } = SaleMode.ByPiece;

    /// <summary>订单创建时刻（<c>LastFireAt</c> 为空时作起算点）。</summary>
    public DateTimeOffset? OrderCreateTime { get; init; }

    /// <summary>当前时刻（Core 零 IO，一律由调用方传入）。</summary>
    public required DateTimeOffset Now { get; init; }

    /// <summary>已处理过的幂等键（命中即 <see cref="ErrorCode.DuplicateEvent"/>）；<see langword="null"/> = 不去重。</summary>
    public IReadOnlySet<Guid>? ProcessedClientEventIds { get; init; }
}

/// <summary>
/// 划单「要写什么」的一次说清（设计 §5.2 表 / §5.6 七步写路径的第 ②–⑤ 步输入）。
/// </summary>
/// <remarks>
/// 纯数据，不含仓储/回执对象；<c>OutboundReceipt</c> / <c>ScreenEvent</c> / <c>PrintTaskHint</c> 的组装
/// 在 Workflow 层按本计划逐字段映射，Core 不引用那些 DTO。
/// </remarks>
public sealed record LineTransitionPlan
{
    /// <summary>写前主状态。</summary>
    public required WorkflowStage FromStage { get; init; }

    /// <summary>写后主状态。</summary>
    public required WorkflowStage ToStage { get; init; }

    /// <summary>写后阶段状态。</summary>
    public required StageStatus ToStatus { get; init; }

    /// <summary>本次划单份数（回执与打印用）。</summary>
    public required decimal Qty { get; init; }

    /// <summary><c>CompletedQty</c> 的增量（= <see cref="Qty"/>）。</summary>
    public decimal CompletedQtyDelta => Qty;

    /// <summary>本次划单后的剩余份数（<see cref="QtyMath.Remaining"/>，已归一）。</summary>
    public required decimal RemainingQtyAfter { get; init; }

    /// <summary>本阶段是否已划完（<c>RemainingQty == 0</c>，D13 的唯一推进守卫）。</summary>
    public bool IsFullComplete => QtyMath.IsZero(RemainingQtyAfter);

    /// <summary>是否推进到了下一站（false = 部分划单 / 最后一次落 Done / 二态）。</summary>
    public bool Advances { get; init; }

    /// <summary>下一站；<see langword="null"/> = 无下一站或二态。</summary>
    public Stage? NextStage { get; init; }

    /// <summary>被越过的工序（系统序；越级划单时非空）。</summary>
    public IReadOnlyList<Stage> SkippedStages { get; init; } = [];

    /// <summary>本次要写入的 <c>ProducedAt</c>；<see langword="null"/> = 不写（不得每次部分划单都写）。</summary>
    public DateTimeOffset? ProducedAt { get; init; }

    /// <summary><c>ProducedSeconds</c>（起算点 = <c>LastFireAt ?? OrderCreateTime</c>）。</summary>
    public int? ProducedSeconds { get; init; }

    /// <summary><c>IsTimeout</c>（严格大于总超时秒数）。</summary>
    public bool? IsTimeout { get; init; }

    /// <summary><c>TimeoutSeconds</c>（超额部分；未超时为 <see langword="null"/>）。</summary>
    public int? TimeoutSeconds { get; init; }

    /// <summary>是否写 <c>StageCompleteTime</c> / <c>StageElapsedSeconds</c>（本阶段完成时写）。</summary>
    public bool WritesStageCompleteTime => IsFullComplete;

    /// <summary>是否重算 <c>StageBeginTime</c>（进入下一站时写 now）。</summary>
    public bool WritesStageBeginTime => Advances;

    /// <summary>是否重算 <c>CurrentStationId</c>（进入下一站时重算）。</summary>
    public bool RecomputesCurrentStation => Advances;

    /// <summary>是否重新记录 <c>SkippedStages</c>（有越级时写）。</summary>
    public bool WritesSkippedStages => SkippedStages.Count > 0;

    /// <summary>发 <c>Item.Complete</c> 回执（允许划单即发）。</summary>
    public bool SendsItemComplete => true;

    /// <summary>发整单完成回执 <c>Order.Done</c>（三态下最后一次落 Done）。</summary>
    public bool SendsOrderDone { get; init; }

    /// <summary>
    /// 本次划单的运行期告警 / 降级码（设计 stage-no-station-degradation §3 D1）：空列表 = 正常。
    /// V1 只有一个取值 <c>STAGE_NO_STATION</c>：三态 ∧ 本笔整行划满 ∧ 命中档口集合为空时填写；
    /// 部分划单 / 二态 / 合法「无屏承接」跳过恒为空。
    /// </summary>
    public IReadOnlyList<string> WarningCodes { get; init; } = [];

    /// <summary>推送 <c>LineCompleted</c>（上游屏移除；部分划单不推）。</summary>
    public bool PushesLineCompleted => IsFullComplete;

    /// <summary>推送 <c>StageAdvanced</c>（下游屏新增）。</summary>
    public bool PushesStageAdvanced => Advances;

    /// <summary>打印份数（= 本次份数）。</summary>
    public decimal PrintQty => Qty;
}

/// <summary>
/// 划单判定结果（设计 §5.2 / 铁律 E3：返回错误码，不抛异常）。
/// </summary>
public sealed record BumpDecision
{
    /// <summary>是否允许写入（幂等命中为 <see langword="false"/>，见 <see cref="IsDuplicate"/>）。</summary>
    public required bool IsAllowed { get; init; }

    /// <summary>错误码；允许时为 <see cref="ErrorCode.Ok"/>。</summary>
    public required ErrorCode ErrorCode { get; init; }

    /// <summary>机器可读补充原因。</summary>
    public string? Reason { get; init; }

    /// <summary>允许时要写入的计划；拒绝/幂等命中时为 <see langword="null"/>。</summary>
    public LineTransitionPlan? Plan { get; init; }

    /// <summary>
    /// 幂等命中（<see cref="ErrorCode.DuplicateEvent"/>）：不是失败，HTTP 层按 200 返回（B10），
    /// 但**不得生成写计划**——重复累加就是错账。
    /// </summary>
    public bool IsDuplicate => ErrorCode == ErrorCode.DuplicateEvent;

    /// <summary>是否算「成功」（允许写入 或 幂等命中）。</summary>
    public bool IsSuccess => IsAllowed || IsDuplicate;

    /// <summary>构造「允许」结果。</summary>
    /// <param name="plan">要写入的计划。</param>
    public static BumpDecision Allow(LineTransitionPlan plan) => new()
    {
        IsAllowed = true,
        ErrorCode = ErrorCode.Ok,
        Plan = plan,
    };

    /// <summary>构造「拒绝」结果。</summary>
    /// <param name="code">非成功错误码。</param>
    /// <param name="reason">机器可读补充原因。</param>
    public static BumpDecision Reject(ErrorCode code, string? reason = null) => new()
    {
        IsAllowed = false,
        ErrorCode = code,
        Reason = reason,
    };

    /// <summary>构造「幂等命中」结果。</summary>
    /// <param name="reason">补充原因。</param>
    public static BumpDecision Duplicate(string? reason = "Idempotent") => new()
    {
        IsAllowed = false,
        ErrorCode = ErrorCode.DuplicateEvent,
        Reason = reason,
    };
}
