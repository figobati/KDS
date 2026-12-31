using System.Text.Json;
using Kds.Core;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// 品项未命中档口（<c>STAGE_NO_STATION</c>）有痕降级判据（设计 <c>docs/Design/stage-no-station-degradation.md</c> §3 D1 / §6）：
/// <code>
/// 降级码触发 ⟺ EnableWorkflowState ∧ (本笔 RemainingQtyAfter == 0，整行划满) ∧ MatchedStationIds.Count == 0
/// </code>
/// 覆盖 B1 / B2 / B4 / B5 / B6 / B7 / B10 与 <c>OperationLog.WarningCodes</c> 格式化。
/// </summary>
public sealed class BumpPolicyWarningCodesTests
{
    // ── B1：三态 ∧ 划满 ∧ matched=∅ → 带 STAGE_NO_STATION ──────────────────────────────────────

    [Fact]
    public void B1_ThreeState_FullComplete_NoMatchedStation_EmitsStageNoStation()
    {
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(stage: Stage.Prep, qty: 1m),
            BumpFixture.Line(WorkflowStage.Prep, qty: 1m),
            BumpFixture.Context(matchedStationIds: []));

        Assert.True(decision.IsAllowed);
        Assert.Equal(ErrorCode.Ok, decision.ErrorCode);
        var plan = decision.Plan!;

