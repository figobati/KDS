using Kds.Core.Domain;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// 设计 <c>docs/Design/sold-out-void.md</c> §4.4：<see cref="SoldOutRules"/> 状态机与判定纯函数。
/// 正 + 反全矩阵（§4.4 末段单测口径）。
/// </summary>
public sealed class SoldOutRulesTests
{
    private const string Requested = SoldOutRules.StatusRequested;
    private const string Active = SoldOutRules.StatusActive;
    private const string Rejected = SoldOutRules.StatusRejected;
    private const string Ended = SoldOutRules.StatusEnded;

    // ---------------------------------------------------------------- 常量值（契约字面量，只增不改）

    [Fact]
    public void Constants_MatchDesignLiteralValues()
    {
        Assert.Equal("Requested", SoldOutRules.StatusRequested);
        Assert.Equal("Active", SoldOutRules.StatusActive);
        Assert.Equal("Rejected", SoldOutRules.StatusRejected);
        Assert.Equal("Ended", SoldOutRules.StatusEnded);
        Assert.Equal("UntilManual", SoldOutRules.TypeUntilManual);
        Assert.Equal("UntilTime", SoldOutRules.TypeUntilTime);
        Assert.Equal("LimitedQty", SoldOutRules.TypeLimitedQty);
        Assert.Equal("Manual", SoldOutRules.EndManual);
        Assert.Equal("AutoTime", SoldOutRules.EndAutoTime);
        Assert.Equal("LimitReached", SoldOutRules.EndLimitReached);
        Assert.Equal("CrossDay", SoldOutRules.EndCrossDay);
    }

    // ---------------------------------------------------------------- CanApprove / CanRelease（4 态 × 2 动作全矩阵）

    [Theory]
    [InlineData(Requested, true)]
    [InlineData(Active, false)]
    [InlineData(Rejected, false)]
    [InlineData(Ended, false)]
    public void CanApprove_FourByTwoMatrix_OnlyRequestedIsLegal(string from, bool expected)
    {
        Assert.Equal(expected, SoldOutRules.CanApprove(from));
    }

    [Theory]
    [InlineData(Requested, true)]
    [InlineData(Active, true)]
    [InlineData(Rejected, false)]
    [InlineData(Ended, false)]
    public void CanRelease_FourByTwoMatrix_OnlyRequestedOrActiveIsLegal(string from, bool expected)
    {
        Assert.Equal(expected, SoldOutRules.CanRelease(from));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("requested")]
    [InlineData("Bogus")]
    [InlineData("1")]
    public void CanApproveAndCanRelease_UnknownOrNullFrom_IsFalse(string? from)
    {
        Assert.False(SoldOutRules.CanApprove(from));
        Assert.False(SoldOutRules.CanRelease(from));
    }

    // ---------------------------------------------------------------- IsExhausted

    [Theory]
    [InlineData(SoldOutRules.TypeLimitedQty, 5, 5, true)]   // 相等 = 耗尽
    [InlineData(SoldOutRules.TypeLimitedQty, 5, 6, true)]   // 超过不封顶
    [InlineData(SoldOutRules.TypeLimitedQty, 5, 4, false)]
    [InlineData(SoldOutRules.TypeLimitedQty, 5, 0, false)]
    [InlineData(SoldOutRules.TypeLimitedQty, 0, 0, true)]   // 公式边界：SoldQty ≥ LimitQty
    public void IsExhausted_LimitedQty_SoldQtyAtOrAboveLimitIsTrue(string soldOutType, int limit, int sold, bool expected)
    {
        Assert.Equal(expected, SoldOutRules.IsExhausted(soldOutType, limit, sold));
    }

    [Fact]
    public void IsExhausted_LimitedQty_NullLimitDirtyData_IsFalse()
    {
        // 脏数据：LimitedQty 但 LimitQty 缺失 → 不判耗尽（不抛异常、不算已沽清）
        Assert.False(SoldOutRules.IsExhausted(SoldOutRules.TypeLimitedQty, null, 0));
        Assert.False(SoldOutRules.IsExhausted(SoldOutRules.TypeLimitedQty, null, 100));
    }

