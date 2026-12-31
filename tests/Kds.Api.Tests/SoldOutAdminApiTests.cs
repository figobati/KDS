namespace Kds.Api.Tests;

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Api.Outbox;
using Kds.Api.Realtime;
using Kds.Api.Reporting;
using Kds.Api.Services;
using Kds.Api.Snapshot;
using Kds.Core.Auth;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

/// <summary>
/// 沽清/报损卡 3（设计 <c>docs/Design/sold-out-void.md</c> §5.1–§5.4 / §12）：管理端沽清审批流
/// <c>GET /api/Admin/SoldOuts</c> + <c>POST …/Approve</c> + <c>POST …/Release</c> + <c>POST /api/Admin/SoldOuts</c> 补齐。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite 迁移 + 真种子），断言一律看接口响应 + <c>SoldOutLog</c> / <c>DishItem</c> /
/// <c>OperationLog</c> / <c>OutboxMessage</c> 表 + 内存投影（<c>/api/Admin/dishes</c> / <c>ActiveItems</c>），
/// 每条用例独立临时库。边界编号对应设计 §12（B1–B18、B21–B25 属本卡范围；B19 屏端 / B20 做不了在卡 7）。
/// </remarks>
public sealed class SoldOutAdminApiTests
{
    private const string Password = "Passw0rd!2026";
    private const string ActionApprove = "ItemSoldOutApprove";
    private const string ActionRelease = "ItemSoldOutRelease";

    // ── B3 / B4 / B5：不存在 / 已删 / 他店 → 404 ──────────────────────────────────────────────

    [Fact]
    public async Task B3_B4_B5_Approve_returns_404_for_missing_deleted_and_other_store_rows()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishId = await PickDishAsync(host, 0);

        // 随机 guid → 404 SOLD_OUT_NOT_FOUND Reason=Uid:{guid}
        var missing = Guid.NewGuid();
        var (missingStatus, missingRaw) = await host.PostAsync(
            $"/api/Admin/SoldOuts/{missing}/Approve",
            new { });
        Assert.Equal(HttpStatusCode.NotFound, missingStatus);
        var missingError = KdsApiTestHost.Parse<ApiError>(missingRaw);
        Assert.Equal("SOLD_OUT_NOT_FOUND", missingError.ErrorCode);
        Assert.Equal("Uid:" + missing, missingError.Reason);

        // 已软删
        var deleted = await SeedLogAsync(host, dishId, SoldOutRules.StatusRequested, log => log.IsDeleted = true);
        var (deletedStatus, deletedRaw) = await host.PostAsync($"/api/Admin/SoldOuts/{deleted.Uid}/Approve", new { });
        Assert.Equal(HttpStatusCode.NotFound, deletedStatus);
        Assert.Equal("SOLD_OUT_NOT_FOUND", KdsApiTestHost.Parse<ApiError>(deletedRaw).ErrorCode);

        // 他店（StoreId 不符）
        var otherStore = await SeedLogAsync(host, dishId, SoldOutRules.StatusRequested, log => log.StoreId = "other-store");
        var (otherStatus, otherRaw) = await host.PostAsync($"/api/Admin/SoldOuts/{otherStore.Uid}/Approve", new { });
        Assert.Equal(HttpStatusCode.NotFound, otherStatus);
        Assert.Equal("SOLD_OUT_NOT_FOUND", KdsApiTestHost.Parse<ApiError>(otherRaw).ErrorCode);

        // Release 同样 404
        var (releaseStatus, releaseRaw) = await host.PostAsync($"/api/Admin/SoldOuts/{missing}/Release", new { });
        Assert.Equal(HttpStatusCode.NotFound, releaseStatus);
        Assert.Equal("SOLD_OUT_NOT_FOUND", KdsApiTestHost.Parse<ApiError>(releaseRaw).ErrorCode);

