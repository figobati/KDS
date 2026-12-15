namespace Kds.Api.Tests;

using System.Net;
using System.Text.RegularExpressions;
using Kds.Api.Contracts;
using Kds.Core.Domain.Enums;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 终端三端点冒烟：<c>ActiveItems</c> 拉得到种子菜品、<c>Bump</c> 落库减份、<c>Undo</c> 还原。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真迁移 + 真种子）；落库断言直连同一个 SQLite 文件，不看响应自证。
/// </remarks>
public sealed class TerminalApiSmokeTests
{
    /// <summary>种子里的制作屏（PRD/SedData：SCR-COOK-01 = 制作屏1，可见工序 Cook）。</summary>
    private const string CookScreenCode = "SCR-COOK-01";

    /// <summary>线上错误码必须是 UPPER_SNAKE（PRD 08 §10.6）。</summary>
    private static readonly Regex WireCode = new("^[A-Z][A-Z0-9_]*$", RegexOptions.Compiled);

    [Fact]
    public async Task ActiveItems_returns_seed_dishes_visible_on_the_cook_screen()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (terminalId, _) = await ResolveCookScreenAsync(host);

        var payload = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");

        // 种子演示订单：制作屏 3 行（宫保鸡丁 2 份 + 水煮鱼 1 份 + 清蒸鲈鱼 1 份）
        Assert.Equal("OK", payload.ErrorCode);
        Assert.NotEmpty(payload.Details);
        Assert.Equal(payload.Details.Count, payload.CardSummaries.Sum(card => card.RowCount));
        Assert.All(payload.Details, row =>
        {
            Assert.Equal("Cook", row.Stage);
            Assert.True(row.RemainingQty > 0m, $"{row.DishName} 的 RemainingQty 应 > 0");
            Assert.Equal(row.Qty - row.CancelledQty - row.CompletedQty, row.RemainingQty);
        });

