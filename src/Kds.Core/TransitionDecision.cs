namespace Kds.Core;

using Kds.Core.Domain.Enums;

/// <summary>
/// 转换判定结果（设计 §2.6）：所有策略共用的返回类型。铁律 E3——不允许就返回错误码，不抛异常。
/// </summary>
/// <remarks>
/// 设计 §2.6 里的 <c>Plan</c>（<c>LineTransitionPlan</c>）依赖划单写路径的
/// <c>OutboundReceipt</c> / <c>StageLogWrite</c> / <c>ScreenEvent</c> / <c>PrintTaskHint</c> 等 DTO，
/// 属 §5 划单卡范围；本卡只落判定面（是否允许 + 错误码 + 机器可读原因），
/// <c>Plan</c> 以 <c>init</c> 属性后加，不破坏既有调用方。
/// </remarks>
public sealed record TransitionDecision
{
    /// <summary>是否允许。</summary>
    public required bool IsAllowed { get; init; }

    /// <summary>错误码；允许时为 <see cref="ErrorCode.Ok"/>。</summary>
    public required ErrorCode ErrorCode { get; init; }

    /// <summary>机器可读补充（如 <c>Terminal</c> / <c>Void</c> / <c>MissingStage</c>）。</summary>
    public string? Reason { get; init; }

    /// <summary>构造「允许」结果。</summary>
    public static TransitionDecision Allow(string? reason = null) => new()
    {
        IsAllowed = true,
        ErrorCode = ErrorCode.Ok,
        Reason = reason,
    };

    /// <summary>构造「拒绝」结果。</summary>
    /// <param name="code">非成功错误码。</param>
    /// <param name="reason">机器可读补充原因。</param>
    public static TransitionDecision Reject(ErrorCode code, string? reason = null) => new()
    {
        IsAllowed = false,
        ErrorCode = code,
        Reason = reason,
    };
}