    [Theory]
    [InlineData(SoldOutRules.TypeUntilManual)]
    [InlineData(SoldOutRules.TypeUntilTime)]
    [InlineData("UnknownType")]
    public void IsExhausted_NonLimitedType_IsAlwaysFalse(string soldOutType)
    {
        Assert.False(SoldOutRules.IsExhausted(soldOutType, null, 0));
        Assert.False(SoldOutRules.IsExhausted(soldOutType, 5, 999)); // 非限量即便带了 LimitQty 脏数据也不耗
    }

    // ---------------------------------------------------------------- IsEffective

    [Theory]
    [InlineData(Active, SoldOutRules.TypeUntilManual, null, 0, true)]         // Active + UntilManual → 生效
    [InlineData(Active, SoldOutRules.TypeUntilTime, null, 0, true)]           // Active + UntilTime → 生效
    [InlineData(Active, SoldOutRules.TypeLimitedQty, 5, 2, false)]            // Active + 限量未耗尽 → 不生效
    [InlineData(Active, SoldOutRules.TypeLimitedQty, 5, 5, true)]             // Active + 限量耗尽 → 生效
    [InlineData(Active, SoldOutRules.TypeLimitedQty, 5, 7, true)]             // 超过也不封顶
    [InlineData(Active, SoldOutRules.TypeLimitedQty, null, 10, false)]        // 限量为 null 脏数据：IsExhausted=false → !(LimitedQty && !Exhausted)=false（不误判已沽清）
    [InlineData(Requested, SoldOutRules.TypeUntilManual, null, 0, false)]     // 非 Active → 不生效
    [InlineData(Rejected, SoldOutRules.TypeUntilManual, null, 0, false)]
    [InlineData(Ended, SoldOutRules.TypeUntilManual, null, 0, false)]
    [InlineData(Requested, SoldOutRules.TypeLimitedQty, 5, 5, false)]         // 限量耗尽但未 Active → 不生效
    public void IsEffective_Matrix(string status, string soldOutType, int? limitQty, int soldQty, bool expected)
    {
        Assert.Equal(expected, SoldOutRules.IsEffective(status, soldOutType, limitQty, soldQty));
    }

    [Fact]
    public void IsEffectivity_UntilManualActiveRecord_NeverDependsOnQtyFields()
    {
        // 反例：非限量记录带脏数据（LimitQty 给了、SoldQty 很小）仍是生效
        Assert.True(SoldOutRules.IsEffective(Active, SoldOutRules.TypeUntilManual, 999, 0));
        Assert.True(SoldOutRules.IsEffective(Active, SoldOutRules.TypeUntilTime, 1, 0));
    }

    // ---------------------------------------------------------------- ShouldFlipIsSoldOut

    [Fact]
    public void ShouldFlip_ActiveExhaustedLimitedQty_IsTrue()
    {
        var logs = new List<(string, string, decimal?, decimal)>
        {
            (Active, SoldOutRules.TypeLimitedQty, 5, 5),
        };

        Assert.True(SoldOutRules.ShouldFlipIsSoldOut(logs));
    }

    [Fact]
    public void ShouldFlip_ActiveLimitedQtyNotExhausted_IsFalse()
    {
        var logs = new List<(string, string, decimal?, decimal)>
        {
            (Active, SoldOutRules.TypeLimitedQty, 5, 2),
        };

        Assert.False(SoldOutRules.ShouldFlipIsSoldOut(logs));
    }

    [Fact]
    public void ShouldFlip_ActiveUntilManual_IsTrue()
    {
        var logs = new List<(string, string, decimal?, decimal)>
        {
            (Active, SoldOutRules.TypeUntilManual, null, 0),
        };

        Assert.True(SoldOutRules.ShouldFlipIsSoldOut(logs));
    }

    [Fact]
    public void ShouldFlip_OnlyRequested_IsFalse()
    {
        var logs = new List<(string, string, decimal?, decimal)>
        {
            (Requested, SoldOutRules.TypeUntilManual, null, 0),
            (Requested, SoldOutRules.TypeLimitedQty, 5, 5),
        };

        Assert.False(SoldOutRules.ShouldFlipIsSoldOut(logs));
    }

    [Fact]
    public void ShouldFlip_OnlyEnded_IsFalse()
    {
        var logs = new List<(string, string, decimal?, decimal)>
        {
            (Ended, SoldOutRules.TypeUntilManual, null, 0),
            (Rejected, SoldOutRules.TypeUntilManual, null, 0),
        };

        Assert.False(SoldOutRules.ShouldFlipIsSoldOut(logs));
    }