        // 三行都没被改
        await using var db = host.CreateDbContext();
        Assert.Equal(SoldOutRules.StatusRequested, (await db.SoldOutLogs.AsNoTracking().SingleAsync(x => x.Uid == deleted.Uid)).Status);
        Assert.True((await db.SoldOutLogs.AsNoTracking().SingleAsync(x => x.Uid == deleted.Uid)).IsDeleted);
        Assert.Equal(SoldOutRules.StatusRequested, (await db.SoldOutLogs.AsNoTracking().SingleAsync(x => x.Uid == otherStore.Uid)).Status);
        Assert.Equal(0, await db.OperationLogs.AsNoTracking().CountAsync(x => x.Action == ActionApprove));
    }

    // ── B1：重复审批（顺序）─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task B1_Approve_twice_sequentially_is_idempotent_and_logs_once()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishId = await PickDishAsync(host, 0);
        var log = await SeedLogAsync(host, dishId, SoldOutRules.StatusRequested, row => row.DishNameSnapshot = "清蒸鲈鱼");

        var (firstStatus, firstRaw) = await host.PostAsync($"/api/Admin/SoldOuts/{log.Uid}/Approve", new { });
        Assert.Equal(HttpStatusCode.OK, firstStatus);
        var first = KdsApiTestHost.Parse<AdminWriteResponse<AdminSoldOutLogDto>>(firstRaw);
        Assert.Equal("OK", first.ErrorCode);
        Assert.Equal(log.Uid, first.Item.Uid);
        Assert.Equal(SoldOutRules.StatusActive, first.Item.Status);
        Assert.Equal("admin", first.Item.ApprovedBy);
        Assert.NotNull(first.Item.ApprovedAt);
        Assert.True(first.Item.IsEffective);
        Assert.Equal("清蒸鲈鱼", first.Item.DishName);
        Assert.False(string.IsNullOrEmpty(first.Item.ItemCode));

        await Task.Delay(1100);

        var (secondStatus, secondRaw) = await host.PostAsync($"/api/Admin/SoldOuts/{log.Uid}/Approve", new { });
        Assert.Equal(HttpStatusCode.OK, secondStatus);
        var second = KdsApiTestHost.Parse<AdminWriteResponse<AdminSoldOutLogDto>>(secondRaw);
        Assert.Equal(SoldOutRules.StatusActive, second.Item.Status);
        // 原样 DTO：ApprovedAt 不被刷新
        Assert.Equal(first.Item.ApprovedAt, second.Item.ApprovedAt);
        Assert.Equal(first.Item.ApprovedBy, second.Item.ApprovedBy);
        Assert.Equal(first.Item.UpdatedAt, second.Item.UpdatedAt);

        await using var db = host.CreateDbContext();
        var stored = await db.SoldOutLogs.AsNoTracking().SingleAsync(x => x.Uid == log.Uid);
        Assert.Equal(SoldOutRules.StatusActive, stored.Status);
        Assert.Equal(first.Item.ApprovedAt, stored.ApprovedAt);

        // OperationLog 仍 1 行；无 Outbox（D6：审批不产生出站回执）
        var operation = await db.OperationLogs.AsNoTracking().SingleAsync(x => x.Action == ActionApprove);
        Assert.Equal("admin", operation.OperatorName);
        Assert.Equal($"SoldOutLog:{log.Uid:N}:Requested->Active", operation.AfterState);
        Assert.Equal("清蒸鲈鱼", operation.Remark);
        Assert.Equal("Success", operation.Result);
        Assert.False(operation.IsUndoable);
        Assert.Null(operation.TerminalId);
        Assert.Null(operation.OrderId);
        Assert.Null(operation.DetailId);
        Assert.Null(operation.Qty);
        Assert.Equal(0, await db.OutboxMessages.AsNoTracking().CountAsync());
    }

    // ── B2：重复审批（并发，恰 1 次迁移 + 1 行日志，两响应均 200）──────────────────────────

    [Fact]
    public async Task B2_Concurrent_Approve_migrates_exactly_once_and_both_return_200()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishId = await PickDishAsync(host, 0);
        var log = await SeedLogAsync(host, dishId, SoldOutRules.StatusRequested);

        var tasks = new[]
        {
            host.PostAsync($"/api/Admin/SoldOuts/{log.Uid}/Approve", new { }),
            host.PostAsync($"/api/Admin/SoldOuts/{log.Uid}/Approve", new { }),
        };
        var results = await Task.WhenAll(tasks);

        Assert.All(results, result =>
        {
            Assert.Equal(HttpStatusCode.OK, result.Status);
            var body = KdsApiTestHost.Parse<AdminWriteResponse<AdminSoldOutLogDto>>(result.Body);
            Assert.Equal(SoldOutRules.StatusActive, body.Item.Status);
            Assert.Equal("admin", body.Item.ApprovedBy);
            Assert.Equal(log.Uid, body.Item.Uid);
        });

        // 两响应的 ApprovedAt 一致（一迁移一幂等）
        var first = KdsApiTestHost.Parse<AdminWriteResponse<AdminSoldOutLogDto>>(results[0].Body);
        var second = KdsApiTestHost.Parse<AdminWriteResponse<AdminSoldOutLogDto>>(results[1].Body);
        Assert.Equal(first.Item.ApprovedAt, second.Item.ApprovedAt);

        await using var db = host.CreateDbContext();
        Assert.Equal(SoldOutRules.StatusActive, (await db.SoldOutLogs.AsNoTracking().SingleAsync(x => x.Uid == log.Uid)).Status);
        Assert.Equal(1, await db.OperationLogs.AsNoTracking().CountAsync(x => x.Action == ActionApprove));
    }

    // ── B6 / B13：非法迁移 → 409 SOLD_OUT_INVALID_TRANSITION ────────────────────────────────

    [Theory]
    [InlineData(SoldOutRules.StatusEnded, "From:Ended:Action:Approve")]
    [InlineData(SoldOutRules.StatusRejected, "From:Rejected:Action:Approve")]
    public async Task B6_Approve_rejects_illegal_transitions_with_409(string fromStatus, string expectedReason)
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishId = await PickDishAsync(host, 0);
        var log = await SeedLogAsync(host, dishId, fromStatus);
        var beforeUpdatedAt = log.UpdatedAt;

        var (status, raw) = await host.PostAsync($"/api/Admin/SoldOuts/{log.Uid}/Approve", new { });

        Assert.Equal(HttpStatusCode.Conflict, status);
        var error = KdsApiTestHost.Parse<ApiError>(raw);
        Assert.Equal("SOLD_OUT_INVALID_TRANSITION", error.ErrorCode);
        Assert.Equal(expectedReason, error.Reason);

        await using var db = host.CreateDbContext();
        var stored = await db.SoldOutLogs.AsNoTracking().SingleAsync(x => x.Uid == log.Uid);
        Assert.Equal(fromStatus, stored.Status);
        Assert.Equal(beforeUpdatedAt, stored.UpdatedAt);
        Assert.Null(stored.ApprovedBy);
        Assert.Null(stored.ApprovedAt);
        Assert.Equal(0, await db.OperationLogs.AsNoTracking().CountAsync(x => x.Action == ActionApprove));
        Assert.Equal(0, await db.OutboxMessages.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task B13_Release_rejects_Rejected_row_with_409()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishId = await PickDishAsync(host, 0);
        var log = await SeedLogAsync(host, dishId, SoldOutRules.StatusRejected);

        var (status, raw) = await host.PostAsync($"/api/Admin/SoldOuts/{log.Uid}/Release", new { });

        Assert.Equal(HttpStatusCode.Conflict, status);
        var error = KdsApiTestHost.Parse<ApiError>(raw);
        Assert.Equal("SOLD_OUT_INVALID_TRANSITION", error.ErrorCode);
        Assert.Equal("From:Rejected:Action:Release", error.Reason);

        await using var db = host.CreateDbContext();
        var stored = await db.SoldOutLogs.AsNoTracking().SingleAsync(x => x.Uid == log.Uid);
        Assert.Equal(SoldOutRules.StatusRejected, stored.Status);
        Assert.Null(stored.EndReason);
        Assert.Equal(0, await db.OperationLogs.AsNoTracking().CountAsync(x => x.Action == ActionRelease));
    }

    // ── B7：审批 Requested 后 IsSoldOut / DishState / ActiveItems 全链路 ────────────────────

    [Fact]
    public async Task B7_Approve_flips_IsSoldOut_and_reloads_projection()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (dishId, detailId) = await PickActiveCookDetailAsync(host);

        // 前置：DishItem.IsSoldOut=false 且存在一条 Requested
        await SetDishIsSoldOutAsync(host, dishId, false);
        var log = await SeedLogAsync(host, dishId, SoldOutRules.StatusRequested);

        var (status, raw) = await host.PostAsync($"/api/Admin/SoldOuts/{log.Uid}/Approve", new { });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(SoldOutRules.StatusActive, KdsApiTestHost.Parse<AdminWriteResponse<AdminSoldOutLogDto>>(raw).Item.Status);

        // ① 落库
        await using (var db = host.CreateDbContext())
        {
            var dish = await db.DishItems.AsNoTracking().SingleAsync(x => x.Uid == dishId);
            Assert.True(dish.IsSoldOut);
            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(x => x.Action == ActionApprove);
            Assert.Contains(log.Uid.ToString("N"), operation.AfterState, StringComparison.Ordinal);
            Assert.Equal(0, await db.OutboxMessages.AsNoTracking().CountAsync());
        }

        // ② 内存投影：/api/Admin/dishes
        var dishes = await host.GetAsync<AdminListResponse<AdminDishDto>>("/api/Admin/dishes");
        Assert.True(dishes.Items.Single(item => item.Uid == dishId).IsSoldOut);

        // ③ 作业屏 ActiveItems：该行 IsSoldOut=true
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        var cookTerminal = terminals.Items.First(terminal => terminal.VisibleStages.Contains("Cook"));
        var screen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{cookTerminal.Uid}/ActiveItems");
        Assert.True(screen.Details.Single(row => row.DetailId == detailId).IsSoldOut);
    }

    // ── B8：审批限量未耗尽 → Active 但 IsSoldOut=false ─────────────────────────────────────

    [Fact]
    public async Task B8_Approve_limited_qty_not_exhausted_keeps_IsSoldOut_false()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishId = await PickDishAsync(host, 0);
        await SetDishIsSoldOutAsync(host, dishId, false);

        var log = await SeedLogAsync(host, dishId, SoldOutRules.StatusRequested, row =>
        {
            row.SoldOutType = SoldOutRules.TypeLimitedQty;
            row.LimitQty = 5m;
            row.SoldQty = 2m;
        });

        var (status, raw) = await host.PostAsync($"/api/Admin/SoldOuts/{log.Uid}/Approve", new { });

        Assert.Equal(HttpStatusCode.OK, status);
        var body = KdsApiTestHost.Parse<AdminWriteResponse<AdminSoldOutLogDto>>(raw);
        Assert.Equal(SoldOutRules.StatusActive, body.Item.Status);
        Assert.False(body.Item.IsEffective);
        Assert.Equal(5m, body.Item.LimitQty);
        Assert.Equal(2m, body.Item.SoldQty);
        Assert.Equal(3m, body.Item.RemainingQty);

        await using (var db = host.CreateDbContext())
        {
            var stored = await db.SoldOutLogs.AsNoTracking().SingleAsync(x => x.Uid == log.Uid);
            Assert.Equal(SoldOutRules.StatusActive, stored.Status);
            var dish = await db.DishItems.AsNoTracking().SingleAsync(x => x.Uid == dishId);
            Assert.False(dish.IsSoldOut);
        }

        var dishes = await host.GetAsync<AdminListResponse<AdminDishDto>>("/api/Admin/dishes");
        Assert.False(dishes.Items.Single(item => item.Uid == dishId).IsSoldOut);

        // 对照：耗尽（5/5）审批后应翻 true
        var exhausted = await SeedLogAsync(host, await PickDishAsync(host, 1), SoldOutRules.StatusRequested, row =>
        {
            row.SoldOutType = SoldOutRules.TypeLimitedQty;
            row.LimitQty = 5m;
            row.SoldQty = 5m;
        });
        var (exhaustedStatus, exhaustedRaw) = await host.PostAsync($"/api/Admin/SoldOuts/{exhausted.Uid}/Approve", new { });
        Assert.Equal(HttpStatusCode.OK, exhaustedStatus);
        var exhaustedBody = KdsApiTestHost.Parse<AdminWriteResponse<AdminSoldOutLogDto>>(exhaustedRaw);
        Assert.True(exhaustedBody.Item.IsEffective);
        Assert.Equal(0m, exhaustedBody.Item.RemainingQty);
        await using (var db = host.CreateDbContext())
        {
            Assert.True((await db.DishItems.AsNoTracking().SingleAsync(x => x.Uid == exhausted.DishItemId)).IsSoldOut);
        }
    }

    // ── B9：恢复售卖（Active → Ended）+ 投影清除 + 日志 + 无回执 ───────────────────────────

    [Fact]
    public async Task B9_Release_active_row_ends_record_clears_projection_and_logs()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (dishId, detailId) = await PickActiveCookDetailAsync(host);
        await SetDishIsSoldOutAsync(host, dishId, false);

        // 走 KdsDirect 发起 → Active + IsSoldOut=true + 投影已重载
        await SetSoldOutModeAsync(host, "KdsDirect");
        var (createStatus, createRaw) = await host.PostAsync("/api/Admin/SoldOuts", new AdminSoldOutRequest
        {
            Items = [new AdminSoldOutItem { DishItemId = dishId, SoldOutType = "UntilManual" }],
            ReasonCode = 10,
        });
        Assert.Equal(HttpStatusCode.OK, createStatus);
        var created = KdsApiTestHost.Parse<AdminSoldOutResponse>(createRaw);
        var logUid = Assert.Single(created.Items).Uid;
        await using (var db = host.CreateDbContext())
        {
            Assert.True((await db.DishItems.AsNoTracking().SingleAsync(x => x.Uid == dishId)).IsSoldOut);
        }

        var beforeRelease = DateTimeOffset.Now.AddSeconds(-1);
        var (status, raw) = await host.PostAsync($"/api/Admin/SoldOuts/{logUid}/Release", new { });
        Assert.Equal(HttpStatusCode.OK, status);
        var body = KdsApiTestHost.Parse<AdminWriteResponse<AdminSoldOutLogDto>>(raw);
        Assert.Equal(logUid, body.Item.Uid);
        Assert.Equal(SoldOutRules.StatusEnded, body.Item.Status);
        Assert.Equal(SoldOutRules.EndManual, body.Item.EndReason);
        Assert.NotNull(body.Item.EndAt);
        Assert.InRange(body.Item.EndAt!.Value, beforeRelease, DateTimeOffset.Now.AddSeconds(2));
        Assert.False(body.Item.IsEffective);

        await using (var db = host.CreateDbContext())
        {
            var stored = await db.SoldOutLogs.AsNoTracking().SingleAsync(x => x.Uid == logUid);
            Assert.Equal(SoldOutRules.StatusEnded, stored.Status);
            Assert.Equal(SoldOutRules.EndManual, stored.EndReason);
            Assert.Equal(body.Item.EndAt, stored.EndAt);

            var dish = await db.DishItems.AsNoTracking().SingleAsync(x => x.Uid == dishId);
            Assert.False(dish.IsSoldOut);

            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(x => x.Action == ActionRelease);
            Assert.Equal("admin", operation.OperatorName);
            Assert.Equal($"SoldOutLog:{logUid:N}:Active->Ended", operation.AfterState);

            // 无出站回执（D7）：Outbox 只有 KdsDirect 发起时那条 Notify
            Assert.Equal(1, await db.OutboxMessages.AsNoTracking().CountAsync());
        }

        // 投影已清：/api/Admin/dishes + ActiveItems
        var dishes = await host.GetAsync<AdminListResponse<AdminDishDto>>("/api/Admin/dishes");
        Assert.False(dishes.Items.Single(item => item.Uid == dishId).IsSoldOut);
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        var cookTerminal = terminals.Items.First(terminal => terminal.VisibleStages.Contains("Cook"));
        var screen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{cookTerminal.Uid}/ActiveItems");
        Assert.False(screen.Details.Single(row => row.DetailId == detailId).IsSoldOut);
    }

    // ── B10：UntilTime Release 覆盖计划时刻 ────────────────────────────────────────────────

    [Fact]
    public async Task B10_Release_until_time_overrides_planned_end_at_with_actual_now()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishId = await PickDishAsync(host, 0);
        var planned = TruncateToSeconds(DateTimeOffset.Now).AddHours(2);
        var log = await SeedLogAsync(host, dishId, SoldOutRules.StatusActive, row =>
        {
            row.SoldOutType = SoldOutRules.TypeUntilTime;
            row.EndAt = planned;
        });

        var beforeRelease = TruncateToSeconds(DateTimeOffset.Now).AddSeconds(-1);
        var (status, raw) = await host.PostAsync($"/api/Admin/SoldOuts/{log.Uid}/Release", new { });

        Assert.Equal(HttpStatusCode.OK, status);
        var body = KdsApiTestHost.Parse<AdminWriteResponse<AdminSoldOutLogDto>>(raw);
        Assert.Equal(SoldOutRules.StatusEnded, body.Item.Status);
        Assert.Equal(SoldOutRules.EndManual, body.Item.EndReason);
        Assert.NotNull(body.Item.EndAt);
        // 实际结束时刻覆盖计划恢复时刻（远早于 planned）
        Assert.NotEqual(planned, body.Item.EndAt);
        Assert.InRange(body.Item.EndAt!.Value, beforeRelease, DateTimeOffset.Now.AddSeconds(2));

        await using var db = host.CreateDbContext();
        var stored = await db.SoldOutLogs.AsNoTracking().SingleAsync(x => x.Uid == log.Uid);
        Assert.Equal(body.Item.EndAt, stored.EndAt);
        Assert.Equal(SoldOutRules.EndManual, stored.EndReason);
    }

    // ── B11：撤回申请（Requested → Ended）──────────────────────────────────────────────────

    [Fact]
    public async Task B11_Release_requested_row_withdraws_request_without_outbox()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishId = await PickDishAsync(host, 0);
        var log = await SeedLogAsync(host, dishId, SoldOutRules.StatusRequested);

        var (status, raw) = await host.PostAsync($"/api/Admin/SoldOuts/{log.Uid}/Release", new { });

        Assert.Equal(HttpStatusCode.OK, status);
        var body = KdsApiTestHost.Parse<AdminWriteResponse<AdminSoldOutLogDto>>(raw);
        Assert.Equal(SoldOutRules.StatusEnded, body.Item.Status);
        Assert.Equal(SoldOutRules.EndManual, body.Item.EndReason);
        Assert.NotNull(body.Item.EndAt);

        await using var db = host.CreateDbContext();
        var stored = await db.SoldOutLogs.AsNoTracking().SingleAsync(x => x.Uid == log.Uid);
        Assert.Equal(SoldOutRules.StatusEnded, stored.Status);
        Assert.Equal(SoldOutRules.EndManual, stored.EndReason);
        Assert.Equal($"SoldOutLog:{log.Uid:N}:Requested->Ended",
            (await db.OperationLogs.AsNoTracking().SingleAsync(x => x.Action == ActionRelease)).AfterState);
        Assert.Equal(0, await db.OutboxMessages.AsNoTracking().CountAsync());
    }

    // ── B12：恢复售卖幂等（已 Ended 再 Release，不刷新 EndAt / 不增日志）────────────────────

    [Fact]
    public async Task B12_Release_twice_is_idempotent_and_never_refreshes_EndAt()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishId = await PickDishAsync(host, 0);
        var originalEndAt = TruncateToSeconds(DateTimeOffset.Now).AddMinutes(-30);
        var log = await SeedLogAsync(host, dishId, SoldOutRules.StatusEnded, row =>
        {
            row.EndAt = originalEndAt;
            row.EndReason = SoldOutRules.EndManual;
        });

        var (status, raw) = await host.PostAsync($"/api/Admin/SoldOuts/{log.Uid}/Release", new { });

        Assert.Equal(HttpStatusCode.OK, status);
        var body = KdsApiTestHost.Parse<AdminWriteResponse<AdminSoldOutLogDto>>(raw);
        Assert.Equal(SoldOutRules.StatusEnded, body.Item.Status);
        Assert.Equal(originalEndAt, body.Item.EndAt);

        await using var db = host.CreateDbContext();
        Assert.Equal(originalEndAt, (await db.SoldOutLogs.AsNoTracking().SingleAsync(x => x.Uid == log.Uid)).EndAt);
        Assert.Equal(0, await db.OperationLogs.AsNoTracking().CountAsync(x => x.Action == ActionRelease));
    }

    // ── B14：越权（无 Cookie / Viewer / 缺 CSRF）─────────────────────────────────────────────

    [Fact]
    public async Task B14_Approve_and_Release_enforce_session_permission_and_csrf()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await host.SeedAccountAsync("viewer1", Password, accountType: "Admin", role: "Viewer");
        var dishId = await PickDishAsync(host, 0);
        var log = await SeedLogAsync(host, dishId, SoldOutRules.StatusRequested);

        // 1) 无 Cookie → 401 AUTH_REQUIRED
        using var anonymous = host.CreateAnonymousClient();
        anonymous.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        foreach (var action in new[] { "Approve", "Release" })
        {
            using var response = await anonymous.PostAsync($"/api/Admin/SoldOuts/{log.Uid}/{action}", JsonContent.Create(new { }));
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("AUTH_REQUIRED", error.ErrorCode);
        }

        // 2) Viewer 会话 + CSRF → 403 FORBIDDEN MissingPermission:VOID_SOLD_OUT_RECOVER
        using var viewer = host.CreateAnonymousClient();
        viewer.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        var login = await LoginAsync(viewer, "viewer1", Password);
        Assert.Equal(HttpStatusCode.OK, login.Status);
        foreach (var action in new[] { "Approve", "Release" })
        {
            using var response = await viewer.PostAsync($"/api/Admin/SoldOuts/{log.Uid}/{action}", JsonContent.Create(new { }));
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("FORBIDDEN", error.ErrorCode);
            Assert.Equal("MissingPermission:VOID_SOLD_OUT_RECOVER", error.Reason);
        }

        // Viewer 读列表放行（B15 后半）
        using (var viewerList = await viewer.GetAsync("/api/Admin/SoldOuts?businessDate=all"))
        {
            Assert.Equal(HttpStatusCode.OK, viewerList.StatusCode);
        }

        // 3) 有会话但缺 X-Kds-Request → 403 MissingCsrfHeader
        var ownerNoCsrf = host.CreateClientWithSession(login.Token!, includeCsrfHeader: false);
        foreach (var action in new[] { "Approve", "Release" })
        {
            using var response = await ownerNoCsrf.PostAsync($"/api/Admin/SoldOuts/{log.Uid}/{action}", JsonContent.Create(new { }));
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("FORBIDDEN", error.ErrorCode);
            Assert.Equal("MissingCsrfHeader", error.Reason);
        }

        // 库不变
        await using (var db = host.CreateDbContext())
        {
            var stored = await db.SoldOutLogs.AsNoTracking().SingleAsync(x => x.Uid == log.Uid);
            Assert.Equal(SoldOutRules.StatusRequested, stored.Status);
            Assert.Equal(0, await db.OperationLogs.AsNoTracking().CountAsync(x => x.Action != "I18nSelfCheck" && x.Action != "RoutingSelfCheck"));
        }
    }

    // ── B15：读端点门禁 ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task B15_List_endpoint_requires_admin_session()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        using var anonymous = host.CreateAnonymousClient();
        using (var response = await anonymous.GetAsync("/api/Admin/SoldOuts"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("AUTH_REQUIRED", error.ErrorCode);
        }

        // 带会话（Owner 默认 Client）→ 200
        var list = await host.GetAsync<AdminListResponse<AdminSoldOutLogDto>>("/api/Admin/SoldOuts");
        Assert.Equal("OK", list.ErrorCode);
        Assert.Equal(0, list.Total);
        Assert.Empty(list.Items);
    }

    // ── B16：列表筛选 + 分页 + 参数校验 ────────────────────────────────────────────────────

    [Fact]
    public async Task B16_List_filters_pages_clamps_and_validates_parameters()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (storeId, startHour) = await LoadStoreAsync(host);
        var dishA = await PickDishAsync(host, 0);
        var dishB = await PickDishAsync(host, 1);
        var today = BusinessDateOf(DateTimeOffset.Now, startHour);
        var yesterday = today.AddDays(-1);
        var statuses = new[]
        {
            SoldOutRules.StatusRequested, SoldOutRules.StatusActive, SoldOutRules.StatusRejected, SoldOutRules.StatusEnded,
        };
        var types = new[] { SoldOutRules.TypeUntilManual, SoldOutRules.TypeUntilTime, SoldOutRules.TypeLimitedQty };

        // 造 205 行：跨 2 营业日 / 4 态 / 3 类型；今日 105 行（其中 Active 27 行），昨日 100 行
        var seeded = new List<SoldOutLog>(205);
        var now = TruncateToSeconds(DateTimeOffset.Now);
        for (var i = 0; i < 205; i++)
        {
            var isToday = i < 105;
            var status = statuses[i % 4];
            seeded.Add(new SoldOutLog
            {
                Uid = Guid.NewGuid(),
                StoreId = storeId,
                DishItemId = i % 2 == 0 ? dishA : dishB,
                DishTypeId = null,
                DishNameSnapshot = "菜_" + i.ToString("D3", CultureInfo.InvariantCulture),
                SoldOutType = types[i % 3],
                LimitQty = types[i % 3] == SoldOutRules.TypeLimitedQty ? 5m : null,
                SoldQty = 0m,
                ReasonCode = 0,
                Remark = null,
                StartAt = now.AddMinutes(-i),
                EndAt = null,
                EndReason = null,
                Status = status,
                RequestedBy = "COOK-01",
                RequestedFrom = "Admin",
                ApprovedBy = null,
                ApprovedAt = null,
                BusinessDate = isToday ? today : yesterday,
                CreatedAt = now.AddMinutes(-i),
                UpdatedAt = now.AddMinutes(-i),
                IsDeleted = false,
            });
        }

        await using (var db = host.CreateDbContext())
        {
            db.SoldOutLogs.AddRange(seeded);
            await db.SaveChangesAsync();
        }

        var todayText = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // ① businessDate + status=Active：只回当日 Active
        var activeToday = await host.GetAsync<AdminListResponse<AdminSoldOutLogDto>>(
            $"/api/Admin/SoldOuts?businessDate={todayText}&status=Active&pageSize=200");
        var expectedActiveToday = seeded.Where(x => x.BusinessDate == today && x.Status == SoldOutRules.StatusActive).ToList();
        Assert.Equal(expectedActiveToday.Count, activeToday.Total);
        Assert.Equal(expectedActiveToday.Count, activeToday.Items.Count);
        Assert.All(activeToday.Items, item =>
        {
            Assert.Equal(SoldOutRules.StatusActive, item.Status);
            Assert.Equal(todayText, item.BusinessDate);
        });

        // 排序：BusinessDate DESC, Status ASC, Uid ASC（同状态内 Uid 升序）
        var sameDayActive = activeToday.Items.Select(item => item.Uid.ToString()).ToList();
        Assert.Equal(sameDayActive.OrderBy(uid => uid, StringComparer.Ordinal).ToList(), sameDayActive);

        // ② pageSize=500 夹到 200；page=2 取余 5 行；Total=205
        var clamped = await host.GetAsync<AdminListResponse<AdminSoldOutLogDto>>(
            "/api/Admin/SoldOuts?businessDate=all&pageSize=500&page=1");
        Assert.Equal(205, clamped.Total);
        Assert.Equal(200, clamped.Items.Count);
        var secondPage = await host.GetAsync<AdminListResponse<AdminSoldOutLogDto>>(
            "/api/Admin/SoldOuts?businessDate=all&pageSize=500&page=2");
        Assert.Equal(205, secondPage.Total);
        Assert.Equal(5, secondPage.Items.Count);
        // 两页无重叠
        Assert.Empty(clamped.Items.Select(x => x.Uid).Intersect(secondPage.Items.Select(x => x.Uid)));

        // 两页整体满足 BusinessDate DESC（今日在前，昨日在后）
        Assert.Equal(105, clamped.Items.Count(item => item.BusinessDate == todayText));

        // ③ soldOutType / dishItemId / keyword 筛选
        var limited = await host.GetAsync<AdminListResponse<AdminSoldOutLogDto>>(
            "/api/Admin/SoldOuts?businessDate=all&soldOutType=LimitedQty&pageSize=200");
        Assert.All(limited.Items, item =>
        {
            Assert.Equal(SoldOutRules.TypeLimitedQty, item.SoldOutType);
            Assert.Equal(5m, item.LimitQty);
            Assert.Equal(5m, item.RemainingQty);
        });
        Assert.Equal(seeded.Count(x => x.SoldOutType == SoldOutRules.TypeLimitedQty), limited.Total);

        var byDish = await host.GetAsync<AdminListResponse<AdminSoldOutLogDto>>(
            $"/api/Admin/SoldOuts?businessDate=all&dishItemId={dishB}&pageSize=200");
        Assert.Equal(seeded.Count(x => x.DishItemId == dishB), byDish.Total);
        Assert.All(byDish.Items, item => Assert.Equal(dishB, item.DishItemId));

        var byKeyword = await host.GetAsync<AdminListResponse<AdminSoldOutLogDto>>(
            "/api/Admin/SoldOuts?businessDate=all&keyword=菜_00&pageSize=200");
        Assert.True(byKeyword.Total > 0);
        Assert.All(byKeyword.Items, item => Assert.Contains("菜_00", item.DishName, StringComparison.Ordinal));

        // 按 ItemCode 命中（子查询）
        var dishCodes = await host.GetAsync<AdminListResponse<AdminDishDto>>("/api/Admin/dishes");
        var codeA = dishCodes.Items.Single(item => item.Uid == dishA).ItemCode;
        var byCode = await host.GetAsync<AdminListResponse<AdminSoldOutLogDto>>(
            $"/api/Admin/SoldOuts?businessDate=all&keyword={Uri.EscapeDataString(codeA)}&pageSize=200");
        Assert.True(byCode.Total >= seeded.Count(x => x.DishItemId == dishA));
        Assert.Contains(byCode.Items, item => item.DishItemId == dishA && item.ItemCode == codeA);
        Assert.All(byCode.Items, item => Assert.Contains(codeA, item.ItemCode ?? string.Empty, StringComparison.OrdinalIgnoreCase));

        // 不存在的 dishItemId → 200 空列表
        var unknownDish = await host.GetAsync<AdminListResponse<AdminSoldOutLogDto>>(
            $"/api/Admin/SoldOuts?businessDate=all&dishItemId={Guid.NewGuid()}");
        Assert.Equal(0, unknownDish.Total);
        Assert.Empty(unknownDish.Items);

        // ④ 非法参数 → 400 VALIDATION_FAILED + 对应 Reason
        await AssertListFailsAsync(host, "/api/Admin/SoldOuts?page=0", "InvalidPage");
        await AssertListFailsAsync(host, "/api/Admin/SoldOuts?pageSize=0", "InvalidPageSize");
        await AssertListFailsAsync(host, "/api/Admin/SoldOuts?businessDate=2026/12/27", "InvalidBusinessDate");
        await AssertListFailsAsync(host, "/api/Admin/SoldOuts?status=Foo", "InvalidStatus");
        await AssertListFailsAsync(host, "/api/Admin/SoldOuts?soldOutType=Foo", "InvalidSoldOutType");
        await AssertListFailsAsync(host, "/api/Admin/SoldOuts?dishItemId=not-a-guid", "InvalidDishItemId");
        await AssertListFailsAsync(host, "/api/Admin/SoldOuts?keyword=" + new string('长', 65), "KeywordTooLong");
    }

    // ── B17：列表 RemainingQty / IsEffective / ItemCode 补查 ────────────────────────────────

    [Fact]
    public async Task B17_List_derives_remaining_qty_is_effective_and_item_code()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishId = await PickDishAsync(host, 0);
        var code = await GetDishCodeAsync(host, dishId);

        var exhausted = await SeedLogAsync(host, dishId, SoldOutRules.StatusActive, row =>
        {
            row.SoldOutType = SoldOutRules.TypeLimitedQty;
            row.LimitQty = 5m;
            row.SoldQty = 5m;
        });
        var partial = await SeedLogAsync(host, dishId, SoldOutRules.StatusActive, row =>
        {
            row.SoldOutType = SoldOutRules.TypeLimitedQty;
            row.LimitQty = 5m;
            row.SoldQty = 2m;
        });
        var manual = await SeedLogAsync(host, dishId, SoldOutRules.StatusActive);

        var list = await host.GetAsync<AdminListResponse<AdminSoldOutLogDto>>(
            $"/api/Admin/SoldOuts?businessDate=all&dishItemId={dishId}&pageSize=200");
        Assert.Equal(3, list.Total);
        var byUid = list.Items.ToDictionary(item => item.Uid);

        var exhaustedDto = byUid[exhausted.Uid];
        Assert.Equal(0m, exhaustedDto.RemainingQty);
        Assert.True(exhaustedDto.IsEffective);
        Assert.Equal(code, exhaustedDto.ItemCode);
        Assert.Equal(SoldOutRules.TypeLimitedQty, exhaustedDto.SoldOutType);

        var partialDto = byUid[partial.Uid];
        Assert.Equal(3m, partialDto.RemainingQty);
        Assert.False(partialDto.IsEffective);

        var manualDto = byUid[manual.Uid];
        Assert.Null(manualDto.RemainingQty);
        Assert.True(manualDto.IsEffective);
        Assert.Null(manualDto.LimitQty);
    }

    // ── B18：PosOnly 拒（管理端）───────────────────────────────────────────────────────────

    [Fact]
    public async Task B18_PosOnly_mode_rejects_admin_SoldOut_without_writing()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishId = await PickDishAsync(host, 0);
        await SetSoldOutModeAsync(host, "PosOnly");

        var (status, raw) = await host.PostAsync("/api/Admin/SoldOuts", new AdminSoldOutRequest
        {
            Items = [new AdminSoldOutItem { DishItemId = dishId, SoldOutType = "UntilManual" }],
            ReasonCode = 10,
        });

        Assert.Equal(HttpStatusCode.Conflict, status);
        var error = KdsApiTestHost.Parse<ApiError>(raw);
        Assert.Equal("SOLD_OUT_POS_ONLY", error.ErrorCode);

        await using var db = host.CreateDbContext();
        Assert.Equal(0, await db.SoldOutLogs.AsNoTracking().CountAsync());
        Assert.Equal(0, await db.OutboxMessages.AsNoTracking().CountAsync());
        Assert.False((await db.DishItems.AsNoTracking().SingleAsync(x => x.Uid == dishId)).IsSoldOut);
    }

    // ── B21：能力位关闭（SupportsSoldOut=false）→ 本地生效、不入队 ─────────────────────────

    [Fact]
    public async Task B21_SupportsSoldOut_false_applies_locally_without_outbox_for_both_modes()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        foreach (var mode in new[] { "PosConfirm", "KdsDirect" })
        {
            await SetSoldOutModeAsync(host, mode);
            var manualDishId = await PickDishAsync(host, mode == "PosConfirm" ? 0 : 1);
            await SetDishIsSoldOutAsync(host, manualDishId, false);
            var limitedDishId = await PickDishAsync(host, mode == "PosConfirm" ? 2 : 3);
            await SetDishIsSoldOutAsync(host, limitedDishId, false);

            using var scope = host.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<KdsDbContext>();
            var service = new AdminOutboxService(
                db,
                scope.ServiceProvider.GetRequiredService<MasterSnapshot>(),
                scope.ServiceProvider.GetRequiredService<RevisionJournal>(),
                Options.Create(new PosCapabilities { SupportsSoldOut = false }),
                NullLogger<AdminOutboxService>.Instance,
                new ReportDirtyTracker());

            var outcome = await service.SoldOutAsync(
                new AdminSoldOutRequest
                {
                    Items =
                    [
                        new AdminSoldOutItem { DishItemId = manualDishId, SoldOutType = "UntilManual" },
                        new AdminSoldOutItem { DishItemId = limitedDishId, SoldOutType = "LimitedQty", LimitQty = 5m },
                    ],
                    ReasonCode = 10,
                    RequestedBy = "COOK-01",
                },
                DateTimeOffset.Now);

            Assert.True(outcome.IsSuccess, outcome.Error?.ErrorMessage);
            var response = outcome.Value!;
            Assert.Equal("OK", response.ErrorCode);
            Assert.True(response.LocalOnly);
            Assert.Null(response.EventType);
            Assert.Null(response.OutboxUid);
            Assert.Null(response.IdempotencyKey);
            Assert.Equal(2, response.Items.Count);
            Assert.All(response.Items, item => Assert.Equal(SoldOutRules.StatusActive, item.Status));
            // D3：UntilManual 生效；LimitedQty 未耗尽不算已沽清
            Assert.True(response.Items[0].IsEffective);
            Assert.False(response.Items[1].IsEffective);

            await using var verifyDb = host.CreateDbContext();
            Assert.Equal(0, await verifyDb.OutboxMessages.AsNoTracking().CountAsync());
            Assert.Equal(0, await verifyDb.OperationLogs.AsNoTracking().CountAsync(x => x.Action != "I18nSelfCheck" && x.Action != "RoutingSelfCheck"));

            var manualLog = await verifyDb.SoldOutLogs.AsNoTracking()
                .SingleAsync(x => x.DishItemId == manualDishId);
            Assert.Equal(SoldOutRules.StatusActive, manualLog.Status);
            Assert.Equal("COOK-01", manualLog.ApprovedBy);
            Assert.NotNull(manualLog.ApprovedAt);
            Assert.True((await verifyDb.DishItems.AsNoTracking().SingleAsync(x => x.Uid == manualDishId)).IsSoldOut);

            var limitedLog = await verifyDb.SoldOutLogs.AsNoTracking()
                .SingleAsync(x => x.DishItemId == limitedDishId);
            Assert.Equal(SoldOutRules.StatusActive, limitedLog.Status);
            Assert.False((await verifyDb.DishItems.AsNoTracking().SingleAsync(x => x.Uid == limitedDishId)).IsSoldOut);
        }
    }

    // ── B22：跨字段校验（V5–V10）────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("LimitedQty", null, null, "LimitQtyRequired")]
    [InlineData("UntilTime", null, null, "EndAtRequired")]
    [InlineData("UntilTime", -300, null, "EndAtNotFuture")]
    [InlineData("UntilManual", null, 3, "LimitQtyNotAllowed")]
    [InlineData("UntilManual", 300, null, "EndAtNotAllowed")]
    [InlineData("LimitedQty", null, 0, "LimitQtyNotPositive")]
    public async Task B22_SoldOut_cross_field_validation_short_circuits_with_400(
        string soldOutType,
        int? endAtOffsetSeconds,
        int? limitQty,
        string expectedReason)
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishId = await PickDishAsync(host, 0);
        await SetSoldOutModeAsync(host, "KdsDirect");

        var request = new AdminSoldOutRequest
        {
            Items =
            [
                new AdminSoldOutItem
                {
                    DishItemId = dishId,
                    SoldOutType = soldOutType,
                    EndAt = endAtOffsetSeconds is { } offset ? DateTimeOffset.Now.AddSeconds(offset) : null,
                    LimitQty = limitQty,
                },
            ],
        };

        var (status, raw) = await host.PostAsync("/api/Admin/SoldOuts", request);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        var error = KdsApiTestHost.Parse<ApiError>(raw);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Equal(expectedReason, error.Reason);

        await using var db = host.CreateDbContext();
        Assert.Equal(0, await db.SoldOutLogs.AsNoTracking().CountAsync());
        Assert.Equal(0, await db.OutboxMessages.AsNoTracking().CountAsync());
        Assert.False((await db.DishItems.AsNoTracking().SingleAsync(x => x.Uid == dishId)).IsSoldOut);
    }

    // ── B23：重复发起（已有 Active）→ 409，整单原子拒绝 ────────────────────────────────────

    [Fact]
    public async Task B23_Existing_active_target_rejects_whole_batch_atomically()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var activeDishId = await PickDishAsync(host, 0);
        var freshDishId = await PickDishAsync(host, 1);
        await SeedLogAsync(host, activeDishId, SoldOutRules.StatusActive);
        var freshBefore = await ReadDishAsync(host, freshDishId);

        var (status, raw) = await host.PostAsync("/api/Admin/SoldOuts", new AdminSoldOutRequest
        {
            Items =
            [
                new AdminSoldOutItem { DishItemId = freshDishId, SoldOutType = "UntilManual" },
                new AdminSoldOutItem { DishItemId = activeDishId, SoldOutType = "UntilManual" },
            ],
            ReasonCode = 10,
        });

        Assert.Equal(HttpStatusCode.Conflict, status);
        var error = KdsApiTestHost.Parse<ApiError>(raw);
        Assert.Equal("SOLD_OUT_ALREADY_ACTIVE", error.ErrorCode);
        Assert.Equal("DishItemId:" + activeDishId, error.Reason);

        await using var db = host.CreateDbContext();
        // 整单不写：批量里的另一品项也不落行/不入队/不翻 IsSoldOut
        Assert.Equal(1, await db.SoldOutLogs.AsNoTracking().CountAsync());
        Assert.False(await db.SoldOutLogs.AsNoTracking().AnyAsync(x => x.DishItemId == freshDishId));
        Assert.Equal(0, await db.OutboxMessages.AsNoTracking().CountAsync());
        var freshAfter = await db.DishItems.AsNoTracking().SingleAsync(x => x.Uid == freshDishId);
        Assert.Equal(freshBefore.IsSoldOut, freshAfter.IsSoldOut);
        Assert.Equal(freshBefore.UpdatedAt, freshAfter.UpdatedAt);
    }

    // ── B24：批量部分目标不存在 → 整单不写 ─────────────────────────────────────────────────

    [Fact]
    public async Task B24_Batch_with_missing_target_writes_nothing()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishId = await PickDishAsync(host, 0);

        var (status, raw) = await host.PostAsync("/api/Admin/SoldOuts", new AdminSoldOutRequest
        {
            Items =
            [
                new AdminSoldOutItem { DishItemId = dishId, SoldOutType = "UntilManual" },
                new AdminSoldOutItem { ItemCode = "NO-SUCH-CODE", SoldOutType = "UntilManual" },
            ],
        });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        var error = KdsApiTestHost.Parse<ApiError>(raw);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Equal("TargetNotFound:ItemCode=NO-SUCH-CODE", error.Reason);

        await using var db = host.CreateDbContext();
        Assert.Equal(0, await db.SoldOutLogs.AsNoTracking().CountAsync());
        Assert.Equal(0, await db.OutboxMessages.AsNoTracking().CountAsync());
    }

    // ── B25：KdsDirect 收口旧 Requested + Notify 回执 + 响应形状 ───────────────────────────

    [Fact]
    public async Task B25_KdsDirect_closes_existing_requested_and_returns_sold_out_response()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishId = await PickDishAsync(host, 0);
        await SetDishIsSoldOutAsync(host, dishId, false);
        var oldRequested = await SeedLogAsync(host, dishId, SoldOutRules.StatusRequested, row =>
        {
            row.RequestedFrom = "Admin";
            row.RequestedBy = "COOK-01";
        });

        await SetSoldOutModeAsync(host, "KdsDirect");
        var (status, raw) = await host.PostAsync("/api/Admin/SoldOuts", new AdminSoldOutRequest
        {
            Items = [new AdminSoldOutItem { DishItemId = dishId, SoldOutType = "UntilManual" }],
            ReasonCode = 10,
            Remark = "食材售罄",
            RequestedBy = "COOK-02",
        });

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<AdminSoldOutResponse>(raw);
        Assert.Equal("OK", response.ErrorCode);
        Assert.False(response.LocalOnly);
        Assert.Equal("Item.SoldOutRequest", response.EventType);
        Assert.NotNull(response.OutboxUid);
        Assert.StartsWith("Item.SoldOutRequest:", response.IdempotencyKey, StringComparison.Ordinal);
        var item = Assert.Single(response.Items);
        Assert.Equal(dishId, item.DishItemId);
        Assert.Equal(SoldOutRules.StatusActive, item.Status);
        Assert.Equal(SoldOutRules.TypeUntilManual, item.SoldOutType);
        Assert.Null(item.LimitQty);
        Assert.True(item.IsEffective);
        Assert.False(string.IsNullOrEmpty(item.ItemCode));
        Assert.False(string.IsNullOrEmpty(item.DishName));
        Assert.NotEqual(oldRequested.Uid, item.Uid);

        await using var db = host.CreateDbContext();
        var logs = await db.SoldOutLogs.AsNoTracking()
            .Where(x => x.DishItemId == dishId)
            .ToListAsync();
        Assert.Equal(2, logs.Count);

        var closed = logs.Single(x => x.Uid == oldRequested.Uid);
        Assert.Equal(SoldOutRules.StatusEnded, closed.Status);
        Assert.Equal(SoldOutRules.EndManual, closed.EndReason);
        Assert.NotNull(closed.EndAt);

        var created = logs.Single(x => x.Uid == item.Uid);
        Assert.Equal(SoldOutRules.StatusActive, created.Status);
        Assert.Equal("COOK-02", created.ApprovedBy);
        Assert.NotNull(created.ApprovedAt);
        Assert.Equal("Admin", created.RequestedFrom);

        Assert.True((await db.DishItems.AsNoTracking().SingleAsync(x => x.Uid == dishId)).IsSoldOut);

        var message = await db.OutboxMessages.AsNoTracking().SingleAsync(x => x.EventType == "Item.SoldOutRequest");
        Assert.Equal(response.OutboxUid, message.Uid);
        Assert.Equal(response.IdempotencyKey, message.IdempotencyKey);
        using var payload = JsonDocument.Parse(message.Payload);
        Assert.Equal("Notify", payload.RootElement.GetProperty("Mode").GetString());
    }

    // ── PosConfirm 发起：Requested + Request 回执 + 响应形状 ────────────────────────────────

    [Fact]
    public async Task SoldOut_pos_confirm_creates_requested_with_request_mode_and_response_items()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishId = await PickDishAsync(host, 0);
        var code = await GetDishCodeAsync(host, dishId);

        var (status, raw) = await host.PostAsync("/api/Admin/SoldOuts", new AdminSoldOutRequest
        {
            Items = [new AdminSoldOutItem { DishItemId = dishId, SoldOutType = "UntilManual" }],
            ReasonCode = 20,
            RequestedBy = "COOK-01",
        });

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<AdminSoldOutResponse>(raw);
        Assert.False(response.LocalOnly);
        Assert.Equal("Item.SoldOutRequest", response.EventType);
        var item = Assert.Single(response.Items);
        Assert.Equal(SoldOutRules.StatusRequested, item.Status);
        Assert.False(item.IsEffective);
        Assert.Equal(code, item.ItemCode);

        await using var db = host.CreateDbContext();
        var log = await db.SoldOutLogs.AsNoTracking().SingleAsync(x => x.Uid == item.Uid);
        Assert.Equal(SoldOutRules.StatusRequested, log.Status);
        Assert.Equal("Admin", log.RequestedFrom);
        Assert.Null(log.ApprovedBy);
        Assert.Null(log.ApprovedAt);
        Assert.Equal(20, log.ReasonCode);
        Assert.False((await db.DishItems.AsNoTracking().SingleAsync(x => x.Uid == dishId)).IsSoldOut);

        var message = await db.OutboxMessages.AsNoTracking().SingleAsync(x => x.EventType == "Item.SoldOutRequest");
        Assert.Equal(response.OutboxUid, message.Uid);
        Assert.Equal(response.IdempotencyKey, message.IdempotencyKey);
        using var payload = JsonDocument.Parse(message.Payload);
        Assert.Equal("Request", payload.RootElement.GetProperty("Mode").GetString());
    }

    // ── 夹具 ──────────────────────────────────────────────────────────────────────────────

    private static async Task AssertListFailsAsync(KdsApiTestHost host, string path, string expectedReason)
    {
        using var response = await host.Client.GetAsync(path);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = KdsApiTestHost.Parse<ApiError>(raw);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Equal(expectedReason, error.Reason);
    }

    private static async Task<(string StoreId, int BusinessDayStartHour)> LoadStoreAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        var store = await db.StoreConfigs.AsNoTracking().OrderBy(x => x.Uid).FirstAsync();
        return (store.StoreId, store.BusinessDayStartHour);
    }

    private static async Task SetSoldOutModeAsync(KdsApiTestHost host, string mode)
    {
        await using var db = host.CreateDbContext();
        var store = await db.StoreConfigs.OrderBy(x => x.Uid).FirstAsync();
        store.SoldOutMode = mode;
        await db.SaveChangesAsync();
    }

    private static async Task<Guid> PickDishAsync(KdsApiTestHost host, int index)
    {
        await using var db = host.CreateDbContext();
        var ids = await db.DishItems.AsNoTracking()
            .Where(item => !item.IsDeleted && item.IsEnabled)
            .OrderBy(item => item.Uid)
            .Select(item => item.Uid)
            .ToListAsync();
        return ids[index % ids.Count];
    }

    private static async Task<string> GetDishCodeAsync(KdsApiTestHost host, Guid dishId)
    {
        await using var db = host.CreateDbContext();
        return await db.DishItems.AsNoTracking()
            .Where(item => item.Uid == dishId)
            .Select(item => item.ItemCode)
            .FirstAsync();
    }

    private static async Task<DishItem> ReadDishAsync(KdsApiTestHost host, Guid dishId)
    {
        await using var db = host.CreateDbContext();
        return await db.DishItems.AsNoTracking().SingleAsync(item => item.Uid == dishId);
    }

    private static async Task SetDishIsSoldOutAsync(KdsApiTestHost host, Guid dishId, bool isSoldOut)
    {
        await using var db = host.CreateDbContext();
        var dish = await db.DishItems.FirstAsync(item => item.Uid == dishId);
        if (dish.IsSoldOut != isSoldOut)
        {
            dish.IsSoldOut = isSoldOut;
            await db.SaveChangesAsync();
        }

        // 让内存投影与库一致（种子默认 IsSoldOut=false，这里显式重载一次避免用例互相影响）
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        await using var loadDb = host.CreateDbContext();
        snapshot.Load(await SnapshotLoader.LoadAsync(loadDb, DateTimeOffset.Now));
    }

    private static async Task<(Guid DishItemId, Guid DetailId)> PickActiveCookDetailAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        var orderIds = await db.OrderHeaders.AsNoTracking()
            .Where(order => !order.IsDeleted && order.OrderStatus != OrderStatus.Archived)
            .Select(order => order.OrderId)
            .ToListAsync();
        var detail = await db.OrderDetails.AsNoTracking()
            .Where(row => !row.IsDeleted
                && orderIds.Contains(row.OrderId)
                && row.WorkflowStage == WorkflowStage.Cook
                && row.DishItemId != null)
            .OrderBy(row => row.DetailId)
            .FirstAsync();
        return (detail.DishItemId!.Value, detail.DetailId);
    }

    /// <summary>造一行 <c>SoldOutLog</c>（默认 Today 的营业日、当前店、当前时刻）。</summary>
    private static async Task<SoldOutLog> SeedLogAsync(
        KdsApiTestHost host,
        Guid dishItemId,
        string status,
        Action<SoldOutLog>? configure = null)
    {
        var (storeId, startHour) = await LoadStoreAsync(host);
        var now = TruncateToSeconds(DateTimeOffset.Now);
        Guid? dishTypeId;
        await using (var readDb = host.CreateDbContext())
        {
            dishTypeId = await readDb.DishItems.AsNoTracking()
                .Where(item => item.Uid == dishItemId)
                .Select(item => item.DishTypeId)
                .FirstOrDefaultAsync();
        }

        var log = new SoldOutLog
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            DishItemId = dishItemId,
            DishTypeId = dishTypeId,
            DishNameSnapshot = "测试菜",
            SoldOutType = SoldOutRules.TypeUntilManual,
            LimitQty = null,
            SoldQty = 0m,
            ReasonCode = 10,
            Remark = null,
            StartAt = now.AddMinutes(-30),
            EndAt = null,
            EndReason = null,
            Status = status,
            RequestedBy = "COOK-01",
            RequestedFrom = "Admin",
            ApprovedBy = status == SoldOutRules.StatusActive ? "manager" : null,
            ApprovedAt = status == SoldOutRules.StatusActive ? now.AddMinutes(-10) : null,
            BusinessDate = BusinessDateOf(now, startHour),
            CreatedAt = now.AddMinutes(-30),
            UpdatedAt = now.AddMinutes(-10),
            IsDeleted = false,
        };
        configure?.Invoke(log);

        await using var db = host.CreateDbContext();
        db.SoldOutLogs.Add(log);
        await db.SaveChangesAsync();
        return log;
    }

    private static DateOnly BusinessDateOf(DateTimeOffset at, int startHour)
    {
        var local = at.LocalDateTime;
        var date = DateOnly.FromDateTime(local);
        return local.Hour < startHour ? date.AddDays(-1) : date;
    }

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value) =>
        new(value.Year, value.Month, value.Day, value.Hour, value.Minute, value.Second, value.Offset);

    private sealed record LoginAttempt(HttpStatusCode Status, string? Token);

    private static async Task<LoginAttempt> LoginAsync(HttpClient client, string userName, string password)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/Login")
        {
            Content = JsonContent.Create(new AuthLoginRequest(userName, password)),
        };
        request.Headers.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        using var response = await client.SendAsync(request);
        var setCookie = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.FirstOrDefault() : null;
        var token = setCookie is null ? null : ExtractCookieToken(setCookie);
        return new LoginAttempt(response.StatusCode, token);
    }

    private static string ExtractCookieToken(string setCookie)
    {
        var first = setCookie.Split(';')[0].Trim();
        var index = first.IndexOf('=');
        return first[(index + 1)..];
    }
}
