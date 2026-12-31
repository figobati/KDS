namespace Kds.Api.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kds.Api.Contracts;
using Kds.Api.Outbox;
using Kds.Api.Realtime;
using Kds.Api.Reporting;
using Kds.Api.Services;
using Kds.Api.Snapshot;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Core.Engine;
using Kds.Core.Reference;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

/// <summary>
/// 沽清/报损卡 7（设计 <c>docs/Design/sold-out-void.md</c> §9.1–§9.3 / §12）：屏端「做不了」
/// <c>POST /api/Terminal/{id}/UnableToCook</c> + 屏端沽清 <c>POST /api/Terminal/{id}/SoldOut</c> +
/// <c>GET /api/Terminal/{id}/SoldOutCandidates</c> + 离线别名 <c>Action=ItemUnableToCook</c> + <c>/Config</c> 4 字段。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite 迁移 + 真种子），断言一律看接口响应 + <c>OrderDetail</c> / <c>SoldOutLog</c> /
/// <c>OperationLog</c> / <c>OutboxMessage</c> 表；边界编号对应设计 §12（B20–B21、B46–B49 属本卡范围）。
/// </remarks>
public sealed class KitchenActionEndpointTests
{
    private const string PrepScreenCode = "SCR-PREP-01";
    private const string CookScreenCode = "SCR-COOK-01";
    private const string BarScreenCode = "SCR-BAR-01";

    // ── B46：屏端做不了不改数量（红线断言 Qty/CompletedQty/CancelledQty/Version 原值）─────────────

    [Fact]
    public async Task B46_Terminal_UnableToCook_enqueues_receipt_without_changing_any_quantity()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminalId = await ResolveTerminalIdAsync(host, PrepScreenCode);
        var detail = await PickDetailAsync(host, WorkflowStage.Prep);
        var header = await ReadHeaderAsync(host, detail.OrderId);
        var client = host.CreateAnonymousClient();
        var clientEventId = Guid.NewGuid();

        var (status, raw) = await PostScreenAsync(
            client,
            $"/api/Terminal/{terminalId}/UnableToCook",
            new TerminalUnableToCookRequest
            {
                DetailId = detail.DetailId,
                Reason = "  鲈鱼已售完  ",
                RequestedBy = "张师傅",
                ClientEventId = clientEventId,
            });

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<AdminOutboxResponse>(raw);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Item.UnableToCook", response.EventType);
        Assert.Equal(detail.DetailId, response.DetailId);
        Assert.NotEqual(Guid.Empty, response.OutboxUid);
        var idempotencyPrefix = $"Item.UnableToCook:{detail.DetailId}:";
        Assert.StartsWith(idempotencyPrefix, response.IdempotencyKey, StringComparison.Ordinal);
        var operationUid = Guid.Parse(response.IdempotencyKey[idempotencyPrefix.Length..]);

        await using (var db = host.CreateDbContext())
        {
            var message = await db.OutboxMessages.AsNoTracking()
                .SingleAsync(row => row.EventType == "Item.UnableToCook");
            Assert.Equal(response.OutboxUid, message.Uid);
            Assert.Equal(response.IdempotencyKey, message.IdempotencyKey);
            Assert.Equal("Pending", message.Status);

            using (var payload = JsonDocument.Parse(message.Payload))
            {
                var root = payload.RootElement;
                Assert.Equal(header.PosOrderNo, root.GetProperty("PosOrderNo").GetString());
                Assert.Equal(detail.LineNo, root.GetProperty("LineNo").GetInt32());
                Assert.Equal(detail.DetailId, root.GetProperty("DetailId").GetGuid());
                Assert.Equal("鲈鱼已售完", root.GetProperty("Reason").GetString());
                Assert.Equal("张师傅", root.GetProperty("RequestedBy").GetString());
                Assert.True(root.GetProperty("RequestedAt").GetDateTimeOffset() > DateTimeOffset.MinValue);
            }

            // 红线 §4.7.2：不改任何数量（Qty/CompletedQty/CancelledQty/Version 原值）
            var after = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == detail.DetailId);
            Assert.Equal(detail.Qty, after.Qty);
            Assert.Equal(detail.CompletedQty, after.CompletedQty);
            Assert.Equal(detail.CancelledQty, after.CancelledQty);
            Assert.Equal(detail.Version, after.Version);
            Assert.Equal(detail.WorkflowStage, after.WorkflowStage);
            Assert.Equal(0m, after.VoidQty);

