namespace Kds.App.Tests.Printing;

using Kds.App.Printing;
using Xunit;

/// <summary>租约预算纯函数（设计 §4.4 / §8.2 T7）。</summary>
public sealed class PrintLeaseBudgetTests
{
    // T7：120s → 90s；60s → 45s；10s → 15s（下限）；0s 或负 → 15s
    [Fact]
    public void T7_Compute_ClampsTo90sUpperAnd15sLower()
    {
        var now = DateTimeOffset.Parse("2026-12-30T10:00:00+08:00");

        Assert.Equal(TimeSpan.FromSeconds(90), PrintLeaseBudget.Compute(now.AddSeconds(120), now, now));
        Assert.Equal(TimeSpan.FromSeconds(45), PrintLeaseBudget.Compute(now.AddSeconds(60), now, now));
        Assert.Equal(TimeSpan.FromSeconds(15), PrintLeaseBudget.Compute(now.AddSeconds(10), now, now));
        Assert.Equal(TimeSpan.FromSeconds(15), PrintLeaseBudget.Compute(now, now, now));
        Assert.Equal(TimeSpan.FromSeconds(15), PrintLeaseBudget.Compute(now.AddSeconds(-30), now, now));

        // 只看服务端相对时间：now 推进 30s（租约 120s 剩 90s，再留 15s → 75s）
        Assert.Equal(TimeSpan.FromSeconds(75), PrintLeaseBudget.Compute(now.AddSeconds(120), now, now.AddSeconds(30)));

        // 终端墙上时钟漂移不影响（now 参数已是推算的服务端时间）
        var driftedLease = now.AddSeconds(120);
        var driftedServer = now;
        Assert.Equal(
            TimeSpan.FromSeconds(90),
            PrintLeaseBudget.Compute(driftedLease, driftedServer, driftedServer));
    }
}
