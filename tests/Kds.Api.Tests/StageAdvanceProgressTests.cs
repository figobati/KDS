namespace Kds.Api.Tests;

using System.Net;
using System.Text.Json;
using Kds.Api.Contracts;
using Kds.Core.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

/// <summary>
/// 口径 A 回归锁：三态阶段推进 <c>CompletedQty</c> 归零 + 撤销回滚（修复「第二工序无法划单」）。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite + 真种子），构造与断言全部走真实 API，落库断言直连同一个 SQLite 文件。
/// 种子演示订单：Cook 屏 3 行（宫保鸡丁 2 份 / 水煮鱼 1 份 / 清蒸鲈鱼 1 份），Expo 屏起初 0 行。
/// </remarks>
public sealed class StageAdvanceProgressTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    /// <summary>种子里的制作屏（可见工序 Cook）。</summary>
    private const string CookScreenCode = "SCR-COOK-01";

    /// <summary>种子里的传菜屏（可见工序 Expo）。</summary>
    private const string ExpoScreenCode = "SCR-EXPO-01";

    [Fact]
    public async Task Three_state_flow_advances_to_expo_and_completes_at_done()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (cookId, cookScreen) = await ResolveScreenAsync(host, CookScreenCode);

        var target = cookScreen.Details.Single(row => row.Qty == 2m);
        Assert.Equal("Cook", target.Stage);
        Assert.Equal(0m, target.CompletedQty);

        // ① Cook 整行划完 → 推进 Expo，新阶段进度从 0 起（口径 A）
        var (status1, body1) = await host.PostAsync(
            $"/api/Terminal/{cookId}/Bump",
            new BumpRequest(target.DetailId, "Cook", 2m, target.Version, null, "tester", null));
        Assert.Equal(HttpStatusCode.OK, status1);
        var bumped = KdsApiTestHost.Parse<BumpResponse>(body1);
        Assert.Equal("OK", bumped.ErrorCode);
        Assert.Equal("Expo", bumped.ToStage);
        Assert.True(bumped.Advances);
        Assert.True(bumped.IsFullComplete);
        Assert.Equal(0m, bumped.RemainingQty);

        await using (var db = host.CreateDbContext())
        {
            var persisted = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == target.DetailId);
            Assert.Equal(WorkflowStage.Expo, persisted.WorkflowStage);
            Assert.Equal(StageStatus.Waiting, persisted.StageStatus);
            Assert.Equal(0m, persisted.CompletedQty);
        }

        // ② Expo 屏应看到该行，RemainingQty 由新投影给出 = Qty − CancelledQty − CompletedQty = 2
        var (expoId, expoScreen) = await ResolveScreenAsync(host, ExpoScreenCode);
        var atExpo = expoScreen.Details.Single(row => row.DetailId == target.DetailId);
        Assert.Equal("Expo", atExpo.Stage);
        Assert.Equal(0m, atExpo.CompletedQty);
        Assert.Equal(2m, atExpo.RemainingQty);
        Assert.Equal(bumped.Version, atExpo.Version);

        // ③ Expo 部分划 1 → Doing（Advances=false，累加）
        var (status2, body2) = await host.PostAsync(
            $"/api/Terminal/{expoId}/Bump",
            new BumpRequest(target.DetailId, "Expo", 1m, atExpo.Version, null, "tester", null));
        Assert.Equal(HttpStatusCode.OK, status2);
        var partial = KdsApiTestHost.Parse<BumpResponse>(body2);
        Assert.Equal("OK", partial.ErrorCode);
        Assert.Equal("Expo", partial.ToStage);
        Assert.Equal("Doing", partial.StageStatus);
        Assert.False(partial.Advances);
        Assert.False(partial.IsFullComplete);
        Assert.Equal(1m, partial.RemainingQty);
        Assert.Equal(atExpo.Version + 1, partial.Version);

        await using (var db = host.CreateDbContext())
        {
            var persisted = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == target.DetailId);
            Assert.Equal(WorkflowStage.Expo, persisted.WorkflowStage);
            Assert.Equal(StageStatus.Doing, persisted.StageStatus);
            Assert.Equal(1m, persisted.CompletedQty);
        }

        // ④ Expo 最后一站划完 → Done（Advances=false，累加定格 CompletedQty = Qty − CancelledQty = 2）
        var (status3, body3) = await host.PostAsync(
            $"/api/Terminal/{expoId}/Bump",
            new BumpRequest(target.DetailId, "Expo", 1m, partial.Version, null, "tester", null));
        Assert.Equal(HttpStatusCode.OK, status3);
        var done = KdsApiTestHost.Parse<BumpResponse>(body3);
        Assert.Equal("OK", done.ErrorCode);
        Assert.Equal("Done", done.ToStage);
        Assert.Equal("Completed", done.StageStatus);
        Assert.False(done.Advances);
        Assert.True(done.IsFullComplete);
        Assert.Equal(0m, done.RemainingQty);

        await using (var db = host.CreateDbContext())
        {
            var persisted = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == target.DetailId);
            Assert.Equal(WorkflowStage.Done, persisted.WorkflowStage);
            Assert.Equal(StageStatus.Completed, persisted.StageStatus);
            Assert.Equal(2m, persisted.CompletedQty);
        }

        // ⑤ Done 行再划 → 409 DETAIL_ALREADY_COMPLETED（Reason=Done）
        var (status4, body4) = await host.PostAsync(
            $"/api/Terminal/{expoId}/Bump",
            new BumpRequest(target.DetailId, "Expo", 1m, done.Version, null, "tester", null));
        Assert.Equal(HttpStatusCode.Conflict, status4);
        var error = KdsApiTestHost.Parse<ApiError>(body4);
        Assert.Equal("DETAIL_ALREADY_COMPLETED", error.ErrorCode);
        Assert.Equal("Done", error.Reason);
    }

    [Fact]
    public async Task Undo_of_advance_restores_partial_progress_and_allows_bumping_again()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (cookId, cookScreen) = await ResolveScreenAsync(host, CookScreenCode);

        var target = cookScreen.Details.Single(row => row.Qty == 2m);
        var remaining = target.RemainingQty - 1m;
        Assert.Equal(1m, remaining);

        // ① 先部分划 1：Doing, CompletedQty=1
        var (status1, body1) = await host.PostAsync(
            $"/api/Terminal/{cookId}/Bump",
            new BumpRequest(target.DetailId, "Cook", 1m, target.Version, null, "tester", null));
        Assert.Equal(HttpStatusCode.OK, status1);
        var partial = KdsApiTestHost.Parse<BumpResponse>(body1);
        Assert.Equal("OK", partial.ErrorCode);
        Assert.Equal("Doing", partial.StageStatus);
        Assert.False(partial.Advances);
        Assert.Equal(remaining, partial.RemainingQty);

        // ② 再划剩余全部 → 推进 Expo，CompletedQty 归零
        var (status2, body2) = await host.PostAsync(
            $"/api/Terminal/{cookId}/Bump",
            new BumpRequest(target.DetailId, "Cook", remaining, partial.Version, null, "tester", null));
        Assert.Equal(HttpStatusCode.OK, status2);
        var advance = KdsApiTestHost.Parse<BumpResponse>(body2);
        Assert.Equal("OK", advance.ErrorCode);
        Assert.Equal("Expo", advance.ToStage);
        Assert.True(advance.Advances);

        await using (var db = host.CreateDbContext())
        {
            var persisted = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == target.DetailId);
            Assert.Equal(WorkflowStage.Expo, persisted.WorkflowStage);
            Assert.Equal(0m, persisted.CompletedQty);
        }

        // ③ 撤销推进那一笔：回 CompletedQty = Qty − CancelledQty − 本次 = 2 − 0 − 1 = 1（不是 Qty − CancelledQty = 2）
        var (status3, body3) = await host.PostAsync(
            $"/api/Terminal/{cookId}/Undo",
            new UndoRequest(advance.OperationUid, advance.Version, null, "tester", null));
        Assert.Equal(HttpStatusCode.OK, status3);
        var undone = KdsApiTestHost.Parse<UndoResponse>(body3);
        Assert.Equal("OK", undone.ErrorCode);
        Assert.Equal("Cook", undone.RestoredStage);
        Assert.Equal("Doing", undone.StageStatus);
        Assert.Equal(1m, undone.CompletedQty);
        Assert.Equal(remaining, undone.RemainingQty);
        Assert.Equal(advance.Version + 1, undone.Version);

        await using (var db = host.CreateDbContext())
        {
            var persisted = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == target.DetailId);
            Assert.Equal(WorkflowStage.Cook, persisted.WorkflowStage);
            Assert.Equal(StageStatus.Doing, persisted.StageStatus);
            Assert.Equal(1m, persisted.CompletedQty);
            Assert.Equal(undone.Version, persisted.Version);
        }

        // ④ 死态回归锁：撤销后必须能再次划单（剩余 1 份划完 → 再次推进 Expo）
        var (status4, body4) = await host.PostAsync(
            $"/api/Terminal/{cookId}/Bump",
            new BumpRequest(target.DetailId, "Cook", remaining, undone.Version, null, "tester", null));
        Assert.Equal(HttpStatusCode.OK, status4);
        var advancedAgain = KdsApiTestHost.Parse<BumpResponse>(body4);
        Assert.Equal("OK", advancedAgain.ErrorCode);
        Assert.Equal("Expo", advancedAgain.ToStage);
        Assert.True(advancedAgain.Advances);
        Assert.True(advancedAgain.IsFullComplete);
        Assert.Equal(0m, advancedAgain.RemainingQty);

        await using (var db = host.CreateDbContext())
        {
            var persisted = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == target.DetailId);
            Assert.Equal(WorkflowStage.Expo, persisted.WorkflowStage);
            Assert.Equal(StageStatus.Waiting, persisted.StageStatus);
            Assert.Equal(0m, persisted.CompletedQty);
        }
    }

    [Fact]
    public async Task Undo_of_done_restores_expo_waiting_and_can_be_bumped_to_done_again()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (cookId, cookScreen) = await ResolveScreenAsync(host, CookScreenCode);

        var target = cookScreen.Details.Single(row => row.Qty == 2m);

        // Cook 整行划完 → 推进 Expo
        var (status1, body1) = await host.PostAsync(
            $"/api/Terminal/{cookId}/Bump",
            new BumpRequest(target.DetailId, "Cook", 2m, target.Version, null, "tester", null));
        Assert.Equal(HttpStatusCode.OK, status1);
        var advanced = KdsApiTestHost.Parse<BumpResponse>(body1);
        Assert.Equal("OK", advanced.ErrorCode);
        Assert.True(advanced.Advances);

        var (expoId, expoScreen) = await ResolveScreenAsync(host, ExpoScreenCode);
        var atExpo = expoScreen.Details.Single(row => row.DetailId == target.DetailId);

        // Expo 整行划完 → Done（终态定格 CompletedQty=2）
        var (status2, body2) = await host.PostAsync(
            $"/api/Terminal/{expoId}/Bump",
            new BumpRequest(target.DetailId, "Expo", 2m, atExpo.Version, null, "tester", null));
        Assert.Equal(HttpStatusCode.OK, status2);
        var done = KdsApiTestHost.Parse<BumpResponse>(body2);
        Assert.Equal("OK", done.ErrorCode);
        Assert.Equal("Done", done.ToStage);
        Assert.Equal("Completed", done.StageStatus);

        // 撤销交付那一笔：Done → Expo/Waiting，CompletedQty 回 0，RemainingQty=2
        var (status3, body3) = await host.PostAsync(
            $"/api/Terminal/{expoId}/Undo",
            new UndoRequest(done.OperationUid, done.Version, null, "tester", null));
        Assert.Equal(HttpStatusCode.OK, status3);
        var undone = KdsApiTestHost.Parse<UndoResponse>(body3);
        Assert.Equal("OK", undone.ErrorCode);
        Assert.Equal("Expo", undone.RestoredStage);
        Assert.Equal("Waiting", undone.StageStatus);
        Assert.Equal(0m, undone.CompletedQty);
        Assert.Equal(2m, undone.RemainingQty);
        Assert.Equal(done.Version + 1, undone.Version);

        await using (var db = host.CreateDbContext())
        {
            var persisted = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == target.DetailId);
            Assert.Equal(WorkflowStage.Expo, persisted.WorkflowStage);
            Assert.Equal(StageStatus.Waiting, persisted.StageStatus);
            Assert.Equal(0m, persisted.CompletedQty);
            Assert.Equal(undone.Version, persisted.Version);
        }

        // 撤销回执 Item.Undo（POS 消费的那条）：UndoStage 按 common.schema.json#/$defs/Stage 只能是
        // Prep|Cook|Expo —— 撤销「已划满(Done)」的行发最后业务阶段 Expo，不得再发越界的 Done
        await using (var db = host.CreateDbContext())
        {
            var undoReceipt = await db.OutboxMessages
                .AsNoTracking()
                .SingleAsync(message => message.EventType == "Item.Undo");

            using var payload = JsonDocument.Parse(undoReceipt.Payload);
            var root = payload.RootElement;
            var undoStage = root.GetProperty("UndoStage").GetString();
            Assert.Equal("Expo", undoStage);
            Assert.Contains(undoStage, new[] { "Prep", "Cook", "Expo" });
            Assert.NotEqual("Done", undoStage);
            Assert.Equal("Expo", root.GetProperty("RestoredStage").GetString());
            Assert.Equal(2m, root.GetProperty("Qty").GetDecimal());
            Assert.Equal(target.LineNo, root.GetProperty("LineNo").GetInt32());
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("PosOrderNo").GetString()));

            // 幂等键结构不变：Item.Undo:{DetailId}:{UndoStage}:{operationUid}（UndoStage 段 = Expo）
            Assert.Equal(
                $"Item.Undo:{target.DetailId:N}:Expo:{done.OperationUid:N}",
                undoReceipt.IdempotencyKey);

            _output.WriteLine("Item.Undo Payload=" + undoReceipt.Payload);
            _output.WriteLine("Item.Undo IdempotencyKey=" + undoReceipt.IdempotencyKey);
        }

        // 死态回归锁：撤销后再次整行划完 → 仍能落 Done，CompletedQty=2
        var (status4, body4) = await host.PostAsync(
            $"/api/Terminal/{expoId}/Bump",
            new BumpRequest(target.DetailId, "Expo", 2m, undone.Version, null, "tester", null));
        Assert.Equal(HttpStatusCode.OK, status4);
        var redone = KdsApiTestHost.Parse<BumpResponse>(body4);
        Assert.Equal("OK", redone.ErrorCode);
        Assert.Equal("Done", redone.ToStage);
        Assert.Equal("Completed", redone.StageStatus);
        Assert.True(redone.IsFullComplete);

        await using (var db = host.CreateDbContext())
        {
            var persisted = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == target.DetailId);
            Assert.Equal(WorkflowStage.Done, persisted.WorkflowStage);
            Assert.Equal(StageStatus.Completed, persisted.StageStatus);
            Assert.Equal(2m, persisted.CompletedQty);
        }
    }

    private static async Task<(Guid TerminalId, ActiveItemsResponse Screen)> ResolveScreenAsync(
        KdsApiTestHost host,
        string terminalCode)
    {
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        Assert.Equal("OK", terminals.ErrorCode);

        var terminal = terminals.Items.Single(item => item.TerminalCode == terminalCode);
        Assert.True(terminal.IsEnabled);
        Assert.True(terminal.EnableOperate);

        var screen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminal.Uid}/ActiveItems");
        return (terminal.Uid, screen);
    }
}