            var log = await db.OperationLogs.AsNoTracking()
                .SingleAsync(row => row.Action == "ItemUnableToCook");
            Assert.Equal(operationUid, log.Uid);
            Assert.Equal(terminalId, log.TerminalId);
            Assert.Equal("张师傅", log.OperatorName);
            Assert.Equal(detail.OrderId, log.OrderId);
            Assert.Equal(detail.DetailId, log.DetailId);
            Assert.Equal(clientEventId, log.ClientEventId);
            Assert.Equal(header.PosOrderNo, log.Remark);
            Assert.Equal("Success", log.Result);
            Assert.False(log.IsUndoable);
            Assert.Null(log.Qty);
            Assert.Equal(detail.Version, log.VersionAt);
        }

        // 第二路：PosOrderNo + LineNo 定位 + RequestedBy 缺省 = 屏 TerminalCode
        var (secondStatus, secondRaw) = await PostScreenAsync(
            client,
            $"/api/Terminal/{terminalId}/UnableToCook",
            new TerminalUnableToCookRequest
            {
                PosOrderNo = header.PosOrderNo,
                LineNo = detail.LineNo,
                Reason = "设备故障",
            });

        Assert.Equal(HttpStatusCode.OK, secondStatus);
        var second = KdsApiTestHost.Parse<AdminOutboxResponse>(secondRaw);
        Assert.Equal(detail.DetailId, second.DetailId);
        Assert.Equal("Item.UnableToCook", second.EventType);

        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(2, await db.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == "Item.UnableToCook"));
            var logs = await db.OperationLogs.AsNoTracking()
                .Where(row => row.Action == "ItemUnableToCook")
                .OrderBy(row => row.OperatorName)
                .ToListAsync();
            var secondOperationUid = Guid.Parse(second.IdempotencyKey[idempotencyPrefix.Length..]);
            Assert.NotEqual(operationUid, secondOperationUid);
            var defaulted = logs.Single(row => row.Uid == secondOperationUid);
            Assert.Equal(PrepScreenCode, defaulted.OperatorName);
            Assert.Null(defaulted.ClientEventId);

            // 第二次同样零数量变更
            var after = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == detail.DetailId);
            Assert.Equal(detail.Qty, after.Qty);
            Assert.Equal(detail.Version, after.Version);
        }
    }

    [Fact]
    public async Task B46_Terminal_UnableToCook_validates_payload_before_writing()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminalId = await ResolveTerminalIdAsync(host, PrepScreenCode);
        var detail = await PickDetailAsync(host, WorkflowStage.Cook);
        var client = host.CreateAnonymousClient();

        await AssertUnableFailsAsync(client, terminalId, new TerminalUnableToCookRequest { Reason = "缺少行定位" }, HttpStatusCode.BadRequest, "VALIDATION_FAILED", "DetailIdOrPosOrderNoLineNoRequired");
        await AssertUnableFailsAsync(client, terminalId, new TerminalUnableToCookRequest { DetailId = detail.DetailId, Reason = "   " }, HttpStatusCode.BadRequest, "VALIDATION_FAILED", "ReasonRequired");
        await AssertUnableFailsAsync(client, terminalId, new TerminalUnableToCookRequest { DetailId = detail.DetailId, Reason = new string('长', 201) }, HttpStatusCode.BadRequest, "VALIDATION_FAILED", "ReasonTooLong");
        await AssertUnableFailsAsync(client, terminalId, new TerminalUnableToCookRequest { DetailId = detail.DetailId, Reason = "缺料", RequestedBy = new string('a', 65) }, HttpStatusCode.BadRequest, "VALIDATION_FAILED", "RequestedByTooLong");
        await AssertUnableFailsAsync(client, terminalId, new TerminalUnableToCookRequest { DetailId = Guid.NewGuid(), Reason = "缺料" }, HttpStatusCode.NotFound, "DETAIL_NOT_FOUND", null);
        await AssertUnableFailsAsync(client, terminalId, new TerminalUnableToCookRequest { PosOrderNo = "NO-SUCH-ORDER", LineNo = 1, Reason = "缺料" }, HttpStatusCode.NotFound, "ORDER_NOT_FOUND", null);

        await using var db = host.CreateDbContext();
        Assert.Equal(0, await db.OutboxMessages.AsNoTracking().CountAsync());
        Assert.Equal(0, await db.OperationLogs.AsNoTracking().CountAsync(x => x.Action != "I18nSelfCheck" && x.Action != "RoutingSelfCheck"));
    }

    // ── B47：屏端做不了鉴权四态 ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task B47_Terminal_UnableToCook_enforces_terminal_authorization()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminalId = await ResolveTerminalIdAsync(host, PrepScreenCode);
        var detail = await PickDetailAsync(host, WorkflowStage.Cook);
        var client = host.CreateAnonymousClient();
        var request = new TerminalUnableToCookRequest { DetailId = detail.DetailId, Reason = "鲈鱼已售完" };
        const string deviceKey = "key-prep-01";

        // ① 不存在 → 401 UNAUTHORIZED TerminalNotFound
        var (missingStatus, missingRaw) = await PostScreenAsync(client, $"/api/Terminal/{Guid.NewGuid()}/UnableToCook", request);
        Assert.Equal(HttpStatusCode.Unauthorized, missingStatus);
        var missing = KdsApiTestHost.Parse<ApiError>(missingRaw);
        Assert.Equal("UNAUTHORIZED", missing.ErrorCode);
        Assert.Equal("TerminalNotFound", missing.Reason);

        // ② DeviceKey 配置了必须等值 → 缺头 / 错值 401 DeviceKeyMismatch
        await UpdateTerminalAsync(host, terminalId, row => row.DeviceKey = deviceKey);
        var (noKeyStatus, noKeyRaw) = await PostScreenAsync(client, $"/api/Terminal/{terminalId}/UnableToCook", request);
        Assert.Equal(HttpStatusCode.Unauthorized, noKeyStatus);
        var noKey = KdsApiTestHost.Parse<ApiError>(noKeyRaw);
        Assert.Equal("UNAUTHORIZED", noKey.ErrorCode);
        Assert.Equal("DeviceKeyMismatch", noKey.Reason);

        var (wrongKeyStatus, wrongKeyRaw) = await PostScreenAsync(client, $"/api/Terminal/{terminalId}/UnableToCook", request, "wrong-key");
        Assert.Equal(HttpStatusCode.Unauthorized, wrongKeyStatus);
        Assert.Equal("DeviceKeyMismatch", KdsApiTestHost.Parse<ApiError>(wrongKeyRaw).Reason);

        // 等值头放行 → 200（同时证明 DeviceKey 校验在 EnableOperate 之前不误伤）
        var (okStatus, okRaw) = await PostScreenAsync(client, $"/api/Terminal/{terminalId}/UnableToCook", request, deviceKey);
        Assert.Equal(HttpStatusCode.OK, okStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<AdminOutboxResponse>(okRaw).ErrorCode);

        // ③ IsEnabled=false → 403 TERMINAL_DISABLED
        await UpdateTerminalAsync(host, terminalId, row =>
        {
            row.DeviceKey = null;
            row.IsEnabled = false;
        });
        var (disabledStatus, disabledRaw) = await PostScreenAsync(client, $"/api/Terminal/{terminalId}/UnableToCook", request);
        Assert.Equal(HttpStatusCode.Forbidden, disabledStatus);
        Assert.Equal("TERMINAL_DISABLED", KdsApiTestHost.Parse<ApiError>(disabledRaw).ErrorCode);

        // ④ EnableOperate=false → 403 TERMINAL_NOT_ALLOWED EnableOperateDisabled
        await UpdateTerminalAsync(host, terminalId, row =>
        {
            row.IsEnabled = true;
            row.EnableOperate = false;
        });
        var (readonlyStatus, readonlyRaw) = await PostScreenAsync(client, $"/api/Terminal/{terminalId}/UnableToCook", request);
        Assert.Equal(HttpStatusCode.Forbidden, readonlyStatus);
        var readonlyError = KdsApiTestHost.Parse<ApiError>(readonlyRaw);
        Assert.Equal("TERMINAL_NOT_ALLOWED", readonlyError.ErrorCode);
        Assert.Equal("EnableOperateDisabled", readonlyError.Reason);

        await using var db = host.CreateDbContext();
        // 四次拒绝均零写入：只留 ② 放行的那 1 条
        Assert.Equal(1, await db.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == "Item.UnableToCook"));
        Assert.Equal(1, await db.OperationLogs.AsNoTracking().CountAsync(row => row.Action == "ItemUnableToCook"));
    }

    // ── B48：终态行 409 ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task B48_Terminal_UnableToCook_rejects_void_cancelled_closed_lines_with_409()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminalId = await ResolveTerminalIdAsync(host, PrepScreenCode);
        var detail = await PickDetailAsync(host, WorkflowStage.Cook);
        var client = host.CreateAnonymousClient();

        var cases = new[]
        {
            (Stage: WorkflowStage.Void, Code: "DETAIL_VOIDED"),
            (Stage: WorkflowStage.Cancelled, Code: "DETAIL_CANCELLED"),
            (Stage: WorkflowStage.Closed, Code: "DETAIL_CLOSED"),
        };

        foreach (var (stage, code) in cases)
        {
            await SetDetailStageAsync(host, detail.DetailId, stage);
            var (status, raw) = await PostScreenAsync(
                client,
                $"/api/Terminal/{terminalId}/UnableToCook",
                new TerminalUnableToCookRequest { DetailId = detail.DetailId, Reason = "缺料" });

            Assert.Equal(HttpStatusCode.Conflict, status);
            var error = KdsApiTestHost.Parse<ApiError>(raw);
            Assert.Equal(code, error.ErrorCode);
            Assert.Equal("LineNo:" + detail.LineNo, error.Reason);
        }

        await using var db = host.CreateDbContext();
        Assert.Equal(0, await db.OutboxMessages.AsNoTracking().CountAsync());
        Assert.Equal(0, await db.OperationLogs.AsNoTracking().CountAsync(row => row.Action == "ItemUnableToCook"));
    }

    // ── B49：/Action · /ReportAction 离线别名 + CallTable 不回归 ────────────────────────────

    [Fact]
    public async Task B49_Action_and_ReportAction_alias_ItemUnableToCook_and_keep_CallTable()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminalId = await ResolveTerminalIdAsync(host, PrepScreenCode);
        var detail = await PickDetailAsync(host, WorkflowStage.Cook);
        var header = await ReadHeaderAsync(host, detail.OrderId);
        var client = host.CreateAnonymousClient();

        // /Action 别名 → 行为同 /UnableToCook
        var (actionStatus, actionRaw) = await PostScreenAsync(
            client,
            $"/api/Terminal/{terminalId}/Action",
            new TerminalActionRequest
            {
                Action = "ItemUnableToCook",
                DetailId = detail.DetailId,
                Reason = "鲈鱼已售完",
                RequestedBy = "张师傅",
            });

        Assert.Equal(HttpStatusCode.OK, actionStatus);
        var actionResponse = KdsApiTestHost.Parse<AdminOutboxResponse>(actionRaw);
        Assert.Equal("OK", actionResponse.ErrorCode);
        Assert.Equal("Item.UnableToCook", actionResponse.EventType);
        Assert.Equal(detail.DetailId, actionResponse.DetailId);

        // /ReportAction 同语义别名（PosOrderNo + LineNo 定位）
        var (reportStatus, reportRaw) = await PostScreenAsync(
            client,
            $"/api/Terminal/{terminalId}/ReportAction",
            new TerminalActionRequest
            {
                Action = "ItemUnableToCook",
                PosOrderNo = header.PosOrderNo,
                LineNo = detail.LineNo,
                Reason = "设备故障",
            });

        Assert.Equal(HttpStatusCode.OK, reportStatus);
        Assert.Equal("Item.UnableToCook", KdsApiTestHost.Parse<AdminOutboxResponse>(reportRaw).EventType);

        // 其它 Action 仍 400 UnsupportedAction:{x}
        var (unknownStatus, unknownRaw) = await PostScreenAsync(
            client,
            $"/api/Terminal/{terminalId}/Action",
            new TerminalActionRequest { Action = "Unknown" });
        Assert.Equal(HttpStatusCode.BadRequest, unknownStatus);
        var unknownError = KdsApiTestHost.Parse<ApiError>(unknownRaw);
        Assert.Equal("VALIDATION_FAILED", unknownError.ErrorCode);
        Assert.Equal("UnsupportedAction:Unknown", unknownError.Reason);

        // CallTable 仍走叫号（不回归）：缺 TableId → 叫号服务自己的 400 MissingTableId，不是 UnsupportedAction
        var (callStatus, callRaw) = await PostScreenAsync(
            client,
            $"/api/Terminal/{terminalId}/Action",
            new { Action = "CallTable", OrderId = header.OrderId });
        Assert.Equal(HttpStatusCode.BadRequest, callStatus);
        var callError = KdsApiTestHost.Parse<ApiError>(callRaw);
        Assert.Equal("VALIDATION_FAILED", callError.ErrorCode);
        Assert.Equal("MissingTableId", callError.Reason);

        await using var db = host.CreateDbContext();
        Assert.Equal(2, await db.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == "Item.UnableToCook"));
        var logs = await db.OperationLogs.AsNoTracking()
            .Where(row => row.Action == "ItemUnableToCook")
            .ToListAsync();
        Assert.Equal(2, logs.Count);
        Assert.All(logs, log => Assert.Equal(terminalId, log.TerminalId));
        Assert.Equal(0, await db.CallLogs.AsNoTracking().CountAsync());
    }

    // ── B20：能力位关闭「做不了」→ 409 + /Config.SupportsUnableToCook=false ─────────────────

    [Fact]
    public async Task B20_SupportsUnableToCook_false_blocks_admin_terminal_and_config()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminalId = await ResolveTerminalIdAsync(host, PrepScreenCode);
        var detail = await PickDetailAsync(host, WorkflowStage.Cook);
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        var capabilities = Options.Create(new PosCapabilities { SupportsUnableToCook = false });

        using (var scope = host.Services.CreateScope())
        {
            var service = new AdminOutboxService(
                scope.ServiceProvider.GetRequiredService<KdsDbContext>(),
                snapshot,
                scope.ServiceProvider.GetRequiredService<RevisionJournal>(),
                capabilities,
                NullLogger<AdminOutboxService>.Instance,
                new ReportDirtyTracker());

            var admin = await service.UnableToCookAsync(
                new AdminUnableToCookRequest { DetailId = detail.DetailId, Reason = "鲈鱼已售完" },
                DateTimeOffset.Now);
            Assert.False(admin.IsSuccess);
            Assert.Equal("POS_CAPABILITY_UNSUPPORTED", admin.Error!.ErrorCode);
            Assert.Equal("SupportsUnableToCook", admin.Error.Reason);
            Assert.Equal(409, admin.Error.HttpStatus);

            var terminal = await service.UnableToCookFromTerminalAsync(
                terminalId,
                null,
                new TerminalUnableToCookRequest { DetailId = detail.DetailId, Reason = "鲈鱼已售完" },
                DateTimeOffset.Now);
            Assert.False(terminal.IsSuccess);
            Assert.Equal("POS_CAPABILITY_UNSUPPORTED", terminal.Error!.ErrorCode);
            Assert.Equal("SupportsUnableToCook", terminal.Error.Reason);
            Assert.Equal(409, terminal.Error.HttpStatus);
        }

        // /Config.SupportsUnableToCook=false（同一 options）
        var configService = new TerminalConfigService(snapshot, capabilities);
        var config = configService.GetConfig(terminalId);
        Assert.True(config.IsSuccess);
        Assert.False(config.Value!.SupportsUnableToCook);
        Assert.True(config.Value.SupportsSoldOut);

        await using var db = host.CreateDbContext();
        Assert.Equal(0, await db.OutboxMessages.AsNoTracking().CountAsync());
        Assert.Equal(0, await db.OperationLogs.AsNoTracking().CountAsync(x => x.Action != "I18nSelfCheck" && x.Action != "RoutingSelfCheck"));
    }

    // ── B21：能力位关闭沽清降级 → LocalOnly / Outbox 0 条（PosConfirm 与 KdsDirect 两模式）──

    [Fact]
    public async Task B21_SupportsSoldOut_false_terminal_SoldOut_is_local_only_for_both_modes()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminalId = await ResolveTerminalIdAsync(host, PrepScreenCode);
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        var capabilities = Options.Create(new PosCapabilities { SupportsSoldOut = false });

        var modes = new[] { "PosConfirm", "KdsDirect" };
        for (var index = 0; index < modes.Length; index++)
        {
            await SetStoreSoldOutModeAsync(host, modes[index]);
            var dish = await PickDishAsync(host, index);
            await SetDishIsSoldOutAsync(host, dish.Uid, false);

            using var scope = host.Services.CreateScope();
            var service = new AdminOutboxService(
                scope.ServiceProvider.GetRequiredService<KdsDbContext>(),
                snapshot,
                scope.ServiceProvider.GetRequiredService<RevisionJournal>(),
                capabilities,
                NullLogger<AdminOutboxService>.Instance,
                new ReportDirtyTracker());

            var outcome = await service.SoldOutFromTerminalAsync(
                terminalId,
                deviceKeyHeader: null,
                new AdminSoldOutRequest
                {
                    Items = [new AdminSoldOutItem { DishItemId = dish.Uid, SoldOutType = "UntilManual" }],
                    ReasonCode = 10,
                },
                DateTimeOffset.Now);

            Assert.True(outcome.IsSuccess, outcome.Error?.ErrorMessage);
            var response = outcome.Value!;
            Assert.Equal("OK", response.ErrorCode);
            Assert.True(response.LocalOnly);
            Assert.Null(response.EventType);
            Assert.Null(response.OutboxUid);
            Assert.Null(response.IdempotencyKey);
            var item = Assert.Single(response.Items);
            Assert.Equal("Active", item.Status);
            Assert.True(item.IsEffective);

            await using var verifyDb = host.CreateDbContext();
            Assert.Equal(0, await verifyDb.OutboxMessages.AsNoTracking().CountAsync());
            var log = await verifyDb.SoldOutLogs.AsNoTracking()
                .SingleAsync(row => row.DishItemId == dish.Uid);
            Assert.Equal(SoldOutRules.StatusActive, log.Status);
            Assert.Equal("Kds", log.RequestedFrom);
            Assert.Equal(PrepScreenCode, log.RequestedBy);
            Assert.Equal(PrepScreenCode, log.ApprovedBy);
            Assert.True((await verifyDb.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dish.Uid)).IsSoldOut);
        }
    }

    // ── §9.2：屏端沽清（PosConfirm / KdsDirect / PosOnly / 鉴权）───────────────────────────────

    [Fact]
    public async Task Terminal_SoldOut_follows_store_mode_with_Kds_requested_from()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminalId = await ResolveTerminalIdAsync(host, PrepScreenCode);
        var client = host.CreateAnonymousClient();

        // PosConfirm（默认）→ Requested + 回执 Mode=Request + RequestedFrom=Kds
        var requestDish = await PickDishAsync(host, 0);
        var (requestStatus, requestRaw) = await PostScreenAsync(
            client,
            $"/api/Terminal/{terminalId}/SoldOut",
            new AdminSoldOutRequest
            {
                Items = [new AdminSoldOutItem { DishItemId = requestDish.Uid, SoldOutType = "UntilManual" }],
                ReasonCode = 10,
                Remark = "食材售罄",
            });

        Assert.Equal(HttpStatusCode.OK, requestStatus);
        var requested = KdsApiTestHost.Parse<AdminSoldOutResponse>(requestRaw);
        Assert.Equal("OK", requested.ErrorCode);
        Assert.False(requested.LocalOnly);
        Assert.Equal("Item.SoldOutRequest", requested.EventType);
        Assert.NotNull(requested.OutboxUid);
        var requestedItem = Assert.Single(requested.Items);
        Assert.Equal("Requested", requestedItem.Status);

        await using (var db = host.CreateDbContext())
        {
            var message = await db.OutboxMessages.AsNoTracking()
                .SingleAsync(row => row.Uid == requested.OutboxUid);
            using var payload = JsonDocument.Parse(message.Payload);
            Assert.Equal("Request", payload.RootElement.GetProperty("Mode").GetString());

            var log = await db.SoldOutLogs.AsNoTracking().SingleAsync(row => row.DishItemId == requestDish.Uid);
            Assert.Equal(SoldOutRules.StatusRequested, log.Status);
            Assert.Equal("Kds", log.RequestedFrom);
            Assert.Equal(PrepScreenCode, log.RequestedBy);
            Assert.Equal(10, log.ReasonCode);
            Assert.Equal("食材售罄", log.Remark);
        }

        // KdsDirect → Active + 回执 Mode=Notify + 本地翻 IsSoldOut
        await SetStoreSoldOutModeAsync(host, "KdsDirect");
        var directDish = await PickDishAsync(host, 1);
        var (directStatus, directRaw) = await PostScreenAsync(
            client,
            $"/api/Terminal/{terminalId}/SoldOut",
            new AdminSoldOutRequest
            {
                Items = [new AdminSoldOutItem { DishItemId = directDish.Uid, SoldOutType = "UntilManual" }],
                ReasonCode = 20,
                RequestedBy = "张师傅",
            });

        Assert.Equal(HttpStatusCode.OK, directStatus);
        var direct = KdsApiTestHost.Parse<AdminSoldOutResponse>(directRaw);
        Assert.False(direct.LocalOnly);
        Assert.Equal("Item.SoldOutRequest", direct.EventType);
        var directItem = Assert.Single(direct.Items);
        Assert.Equal("Active", directItem.Status);

        await using (var db = host.CreateDbContext())
        {
            var message = await db.OutboxMessages.AsNoTracking()
                .SingleAsync(row => row.Uid == direct.OutboxUid);
            using (var payload = JsonDocument.Parse(message.Payload))
            {
                Assert.Equal("Notify", payload.RootElement.GetProperty("Mode").GetString());
                Assert.Equal("张师傅", payload.RootElement.GetProperty("RequestedBy").GetString());
            }

            var log = await db.SoldOutLogs.AsNoTracking().SingleAsync(row => row.DishItemId == directDish.Uid);
            Assert.Equal(SoldOutRules.StatusActive, log.Status);
            Assert.Equal("Kds", log.RequestedFrom);
            Assert.Equal("张师傅", log.RequestedBy);
            Assert.Equal("张师傅", log.ApprovedBy);
            Assert.True((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == directDish.Uid)).IsSoldOut);
        }

        // PosOnly → 409 SOLD_OUT_POS_ONLY，不写任何行
        await SetStoreSoldOutModeAsync(host, "PosOnly");
        var posOnlyDish = await PickDishAsync(host, 2);
        var (posOnlyStatus, posOnlyRaw) = await PostScreenAsync(
            client,
            $"/api/Terminal/{terminalId}/SoldOut",
            new AdminSoldOutRequest
            {
                Items = [new AdminSoldOutItem { DishItemId = posOnlyDish.Uid, SoldOutType = "UntilManual" }],
            });

        Assert.Equal(HttpStatusCode.Conflict, posOnlyStatus);
        Assert.Equal("SOLD_OUT_POS_ONLY", KdsApiTestHost.Parse<ApiError>(posOnlyRaw).ErrorCode);

        await using var verifyDb = host.CreateDbContext();
        Assert.Equal(2, await verifyDb.SoldOutLogs.AsNoTracking().CountAsync());
        Assert.Equal(2, await verifyDb.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == "Item.SoldOutRequest"));
        Assert.False((await verifyDb.DishItems.AsNoTracking().SingleAsync(row => row.Uid == posOnlyDish.Uid)).IsSoldOut);
    }

    [Fact]
    public async Task Terminal_SoldOut_requires_device_key_and_enable_operate()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminalId = await ResolveTerminalIdAsync(host, PrepScreenCode);
        var client = host.CreateAnonymousClient();
        var dish = await PickDishAsync(host, 0);
        var body = new AdminSoldOutRequest
        {
            Items = [new AdminSoldOutItem { DishItemId = dish.Uid, SoldOutType = "UntilManual" }],
        };

        // 不存在终端 → 401 TerminalNotFound
        var (missingStatus, missingRaw) = await PostScreenAsync(client, $"/api/Terminal/{Guid.NewGuid()}/SoldOut", body);
        Assert.Equal(HttpStatusCode.Unauthorized, missingStatus);
        Assert.Equal("TerminalNotFound", KdsApiTestHost.Parse<ApiError>(missingRaw).Reason);

        // DeviceKey 不匹配 → 401 DeviceKeyMismatch
        await UpdateTerminalAsync(host, terminalId, row => row.DeviceKey = "key-soldout");
        var (keyStatus, keyRaw) = await PostScreenAsync(client, $"/api/Terminal/{terminalId}/SoldOut", body, "bad-key");
        Assert.Equal(HttpStatusCode.Unauthorized, keyStatus);
        Assert.Equal("DeviceKeyMismatch", KdsApiTestHost.Parse<ApiError>(keyRaw).Reason);

        // EnableOperate=false → 403 TERMINAL_NOT_ALLOWED EnableOperateDisabled（透传正确头后仍拒）
        await UpdateTerminalAsync(host, terminalId, row => row.EnableOperate = false);
        var (readonlyStatus, readonlyRaw) = await PostScreenAsync(client, $"/api/Terminal/{terminalId}/SoldOut", body, "key-soldout");
        Assert.Equal(HttpStatusCode.Forbidden, readonlyStatus);
        var readonlyError = KdsApiTestHost.Parse<ApiError>(readonlyRaw);
        Assert.Equal("TERMINAL_NOT_ALLOWED", readonlyError.ErrorCode);
        Assert.Equal("EnableOperateDisabled", readonlyError.Reason);

        // 停用 → 403 TERMINAL_DISABLED
        await UpdateTerminalAsync(host, terminalId, row =>
        {
            row.EnableOperate = true;
            row.IsEnabled = false;
        });
        var (disabledStatus, disabledRaw) = await PostScreenAsync(client, $"/api/Terminal/{terminalId}/SoldOut", body, "key-soldout");
        Assert.Equal(HttpStatusCode.Forbidden, disabledStatus);
        Assert.Equal("TERMINAL_DISABLED", KdsApiTestHost.Parse<ApiError>(disabledRaw).ErrorCode);

        await using var db = host.CreateDbContext();
        Assert.Equal(0, await db.SoldOutLogs.AsNoTracking().CountAsync());
        Assert.Equal(0, await db.OutboxMessages.AsNoTracking().CountAsync());
    }

    // ── §9.2：屏端沽清候选（快照 0 查库）──────────────────────────────────────────────────────

    [Fact]
    public async Task SoldOutCandidates_match_snapshot_dishes_and_screen_station_scope()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminalId = await ResolveTerminalIdAsync(host, PrepScreenCode);
        var client = host.CreateAnonymousClient();

        var (status, json) = await GetScreenAsync(client, $"/api/Terminal/{terminalId}/SoldOutCandidates");
        Assert.Equal(HttpStatusCode.OK, status);
        var payload = KdsApiTestHost.Parse<SoldOutCandidatesResponse>(json);
        Assert.Equal("OK", payload.ErrorCode);
        Assert.NotEmpty(payload.Items);

        // 线上字段名必须是 PascalCase 且字段齐全
        Assert.Contains("\"DishItemId\"", json, StringComparison.Ordinal);
        Assert.Contains("\"ItemCode\"", json, StringComparison.Ordinal);
        Assert.Contains("\"Name\"", json, StringComparison.Ordinal);
        Assert.Contains("\"DishTypeId\"", json, StringComparison.Ordinal);
        Assert.Contains("\"IsSoldOut\":false", json, StringComparison.Ordinal);
        Assert.Contains("\"SoldOutPending\":false", json, StringComparison.Ordinal);
        Assert.Contains("\"LimitedRemaining\":null", json, StringComparison.Ordinal);

        // 期望集合 = 快照 Dishes 中 IsEnabled && !IsSoldOut 且命中本屏档口反选（StationMatcher 同口径）
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        Assert.True(snapshot.TryGetTerminal(terminalId, out var terminal));
        var rules = snapshot.Stations.Select(station => station.Rule).ToList();
        var expected = snapshot.Dishes
            .Where(dish => dish.IsEnabled && !dish.IsSoldOut)
            .Where(dish => StationMatcher.Match(rules, dish.Identity).Any(rule => terminal.StationIds.Contains(rule.StationId)))
            .Select(dish => dish.Uid)
            .OrderBy(uid => uid)
            .ToList();

        Assert.Equal(expected, payload.Items.Select(item => item.DishItemId).OrderBy(uid => uid).ToList());
        Assert.All(payload.Items, item =>
        {
            Assert.False(item.IsSoldOut);
            Assert.False(item.SoldOutPending);
            Assert.Null(item.LimitedRemaining);
            Assert.NotEqual(Guid.Empty, item.DishTypeId ?? Guid.Empty);
        });

        // 排序：ItemCode 升序（同编码按 DishItemId）
        var ordered = payload.Items
            .OrderBy(item => item.ItemCode, StringComparer.Ordinal)
            .ThenBy(item => item.DishItemId)
            .Select(item => item.DishItemId)
            .ToList();
        Assert.Equal(ordered, payload.Items.Select(item => item.DishItemId).ToList());

        // 综合屏未绑档口 = 不约束；档口屏未绑档口 = 空集
        var compositeId = await ResolveTerminalIdAsync(host, "SCR-ALL-01");
        var (compositeStatus, compositeJson) = await GetScreenAsync(client, $"/api/Terminal/{compositeId}/SoldOutCandidates");
        Assert.Equal(HttpStatusCode.OK, compositeStatus);
        var compositePayload = KdsApiTestHost.Parse<SoldOutCandidatesResponse>(compositeJson);
        Assert.Equal(
            snapshot.Dishes.Count(dish => dish.IsEnabled && !dish.IsSoldOut),
            compositePayload.Items.Count);

        var barId = await ResolveTerminalIdAsync(host, BarScreenCode);
        await UpdateTerminalAsync(host, barId, row => row.StationIds = null);
        var (barStatus, barJson) = await GetScreenAsync(client, $"/api/Terminal/{barId}/SoldOutCandidates");
        Assert.Equal(HttpStatusCode.OK, barStatus);
        Assert.Empty(KdsApiTestHost.Parse<SoldOutCandidatesResponse>(barJson).Items);
    }

    [Fact]
    public async Task SoldOutCandidates_expose_pending_limited_remaining_and_drop_sold_out()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminalId = await ResolveTerminalIdAsync(host, PrepScreenCode);
        var client = host.CreateAnonymousClient();

        var (_, beforeRaw) = await GetScreenAsync(client, $"/api/Terminal/{terminalId}/SoldOutCandidates");
        var candidates = KdsApiTestHost.Parse<SoldOutCandidatesResponse>(beforeRaw).Items;
        Assert.True(candidates.Count >= 3, "种子候选不足 3 个，无法覆盖 pending/limited/soldout 三态");

        var pendingDishId = candidates[0].DishItemId;
        var limitedDishId = candidates[1].DishItemId;
        var soldOutDishId = candidates[2].DishItemId;
        var soldOutName = candidates[2].Name;

        var storeId = await ReadStoreIdAsync(host);
        var now = DateTimeOffset.Now;
        await SeedLogAsync(host, storeId, pendingDishId, SoldOutRules.StatusRequested, log => { });
        await SeedLogAsync(host, storeId, limitedDishId, SoldOutRules.StatusActive, log =>
        {
            log.SoldOutType = SoldOutRules.TypeLimitedQty;
            log.LimitQty = 5m;
            log.SoldQty = 2m;
        });
        await SeedLogAsync(host, storeId, soldOutDishId, SoldOutRules.StatusActive, log => { });
        await SetDishIsSoldOutAsync(host, soldOutDishId, true);
        await ReloadSnapshotAsync(host);

        var (status, afterRaw) = await GetScreenAsync(client, $"/api/Terminal/{terminalId}/SoldOutCandidates");
        Assert.Equal(HttpStatusCode.OK, status);
        var after = KdsApiTestHost.Parse<SoldOutCandidatesResponse>(afterRaw);
        var byDish = after.Items.ToDictionary(item => item.DishItemId);

        // Requested → SoldOutPending=true，仍留在候选（尚未生效沽清）
        var pending = byDish[pendingDishId];
        Assert.True(pending.SoldOutPending);
        Assert.False(pending.IsSoldOut);
        Assert.Null(pending.LimitedRemaining);

        // Active LimitedQty 5/2 → LimitedRemaining=3，未耗尽不翻 IsSoldOut → 仍是候选
        var limited = byDish[limitedDishId];
        Assert.False(limited.SoldOutPending);
        Assert.False(limited.IsSoldOut);
        Assert.Equal(3m, limited.LimitedRemaining);

        // 已沽清（DishItem.IsSoldOut=true）→ 不在候选内
        Assert.DoesNotContain(after.Items, item => item.DishItemId == soldOutDishId);
        Assert.DoesNotContain(after.Items, item => item.Name == soldOutName && item.DishItemId == soldOutDishId);
    }

    [Fact]
    public async Task SoldOutCandidates_reject_missing_or_disabled_terminal_and_never_query_db()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminalId = await ResolveTerminalIdAsync(host, PrepScreenCode);
        var client = host.CreateAnonymousClient();

        var (missingStatus, missingJson) = await GetScreenAsync(client, $"/api/Terminal/{Guid.NewGuid()}/SoldOutCandidates");
        Assert.Equal(HttpStatusCode.Unauthorized, missingStatus);
        Assert.Equal("TerminalNotFound", KdsApiTestHost.Parse<ApiError>(missingJson).Reason);

        await UpdateTerminalAsync(host, terminalId, row => row.IsEnabled = false);
        var (disabledStatus, disabledJson) = await GetScreenAsync(client, $"/api/Terminal/{terminalId}/SoldOutCandidates");
        Assert.Equal(HttpStatusCode.Forbidden, disabledStatus);
        Assert.Equal("TERMINAL_DISABLED", KdsApiTestHost.Parse<ApiError>(disabledJson).ErrorCode);

        // 0 查库：服务只读内存快照 —— 给一个未初始化的空 SQLite 连接（任何 SQL 都会抛 no such table）
        await UpdateTerminalAsync(host, terminalId, row => row.IsEnabled = true);
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        var unusableOptions = new DbContextOptionsBuilder<KdsDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;
        await using var unusableDb = new KdsDbContext(unusableOptions);
        var service = new AdminOutboxService(
            unusableDb,
            snapshot,
            host.Services.GetRequiredService<RevisionJournal>(),
            Options.Create(new PosCapabilities()),
            NullLogger<AdminOutboxService>.Instance,
            new ReportDirtyTracker());

        var outcome = service.GetSoldOutCandidates(terminalId);
        Assert.True(outcome.IsSuccess, outcome.Error?.ErrorMessage);
        Assert.NotEmpty(outcome.Value!.Items);
    }

    // ── §9.3：/Config 4 字段 ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Config_exposes_enable_operate_sold_out_mode_and_capabilities()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminalId = await ResolveTerminalIdAsync(host, PrepScreenCode);

        using (var response = await host.Client.GetAsync($"/api/Terminal/{terminalId}/Config"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var raw = await response.Content.ReadAsStringAsync();
            Assert.Contains("\"EnableOperate\":true", raw, StringComparison.Ordinal);
            Assert.Contains("\"SoldOutMode\":\"PosConfirm\"", raw, StringComparison.Ordinal);
            Assert.Contains("\"SupportsUnableToCook\":true", raw, StringComparison.Ordinal);
            Assert.Contains("\"SupportsSoldOut\":true", raw, StringComparison.Ordinal);

            var config = KdsApiTestHost.Parse<TerminalConfigResponse>(raw);
            Assert.True(config.EnableOperate);
            Assert.Equal("PosConfirm", config.SoldOutMode);
            Assert.True(config.SupportsUnableToCook);
            Assert.True(config.SupportsSoldOut);
        }

        // 门店 SoldOutMode 变化（快照重载后）→ /Config 跟着变
        await SetStoreSoldOutModeAsync(host, "PosOnly");
        var posOnly = await host.GetAsync<TerminalConfigResponse>($"/api/Terminal/{terminalId}/Config");
        Assert.Equal("PosOnly", posOnly.SoldOutMode);

        // 终端 EnableOperate=false → /Config.EnableOperate=false
        await UpdateTerminalAsync(host, terminalId, row => row.EnableOperate = false);
        var readonlyConfig = await host.GetAsync<TerminalConfigResponse>($"/api/Terminal/{terminalId}/Config");
        Assert.False(readonlyConfig.EnableOperate);

        // 能力位关闭 → /Config 两个 Supports* 均 false（同一 options 实例）
        await UpdateTerminalAsync(host, terminalId, row => row.EnableOperate = true);
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        var service = new TerminalConfigService(
            snapshot,
            Options.Create(new PosCapabilities { SupportsUnableToCook = false, SupportsSoldOut = false }));
        var outcome = service.GetConfig(terminalId);
        Assert.True(outcome.IsSuccess);
        Assert.False(outcome.Value!.SupportsUnableToCook);
        Assert.False(outcome.Value.SupportsSoldOut);
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────────────

    private static async Task AssertUnableFailsAsync(
        HttpClient client,
        Guid terminalId,
        TerminalUnableToCookRequest request,
        HttpStatusCode expectedStatus,
        string expectedErrorCode,
        string? expectedReason)
    {
        var (status, raw) = await PostScreenAsync(client, $"/api/Terminal/{terminalId}/UnableToCook", request);
        Assert.Equal(expectedStatus, status);
        var error = KdsApiTestHost.Parse<ApiError>(raw);
        Assert.Equal(expectedErrorCode, error.ErrorCode);
        if (expectedReason is not null)
        {
            Assert.Equal(expectedReason, error.Reason);
        }
    }

    private static async Task<(HttpStatusCode Status, string Body)> GetScreenAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        var raw = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, raw);
    }

    private static async Task<(HttpStatusCode Status, string Body)> PostScreenAsync<TBody>(
        HttpClient client,
        string path,
        TBody body,
        string? deviceKeyHeader = null)
    {
        using var content = JsonContent.Create(body, options: ApiJson.Options);
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        if (deviceKeyHeader is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Kds-DeviceKey", deviceKeyHeader);
        }

        using var response = await client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, raw);
    }

    private static async Task<Guid> ResolveTerminalIdAsync(KdsApiTestHost host, string terminalCode)
    {
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        return terminals.Items.Single(item => item.TerminalCode == terminalCode).Uid;
    }

    private static async Task<OrderDetail> PickDetailAsync(KdsApiTestHost host, WorkflowStage stage)
    {
        await using var db = host.CreateDbContext();
        var orderIds = await db.OrderHeaders.AsNoTracking()
            .Where(order => !order.IsDeleted && order.OrderStatus != OrderStatus.Archived)
            .Select(order => order.OrderId)
            .ToListAsync();
        return await db.OrderDetails.AsNoTracking()
            .Where(row => !row.IsDeleted
                && orderIds.Contains(row.OrderId)
                && row.WorkflowStage == stage
                && row.DishItemId != null)
            .OrderBy(row => row.DetailId)
            .FirstAsync();
    }

    private static async Task<OrderHeader> ReadHeaderAsync(KdsApiTestHost host, Guid orderId)
    {
        await using var db = host.CreateDbContext();
        return await db.OrderHeaders.AsNoTracking().SingleAsync(order => order.OrderId == orderId);
    }

    private static async Task<DishItem> PickDishAsync(KdsApiTestHost host, int skip)
    {
        await using var db = host.CreateDbContext();
        var dishes = await db.DishItems.AsNoTracking()
            .Where(item => !item.IsDeleted && item.IsEnabled)
            .OrderBy(item => item.Uid)
            .ToListAsync();
        return dishes[skip];
    }

    private static async Task<string> ReadStoreIdAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        return await db.StoreConfigs.AsNoTracking().Select(config => config.StoreId).FirstAsync();
    }

    private static async Task SetDetailStageAsync(KdsApiTestHost host, Guid detailId, WorkflowStage stage)
    {
        await using var db = host.CreateDbContext();
        var row = await db.OrderDetails.SingleAsync(detail => detail.DetailId == detailId);
        row.WorkflowStage = stage;
        await db.SaveChangesAsync();
    }

    private static async Task SetStoreSoldOutModeAsync(KdsApiTestHost host, string mode)
    {
        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.OrderBy(config => config.Uid).FirstAsync();
            store.SoldOutMode = mode;
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);
    }

    private static async Task SetDishIsSoldOutAsync(KdsApiTestHost host, Guid dishId, bool isSoldOut)
    {
        await using (var db = host.CreateDbContext())
        {
            var dish = await db.DishItems.SingleAsync(item => item.Uid == dishId);
            if (dish.IsSoldOut != isSoldOut)
            {
                dish.IsSoldOut = isSoldOut;
                await db.SaveChangesAsync();
            }
        }

        await ReloadSnapshotAsync(host);
    }

    private static async Task SeedLogAsync(
        KdsApiTestHost host,
        string storeId,
        Guid dishItemId,
        string status,
        Action<SoldOutLog> configure)
    {
        Guid? dishTypeId;
        await using (var readDb = host.CreateDbContext())
        {
            dishTypeId = await readDb.DishItems.AsNoTracking()
                .Where(item => item.Uid == dishItemId)
                .Select(item => item.DishTypeId)
                .FirstOrDefaultAsync();
        }

        var now = DateTimeOffset.Now;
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
            BusinessDate = DateOnly.FromDateTime(now.LocalDateTime),
            CreatedAt = now.AddMinutes(-30),
            UpdatedAt = now.AddMinutes(-10),
            IsDeleted = false,
        };
        configure(log);

        await using var db = host.CreateDbContext();
        db.SoldOutLogs.Add(log);
        await db.SaveChangesAsync();
    }

    private static async Task UpdateTerminalAsync(KdsApiTestHost host, Guid terminalId, Action<TerminalConfig> mutate)
    {
        await using (var db = host.CreateDbContext())
        {
            var terminal = await db.TerminalConfigs.SingleAsync(row => row.Uid == terminalId);
            mutate(terminal);
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);
    }

    private static async Task ReloadSnapshotAsync(KdsApiTestHost host)
    {
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        var journal = host.Services.GetRequiredService<RevisionJournal>();
        await using var db = host.CreateDbContext();
        var data = await SnapshotLoader.LoadAsync(db, DateTimeOffset.Now);
        snapshot.Load(data);
        journal.Reset(snapshot.Revision);
    }
}