    [Fact]
    public void ShouldFlip_EmptyLogs_IsFalse()
    {
        Assert.False(SoldOutRules.ShouldFlipIsSoldOut([]));
    }

    [Fact]
    public void ShouldFlip_MixedLogs_AnyActiveEffectiveWins()
    {
        var logs = new List<(string Status, string SoldOutType, decimal? LimitQty, decimal SoldQty)>
        {
            (Requested, SoldOutRules.TypeUntilManual, null, 0),
            (Ended, SoldOutRules.TypeUntilManual, null, 0),
            (Active, SoldOutRules.TypeLimitedQty, 5, 1), // 不生效
            (Active, SoldOutRules.TypeUntilTime, null, 0), // 生效 → true
        };
        var snapshot = logs.ToArray();

        Assert.True(SoldOutRules.ShouldFlipIsSoldOut(logs));
        Assert.Equal(snapshot, logs); // 纯函数：不改入参集合
    }

    [Fact]
    public void ShouldFlip_ActiveNotExhaustedFollowedByRequested_IsFalse()
    {
        var logs = new List<(string, string, decimal?, decimal)>
        {
            (Active, SoldOutRules.TypeLimitedQty, 5, 4),
            (Requested, SoldOutRules.TypeUntilManual, null, 0),
        };

        Assert.False(SoldOutRules.ShouldFlipIsSoldOut(logs));
    }

    // ---------------------------------------------------------------- ShouldCloseOnEnded

    [Fact]
    public void ShouldCloseOnEnded_StartAtBeforeCutoff_IsTrue()
    {
        var cutoff = new DateTimeOffset(2026, 12, 27, 10, 0, 0, TimeSpan.FromHours(8));

        Assert.True(SoldOutRules.ShouldCloseOnEnded(cutoff.AddSeconds(-1), cutoff));
    }

    [Fact]
    public void ShouldCloseOnEnded_StartAtEqualsCutoff_IsTrue()
    {
        // 边界：相等算关（StartAt ≤ cutoff）
        var cutoff = new DateTimeOffset(2026, 12, 27, 10, 0, 0, TimeSpan.FromHours(8));

        Assert.True(SoldOutRules.ShouldCloseOnEnded(cutoff, cutoff));
    }

    [Fact]
    public void ShouldCloseOnEnded_StartAtAfterCutoff_IsFalse()
    {
        // 反例（B32）：迟到 Ended 回传不误关新沽清
        var cutoff = new DateTimeOffset(2026, 12, 27, 10, 0, 0, TimeSpan.FromHours(8));

        Assert.False(SoldOutRules.ShouldCloseOnEnded(cutoff.AddTicks(1), cutoff));
        Assert.False(SoldOutRules.ShouldCloseOnEnded(cutoff.AddHours(1), cutoff));
    }

    [Fact]
    public void ShouldCloseOnEnded_ComparesInstantAcrossOffsets()
    {
        // 同一时刻不同偏移 = 相等 → 关；晚 1 秒（UTC 视角）→ 不关
        var startUtc = new DateTimeOffset(2026, 12, 27, 2, 0, 0, TimeSpan.Zero);
        var cutoffPlus8 = new DateTimeOffset(2026, 12, 27, 10, 0, 0, TimeSpan.FromHours(8));

        Assert.Equal(startUtc, cutoffPlus8);
        Assert.True(SoldOutRules.ShouldCloseOnEnded(startUtc, cutoffPlus8));
        Assert.False(SoldOutRules.ShouldCloseOnEnded(startUtc.AddSeconds(1), cutoffPlus8));
    }

    // ---------------------------------------------------------------- InferEndReason

    [Fact]
    public void InferEndReason_ExplicitProvided_WinsOverExhaustionInference()
    {
        // 显式给了 EndReason（即便限量已耗尽）→ 原样用显式值
        Assert.Equal(
            SoldOutRules.EndAutoTime,
            SoldOutRules.InferEndReason(true, SoldOutRules.EndAutoTime, SoldOutRules.TypeLimitedQty, 5, 5));
        Assert.Equal(
            SoldOutRules.EndManual,
            SoldOutRules.InferEndReason(true, SoldOutRules.EndManual, SoldOutRules.TypeLimitedQty, 5, 5));
        Assert.Equal(
            SoldOutRules.EndCrossDay,
            SoldOutRules.InferEndReason(true, SoldOutRules.EndCrossDay, SoldOutRules.TypeUntilManual, null, 0));
    }

