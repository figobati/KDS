using Kds.Core;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// 整卡划单 / 批量划单（设计 §5.4，08 §10.5.4）：
/// 逐条独立乐观锁、部分失败不回滚已成功行、全部无可划行 = NOTHING_TO_BUMP。
/// </summary>
public sealed class StageCompleteBatchTests
{
    [Fact]
    public void StageCompleteBatch_AllLinesAllowed_AllSucceed()
    {
        var detailA = BumpFixture.Item(qty: 3m);
        var detailB = BumpFixture.Item(qty: 3m, detailId: Guid.Parse("dddddddd-0000-4000-8000-00000000000a"));

        var result = BumpPolicy.StageCompleteBatch(
            BumpFixture.BatchCommand(),
            [
                BumpFixture.BatchLine(detailA, BumpFixture.Line(WorkflowStage.Prep, qty: 3m)),
                BumpFixture.BatchLine(detailB, BumpFixture.Line(WorkflowStage.Prep, qty: 3m)),
            ]);

        Assert.Equal(BumpFixture.ClientEvent, result.BatchUid);
        Assert.Null(result.ErrorCode);
        Assert.Equal(2, result.Results.Count);
        Assert.All(result.Results, item => Assert.True(item.Success));
        Assert.All(result.Results, item => Assert.Null(item.ErrorCode));
    }

    [Fact]
    public void StageCompleteBatch_OneItemFails_DoesNotRollBackSucceeded()
    {
        // 部分失败不回滚已成功行：第 1 条成功、第 2 条乐观锁冲突
        var ok = BumpFixture.Item(qty: 3m);
        var stale = BumpFixture.Item(qty: 1m, expectedVersion: 1, detailId: Guid.Parse("eeeeeeee-0000-4000-8000-00000000000b"));

        var result = BumpPolicy.StageCompleteBatch(
            BumpFixture.BatchCommand(),
            [
                BumpFixture.BatchLine(ok, BumpFixture.Line(WorkflowStage.Prep, qty: 3m)),
                BumpFixture.BatchLine(stale, BumpFixture.Line(WorkflowStage.Prep, qty: 3m, version: 5)),
            ]);

        Assert.Null(result.ErrorCode);              // 混合结果不是批次级错误
        Assert.True(result.Results[0].Success);
        Assert.False(result.Results[1].Success);
        Assert.Equal(ErrorCode.VersionConflict, result.Results[1].ErrorCode);
    }

    [Fact]
    public void StageCompleteBatch_NoLineToBump_NothingToBump()
    {
        var result = BumpPolicy.StageCompleteBatch(BumpFixture.BatchCommand(), []);

        Assert.Equal(ErrorCode.NothingToBump, result.ErrorCode);
        Assert.Empty(result.Results);
    }

    [Fact]
    public void StageCompleteBatch_CardScopeWithoutCardKey_ValidationFailed()
    {
        var result = BumpPolicy.StageCompleteBatch(
            BumpFixture.BatchCommand(cardKey: null),
            [BumpFixture.BatchLine(BumpFixture.Item(), BumpFixture.Line(WorkflowStage.Prep))]);

        Assert.Equal(ErrorCode.ValidationFailed, result.ErrorCode);
        Assert.Empty(result.Results);
    }

    [Fact]
    public void StageCompleteBatch_SelectionScopeWithoutItems_ValidationFailed()
    {
        var result = BumpPolicy.StageCompleteBatch(
            BumpFixture.BatchCommand(scope: BumpScope.Selection, cardKey: null),
            [BumpFixture.BatchLine(BumpFixture.Item(), BumpFixture.Line(WorkflowStage.Prep))]);

        Assert.Equal(ErrorCode.ValidationFailed, result.ErrorCode);
    }

    [Fact]
    public void StageCompleteBatch_SelectionScope_UsesItemQtyPerLine()
    {
        // 选中 2 份：该行只划 2 份，剩余 1 份留在屏上
        var item = BumpFixture.Item(qty: 2m);

        var result = BumpPolicy.StageCompleteBatch(
            BumpFixture.BatchCommand(
                scope: BumpScope.Selection,
                cardKey: null,
                items: [item]),
            [BumpFixture.BatchLine(item, BumpFixture.Line(WorkflowStage.Prep, qty: 3m))]);

        Assert.True(result.Results[0].Success);
        Assert.Equal(2m, result.Results[0].Qty);
    }

    [Fact]
    public void StageCompleteBatch_ZeroQtyItem_ValidationFailedForThatItemOnly()
    {
        var zero = BumpFixture.Item(qty: 0m);
        var good = BumpFixture.Item(detailId: Guid.Parse("dddddddd-0000-4000-8000-00000000000a"));

        var result = BumpPolicy.StageCompleteBatch(
            BumpFixture.BatchCommand(scope: BumpScope.Selection, cardKey: null, items: [zero, good]),
            [
                BumpFixture.BatchLine(zero, BumpFixture.Line(WorkflowStage.Prep, qty: 3m)),
                BumpFixture.BatchLine(good, BumpFixture.Line(WorkflowStage.Prep, qty: 3m)),
            ]);

        Assert.Equal(ErrorCode.ValidationFailed, result.Results[0].ErrorCode);
        Assert.True(result.Results[1].Success);
    }

    [Fact]
    public void StageCompleteBatch_SameClientEventIdAsBatch_AllItemsDuplicate()
    {
        var processed = new HashSet<Guid> { BumpFixture.ClientEvent };
        var item = BumpFixture.Item();

        var result = BumpPolicy.StageCompleteBatch(
            BumpFixture.BatchCommand(),
            [BumpFixture.BatchLine(item, BumpFixture.Line(WorkflowStage.Prep), BumpFixture.Context(processedClientEventIds: processed))]);

        Assert.Equal(ErrorCode.DuplicateEvent, result.Results[0].ErrorCode);
        Assert.False(result.Results[0].Success);
    }
}
