using Kds.Core;
using Kds.Core.Domain.Enums;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// 设计 §2.8 S15：<see cref="FlowModeRules"/> 的二态兜底
/// （V1 恒按 <c>Auto</c> 运行，读到 <c>Manual</c> 记 <c>FLOW_MODE_FALLBACK</c> 警告）。
/// </summary>
public sealed class FlowModeRulesTests
{
    [Fact]
    public void Resolve_Auto_KeepsAutoWithoutWarning()
    {
        var resolution = FlowModeRules.Resolve(FlowMode.Auto);

        Assert.Equal(FlowMode.Auto, resolution.Effective);
        Assert.False(resolution.FallbackApplied);
        Assert.Null(resolution.WarningCode);
    }

    [Fact]
    public void Resolve_Manual_FallsBackToAutoWithWarningCode()
    {
        var resolution = FlowModeRules.Resolve(FlowMode.Manual);

        Assert.Equal(FlowMode.Auto, resolution.Effective);
        Assert.True(resolution.FallbackApplied);
        Assert.Equal(FlowModeRules.FallbackWarningCode, resolution.WarningCode);
        Assert.Equal("FLOW_MODE_FALLBACK", FlowModeRules.FallbackWarningCode);
    }

    [Fact]
    public void Resolve_DoesNotReadClockOrConfig()
    {
        // 铁律 E1：同一入参两次调用结果一致（无隐藏状态、无时间依赖）
        Assert.Equal(FlowModeRules.Resolve(FlowMode.Manual), FlowModeRules.Resolve(FlowMode.Manual));
    }
}