        // 写库结果与今天一致：落 Done + SkippedStages，只是多了降级码
        Assert.Equal(WorkflowStage.Done, plan.ToStage);
        Assert.Equal(StageStatus.Completed, plan.ToStatus);
        Assert.False(plan.Advances);
        Assert.Null(plan.NextStage);
        Assert.Equal([Stage.Cook, Stage.Expo], plan.SkippedStages);
        Assert.Equal([StageWarningCodes.StageNoStation], plan.WarningCodes);
        Assert.Equal("STAGE_NO_STATION", Assert.Single(plan.WarningCodes));
    }

    // ── B2：部分划单（RemainingQtyAfter > 0）不触发；第二笔划满才带码 ────────────────────────────

    [Fact]
    public void B2_PartialBump_NoMatchedStation_DoesNotEmitWarning_SecondFullBumpDoes()
    {
        var partial = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(stage: Stage.Prep, qty: 1m),
            BumpFixture.Line(WorkflowStage.Prep, qty: 2m),
            BumpFixture.Context(matchedStationIds: []));

        Assert.True(partial.IsAllowed);
        var partialPlan = partial.Plan!;
        Assert.Equal(WorkflowStage.Prep, partialPlan.ToStage);
        Assert.Equal(StageStatus.Doing, partialPlan.ToStatus);
        Assert.False(partialPlan.Advances);
        Assert.Equal(1m, partialPlan.RemainingQtyAfter);
        Assert.Empty(partialPlan.WarningCodes);

        // 第二笔把剩余 1 份划满 → 才触发降级码
        var second = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(stage: Stage.Prep, qty: 1m),
            BumpFixture.Line(WorkflowStage.Prep, qty: 2m, completedQty: 1m),
            BumpFixture.Context(matchedStationIds: []));

        Assert.True(second.IsAllowed);
        Assert.Equal(WorkflowStage.Done, second.Plan!.ToStage);
        Assert.Equal([StageWarningCodes.StageNoStation], second.Plan.WarningCodes);
    }

    // ── B4：matched 非空但下一站无屏承接（ROLE_NO_SCREEN 合法跳过）→ 不得带码 ─────────────────────

    [Fact]
    public void B4_MatchedStationExists_NoScreenForNextStage_LegalSkip_NoWarning()
    {
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(stage: Stage.Prep, qty: 3m),
            BumpFixture.Line(WorkflowStage.Prep, qty: 3m),
            BumpFixture.Context(
                served: BumpFixture.Serving(Stage.Prep),
                matchedStationIds: [TestData.Station1]));

        Assert.True(decision.IsAllowed);
        var plan = decision.Plan!;
        Assert.Equal(WorkflowStage.Done, plan.ToStage);
        Assert.Equal(StageStatus.Completed, plan.ToStatus);
        Assert.Equal([Stage.Cook, Stage.Expo], plan.SkippedStages);
        Assert.Empty(plan.WarningCodes);
    }

    // ── B5：多档口只命中部分工序 → 全程不带码 ─────────────────────────────────────────────────

    [Fact]
    public void B5_MultipleMatchedStations_PartialCoverage_NoWarning()
    {
        var station1 = TestData.Station1;
        var station2 = Guid.Parse("11111111-1111-1111-1111-111111111112");
        var served = new TestData.StageProbe()
            .Serve(station1, Stage.Prep)
            .Serve(station2, Stage.Cook);
        var context = BumpFixture.Context(served: served, matchedStationIds: [station1, station2]);

        var prep = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(stage: Stage.Prep),
            BumpFixture.Line(WorkflowStage.Prep),
            context);

        Assert.True(prep.IsAllowed);
        Assert.Equal(WorkflowStage.Cook, prep.Plan!.ToStage);
        Assert.True(prep.Plan.Advances);
        Assert.Empty(prep.Plan.WarningCodes);

        var cook = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(stage: Stage.Cook),
            BumpFixture.Line(WorkflowStage.Cook),
            context);

        Assert.True(cook.IsAllowed);
        Assert.Equal(WorkflowStage.Done, cook.Plan!.ToStage);
        Assert.Equal([Stage.Expo], cook.Plan.SkippedStages);
        Assert.Empty(cook.Plan.WarningCodes);
    }

    // ── B6：有命中档口但当前工序无屏承接 → 跳到下个有屏站，不带码 ─────────────────────────────────

    [Fact]
    public void B6_MatchedStationDoesNotServeCurrentStage_JumpsToServedStage_NoWarning()
    {
        var station2 = Guid.Parse("11111111-1111-1111-1111-111111111112");
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(stage: Stage.Prep),
            BumpFixture.Line(WorkflowStage.Prep),
            BumpFixture.Context(
                served: new TestData.StageProbe().Serve(station2, Stage.Cook),
                matchedStationIds: [station2]));

        Assert.True(decision.IsAllowed);
        var plan = decision.Plan!;
        Assert.Equal(WorkflowStage.Cook, plan.ToStage);
        Assert.True(plan.Advances);
        Assert.Equal(Stage.Cook, plan.NextStage);
        Assert.Empty(plan.SkippedStages);
        Assert.Empty(plan.WarningCodes);
    }

    // ── B7：二态门店恒不带码 ────────────────────────────────────────────────────────────────

    [Fact]
    public void B7_TwoState_NoMatchedStation_NoWarning()
    {
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(stage: null, qty: 3m),
            BumpFixture.Line(WorkflowStage.Prep),
            BumpFixture.Context(enableWorkflowState: false, matchedStationIds: []));

        Assert.True(decision.IsAllowed);
        var plan = decision.Plan!;
        Assert.Equal(WorkflowStage.Done, plan.ToStage);
        Assert.Equal(StageStatus.Completed, plan.ToStatus);
        Assert.Empty(plan.WarningCodes);
        Assert.False(plan.SendsOrderDone);
    }

    // ── B10：整桌划 / 多选划混批：逐条带码，降级不算失败 ───────────────────────────────────────

    [Fact]
    public void B10_Batch_MixedNoStationAndNormalLines_WarningsPerLine_SuccessUnchanged()
    {
        var noStationContext = BumpFixture.Context(matchedStationIds: []);
        var normalContext = BumpFixture.Context();

        var ids = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
        var items = ids.Select(id => BumpFixture.Item(qty: 1m, detailId: id)).ToArray();
        var lines = ids.Select((id, index) => BumpFixture.BatchLine(
                items[index],
                BumpFixture.Line(WorkflowStage.Prep, qty: 1m) with { DetailId = id },
                index < 3 ? noStationContext : normalContext))
            .ToArray();

        var result = BumpPolicy.StageCompleteBatch(
            BumpFixture.BatchCommand(scope: BumpScope.Selection, items: items, stage: Stage.Prep),
            lines);

        Assert.Null(result.ErrorCode);
        Assert.Equal(5, result.Results.Count);
        Assert.All(result.Results, item =>
        {
            Assert.True(item.Success);
            Assert.Null(item.ErrorCode);
            Assert.Null(item.ErrorMessage);
        });

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal([StageWarningCodes.StageNoStation], result.Results[i].Warnings);
        }

        for (var i = 3; i < 5; i++)
        {
            Assert.Empty(result.Results[i].Warnings);
        }
    }

    // ── OperationLog.WarningCodes 列值格式 ──────────────────────────────────────────────────

    [Fact]
    public void WarningCodes_ToColumnValue_DedupesInStableOrder_AndNullWhenEmpty()
    {
        Assert.Null(StageWarningCodes.ToColumnValue(null));
        Assert.Null(StageWarningCodes.ToColumnValue([]));
        Assert.Equal("STAGE_NO_STATION", StageWarningCodes.ToColumnValue(["STAGE_NO_STATION"]));
        Assert.Equal(
            "STAGE_NO_STATION;DISH_ITEM_NOT_FOUND",
            StageWarningCodes.ToColumnValue(["STAGE_NO_STATION", "DISH_ITEM_NOT_FOUND", "STAGE_NO_STATION"]));

        // 超 200 字符按码边界截断（不留半个码 / 不留尾部分号）
        var longCode = new string('X', 195);
        var truncated = StageWarningCodes.ToColumnValue([longCode, "SECOND_CODE"]);
        Assert.Equal(longCode, truncated);
        Assert.True(truncated!.Length <= StageWarningCodes.MaxColumnLength);
    }

    // ── 契约序列化：BatchItemResult.Warnings 为 string[]，缺省 [] 非 null，PascalCase ───────────

    [Fact]
    public void BatchItemResult_SerializesWarningsAsEmptyArray_PascalCase()
    {
        var item = new BatchItemResult(Guid.NewGuid(), 1m, true, null, null, []);

        var json = JsonSerializer.Serialize(item, new JsonSerializerOptions { PropertyNamingPolicy = null });

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.True(root.TryGetProperty("Warnings", out var warnings));
        Assert.Equal(JsonValueKind.Array, warnings.ValueKind);
        Assert.Equal(0, warnings.GetArrayLength());
        Assert.True(root.TryGetProperty("ErrorMessage", out _));
        Assert.False(root.TryGetProperty("warnings", out _));
    }
}
