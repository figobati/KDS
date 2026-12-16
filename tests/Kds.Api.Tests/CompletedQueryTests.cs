namespace Kds.Api.Tests;

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Kds.Api.Contracts;
using Kds.Api.Services;
using Kds.Core.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 已完成查询端点（<c>GET /api/Terminal/{terminalId}/Completed</c>）契约测试。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite + 真种子 + 真 Dapper 读路径）：
/// 完成行由真实 <c>Bump</c>（Cook→Expo→Done）推进，退菜行由真实入站 <c>Item.Remove</c> 事件产生，
/// 断言看响应体 + 直连同一个 SQLite 文件校验落库（不看响应自证）。
/// </remarks>
public sealed class CompletedQueryTests
{
    private const string CookScreenCode = "SCR-COOK-01";
    private const string ExpoScreenCode = "SCR-EXPO-01";
    private const string PrepScreenCode = "SCR-PREP-01";

    [Fact]
    public async Task Completed_returns_done_and_cancelled_entries_and_live_undoable()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var cook = await ResolveScreenAsync(host, CookScreenCode);
        var expo = await ResolveScreenAsync(host, ExpoScreenCode);

        // ① 真划单推进：Cook 整行划完 → Expo 整行划完 → Done（写 StageCompleteTime / LastBumpTerminalId）
        var target = cook.Screen.Details.Single(row => row.Qty == 2m);
        var (operationUid, version) = await CompleteRowToDoneAsync(host, cook.TerminalId, expo.TerminalId, target.DetailId);

