namespace Kds.Api.Tests;

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Api.Services;
using Kds.Core.Auth;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 沽清/报损卡 4（设计 <c>docs/Design/sold-out-void.md</c> §5.5 / §7 / §12）：报损读与补归因。
/// <c>GET /api/Admin/Voids</c> + <c>POST /api/Admin/voids/{detailId:guid}/Reason</c> + <c>POST /api/Admin/voids</c> 增量校验。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite 迁移 + 真种子），断言一律看接口响应 + <c>OrderDetail</c> /
/// <c>OperationLog</c> / <c>OutboxMessage</c> / <c>EventLog</c> 表。每个用例独立临时库。
/// 边界编号对应设计 §12（B40–B45 属本卡范围）。
/// </remarks>
public sealed class SoldOutVoidApiTests
{
    private const string Password = "Passw0rd!2026";
    private const string ActionItemVoidReason = "ItemVoidReason";

    // ── B40：入站 Item.Void 缺原因 → 待归因 → 补填（全链路）──────────────────────────────

    [Fact]
    public async Task B40_Inbound_void_without_reason_is_pending_then_backfilled()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (storeId, _) = await LoadStoreAsync(host);
        var (orderId, detailId) = await SeedLineAsync(
            host,
            configureHeader: header => header.PosOrderNo = "TB40001",
            configureDetail: detail =>
            {
                detail.LineNo = 1;
                detail.TableNo = "A1";
                detail.DishName = "宫保鸡丁";
                detail.Qty = 2m;
                detail.CompletedQty = 2m;
            });

        // POS 推 Item.Void（不带 VoidReasonCode）→ 明细 VoidReasonCode 留 NULL = 待归因
        var (inboundStatus, inboundBody) = await PostInboundVoidAsync(host, storeId, "TB40001", lineNo: 1, voidQty: 1m);
        Assert.Equal(HttpStatusCode.OK, inboundStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(inboundBody).ErrorCode);