    [Fact]
    public void InferEndReason_NotProvided_LimitedQtyExhausted_IsLimitReached()
    {
        Assert.Equal(
            SoldOutRules.EndLimitReached,
            SoldOutRules.InferEndReason(false, null, SoldOutRules.TypeLimitedQty, 5, 5));
        Assert.Equal(
            SoldOutRules.EndLimitReached,
            SoldOutRules.InferEndReason(false, null, SoldOutRules.TypeLimitedQty, 5, 6));
    }

    [Fact]
    public void InferEndReason_NotProvided_LimitedQtyNotExhausted_IsManual()
    {
        Assert.Equal(
            SoldOutRules.EndManual,
            SoldOutRules.InferEndReason(false, null, SoldOutRules.TypeLimitedQty, 5, 4));
        Assert.Equal(
            SoldOutRules.EndManual,
            SoldOutRules.InferEndReason(false, null, SoldOutRules.TypeLimitedQty, null, 99));
    }

    [Theory]
    [InlineData(SoldOutRules.TypeUntilManual)]
    [InlineData(SoldOutRules.TypeUntilTime)]
    public void InferEndReason_NotProvided_NonLimitedType_IsManual(string soldOutType)
    {
        Assert.Equal(
            SoldOutRules.EndManual,
            SoldOutRules.InferEndReason(false, null, soldOutType, null, 0));
    }

    [Fact]
    public void InferEndReason_NotProvidedWithStalePayload_IgnoresPayload()
    {
        // 反例：provided=false 时 payload 不参与（调用方没提供就是没提供）
        Assert.Equal(
            SoldOutRules.EndManual,
            SoldOutRules.InferEndReason(false, SoldOutRules.EndAutoTime, SoldOutRules.TypeUntilManual, null, 0));
    }

    [Fact]
    public void InferEndReason_ProvidedButBlankPayload_FallsBackToInference()
    {
        // 显式但空串/空白/ null → 视为「未给」→ 走推断（返回值恒非空）
        Assert.Equal(
            SoldOutRules.EndLimitReached,
            SoldOutRules.InferEndReason(true, null, SoldOutRules.TypeLimitedQty, 5, 5));
        Assert.Equal(
            SoldOutRules.EndLimitReached,
            SoldOutRules.InferEndReason(true, "", SoldOutRules.TypeLimitedQty, 5, 5));
        Assert.Equal(
            SoldOutRules.EndLimitReached,
            SoldOutRules.InferEndReason(true, "  ", SoldOutRules.TypeLimitedQty, 5, 5));
        Assert.Equal(
            SoldOutRules.EndManual,
            SoldOutRules.InferEndReason(true, "", SoldOutRules.TypeLimitedQty, 5, 4));
    }

    // ---------------------------------------------------------------- 纯函数（0 IO / 无隐藏状态）

    [Fact]
    public void Rules_AreDeterministic_NoHiddenState()
    {
        // 铁律 E1：同一入参两次调用结果一致
        Assert.Equal(SoldOutRules.CanApprove(Requested), SoldOutRules.CanApprove(Requested));
        Assert.Equal(SoldOutRules.CanRelease(Active), SoldOutRules.CanRelease(Active));
        Assert.Equal(
            SoldOutRules.IsEffective(Active, SoldOutRules.TypeLimitedQty, 5, 2),
            SoldOutRules.IsEffective(Active, SoldOutRules.TypeLimitedQty, 5, 2));
        Assert.Equal(
            SoldOutRules.IsExhausted(SoldOutRules.TypeLimitedQty, 5, 5),
            SoldOutRules.IsExhausted(SoldOutRules.TypeLimitedQty, 5, 5));

        var cutoff = new DateTimeOffset(2026, 12, 27, 10, 0, 0, TimeSpan.FromHours(8));
        Assert.Equal(SoldOutRules.ShouldCloseOnEnded(cutoff, cutoff), SoldOutRules.ShouldCloseOnEnded(cutoff, cutoff));
        Assert.Equal(
            SoldOutRules.InferEndReason(false, null, SoldOutRules.TypeLimitedQty, 5, 5),
            SoldOutRules.InferEndReason(false, null, SoldOutRules.TypeLimitedQty, 5, 5));
    }
}