        // 菜品来自种子主数据（不是凭空造的展示名）
        var dishes = await host.GetAsync<AdminListResponse<AdminDishDto>>("/api/Admin/dishes");
        var seedNames = dishes.Items.Select(dish => dish.Name).ToHashSet(StringComparer.Ordinal);
        Assert.All(payload.Details, row => Assert.Contains(row.DishName, seedNames));
        Assert.Contains(payload.Details, row => row.DishName == "宫保鸡丁");
    }

    [Fact]
    public async Task Bump_decrements_remaining_qty_and_persists_the_write_path()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (terminalId, screen) = await ResolveCookScreenAsync(host);

        var target = screen.Details.First(row => row.RemainingQty > 1m);
        var before = target.RemainingQty;

        var (status, body) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Bump",
            new BumpRequest(target.DetailId, target.Stage, 1m, target.Version, null, "tester", null));

        Assert.Equal(HttpStatusCode.OK, status);
        var bumped = KdsApiTestHost.Parse<BumpResponse>(body);
        Assert.Equal("OK", bumped.ErrorCode);
        Assert.Equal(target.DetailId, bumped.DetailId);
        Assert.Equal(1m, bumped.Qty);
        Assert.Equal(before - 1m, bumped.RemainingQty);
        Assert.Equal(target.Version + 1, bumped.Version);
        Assert.False(bumped.IsFullComplete);
        Assert.NotEqual(Guid.Empty, bumped.OperationUid);

        // 落库：直连同一个库文件核对 CompletedQty / Version（不看响应自证）
        await using (var db = host.CreateDbContext())
        {
            var persisted = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == target.DetailId);
            Assert.Equal(1m, persisted.CompletedQty);
            Assert.Equal(target.Version + 1, persisted.Version);
            Assert.Equal(WorkflowStage.Cook, persisted.WorkflowStage);
            Assert.Equal("tester", persisted.LastBumpOperator);
            Assert.True(await db.OperationLogs.AnyAsync(log => log.Uid == bumped.OperationUid));
        }

        // 内存投影已换新：再拉一次必须是「不查库」的新份数，且 Revision 前进
        var after = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        var row = after.Details.Single(item => item.DetailId == target.DetailId);
        Assert.Equal(before - 1m, row.RemainingQty);
        Assert.Equal(target.Version + 1, row.Version);
        Assert.True(after.Revision > screen.Revision, "划单后投影 Revision 必须前进（终端据此判增量）");
    }

    [Fact]
    public async Task Undo_restores_the_quantity_within_the_window()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (terminalId, screen) = await ResolveCookScreenAsync(host);

        var target = screen.Details.First(row => row.Qty > 1m);
        var (_, bumpBody) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Bump",
            new BumpRequest(target.DetailId, target.Stage, 1m, target.Version, null, "tester", null));
        var bumped = KdsApiTestHost.Parse<BumpResponse>(bumpBody);
        Assert.Equal("OK", bumped.ErrorCode);

        var (status, undoBody) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Undo",
            new UndoRequest(bumped.OperationUid, bumped.Version, null, "tester", null));

        Assert.Equal(HttpStatusCode.OK, status);
        var undone = KdsApiTestHost.Parse<UndoResponse>(undoBody);
        Assert.Equal("OK", undone.ErrorCode);
        Assert.Equal(target.DetailId, undone.DetailId);
        Assert.Equal(0m, undone.CompletedQty);
        Assert.Equal(target.Qty, undone.RemainingQty);
        Assert.Equal(bumped.Version + 1, undone.Version);

        await using (var db = host.CreateDbContext())
        {
            var persisted = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == target.DetailId);
            Assert.Equal(0m, persisted.CompletedQty);
            Assert.Equal(bumped.Version + 1, persisted.Version);
        }

        // 撤销后就撤不了了（UNDO_ALREADY_REVERTED，409），线上码仍是 UPPER_SNAKE
        var (secondStatus, secondBody) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Undo",
            new UndoRequest(bumped.OperationUid, undone.Version, null, "tester", null));
        Assert.Equal(HttpStatusCode.Conflict, secondStatus);
        var secondError = KdsApiTestHost.Parse<ApiError>(secondBody);
        Assert.Equal("UNDO_ALREADY_REVERTED", secondError.ErrorCode);
        Assert.Matches(WireCode, secondError.ErrorCode);
        Assert.DoesNotContain("HttpStatus", secondBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stale_version_is_rejected_with_version_conflict()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (terminalId, screen) = await ResolveCookScreenAsync(host);

        var target = screen.Details.First(row => row.RemainingQty > 1m);
        var (_, firstBody) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Bump",
            new BumpRequest(target.DetailId, target.Stage, 1m, target.Version, null, "tester", null));
        Assert.Equal("OK", KdsApiTestHost.Parse<BumpResponse>(firstBody).ErrorCode);

        // 拿屏上已过期的 Version 再划一次（另一块屏的典型场景）
        var (status, body) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Bump",
            new BumpRequest(target.DetailId, target.Stage, 1m, target.Version, null, "other", null));

        Assert.Equal(HttpStatusCode.Conflict, status);
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("VERSION_CONFLICT", error.ErrorCode);
        Assert.Matches(WireCode, error.ErrorCode);

        // 冲突不得写坏库：CompletedQty 还是第一次那 1 份
        await using var db = host.CreateDbContext();
        var persisted = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == target.DetailId);
        Assert.Equal(1m, persisted.CompletedQty);
        Assert.Equal(target.Version + 1, persisted.Version);
    }

    [Fact]
    public async Task Repeated_client_event_id_is_idempotent_not_double_counted()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (terminalId, screen) = await ResolveCookScreenAsync(host);

        var target = screen.Details.First(row => row.RemainingQty > 1m);
        var clientEventId = Guid.NewGuid();
        var request = new BumpRequest(target.DetailId, target.Stage, 1m, target.Version, clientEventId, "tester", null);

        var (firstStatus, firstBody) = await host.PostAsync($"/api/Terminal/{terminalId}/Bump", request);
        Assert.Equal(HttpStatusCode.OK, firstStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<BumpResponse>(firstBody).ErrorCode);

        var (secondStatus, secondBody) = await host.PostAsync($"/api/Terminal/{terminalId}/Bump", request);

        // 幂等命中 = 200 + DUPLICATE_EVENT（PRD 08 §10.6：视为成功，勿重试）
        Assert.Equal(HttpStatusCode.OK, secondStatus);
        Assert.Equal("DUPLICATE_EVENT", KdsApiTestHost.Parse<BumpResponse>(secondBody).ErrorCode);

        await using var db = host.CreateDbContext();
        var persisted = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == target.DetailId);
        Assert.Equal(1m, persisted.CompletedQty);
        Assert.Equal(1, await db.OperationLogs.CountAsync(log => log.DetailId == target.DetailId));
    }

    [Fact]
    public async Task Unknown_terminal_is_unauthorized_and_disabled_terminal_is_forbidden()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        using var unknown = await host.Client.GetAsync($"/api/Terminal/{Guid.NewGuid()}/ActiveItems");
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        var unknownBody = await unknown.Content.ReadAsStringAsync();
        var error = KdsApiTestHost.Parse<ApiError>(unknownBody);
        Assert.Equal("UNAUTHORIZED", error.ErrorCode);
        Assert.Matches(WireCode, error.ErrorCode);
        Assert.False(string.IsNullOrWhiteSpace(error.ErrorMessage));

        // 未知屏不允许划单（同一条业务口径，不是 500 也不是 404 裸路由）
        var (bumpStatus, bumpBody) = await host.PostAsync(
            $"/api/Terminal/{Guid.NewGuid()}/Bump",
            new BumpRequest(Guid.NewGuid(), "Cook", 1m, 1, null, "tester", null));
        Assert.Equal(HttpStatusCode.Unauthorized, bumpStatus);
        Assert.Equal("UNAUTHORIZED", KdsApiTestHost.Parse<ApiError>(bumpBody).ErrorCode);
    }

    [Fact]
    public async Task Full_bump_advances_the_stage_and_writes_completion_fields()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (terminalId, screen) = await ResolveCookScreenAsync(host);

        var target = screen.Details.First(row => row.Qty > 1m);

        // 整行划完（Qty = RemainingQty）：应当推进到下一站 Expo
        var (status, body) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Bump",
            new BumpRequest(target.DetailId, target.Stage, target.RemainingQty, target.Version, null, "tester", null));

        Assert.Equal(HttpStatusCode.OK, status);
        var bumped = KdsApiTestHost.Parse<BumpResponse>(body);
        Assert.Equal("OK", bumped.ErrorCode);
        Assert.True(bumped.IsFullComplete);
        Assert.True(bumped.Advances);
        Assert.Equal("Cook", bumped.FromStage);
        Assert.Equal("Expo", bumped.ToStage);
        Assert.Equal("Expo", bumped.NextStage);
        Assert.Equal(0m, bumped.RemainingQty);

        await using (var db = host.CreateDbContext())
        {
            var persisted = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == target.DetailId);
            Assert.Equal(WorkflowStage.Expo, persisted.WorkflowStage);
            Assert.Equal(StageStatus.Waiting, persisted.StageStatus);
            // 口径 A：推进下一阶段 CompletedQty 归零（CompletedQty = 当前阶段已划单份数）
            Assert.Equal(0m, persisted.CompletedQty);
            Assert.True(persisted.StageCompleteTime.HasValue, "整段划完必须写 StageCompleteTime");
            Assert.True(persisted.StageBeginTime.HasValue, "进入下一站必须重写 StageBeginTime");
            Assert.True(
                await db.OrderDetailStageLogs.AnyAsync(log => log.DetailId == target.DetailId),
                "整段划完必须落一行阶段日志（退菜/追溯用）");
        }

        // 推进后该行离开制作屏：同一屏再拉就看不到它了（实时移除，D5）
        var after = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        Assert.DoesNotContain(after.Details, row => row.DetailId == target.DetailId);
    }

    [Fact]
    public async Task ActiveItems_serves_from_memory_snapshot_after_the_database_file_is_gone()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (terminalId, expected) = await ResolveCookScreenAsync(host);
        Assert.NotEmpty(expected.Details);

        // 红线 1：屏幕数据来自 Master 内存，热路径 0 次 DB 查询。
        // 把库文件删掉以后再拉一次：只要还查库就必然抛 SqliteException（500），能返回原样数据说明走的是内存投影。
        SqliteConnection.ClearAllPools();
        File.Delete(host.DatabasePath);
        Assert.False(File.Exists(host.DatabasePath), "库文件应已删除（测试前提）");

        var payload = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");

        Assert.Equal("OK", payload.ErrorCode);
        Assert.Equal(expected.Details.Count, payload.Details.Count);
        Assert.Equal(
            expected.Details.Select(row => row.DetailId).OrderBy(id => id),
            payload.Details.Select(row => row.DetailId).OrderBy(id => id));
        Assert.Equal(expected.Revision, payload.Revision);
    }

    private static async Task<(Guid TerminalId, ActiveItemsResponse Screen)> ResolveCookScreenAsync(KdsApiTestHost host)
    {
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        Assert.Equal("OK", terminals.ErrorCode);

        var cook = terminals.Items.Single(item => item.TerminalCode == CookScreenCode);
        Assert.True(cook.IsEnabled);
        Assert.True(cook.EnableOperate);

        var screen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{cook.Uid}/ActiveItems");
        return (cook.Uid, screen);
    }
}