        DateTimeOffset? originalVoidAt;
        int versionBeforeBackfill;
        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == detailId);
            Assert.Equal(1m, detail.VoidQty);
            Assert.Null(detail.VoidReasonCode);
            Assert.Null(detail.VoidRemark);
            Assert.Equal("PosEvent:Item.Void", detail.VoidBy);
            Assert.NotNull(detail.VoidAt);
            originalVoidAt = detail.VoidAt;
            versionBeforeBackfill = detail.Version;
        }

        // 待归因列表命中
        var pending = await GetVoidsAsync(host, "?reasonPending=true");
        Assert.Equal("OK", pending.ErrorCode);
        var pendingLine = Assert.Single(pending.Items);
        Assert.Equal(detailId, pendingLine.DetailId);
        Assert.Null(pendingLine.VoidReasonCode);
        Assert.Equal(1m, pendingLine.VoidQty);
        Assert.Equal(1m, pendingLine.VoidableQty);
        Assert.Equal("Prep", pendingLine.WorkflowStage);

        // 补填原因
        var (status, raw) = await host.PostAsync(
            $"/api/Admin/voids/{detailId}/Reason",
            new AdminVoidReasonRequest { VoidReasonCode = 20, VoidRemark = "客人说太咸" });
        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<AdminWriteResponse<AdminVoidLineDto>>(raw);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal(detailId, response.Item.DetailId);
        Assert.Equal(20, response.Item.VoidReasonCode);
        Assert.Equal("客人说太咸", response.Item.VoidRemark);
        Assert.Equal("PosEvent:Item.Void", response.Item.VoidBy);
        Assert.Equal(originalVoidAt, response.Item.VoidAt);
        Assert.Equal(1m, response.Item.VoidQty);
        Assert.Equal("TB40001", response.Item.PosOrderNo);
        Assert.Equal(orderId, response.Item.OrderId);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == detailId);
            Assert.Equal(20, detail.VoidReasonCode);
            Assert.Equal("客人说太咸", detail.VoidRemark);
            Assert.Equal("PosEvent:Item.Void", detail.VoidBy);
            Assert.Equal(originalVoidAt, detail.VoidAt);
            Assert.Equal(1m, detail.VoidQty);
            Assert.Equal(versionBeforeBackfill + 1, detail.Version);

            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.Action == ActionItemVoidReason);
            Assert.Equal("admin", operation.OperatorName);
            Assert.Equal(detailId, operation.DetailId);
            Assert.Equal(orderId, operation.OrderId);
            Assert.Equal($"VoidReason:{detailId:N}:->20", operation.AfterState);
            Assert.Equal("客人说太咸", operation.Remark);
            Assert.Equal("Success", operation.Result);
            Assert.Equal(detail.BusinessDate, operation.BusinessDate);
            Assert.Equal(versionBeforeBackfill + 1, operation.VersionAt);
            Assert.Null(operation.TerminalId);
            Assert.False(operation.IsUndoable);

            // 不入队 Outbox
            Assert.Equal(0, await db.OutboxMessages.AsNoTracking().CountAsync());
        }

        // 再调同值（code+remark 与现值相同）→ 200 不写库 / 不记日志
        var (againStatus, againRaw) = await host.PostAsync(
            $"/api/Admin/voids/{detailId}/Reason",
            new AdminVoidReasonRequest { VoidReasonCode = 20, VoidRemark = "客人说太咸" });
        Assert.Equal(HttpStatusCode.OK, againStatus);
        Assert.Equal(20, KdsApiTestHost.Parse<AdminWriteResponse<AdminVoidLineDto>>(againRaw).Item.VoidReasonCode);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == detailId);
            Assert.Equal(versionBeforeBackfill + 1, detail.Version);
            Assert.Equal(1, await db.OperationLogs.AsNoTracking().CountAsync(log => log.Action == ActionItemVoidReason));
            Assert.Equal(0, await db.OutboxMessages.AsNoTracking().CountAsync());
        }

        // 补填后不再命中待归因
        Assert.Equal(0, (await GetVoidsAsync(host, "?reasonPending=true")).Total);
    }

    // ── B41：入站 Item.Void 未知原因 → 归 99 + UNKNOWN_VOID_REASON ─────────────────────────

    [Fact]
    public async Task B41_Inbound_void_with_unknown_reason_falls_back_to_99_with_warning()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (storeId, _) = await LoadStoreAsync(host);
        var (_, detailId) = await SeedLineAsync(
            host,
            configureHeader: header => header.PosOrderNo = "TB41001",
            configureDetail: detail =>
            {
                detail.LineNo = 1;
                detail.Qty = 2m;
                detail.CompletedQty = 2m;
            });

        var eventId = Guid.NewGuid();
        var (status, body) = await PostInboundVoidAsync(
            host, storeId, "TB41001", lineNo: 1, voidQty: 1m, reasonCode: 77, eventId: eventId);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(body).ErrorCode);

        await using var db = host.CreateDbContext();
        var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == detailId);
        Assert.Equal((int)VoidReasonCode.Other, detail.VoidReasonCode);

        var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(log => log.EventId == eventId);
        Assert.Equal("UNKNOWN_VOID_REASON", eventLog.ErrorCode);
        Assert.Equal("UnknownVoidReasonCode:77", eventLog.ErrorMessage);
    }

    // ── B42：管理端报损 99 无备注 → 400 VoidRemarkRequired，无写入 ──────────────────────────

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task B42_Admin_void_99_without_remark_is_400(string remark)
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (_, detailId) = await SeedLineAsync(
            host,
            configureDetail: detail =>
            {
                detail.Qty = 2m;
                detail.CompletedQty = 2m;
            });

        var (status, raw) = await host.PostAsync("/api/Admin/voids", new AdminVoidRequest
        {
            DetailId = detailId,
            VoidQty = 1m,
            VoidReasonCode = 99,
            VoidRemark = remark,
        });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        var error = KdsApiTestHost.Parse<ApiError>(raw);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Equal("VoidRemarkRequired", error.Reason);

        await using var db = host.CreateDbContext();
        var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == detailId);
        Assert.Equal(0m, detail.VoidQty);
        Assert.Null(detail.VoidReasonCode);
        Assert.Equal(1, detail.Version);
        Assert.Equal(0, await db.OutboxMessages.AsNoTracking().CountAsync());
        Assert.Equal(0, await db.OperationLogs.AsNoTracking().CountAsync(x => x.Action != "I18nSelfCheck" && x.Action != "RoutingSelfCheck"));
    }

    // ── B43：管理端报损缺省原因 → 0 Unspecified（C5）─────────────────────────────────────

    [Fact]
    public async Task B43_Admin_void_without_reason_defaults_to_zero_unspecified()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (_, detailId) = await SeedLineAsync(
            host,
            configureDetail: detail =>
            {
                detail.Qty = 2m;
                detail.CompletedQty = 2m;
            });

        var (status, raw) = await host.PostAsync("/api/Admin/voids", new AdminVoidRequest
        {
            DetailId = detailId,
            VoidQty = 1m,
        });

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<AdminOutboxResponse>(raw);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Item.Void", response.EventType);

        await using var db = host.CreateDbContext();
        var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == detailId);
        Assert.Equal((int)VoidReasonCode.Unspecified, detail.VoidReasonCode);
        Assert.Null(detail.VoidRemark);

        var message = await db.OutboxMessages.AsNoTracking().SingleAsync(row => row.EventType == "Item.Void");
        using var payload = JsonDocument.Parse(message.Payload);
        Assert.Equal(0, payload.RootElement.GetProperty("VoidReasonCode").GetInt32());
        Assert.False(payload.RootElement.TryGetProperty("VoidRemark", out _));
    }

    // ── B44：整行已报损（WorkflowStage=Void）再报损 → 409 DETAIL_VOIDED ─────────────────────

    [Fact]
    public async Task B44_Void_on_fully_voided_line_is_409_detail_voided()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (_, detailId) = await SeedLineAsync(
            host,
            configureDetail: detail =>
            {
                detail.LineNo = 3;
                detail.Qty = 1m;
                detail.CompletedQty = 1m;
            });

        // 整行报损（1/1）→ 行转 Void 终态
        var (firstStatus, firstRaw) = await host.PostAsync("/api/Admin/voids", new AdminVoidRequest
        {
            DetailId = detailId,
            VoidQty = 1m,
            VoidReasonCode = 10,
        });
        Assert.Equal(HttpStatusCode.OK, firstStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<AdminOutboxResponse>(firstRaw).ErrorCode);

        int versionAfterFirstVoid;
        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == detailId);
            Assert.Equal(WorkflowStage.Void, detail.WorkflowStage);
            versionAfterFirstVoid = detail.Version;
            Assert.Equal(1, await db.OutboxMessages.AsNoTracking().CountAsync());
        }

        // 再报损 → 409 DETAIL_VOIDED Reason=LineNo:{n}
        var (secondStatus, secondRaw) = await host.PostAsync("/api/Admin/voids", new AdminVoidRequest
        {
            DetailId = detailId,
            VoidQty = 1m,
            VoidReasonCode = 10,
        });

        Assert.Equal(HttpStatusCode.Conflict, secondStatus);
        var error = KdsApiTestHost.Parse<ApiError>(secondRaw);
        Assert.Equal("DETAIL_VOIDED", error.ErrorCode);
        Assert.Equal("LineNo:3", error.Reason);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == detailId);
            Assert.Equal(1m, detail.VoidQty);
            Assert.Equal(versionAfterFirstVoid, detail.Version);
            Assert.Equal(1, await db.OutboxMessages.AsNoTracking().CountAsync());
            Assert.Equal(1, await db.OperationLogs.AsNoTracking().CountAsync(log => log.Action == "ItemVoid"));
        }
    }

    // ── B45：VoidQty=0 的行补归因 → 409 VOID_NOT_FOUND ────────────────────────────────────

    [Fact]
    public async Task B45_Reason_on_line_without_void_is_409_void_not_found()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (_, detailId) = await SeedLineAsync(
            host,
            configureDetail: detail =>
            {
                detail.Qty = 2m;
                detail.CompletedQty = 2m;
                detail.VoidQty = 0m;
            });

        var (status, raw) = await host.PostAsync(
            $"/api/Admin/voids/{detailId}/Reason",
            new AdminVoidReasonRequest { VoidReasonCode = 20 });

        Assert.Equal(HttpStatusCode.Conflict, status);
        var error = KdsApiTestHost.Parse<ApiError>(raw);
        Assert.Equal("VOID_NOT_FOUND", error.ErrorCode);
        Assert.Equal("DetailId:" + detailId, error.Reason);

        await using var db = host.CreateDbContext();
        var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == detailId);
        Assert.Null(detail.VoidReasonCode);
        Assert.Equal(1, detail.Version);
        Assert.Equal(0, await db.OperationLogs.AsNoTracking().CountAsync(log => log.Action == ActionItemVoidReason));
        Assert.Equal(0, await db.OutboxMessages.AsNoTracking().CountAsync());
    }

    // ── 补归因：参数校验（缺省 / 未知 / 99 无备注 / 备注超长）──────────────────────────────

    [Fact]
    public async Task Reason_validates_reason_code_and_remark()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (_, detailId) = await SeedLineAsync(
            host,
            configureDetail: detail =>
            {
                detail.Qty = 2m;
                detail.CompletedQty = 2m;
                detail.VoidQty = 1m;
                detail.VoidReasonCode = null;
            });

        // 缺省 VoidReasonCode → VoidReasonCodeRequired
        var (missingStatus, missingRaw) = await host.PostAsync($"/api/Admin/voids/{detailId}/Reason", new { });
        Assert.Equal(HttpStatusCode.BadRequest, missingStatus);
        var missingError = KdsApiTestHost.Parse<ApiError>(missingRaw);
        Assert.Equal("VALIDATION_FAILED", missingError.ErrorCode);
        Assert.Equal("VoidReasonCodeRequired", missingError.Reason);

        // 不在枚举 → UnknownVoidReasonCode:{n}
        var (unknownStatus, unknownRaw) = await host.PostAsync(
            $"/api/Admin/voids/{detailId}/Reason",
            new AdminVoidReasonRequest { VoidReasonCode = 77 });
        Assert.Equal(HttpStatusCode.BadRequest, unknownStatus);
        var unknownError = KdsApiTestHost.Parse<ApiError>(unknownRaw);
        Assert.Equal("VALIDATION_FAILED", unknownError.ErrorCode);
        Assert.Equal("UnknownVoidReasonCode:77", unknownError.Reason);

        // 99 且备注空 → VoidRemarkRequired
        var (otherStatus, otherRaw) = await host.PostAsync(
            $"/api/Admin/voids/{detailId}/Reason",
            new AdminVoidReasonRequest { VoidReasonCode = 99, VoidRemark = "  " });
        Assert.Equal(HttpStatusCode.BadRequest, otherStatus);
        var otherError = KdsApiTestHost.Parse<ApiError>(otherRaw);
        Assert.Equal("VALIDATION_FAILED", otherError.ErrorCode);
        Assert.Equal("VoidRemarkRequired", otherError.Reason);

        // 备注 >200 → VoidRemarkTooLong
        var (longStatus, longRaw) = await host.PostAsync(
            $"/api/Admin/voids/{detailId}/Reason",
            new AdminVoidReasonRequest { VoidReasonCode = 20, VoidRemark = new string('x', 201) });
        Assert.Equal(HttpStatusCode.BadRequest, longStatus);
        var longError = KdsApiTestHost.Parse<ApiError>(longRaw);
        Assert.Equal("VALIDATION_FAILED", longError.ErrorCode);
        Assert.Equal("VoidRemarkTooLong", longError.Reason);

        // 全部校验失败：不写库 / 不记日志
        await using var db = host.CreateDbContext();
        var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == detailId);
        Assert.Null(detail.VoidReasonCode);
        Assert.Null(detail.VoidRemark);
        Assert.Equal(1, detail.Version);
        Assert.Equal(0, await db.OperationLogs.AsNoTracking().CountAsync(log => log.Action == ActionItemVoidReason));
    }

    // ── 补归因：明细不存在 / 软删 → 404 DETAIL_NOT_FOUND ──────────────────────────────────

    [Fact]
    public async Task Reason_returns_404_for_missing_and_soft_deleted_detail()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var missing = Guid.NewGuid();

        var (missingStatus, missingRaw) = await host.PostAsync(
            $"/api/Admin/voids/{missing}/Reason",
            new AdminVoidReasonRequest { VoidReasonCode = 20 });
        Assert.Equal(HttpStatusCode.NotFound, missingStatus);
        var missingError = KdsApiTestHost.Parse<ApiError>(missingRaw);
        Assert.Equal("DETAIL_NOT_FOUND", missingError.ErrorCode);
        Assert.Equal("DetailId:" + missing, missingError.Reason);

        var (_, deletedId) = await SeedLineAsync(
            host,
            configureDetail: detail =>
            {
                detail.Qty = 2m;
                detail.CompletedQty = 2m;
                detail.VoidQty = 1m;
                detail.IsDeleted = true;
            });

        var (deletedStatus, deletedRaw) = await host.PostAsync(
            $"/api/Admin/voids/{deletedId}/Reason",
            new AdminVoidReasonRequest { VoidReasonCode = 20 });
        Assert.Equal(HttpStatusCode.NotFound, deletedStatus);
        Assert.Equal("DETAIL_NOT_FOUND", KdsApiTestHost.Parse<ApiError>(deletedRaw).ErrorCode);

        await using var db = host.CreateDbContext();
        Assert.Equal(0, await db.OperationLogs.AsNoTracking().CountAsync(log => log.Action == ActionItemVoidReason));
    }

    // ── 补归因：纠正原因（备注缺省不改现值；不动 VoidBy/VoidAt/VoidQty；Version+=1）─────────

    [Fact]
    public async Task Reason_correction_updates_code_only_when_remark_absent_and_keeps_void_columns()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var voidAt = TruncateToSeconds(DateTimeOffset.Now.AddMinutes(-30));
        var (_, detailId) = await SeedLineAsync(
            host,
            configureDetail: detail =>
            {
                detail.Qty = 2m;
                detail.CompletedQty = 2m;
                detail.VoidQty = 1m;
                detail.VoidReasonCode = 20;
                detail.VoidRemark = "旧备注";
                detail.VoidBy = "张师傅";
                detail.VoidAt = voidAt;
                detail.Version = 5;
            });

        var (status, raw) = await host.PostAsync(
            $"/api/Admin/voids/{detailId}/Reason",
            new AdminVoidReasonRequest { VoidReasonCode = 30 });

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<AdminWriteResponse<AdminVoidLineDto>>(raw);
        Assert.Equal(30, response.Item.VoidReasonCode);
        Assert.Equal("旧备注", response.Item.VoidRemark);
        Assert.Equal("张师傅", response.Item.VoidBy);
        Assert.Equal(voidAt, response.Item.VoidAt);
        Assert.Equal(1m, response.Item.VoidQty);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == detailId);
            Assert.Equal(30, detail.VoidReasonCode);
            Assert.Equal("旧备注", detail.VoidRemark);
            Assert.Equal("张师傅", detail.VoidBy);
            Assert.Equal(voidAt, detail.VoidAt);
            Assert.Equal(1m, detail.VoidQty);
            Assert.Equal(6, detail.Version);

            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.Action == ActionItemVoidReason);
            Assert.Equal($"VoidReason:{detailId:N}:20->30", operation.AfterState);
            Assert.Null(operation.Remark);
        }

        // 覆盖备注（99 必带备注）→ 200 写入备注；No Outbox
        var (remarkStatus, remarkRaw) = await host.PostAsync(
            $"/api/Admin/voids/{detailId}/Reason",
            new AdminVoidReasonRequest { VoidReasonCode = 99, VoidRemark = " 其它原因 " });
        Assert.Equal(HttpStatusCode.OK, remarkStatus);
        var remarkResponse = KdsApiTestHost.Parse<AdminWriteResponse<AdminVoidLineDto>>(remarkRaw);
        Assert.Equal(99, remarkResponse.Item.VoidReasonCode);
        Assert.Equal("其它原因", remarkResponse.Item.VoidRemark);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == detailId);
            Assert.Equal(99, detail.VoidReasonCode);
            Assert.Equal("其它原因", detail.VoidRemark);
            Assert.Equal(7, detail.Version);
            Assert.Equal("张师傅", detail.VoidBy);
            Assert.Equal(voidAt, detail.VoidAt);
            Assert.Equal(2, await db.OperationLogs.AsNoTracking().CountAsync(log => log.Action == ActionItemVoidReason));
            Assert.Equal(0, await db.OutboxMessages.AsNoTracking().CountAsync());
        }
    }

    // ── GET /api/Admin/Voids：三用一表过滤 + 排序（BusinessDate DESC, PosOrderNo ASC, LineNo ASC）──

    [Fact]
    public async Task GetVoids_filters_sorting_and_voidable_qty()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (_, startHour) = await LoadStoreAsync(host);
        var today = BusinessDateOf(DateTimeOffset.Now, startHour);
        var yesterday = today.AddDays(-1);
        var voidAt = TruncateToSeconds(DateTimeOffset.Now.AddMinutes(-20));

        // A：Prep 行，CompletedQty=2 VoidQty=1 原因待归因 → 报损记录 / 可报损 / 待归因 三用全命中
        var a = await SeedLineAsync(
            host,
            configureHeader: header => header.PosOrderNo = "TA001",
            configureDetail: detail =>
            {
                detail.LineNo = 1;
                detail.TableNo = "A1";
                detail.DishName = "宫保鸡丁";
                detail.Qty = 2m;
                detail.CompletedQty = 2m;
                detail.VoidQty = 1m;
                detail.VoidAt = voidAt;
                detail.VoidBy = "PosEvent:Item.Void";
            });

        // B：Done 行，未报损但可报损（CompletedQty=2）→ 仅可报损
        await SeedLineAsync(
            host,
            configureHeader: header => header.PosOrderNo = "TB002",
            configureDetail: detail =>
            {
                detail.LineNo = 1;
                detail.TableNo = "B2";
                detail.DishName = "水煮鱼";
                detail.Qty = 2m;
                detail.CompletedQty = 2m;
                detail.WorkflowStage = WorkflowStage.Done;
                detail.StageStatus = StageStatus.Completed;
            });

        // C：Void 终态行（已归因 20）→ 仅报损记录；VoidableQty 恒 0
        await SeedLineAsync(
            host,
            configureHeader: header => header.PosOrderNo = "TC003",
            configureDetail: detail =>
            {
                detail.LineNo = 1;
                detail.TableNo = "C3";
                detail.DishName = "回锅肉";
                detail.Qty = 1m;
                detail.CompletedQty = 1m;
                detail.VoidQty = 1m;
                detail.VoidReasonCode = 20;
                detail.VoidRemark = "已归因";
                detail.VoidAt = voidAt;
                detail.VoidBy = "张师傅";
                detail.WorkflowStage = WorkflowStage.Void;
                detail.StageStatus = StageStatus.Completed;
            });

        // D1：Done 行，报损 1（已归因 10）→ 报损记录 + 可报损
        var d1 = await SeedLineAsync(
            host,
            configureHeader: header => header.PosOrderNo = "TD004",
            configureDetail: detail =>
            {
                detail.LineNo = 1;
                detail.TableNo = "D4";
                detail.DishName = "麻婆豆腐";
                detail.Qty = 2m;
                detail.CompletedQty = 2m;
                detail.VoidQty = 1m;
                detail.VoidReasonCode = 10;
                detail.VoidAt = voidAt;
                detail.VoidBy = "张师傅";
                detail.WorkflowStage = WorkflowStage.Done;
                detail.StageStatus = StageStatus.Completed;
            });

        // D2：同订单第 2 行，Prep 行报损 1（待归因）→ 报损记录 + 可报损 + 待归因；验证 LineNo ASC 排序
        var d2 = await SeedDetailAsync(
            host,
            d1.OrderId,
            detail =>
            {
                detail.LineNo = 2;
                detail.TableNo = "D4";
                detail.DishName = "番茄炒蛋";
                detail.Qty = 2m;
                detail.CompletedQty = 2m;
                detail.VoidQty = 1m;
                detail.VoidAt = voidAt;
                detail.VoidBy = "PosEvent:Item.Void";
            });

        // E：Cancelled 终态行（CompletedQty=2 未报损）→ 不在可报损（终态）
        await SeedLineAsync(
            host,
            configureHeader: header => header.PosOrderNo = "TE005",
            configureDetail: detail =>
            {
                detail.LineNo = 1;
                detail.TableNo = "E5";
                detail.DishName = "鱼香肉丝";
                detail.Qty = 2m;
                detail.CompletedQty = 2m;
                detail.WorkflowStage = WorkflowStage.Cancelled;
                detail.StageStatus = StageStatus.Completed;
            });

        // Y：昨天营业日（待归因）→ 默认当日不出现；businessDate=all / 昨天才出现
        await SeedLineAsync(
            host,
            configureHeader: header =>
            {
                header.PosOrderNo = "T0000";
                header.BusinessDate = yesterday;
            },
            configureDetail: detail =>
            {
                detail.LineNo = 1;
                detail.TableNo = "Z9";
                detail.DishName = "昨日菜";
                detail.Qty = 2m;
                detail.CompletedQty = 2m;
                detail.VoidQty = 1m;
                detail.VoidAt = voidAt;
                detail.VoidBy = "PosEvent:Item.Void";
            });

        // 1) 两个都不给 → 报损记录（VoidQty>0，当日）：TA001 / TC003 / TD004#1 / TD004#2
        var records = await GetVoidsAsync(host);
        Assert.Equal("OK", records.ErrorCode);
        Assert.Equal(4, records.Total);
        Assert.Equal(
            ["TA001#1", "TC003#1", "TD004#1", "TD004#2"],
            records.Items.Select(item => $"{item.PosOrderNo}#{item.LineNo}").ToArray());

        var recordA = records.Items[0];
        Assert.Equal(a.OrderId, recordA.OrderId);
        Assert.Equal(a.DetailId, recordA.DetailId);
        Assert.Equal("A1", recordA.TableNo);
        Assert.NotEqual(Guid.Empty, recordA.DishItemId!.Value);
        Assert.Equal("宫保鸡丁", recordA.DishName);
        Assert.Equal(2m, recordA.Qty);
        Assert.Equal(2m, recordA.CompletedQty);
        Assert.Equal(0m, recordA.CancelledQty);
        Assert.Equal(1m, recordA.VoidQty);
        Assert.Equal(1m, recordA.VoidableQty);
        Assert.Null(recordA.VoidReasonCode);
        Assert.Null(recordA.VoidRemark);
        Assert.Equal(voidAt, recordA.VoidAt);
        Assert.Equal("PosEvent:Item.Void", recordA.VoidBy);
        Assert.Equal("Prep", recordA.WorkflowStage);
        Assert.Equal(today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), recordA.BusinessDate);

        var recordC = records.Items[1];
        Assert.Equal(20, recordC.VoidReasonCode);
        Assert.Equal("已归因", recordC.VoidRemark);
        Assert.Equal("Void", recordC.WorkflowStage);
        Assert.Equal(0m, recordC.VoidableQty);
        Assert.Equal("张师傅", recordC.VoidBy);

        // 2) voidableOnly=true → 可报损候选（CompletedQty−VoidQty>0 且非终态）：TA001 / TB002 / TD004#1 / TD004#2
        var voidable = await GetVoidsAsync(host, "?voidableOnly=true");
        Assert.Equal(4, voidable.Total);
        Assert.Equal(
            ["TA001#1", "TB002#1", "TD004#1", "TD004#2"],
            voidable.Items.Select(item => $"{item.PosOrderNo}#{item.LineNo}").ToArray());
        Assert.Equal([1m, 2m, 1m, 1m], voidable.Items.Select(item => item.VoidableQty).ToArray());
        Assert.Equal("Done", voidable.Items[1].WorkflowStage);

        // 3) reasonPending=true → VoidQty>0 且 VoidReasonCode IS NULL：TA001 / TD004#2
        var pending = await GetVoidsAsync(host, "?reasonPending=true");
        Assert.Equal(2, pending.Total);
        Assert.Equal(
            ["TA001#1", "TD004#2"],
            pending.Items.Select(item => $"{item.PosOrderNo}#{item.LineNo}").ToArray());
        Assert.All(pending.Items, item => Assert.Null(item.VoidReasonCode));
        Assert.Equal(d2, pending.Items[1].DetailId);

        // 4) 两个都给 → 400 MutuallyExclusiveFilters
        var (bothStatus, bothRaw) = await GetRawAsync(host, "/api/Admin/Voids?voidableOnly=true&reasonPending=true");
        Assert.Equal(HttpStatusCode.BadRequest, bothStatus);
        var bothError = KdsApiTestHost.Parse<ApiError>(bothRaw);
        Assert.Equal("VALIDATION_FAILED", bothError.ErrorCode);
        Assert.Equal("MutuallyExclusiveFilters", bothError.Reason);

        // 5) businessDate=all → 含昨日行；BusinessDate DESC → 昨日排最后
        var allDates = await GetVoidsAsync(host, "?businessDate=all");
        Assert.Equal(5, allDates.Total);
        Assert.Equal("T0000#1", allDates.Items[^1].PosOrderNo + "#" + allDates.Items[^1].LineNo);
        Assert.Equal(yesterday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), allDates.Items[^1].BusinessDate);

        // businessDate=昨天 → 只回昨日行；非法 → 400 InvalidBusinessDate
        var onlyYesterday = await GetVoidsAsync(
            host, "?businessDate=" + yesterday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        Assert.Equal(1, onlyYesterday.Total);
        Assert.Equal("T0000", Assert.Single(onlyYesterday.Items).PosOrderNo);

        var (badDateStatus, badDateRaw) = await GetRawAsync(host, "/api/Admin/Voids?businessDate=2026/12/27");
        Assert.Equal(HttpStatusCode.BadRequest, badDateStatus);
        Assert.Equal("InvalidBusinessDate", KdsApiTestHost.Parse<ApiError>(badDateRaw).Reason);

        // 6) keyword：DishName / PosOrderNo / TableNo 包含；>64 → KeywordTooLong
        var byDishName = await GetVoidsAsync(host, "?keyword=" + Uri.EscapeDataString("宫保"));
        Assert.Equal("TA001", Assert.Single(byDishName.Items).PosOrderNo);

        var byTableNo = await GetVoidsAsync(host, "?keyword=A1");
        Assert.Equal("TA001", Assert.Single(byTableNo.Items).PosOrderNo);

        var byOrderNo = await GetVoidsAsync(host, "?voidableOnly=true&keyword=TD004");
        Assert.Equal(["TD004#1", "TD004#2"], byOrderNo.Items.Select(item => $"{item.PosOrderNo}#{item.LineNo}").ToArray());

        Assert.Equal(0, (await GetVoidsAsync(host, "?keyword=TB002")).Total);

        var (longKeywordStatus, longKeywordRaw) = await GetRawAsync(
            host, "/api/Admin/Voids?keyword=" + new string('k', 65));
        Assert.Equal(HttpStatusCode.BadRequest, longKeywordStatus);
        Assert.Equal("KeywordTooLong", KdsApiTestHost.Parse<ApiError>(longKeywordRaw).Reason);

        // 7) 分页：page=0 / pageSize=0 → 400；pageSize 夹到 200；翻页生效
        var (pageStatus, pageRaw) = await GetRawAsync(host, "/api/Admin/Voids?page=0");
        Assert.Equal(HttpStatusCode.BadRequest, pageStatus);
        Assert.Equal("InvalidPage", KdsApiTestHost.Parse<ApiError>(pageRaw).Reason);

        var (sizeStatus, sizeRaw) = await GetRawAsync(host, "/api/Admin/Voids?pageSize=0");
        Assert.Equal(HttpStatusCode.BadRequest, sizeStatus);
        Assert.Equal("InvalidPageSize", KdsApiTestHost.Parse<ApiError>(sizeRaw).Reason);

        var clamped = await GetVoidsAsync(host, "?voidableOnly=true&pageSize=500");
        Assert.Equal(4, clamped.Total);
        Assert.Equal(4, clamped.Items.Count);

        var page2 = await GetVoidsAsync(host, "?voidableOnly=true&pageSize=1&page=2");
        Assert.Equal(4, page2.Total);
        Assert.Equal("TB002#1", $"{Assert.Single(page2.Items).PosOrderNo}#1");
    }

    // ── B14（补归因端点）：鉴权 / 权限 / CSRF ─────────────────────────────────────────────

    [Fact]
    public async Task Reason_endpoint_enforces_session_permission_and_csrf()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await host.SeedAccountAsync("owner1", Password, accountType: "Admin", role: "Owner");
        await host.SeedAccountAsync("viewer1", Password, accountType: "Admin", role: "Viewer");
        var (_, detailId) = await SeedLineAsync(
            host,
            configureDetail: detail =>
            {
                detail.Qty = 2m;
                detail.CompletedQty = 2m;
                detail.VoidQty = 1m;
            });

        var path = $"/api/Admin/voids/{detailId}/Reason";
        var body = new AdminVoidReasonRequest { VoidReasonCode = 20 };

        // 无会话 → 401 AUTH_REQUIRED（带 CSRF 也拦）
        using var anonymous = host.CreateAnonymousClient();
        anonymous.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        using (var response = await anonymous.PostAsync(path, JsonContent.Create(body)))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("AUTH_REQUIRED", error.ErrorCode);
            Assert.Equal("NotAuthenticated", error.Reason);
        }

        // 无会话读端点 → 401
        using (var response = await anonymous.GetAsync("/api/Admin/Voids"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("AUTH_REQUIRED", KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync()).ErrorCode);
        }

        // Viewer：读端点 200；写端点 403 MissingPermission:VOID_SOLD_OUT_RECOVER
        using var viewer = host.CreateAnonymousClient();
        viewer.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(viewer, "viewer1", Password)).Status);

        using (var read = await viewer.GetAsync("/api/Admin/Voids"))
        {
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        }

        using (var write = await viewer.PostAsync(path, JsonContent.Create(body)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, write.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await write.Content.ReadAsStringAsync());
            Assert.Equal("FORBIDDEN", error.ErrorCode);
            Assert.Equal("MissingPermission:VOID_SOLD_OUT_RECOVER", error.Reason);
        }

        // Owner 会话但缺 X-Kds-Request: 1 → 403 FORBIDDEN MissingCsrfHeader
        using var ownerNoCsrf = host.CreateAnonymousClient();
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(ownerNoCsrf, "owner1", Password)).Status);
        using (var noCsrf = await ownerNoCsrf.PostAsync(path, JsonContent.Create(body)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, noCsrf.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await noCsrf.Content.ReadAsStringAsync());
            Assert.Equal("FORBIDDEN", error.ErrorCode);
            Assert.Equal("MissingCsrfHeader", error.Reason);
        }

        // 全部门禁拦截：库不变
        await using var db = host.CreateDbContext();
        var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == detailId);
        Assert.Null(detail.VoidReasonCode);
        Assert.Equal(1, detail.Version);
        Assert.Equal(0, await db.OperationLogs.AsNoTracking().CountAsync(log => log.Action == ActionItemVoidReason));
    }

    // ── 夹具 ──────────────────────────────────────────────────────────────────────────────

    private static async Task<(string StoreId, int StartHour)> LoadStoreAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        var store = await db.StoreConfigs.AsNoTracking().OrderBy(x => x.Uid).FirstAsync();
        return (store.StoreId, store.BusinessDayStartHour);
    }

    /// <summary>造一单一行（克隆演示种子行，改好关键列），返回订单与明细 Uid。</summary>
    private static async Task<(Guid OrderId, Guid DetailId)> SeedLineAsync(
        KdsApiTestHost host,
        Action<OrderHeader>? configureHeader = null,
        Action<OrderDetail>? configureDetail = null)
    {
        await using var db = host.CreateDbContext();
        var templateHeader = await db.OrderHeaders.AsNoTracking().OrderBy(header => header.OrderId).FirstAsync();

        var header = Clone(templateHeader);
        header.OrderId = Guid.NewGuid();
        header.PosOrderNo = "T" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        header.OrderStatus = OrderStatus.Normal;
        header.IsDeleted = false;
        configureHeader?.Invoke(header);
        db.OrderHeaders.Add(header);
        await db.SaveChangesAsync();

        var detailId = await SeedDetailAsync(host, header.OrderId, configureDetail);
        return (header.OrderId, detailId);
    }

    /// <summary>给既有订单追加一行明细（克隆演示种子行，改好关键列）。</summary>
    private static async Task<Guid> SeedDetailAsync(
        KdsApiTestHost host,
        Guid orderId,
        Action<OrderDetail>? configureDetail = null)
    {
        await using var db = host.CreateDbContext();
        var templateDetail = await db.OrderDetails.AsNoTracking().OrderBy(detail => detail.DetailId).FirstAsync();
        var businessDate = await db.OrderHeaders.AsNoTracking()
            .Where(order => order.OrderId == orderId)
            .Select(order => order.BusinessDate)
            .FirstAsync();

        var detail = Clone(templateDetail);
        detail.DetailId = Guid.NewGuid();
        detail.OrderId = orderId;
        detail.LineNo = 1;
        detail.TableNo = "A1";
        detail.DishName = "宫保鸡丁";
        detail.Qty = 2m;
        detail.CompletedQty = 0m;
        detail.CancelledQty = 0m;
        detail.VoidQty = 0m;
        detail.VoidReasonCode = null;
        detail.VoidRemark = null;
        detail.VoidAt = null;
        detail.VoidBy = null;
        detail.WorkflowStage = WorkflowStage.Prep;
        detail.StageStatus = StageStatus.Waiting;
        detail.BusinessDate = businessDate;
        detail.Version = 1;
        detail.IsDeleted = false;
        configureDetail?.Invoke(detail);
        db.OrderDetails.Add(detail);
        await db.SaveChangesAsync();
        return detail.DetailId;
    }

    private static T Clone<T>(T source)
        where T : new()
    {
        var copy = new T();
        foreach (var property in typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.CanRead && property.CanWrite)
            {
                property.SetValue(copy, property.GetValue(source));
            }
        }

        return copy;
    }

    private static async Task<(HttpStatusCode Status, string Raw)> GetRawAsync(KdsApiTestHost host, string path)
    {
        using var response = await host.Client.GetAsync(path);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<AdminListResponse<AdminVoidLineDto>> GetVoidsAsync(KdsApiTestHost host, string query = "")
    {
        var (status, raw) = await GetRawAsync(host, "/api/Admin/Voids" + query);
        Assert.Equal(HttpStatusCode.OK, status);
        return KdsApiTestHost.Parse<AdminListResponse<AdminVoidLineDto>>(raw);
    }

    private static async Task<(HttpStatusCode Status, string Body)> PostInboundVoidAsync(
        KdsApiTestHost host,
        string storeId,
        string posOrderNo,
        int lineNo,
        decimal voidQty,
        int? reasonCode = null,
        string? remark = null,
        Guid? eventId = null)
    {
        var now = DateTimeOffset.Now;
        var timestamp = now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
        var occurredAt = now.AddMinutes(-1).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

        var payload = new JsonObject
        {
            ["PosOrderNo"] = posOrderNo,
            ["LineNo"] = lineNo,
            ["VoidQty"] = voidQty,
            ["OccurredAt"] = occurredAt,
        };
        if (reasonCode is not null)
        {
            payload["VoidReasonCode"] = reasonCode.Value;
        }

        if (remark is not null)
        {
            payload["VoidRemark"] = remark;
        }

        var envelope = new JsonObject
        {
            ["EventId"] = (eventId ?? Guid.NewGuid()).ToString("D"),
            ["EventType"] = "Item.Void",
            ["PosSource"] = "SelfPos01",
            ["StoreId"] = storeId,
            ["Timestamp"] = timestamp,
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = payload,
        };

        using var content = new StringContent(envelope.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await host.Client.PostAsync("/api/Pos/Events", content);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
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
