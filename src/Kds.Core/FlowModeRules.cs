namespace Kds.Core;

using Kds.Core.Domain.Enums;

/// <summary>流转模式的生效结果（设计 §2.8 S15）。</summary>
/// <param name="Effective">实际运行的流转模式。</param>
/// <param name="FallbackApplied">是否发生了降级。</param>
/// <param name="WarningCode">降级告警码（无降级为 <see langword="null"/>）。</param>
public readonly record struct FlowModeResolution(FlowMode Effective, bool FallbackApplied, string? WarningCode);

/// <summary>
/// 流转模式兜底（设计 §2.8 S15）：V1 只实现自动流转，读到 <see cref="FlowMode.Manual"/> 时按
/// <see cref="FlowMode.Auto"/> 运行并告警——**不中断出餐**。
/// </summary>
public static class FlowModeRules
{
    /// <summary>降级告警码（设计 §2.8 S15）。</summary>
    public const string FallbackWarningCode = "FLOW_MODE_FALLBACK";

    /// <summary>把配置值解析成实际运行模式。</summary>
    public static FlowModeResolution Resolve(FlowMode configured)
        => configured == FlowMode.Auto
            ? new FlowModeResolution(FlowMode.Auto, FallbackApplied: false, WarningCode: null)
            : new FlowModeResolution(FlowMode.Auto, FallbackApplied: true, FallbackWarningCode);
}