        DateOnly businessDate;
        await using (var db = host.CreateDbContext())
        {
            var persisted = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == target.DetailId);
            Assert.Equal(WorkflowStage.Done, persisted.WorkflowStage);
            Assert.Equal(2m, persisted.CompletedQty);
            businessDate = persisted.BusinessDate;
        }

        // ② 真退菜事件（退菜直入）：新订单一行 2 份，整行退；CancelledAt 故意提前 → 排序可判定
        var refs = await LoadRefsAsync(host);
        var cancelledAt = DateTimeOffset.Now.AddMinutes(-20);
        const string posOrderNo = "TCOMPLETE001";
        var created = await CreateOrderAsync(
            host,
            refs,
            posOrderNo,
            Line(1, 1m, "鱼香肉丝", "d_kungpao"));
        var removeJson = BuildRemoveEvent(
            Guid.NewGuid(),
            refs,
            posOrderNo,
            lineNo: 1,
            qty: 1m,
            reason: "客人不要了",
            cancelledAt: cancelledAt);
        var (removeStatus, removeBody) = await PostEventAsync(host, removeJson.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, removeStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(removeBody).ErrorCode);

        var cancelledDetail = Assert.Single(created.DetailIds);

        // ③ 查询已完成：完成时间倒序（Done 在前、Cancelled 在后）
        var date = businessDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var payload = await host.GetAsync<CompletedResponse>(
            $"/api/Terminal/{expo.TerminalId}/Completed?businessDate={date}");

        Assert.Equal("OK", payload.ErrorCode);
        Assert.Equal(businessDate, payload.BusinessDate);
        Assert.Equal(2, payload.Total);
        Assert.Equal(1, payload.Page);
        Assert.Equal(CompletedQueryService.DefaultPageSize, payload.PageSize);
        Assert.Equal(2, payload.Items.Count);

        var done = payload.Items[0];
        Assert.Equal("Done", done.TerminalMark);
        Assert.Equal(target.DetailId, done.DetailId);
        Assert.Equal(1, done.LineNo);
        Assert.Equal("宫保鸡丁", done.DishName);
        Assert.False(string.IsNullOrWhiteSpace(done.PosOrderNo));
        Assert.False(string.IsNullOrWhiteSpace(done.TableNo));
        Assert.Equal(done.TableNo, done.TableCode);
        Assert.Equal(2m, done.Qty);
        Assert.Equal(2m, done.CompletedQty);
        Assert.Equal("Expo", done.Stage);
        Assert.Equal("传菜员", done.DoneByOperator);
        Assert.Equal(expo.TerminalId, done.DoneByTerminalId);
        Assert.Equal(expo.TerminalId, done.TerminalId);
        Assert.True(done.IsSelfCompleted);
        Assert.True(done.Undoable);
        Assert.Null(done.UndoBlockedReason);
        Assert.False(done.IsVoid);
        Assert.Null(done.CancelReason);
        Assert.Null(done.CancelAt);
        Assert.Null(done.CancelBy);
        Assert.True(done.CompletedAt > DateTimeOffset.MinValue);

        var cancelled = payload.Items[1];
        Assert.Equal("Cancelled", cancelled.TerminalMark);
        Assert.Equal(cancelledDetail, cancelled.DetailId);
        Assert.Equal("鱼香肉丝", cancelled.DishName);
        Assert.Equal(posOrderNo, cancelled.PosOrderNo);
        Assert.Equal(1m, cancelled.Qty);
        Assert.Equal(0m, cancelled.CompletedQty);
        Assert.Equal("客人不要了", cancelled.CancelReason);
        Assert.Equal("PosEvent:Item.Remove", cancelled.CancelBy);
        Assert.NotNull(cancelled.CancelAt);
        Assert.Equal(cancelledAt.ToUnixTimeSeconds(), cancelled.CancelAt!.Value.ToUnixTimeSeconds());
        Assert.False(cancelled.Undoable);
        Assert.False(string.IsNullOrWhiteSpace(cancelled.UndoBlockedReason));
        Assert.False(cancelled.IsSelfCompleted);
        Assert.Equal("Cancelled", cancelled.Stage);

        // 完成时间倒序：Done 的 CompletedAt 晚于 Cancelled 的 CancelAt
        Assert.True(done.CompletedAt > cancelled.CompletedAt);
        Assert.True(cancelled.CompletedAt > DateTimeOffset.MinValue);

        // ④ 服务端实时 Undoable：把最后那一手撤掉 → Done 行离开已完成视图（实时判定，不是写入时标记）
        var (undoStatus, undoBody) = await host.PostAsync(
            $"/api/Terminal/{expo.TerminalId}/Undo",
            new UndoRequest(operationUid, version, null, "传菜员", null));
        Assert.Equal(HttpStatusCode.OK, undoStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<UndoResponse>(undoBody).ErrorCode);

        var afterUndo = await host.GetAsync<CompletedResponse>(
            $"/api/Terminal/{expo.TerminalId}/Completed?businessDate={date}");
        Assert.Equal(1, afterUndo.Total);
        Assert.DoesNotContain(afterUndo.Items, item => item.DetailId == target.DetailId);
    }

    [Fact]
    public async Task Completed_paginates_and_filters_by_keyword_and_only_self()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var cook = await ResolveScreenAsync(host, CookScreenCode);
        var expo = await ResolveScreenAsync(host, ExpoScreenCode);

        // 1 条本机完成（Expo 屏最后划单）+ 2 条退菜直入（POS 发起，非本机完成）
        var target = cook.Screen.Details.Single(row => row.Qty == 2m);
        await CompleteRowToDoneAsync(host, cook.TerminalId, expo.TerminalId, target.DetailId);

        DateOnly businessDate;
        await using (var db = host.CreateDbContext())
        {
            businessDate = (await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == target.DetailId))
                .BusinessDate;
        }

        var refs = await LoadRefsAsync(host);
        const string posOrderNo = "TCOMPLETE002";
        await CreateOrderAsync(
            host,
            refs,
            posOrderNo,
            Line(1, 1m, "鱼香肉丝", "d_kungpao"),
            Line(2, 1m, "回锅肉", "d_kungpao"));

        foreach (var (lineNo, reason) in new[] { (1, "退鱼香"), (2, "退回锅") })
        {
            var (status, body) = await PostEventAsync(
                host,
                BuildRemoveEvent(Guid.NewGuid(), refs, posOrderNo, lineNo, 1m, reason).ToJsonString());
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(body).ErrorCode);
        }

        var date = businessDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var baseUrl = $"/api/Terminal/{expo.TerminalId}/Completed?businessDate={date}";

        // 分页：3 条 → pageSize=2 两页
        var page1 = await host.GetAsync<CompletedResponse>($"{baseUrl}&page=1&pageSize=2");
        Assert.Equal(3, page1.Total);
        Assert.Equal(1, page1.Page);
        Assert.Equal(2, page1.PageSize);
        Assert.Equal(2, page1.Items.Count);

        var page2 = await host.GetAsync<CompletedResponse>($"{baseUrl}&page=2&pageSize=2");
        Assert.Equal(3, page2.Total);
        Assert.Equal(2, page2.Page);
        var second = Assert.Single(page2.Items);
        Assert.DoesNotContain(page1.Items, item => item.DetailId == second.DetailId && item.TerminalMark == second.TerminalMark);

        var page3 = await host.GetAsync<CompletedResponse>($"{baseUrl}&page=3&pageSize=2");
        Assert.Equal(3, page3.Total);
        Assert.Empty(page3.Items);

        // pageSize 兜底上限 200（PRD 08 §10.5.5）
        var capped = await host.GetAsync<CompletedResponse>($"{baseUrl}&page=1&pageSize=500");
        Assert.Equal(200, capped.PageSize);
        Assert.Equal(3, capped.Items.Count);

        // 关键词：菜名 / 单号 / 桌号
        var byDish = await host.GetAsync<CompletedResponse>($"{baseUrl}&keyword={Uri.EscapeDataString("鱼香")}");
        Assert.Equal(1, byDish.Total);
        Assert.Equal("鱼香肉丝", Assert.Single(byDish.Items).DishName);

        var byDishTrimmed = await host.GetAsync<CompletedResponse>($"{baseUrl}&keyword={Uri.EscapeDataString(" 宫保 ")}");
        Assert.Equal(1, byDishTrimmed.Total);
        Assert.Equal("Done", Assert.Single(byDishTrimmed.Items).TerminalMark);
        Assert.Equal("宫保鸡丁", byDishTrimmed.Items[0].DishName);

        var byOrderNo = await host.GetAsync<CompletedResponse>($"{baseUrl}&keyword={posOrderNo}");
        Assert.Equal(2, byOrderNo.Total);
        Assert.All(byOrderNo.Items, item => Assert.Equal("Cancelled", item.TerminalMark));

        var byTable = await host.GetAsync<CompletedResponse>($"{baseUrl}&keyword={refs.TableCode}");
        Assert.Equal(2, byTable.Total);
        Assert.All(byTable.Items, item => Assert.Equal(posOrderNo, item.PosOrderNo));

        // LIKE 通配符必须转义：字面量 % 不能当通配符把全表捞出来
        var byPercent = await host.GetAsync<CompletedResponse>($"{baseUrl}&keyword={Uri.EscapeDataString("%")}");
        Assert.Equal(0, byPercent.Total);
        Assert.Empty(byPercent.Items);

        // onlySelf / mine：只看本机完成（按 LastBumpTerminalId + Done）
        var self = await host.GetAsync<CompletedResponse>($"{baseUrl}&onlySelf=true");
        Assert.Equal(1, self.Total);
        var selfItem = Assert.Single(self.Items);
        Assert.Equal("Done", selfItem.TerminalMark);
        Assert.Equal(target.DetailId, selfItem.DetailId);
        Assert.True(selfItem.IsSelfCompleted);

        var mineAlias = await host.GetAsync<CompletedResponse>($"{baseUrl}&mine=1");
        Assert.Equal(1, mineAlias.Total);
        Assert.Equal(target.DetailId, Assert.Single(mineAlias.Items).DetailId);

        // 换一块屏（Cook）查 onlySelf：本屏没完成过任何行 → 0 条
        var cookSelf = await host.GetAsync<CompletedResponse>(
            $"/api/Terminal/{cook.TerminalId}/Completed?businessDate={date}&onlySelf=true");
        Assert.Equal(0, cookSelf.Total);
        Assert.Empty(cookSelf.Items);

        // 显式关闭筛选 → 全量
        var all = await host.GetAsync<CompletedResponse>($"{baseUrl}&onlySelf=false&mine=0");
        Assert.Equal(3, all.Total);
    }

    [Fact]
    public async Task Completed_splits_half_returned_line_into_cancelled_and_done_entries()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var prep = await ResolveScreenAsync(host, PrepScreenCode);
        var refs = await LoadRefsAsync(host);

        // 新订单 1 行 3 份（初始 Prep）：切配划 2 份（部分完成）→ 退剩余 1 份 → 退完且已有出品 → Done（半退行）
        const string posOrderNo = "TCOMPLETE003";
        var created = await CreateOrderAsync(
            host,
            refs,
            posOrderNo,
            Line(1, 3m, "宫保鸡丁", "d_kungpao"));
        var detailId = Assert.Single(created.DetailIds);

        var prepScreen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{prep.TerminalId}/ActiveItems");
        var row = prepScreen.Details.Single(item => item.DetailId == detailId);
        var (bumpStatus, bumpBody) = await host.PostAsync(
            $"/api/Terminal/{prep.TerminalId}/Bump",
            new BumpRequest(detailId, row.Stage, 2m, row.Version, null, "切配员", null));
        Assert.Equal(HttpStatusCode.OK, bumpStatus);
        var bumped = KdsApiTestHost.Parse<BumpResponse>(bumpBody);
        Assert.Equal("OK", bumped.ErrorCode);
        Assert.Equal(1m, bumped.RemainingQty);

        var (removeStatus, removeBody) = await PostEventAsync(
            host,
            BuildRemoveEvent(Guid.NewGuid(), refs, posOrderNo, lineNo: 1, qty: 1m, reason: "客人退1份").ToJsonString());
        Assert.Equal(HttpStatusCode.OK, removeStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(removeBody).ErrorCode);

        DateOnly businessDate;
        await using (var db = host.CreateDbContext())
        {
            var persisted = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal(WorkflowStage.Done, persisted.WorkflowStage);
            Assert.Equal(3m, persisted.Qty);
            Assert.Equal(2m, persisted.CompletedQty);
            Assert.Equal(1m, persisted.CancelledQty);
            businessDate = persisted.BusinessDate;
        }

        var date = businessDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var payload = await host.GetAsync<CompletedResponse>(
            $"/api/Terminal/{prep.TerminalId}/Completed?businessDate={date}&keyword={posOrderNo}");

        // 半退行不合并：退 1 份 + 完成 2 份 两条，DetailId 相同、TerminalMark 不同
        Assert.Equal(2, payload.Total);
        Assert.Equal(2, payload.Items.Count);
        Assert.All(payload.Items, item => Assert.Equal(detailId, item.DetailId));

        var cancelled = payload.Items.Single(item => item.TerminalMark == "Cancelled");
        Assert.Equal(1m, cancelled.Qty);
        Assert.Equal(0m, cancelled.CompletedQty);
        Assert.Equal("客人退1份", cancelled.CancelReason);
        Assert.False(cancelled.IsSelfCompleted);
        Assert.False(cancelled.Undoable);

        var done = payload.Items.Single(item => item.TerminalMark == "Done");
        Assert.Equal(2m, done.Qty);
        Assert.Equal(2m, done.CompletedQty);
        Assert.True(done.CompletedAt > DateTimeOffset.MinValue);

        // 实时撤销判定：当前已是 Done，但最后一手是 Prep 的部分划单（ToStage=Prep ≠ Done）→ 状态已被越过
        Assert.False(done.Undoable);
        Assert.Equal("UNDO_STATE_ADVANCED", done.UndoBlockedReason);
    }

    [Fact]
    public async Task Completed_validates_terminal_business_date_and_stage()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var expo = await ResolveScreenAsync(host, ExpoScreenCode);
        var date = "2026-12-16";

        // 缺 businessDate（必填）→ 400 VALIDATION_FAILED + 机器可读原因
        using (var missing = await host.Client.GetAsync($"/api/Terminal/{expo.TerminalId}/Completed"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await missing.Content.ReadAsStringAsync());
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Contains("MissingBusinessDate", error.Reason, StringComparison.Ordinal);
        }

        // 非法营业日格式 → 400 VALIDATION_FAILED（走统一错误信封，不是裸 400）
        using (var invalid = await host.Client.GetAsync($"/api/Terminal/{expo.TerminalId}/Completed?businessDate=2026-13-45"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await invalid.Content.ReadAsStringAsync());
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        }

        // 未知终端 → 401 UNAUTHORIZED（与 ActiveItems 同口径）
        using (var unknown = await host.Client.GetAsync($"/api/Terminal/{Guid.NewGuid()}/Completed?businessDate={date}"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
            Assert.Equal("UNAUTHORIZED", KdsApiTestHost.Parse<ApiError>(await unknown.Content.ReadAsStringAsync()).ErrorCode);
        }

        // 未知工序 → 400 VALIDATION_FAILED
        using (var unknownStage = await host.Client.GetAsync(
                   $"/api/Terminal/{expo.TerminalId}/Completed?businessDate={date}&stage=NoSuchStage"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, unknownStage.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await unknownStage.Content.ReadAsStringAsync());
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Contains("UnknownStage", error.Reason, StringComparison.Ordinal);
        }

        // 越权工序（Expo 屏查 Cook）→ 403 STAGE_NOT_VISIBLE
        using (var forbidden = await host.Client.GetAsync(
                   $"/api/Terminal/{expo.TerminalId}/Completed?businessDate={date}&stage=Cook"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            Assert.Equal(
                "STAGE_NOT_VISIBLE",
                KdsApiTestHost.Parse<ApiError>(await forbidden.Content.ReadAsStringAsync()).ErrorCode);
        }

        // 其它营业日：只按 businessDate 过滤（不混入其它营业日；本日无数据 → 0 条）
        var farDay = await host.GetAsync<CompletedResponse>(
            $"/api/Terminal/{expo.TerminalId}/Completed?businessDate=1999-01-01");
        Assert.Equal("OK", farDay.ErrorCode);
        Assert.Equal(new DateOnly(1999, 1, 1), farDay.BusinessDate);
        Assert.Equal(0, farDay.Total);
        Assert.Empty(farDay.Items);
    }

    private static async Task<ScreenRef> ResolveScreenAsync(KdsApiTestHost host, string terminalCode)
    {
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        Assert.Equal("OK", terminals.ErrorCode);
        var terminal = terminals.Items.Single(item => item.TerminalCode == terminalCode);
        Assert.True(terminal.IsEnabled);

        var screen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminal.Uid}/ActiveItems");
        return new ScreenRef(terminal.Uid, screen);
    }

    /// <summary>走真实划单：Cook 整行划完 → Expo 整行划完 → Done；返回最后一手（传菜）的操作 Uid 与行版本。</summary>
    private static async Task<(Guid OperationUid, int Version)> CompleteRowToDoneAsync(
        KdsApiTestHost host,
        Guid cookTerminalId,
        Guid expoTerminalId,
        Guid detailId)
    {
        var cookScreen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{cookTerminalId}/ActiveItems");
        var cookRow = cookScreen.Details.Single(item => item.DetailId == detailId);
        var (cookStatus, cookBody) = await host.PostAsync(
            $"/api/Terminal/{cookTerminalId}/Bump",
            new BumpRequest(detailId, cookRow.Stage, cookRow.RemainingQty, cookRow.Version, null, "炒锅师傅", null));
        Assert.Equal(HttpStatusCode.OK, cookStatus);
        var cooked = KdsApiTestHost.Parse<BumpResponse>(cookBody);
        Assert.Equal("OK", cooked.ErrorCode);
        Assert.Equal("Expo", cooked.ToStage);

        var expoScreen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{expoTerminalId}/ActiveItems");
        var expoRow = expoScreen.Details.Single(item => item.DetailId == detailId);
        var (expoStatus, expoBody) = await host.PostAsync(
            $"/api/Terminal/{expoTerminalId}/Bump",
            new BumpRequest(detailId, expoRow.Stage, expoRow.RemainingQty, expoRow.Version, null, "传菜员", null));
        Assert.Equal(HttpStatusCode.OK, expoStatus);
        var done = KdsApiTestHost.Parse<BumpResponse>(expoBody);
        Assert.Equal("OK", done.ErrorCode);
        Assert.Equal("Done", done.ToStage);
        Assert.True(done.IsFullComplete);

        return (done.OperationUid, done.Version);
    }

    private static async Task<SeedRefs> LoadRefsAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        var store = await db.StoreConfigs.AsNoTracking().OrderBy(config => config.Uid).FirstAsync();
        var table = await db.DiningTables.AsNoTracking().SingleAsync(item => item.TableCode == "ka003");
        return new SeedRefs(store.StoreId, table.Uid, table.TableCode);
    }

    private static async Task<PosEventResponse> CreateOrderAsync(
        KdsApiTestHost host,
        SeedRefs refs,
        string posOrderNo,
        params JsonObject[] lines)
    {
        var timestamp = NowIso();
        var create = new JsonObject
        {
            ["EventId"] = Guid.NewGuid().ToString("D"),
            ["EventType"] = "Order.Create",
            ["PosSource"] = "TestPos",
            ["StoreId"] = refs.StoreId,
            ["Timestamp"] = timestamp,
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = new JsonObject
            {
                ["PosOrderNo"] = posOrderNo,
                ["OrderType"] = "DineIn",
                ["GuestCount"] = 2,
                ["OrderCreateTime"] = timestamp,
                ["IsSharedTable"] = false,
                ["Tables"] = new JsonArray(
                    new JsonObject
                    {
                        ["TableId"] = refs.TableId.ToString("D"),
                        ["TableCode"] = refs.TableCode,
                        ["SortOrder"] = 2,
                        ["AreaName"] = "一楼大厅",
                    }),
                ["Lines"] = new JsonArray(lines),
            },
        };

        var (status, body) = await PostEventAsync(host, create.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        return response;
    }

    private static JsonObject Line(int lineNo, decimal qty, string dishName, string? itemCode)
    {
        var line = new JsonObject
        {
            ["LineNo"] = lineNo,
            ["DishName"] = dishName,
            ["Qty"] = qty,
            ["IsGift"] = false,
            ["GiftQty"] = 0,
        };

        if (itemCode is not null)
        {
            line["ItemCode"] = itemCode;
        }

        return line;
    }

    private static JsonObject BuildRemoveEvent(
        Guid eventId,
        SeedRefs refs,
        string posOrderNo,
        int lineNo,
        decimal qty,
        string? reason = null,
        DateTimeOffset? cancelledAt = null)
    {
        var payload = new JsonObject
        {
            ["PosOrderNo"] = posOrderNo,
            ["LineNo"] = lineNo,
            ["Qty"] = qty,
        };

        if (reason is not null)
        {
            payload["Reason"] = reason;
        }

        if (cancelledAt is { } at)
        {
            payload["CancelledAt"] = at.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
        }

        return new JsonObject
        {
            ["EventId"] = eventId.ToString("D"),
            ["EventType"] = "Item.Remove",
            ["PosSource"] = "TestPos",
            ["StoreId"] = refs.StoreId,
            ["Timestamp"] = NowIso(),
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = payload,
        };
    }

    private static string NowIso() =>
        DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

    private static async Task<(HttpStatusCode Status, string Body)> PostEventAsync(KdsApiTestHost host, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await host.Client.PostAsync("/api/Pos/Events", content);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private sealed record ScreenRef(Guid TerminalId, ActiveItemsResponse Screen);

    private sealed record SeedRefs(string StoreId, Guid TableId, string TableCode);
}
