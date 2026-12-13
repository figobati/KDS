using Kds.Core.Domain.Enums;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// <see cref="Kds.Core.Domain.LineSnapshot"/> 派生量（设计 §1.4：不落库、禁止建列）。
/// </summary>
public sealed class LineSnapshotTests
{
    [Fact]
    public void RemainingQty_SubtractsCompletedAndCancelled()
    {
        var line = TestData.Line(qty: 3m, completedQty: 1m, cancelledQty: 1m);

        Assert.Equal(1m, line.RemainingQty);
    }

    [Fact]
    public void RemainingQty_NeverNegativeForConsistentRows()
    {
        var line = TestData.Line(qty: 3m, completedQty: 2m, cancelledQty: 1m);

        Assert.Equal(0m, line.RemainingQty);
    }

    [Theory]
    [InlineData(WorkflowStage.Pending, false)]
    [InlineData(WorkflowStage.Cook, false)]
    [InlineData(WorkflowStage.Done, true)]
    [InlineData(WorkflowStage.Cancelled, true)]
    [InlineData(WorkflowStage.Void, true)]
    [InlineData(WorkflowStage.Closed, true)]
    public void IsTerminal_FollowsTerminalStageSet(WorkflowStage stage, bool expected)
    {
        var line = TestData.Line(stage: stage);

        Assert.Equal(expected, line.IsTerminal);
    }
}
