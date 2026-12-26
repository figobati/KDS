namespace Kds.Api.Tests;

using System.Globalization;
using System.Net;
using System.Text;
using Kds.Api.Contracts;
using Kds.Api.Reporting;
using Kds.Api.Snapshot;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 报表-卡8：快照 <see cref="ReportSnapshotStore"/>（<c>IMemoryCache</c>，TTL 5 分钟）契约测试
/// （设计 <c>docs/Design/reporting.md</c> §8.1；边界 B43–B45、B47）。
/// </summary>
/// <remarks>
/// <para>
/// 走真宿主（真 Kestrel + 真 SQLite 迁移 + 真种子），时钟是**可推**的 <see cref="MutableClock"/>
/// （本地 2026-12-15 12:03:20.789，营业日开始 06:00 → 当前营业日 2026-12-15）：
/// 推 5 分钟即验证 TTL 到期（缓存到期时钟绑定 Master <see cref="TimeProvider"/>）。
/// </para>
/// <para>
/// 覆盖：同 slot 同 <c>DataUpdatedAt</c>（Summary + 明细 3 页 + 改 keyword，B43）、meal 分槽互不污染（B44）、
/// TTL 到期重新生成且旧明细子键不再命中（B45）、并发首访单飞（计数器 + 20 并发 HTTP，B47）、
/// 失败不缓存、Details 先建 slot 与后到的 Summary 共享、<c>export=csv</c> 不走快照、
/// <c>Invalidate(storeId)</c>、键格式与关键字/夹取归一化。
/// </para>
/// </remarks>
public sealed class ReportSnapshotTests
{
    private const string SummaryPath = "/api/Admin/Reports/Summary";
    private const string DetailsPath = "/api/Admin/Reports/Details";

    /// <summary>起始固定时刻：本地 2026-12-15 12:03:20.789（当前营业日 2026-12-15）。</summary>
    private static readonly DateTimeOffset Now = LocalTime(2026, 12, 15, 12, 3, 20, 789);

    private static readonly DateOnly Today = new(2026, 12, 15);

    // ── B43 ★ 快照同页同 DataUpdatedAt ─────────────────────────────────────────

    [Fact]
    public async Task B43_Summary_details_pages_and_keyword_share_one_DataUpdatedAt_and_one_set_of_subkeys()
    {
        var clock = new MutableClock(Now);
        await using var host = await StartHostAsync(clock);
        var created = At(Today, 11, 0);
        var (orderId, tableId) = await SeedOrderAsync(host, Today, "RS-B43-001", created);
        await SeedDetailAsync(host, orderId, tableId, Today, 1, CancelSpec("宫保鸡丁", created.AddMinutes(1), 10m), created);
        await SeedDetailAsync(host, orderId, tableId, Today, 2, CancelSpec("鱼香肉丝", created.AddMinutes(2), 20m), created);
        await SeedDetailAsync(host, orderId, tableId, Today, 3, CancelSpec("麻婆豆腐", created.AddMinutes(3), 30m), created);

        var t0 = TruncateToSeconds(Now);
        var storeId = SnapshotStoreId(host);
        Assert.False(string.IsNullOrEmpty(storeId));
        var slotKey = ReportSnapshotStore.BuildSlotKey(storeId, Today, Today, null);

        // Summary 1 次 + Details 翻 3 页 + 改 keyword（同一 (store, from, to, meal)）
        var summary = await GetSummaryAsync(host, "?range=today");
        var page1 = await GetDetailsAsync(host, "?type=Cancel&range=today&page=1&pageSize=1");
        var page2 = await GetDetailsAsync(host, "?type=Cancel&range=today&page=2&pageSize=1");
        var page3 = await GetDetailsAsync(host, "?type=Cancel&range=today&page=3&pageSize=1");
        var keyword = await GetDetailsAsync(
            host,
            "?type=Cancel&range=today&keyword=" + Uri.EscapeDataString("宫保"));

        Assert.Equal(t0, summary.DataUpdatedAt);
        Assert.Equal(t0.Offset, summary.DataUpdatedAt.Offset);
        Assert.Equal(3m, summary.Kpis.CancelledQty);
        Assert.Equal(t0, page1.DataUpdatedAt);
        Assert.Equal(t0, page2.DataUpdatedAt);
        Assert.Equal(t0, page3.DataUpdatedAt);
        Assert.Equal(t0, keyword.DataUpdatedAt);

        // 页脚 Summary 三页相等（全量筛选，不随页变）
        Assert.Equal(page1.Summary, page2.Summary);
        Assert.Equal(page2.Summary, page3.Summary);
        Assert.Equal(3, page1.Summary.Count);
        Assert.Equal(3, page1.Total);
        Assert.Equal(3, page2.Total);
        Assert.Equal(3, page3.Total);
        Assert.Equal(1, page1.Rows[0].Seq);
        Assert.Equal(2, page2.Rows[0].Seq);
        Assert.Equal(3, page3.Rows[0].Seq);

        // 改 keyword：同一 slot（DataUpdatedAt 不变），但明细子键不同
        Assert.Equal(1, keyword.Total);
        Assert.Equal("宫保鸡丁", keyword.Rows[0].DishName);

        // 缓存键逐字对齐 §8.1
        var keys = CacheKeys(host);
        Assert.Equal("rpt:" + storeId + ":20261215:20261215:All", slotKey);
        Assert.Contains(slotKey, keys);
        Assert.Contains(slotKey + ":sum", keys);
        Assert.Contains(slotKey + ":det:Cancel:-:sum", keys);
        Assert.Contains(slotKey + ":det:Cancel:-:1:1", keys);
        Assert.Contains(slotKey + ":det:Cancel:-:2:1", keys);
        Assert.Contains(slotKey + ":det:Cancel:-:3:1", keys);
        Assert.Contains(slotKey + ":det:Cancel:宫保:sum", keys);
        Assert.Contains(slotKey + ":det:Cancel:宫保:1:50", keys);

        // slot 的 DataUpdatedAt / ExpiresAt（TTL = 5 分钟，自生成时刻起不滑动）
        var slot = host.Services.GetRequiredService<ReportSnapshotStore>().GetOrCreateSlot(slotKey);
        Assert.Equal(t0, slot.DataUpdatedAt);
        Assert.Equal(t0 + TimeSpan.FromMinutes(5), slot.ExpiresAt);

        // 5 分钟 + 1 秒后 → 新 slot（DataUpdatedAt 变大）
        clock.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
        var t1 = TruncateToSeconds(clock.GetLocalNow());
        Assert.True(t1 > t0);
        var refreshed = await GetSummaryAsync(host, "?range=today");
        Assert.Equal(t1, refreshed.DataUpdatedAt);
        Assert.Equal(3m, refreshed.Kpis.CancelledQty);
    }

    // ── B44 ★ 快照不跨筛选串（meal 分 slot）────────────────────────────────────

    [Fact]
    public async Task B44_Meal_filters_use_separate_slots_and_do_not_contaminate_each_other()
    {
        var clock = new MutableClock(Now);
        await using var host = await StartHostAsync(clock);
        var created = At(Today, 11, 0);
        var (orderId, tableId) = await SeedOrderAsync(host, Today, "RS-B44-001", created);
        await SeedDetailAsync(
            host, orderId, tableId, Today, 1,
            CancelSpec("午餐退菜", created.AddMinutes(1), 10m, MealPeriod.Lunch), created);
        await SeedDetailAsync(
            host, orderId, tableId, Today, 2,
            CancelSpec("晚餐退菜", created.AddMinutes(2), 20m, MealPeriod.Dinner, cancelledQty: 2m), created);

        var t0 = TruncateToSeconds(Now);
        var storeId = SnapshotStoreId(host);
        var lunchSlot = ReportSnapshotStore.BuildSlotKey(storeId, Today, Today, "Lunch");
        var allSlot = ReportSnapshotStore.BuildSlotKey(storeId, Today, Today, null);

        var lunch = await GetSummaryAsync(host, "?range=today&mealPeriod=Lunch");
        Assert.Equal("Lunch", lunch.MealPeriod);
        Assert.Equal(t0, lunch.DataUpdatedAt);
        Assert.Equal(1m, lunch.Kpis.CancelledQty);

        // 10 秒后查「全部」→ 新 slot（key 含 All），数据只含全量（1 + 2）
        clock.Advance(TimeSpan.FromSeconds(10));
        var t1 = TruncateToSeconds(clock.GetLocalNow());
        var all = await GetSummaryAsync(host, "?range=today");
        Assert.Null(all.MealPeriod);
        Assert.Equal(t1, all.DataUpdatedAt);
        Assert.Equal(3m, all.Kpis.CancelledQty);

        // 再推 10 秒：两个 slot 各自仍命中自己那份，互不污染
        clock.Advance(TimeSpan.FromSeconds(10));
        var lunchAgain = await GetSummaryAsync(host, "?range=today&mealPeriod=Lunch");
        Assert.Equal(t0, lunchAgain.DataUpdatedAt);
        Assert.Equal("Lunch", lunchAgain.MealPeriod);
        Assert.Equal(1m, lunchAgain.Kpis.CancelledQty);

        var allAgain = await GetSummaryAsync(host, "?range=today");
        Assert.Equal(t1, allAgain.DataUpdatedAt);
        Assert.Null(allAgain.MealPeriod);
        Assert.Equal(3m, allAgain.Kpis.CancelledQty);

        var keys = CacheKeys(host);
        Assert.Contains(lunchSlot, keys);
        Assert.Contains(allSlot, keys);
        Assert.Contains(lunchSlot + ":sum", keys);
        Assert.Contains(allSlot + ":sum", keys);
        Assert.NotEqual(lunchSlot, allSlot);

        // Details 同 (from, to, meal) → 复用 Lunch slot 的 DataUpdatedAt；不同 meal 不串
        var lunchDetails = await GetDetailsAsync(host, "?type=Cancel&range=today&mealPeriod=Lunch");
        Assert.Equal("Lunch", lunchDetails.MealPeriod);
        Assert.Equal(1, lunchDetails.Total);
        Assert.Equal(t0, lunchDetails.DataUpdatedAt);

        var allDetails = await GetDetailsAsync(host, "?type=Cancel&range=today");
        Assert.Null(allDetails.MealPeriod);
        Assert.Equal(2, allDetails.Total);
        Assert.Equal(t1, allDetails.DataUpdatedAt);
    }

    // ── B45 快照 TTL 到期 ──────────────────────────────────────────────────────

    [Fact]
    public async Task B45_Slot_expiry_regenerates_summary_and_detail_subkeys()
    {
        var clock = new MutableClock(Now);
        await using var host = await StartHostAsync(clock);
        var created = At(Today, 11, 0);
        var (orderId, tableId) = await SeedOrderAsync(host, Today, "RS-B45-001", created);
        await SeedDetailAsync(host, orderId, tableId, Today, 1, CancelSpec("第一行", created.AddMinutes(1), 10m), created);

        var t0 = TruncateToSeconds(Now);
        var summary = await GetSummaryAsync(host, "?range=today");
        var details = await GetDetailsAsync(host, "?type=Cancel&range=today&pageSize=50");
        Assert.Equal(t0, summary.DataUpdatedAt);
        Assert.Equal(t0, details.DataUpdatedAt);
        Assert.Equal(1, details.Total);
        Assert.Equal(1m, summary.Kpis.CancelledQty);

        // 窗口内新增一行：TTL 未到 → 仍命中旧快照（旧明细页/旧 Summary）
        await SeedDetailAsync(host, orderId, tableId, Today, 2, CancelSpec("第二行", created.AddMinutes(2), 20m), created);
        var cachedDetails = await GetDetailsAsync(host, "?type=Cancel&range=today&pageSize=50");
        var cachedSummary = await GetSummaryAsync(host, "?range=today");
        Assert.Equal(t0, cachedDetails.DataUpdatedAt);
        Assert.Equal(1, cachedDetails.Total);
        Assert.Equal(t0, cachedSummary.DataUpdatedAt);
        Assert.Equal(1m, cachedSummary.Kpis.CancelledQty);

        // 推 5 分钟 + 1 秒：slot 与全部子键一同到期（AbsoluteExpiration = slot.ExpiresAt）→ 重新生成
        clock.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
        var t1 = TruncateToSeconds(clock.GetLocalNow());
        Assert.True(t1 > t0);

        var regeneratedDetails = await GetDetailsAsync(host, "?type=Cancel&range=today&pageSize=50");
        Assert.Equal(t1, regeneratedDetails.DataUpdatedAt);
        Assert.Equal(2, regeneratedDetails.Total);
        Assert.Equal(2, regeneratedDetails.Summary.Count);

        var regeneratedSummary = await GetSummaryAsync(host, "?range=today");
        Assert.Equal(t1, regeneratedSummary.DataUpdatedAt);
        Assert.Equal(2m, regeneratedSummary.Kpis.CancelledQty);

        var slotKey = ReportSnapshotStore.BuildSlotKey(SnapshotStoreId(host), Today, Today, null);
        var slot = host.Services.GetRequiredService<ReportSnapshotStore>().GetOrCreateSlot(slotKey);
        Assert.Equal(t1, slot.DataUpdatedAt);
        Assert.Equal(t1 + TimeSpan.FromMinutes(5), slot.ExpiresAt);
    }

    // ── B47 ★ 并发首访单飞 ─────────────────────────────────────────────────────

    [Fact]
    public async Task B47_Concurrent_first_access_runs_factory_once()
    {
        var clock = new MutableClock(Now);
        await using var host = await StartHostAsync(clock);
        var store = host.Services.GetRequiredService<ReportSnapshotStore>();
        var slotKey = ReportSnapshotStore.BuildSlotKey("S-INFLIGHT", Today, Today, null);
        var calls = 0;

        async Task<string> Factory(ReportSnapshotSlot slot)
        {
            Interlocked.Increment(ref calls);
            await Task.Delay(100);
            return slot.SlotKey;
        }

        var tasks = Enumerable.Range(0, 20)
            .Select(_ => Task.Run(() => store.GetOrBuildSummaryAsync(slotKey, Factory)))
            .ToArray();
        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, calls);
        Assert.All(results, result => Assert.Equal(slotKey, result));
        Assert.Contains(slotKey + ":sum", CacheKeys(host));
    }

    [Fact]
    public async Task B47_Twenty_concurrent_summary_requests_share_one_snapshot()
    {
        var clock = new MutableClock(Now);
        await using var host = await StartHostAsync(clock);
        var created = At(Today, 11, 0);
        var (orderId, tableId) = await SeedOrderAsync(host, Today, "RS-B47-001", created);
        await SeedDetailAsync(host, orderId, tableId, Today, 1, CancelSpec("宫保鸡丁", created.AddMinutes(1), 10m), created);

        var expected = TruncateToSeconds(Now);
        var tasks = Enumerable.Range(0, 20)
            .Select(_ => host.GetAsync<ReportSummaryDto>(SummaryPath + "?range=today"))
            .ToArray();
        var responses = await Task.WhenAll(tasks);

        Assert.All(responses, response =>
        {
            Assert.Equal("OK", response.ErrorCode);
            Assert.Equal(expected, response.DataUpdatedAt);
            Assert.Equal(1m, response.Kpis.CancelledQty);
        });
        Assert.Equal(1, CacheKeys(host).Count(key => key.EndsWith(":sum", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Failed_factory_is_removed_and_retried_on_next_access()
    {
        var clock = new MutableClock(Now);
        await using var host = await StartHostAsync(clock);
        var store = host.Services.GetRequiredService<ReportSnapshotStore>();
        var slotKey = ReportSnapshotStore.BuildSlotKey("S-FAIL", Today, Today, "Lunch");
        var calls = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.GetOrBuildSummaryAsync<string>(slotKey, _ =>
            {
                Interlocked.Increment(ref calls);
                throw new InvalidOperationException("boom");
            }));
        Assert.Equal(1, calls);
        Assert.DoesNotContain(slotKey + ":sum", CacheKeys(host));

        // 失败不缓存：下一次重新调用工厂并成功
        var retry = await store.GetOrBuildSummaryAsync(slotKey, _ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult("ok");
        });
        Assert.Equal("ok", retry);
        Assert.Equal(2, calls);
        Assert.Contains(slotKey + ":sum", CacheKeys(host));
    }

    // ── 同 slot 的 DataUpdatedAt 一律取 slot 的（不是子键生成时刻）───────────────

    [Fact]
    public async Task Slot_created_by_details_is_shared_by_later_summary()
    {
        var clock = new MutableClock(Now);
        await using var host = await StartHostAsync(clock);
        var created = At(Today, 11, 0);
        var (orderId, tableId) = await SeedOrderAsync(host, Today, "RS-SLOT-001", created);
        await SeedDetailAsync(host, orderId, tableId, Today, 1, CancelSpec("宫保鸡丁", created.AddMinutes(1), 10m), created);

        var t0 = TruncateToSeconds(Now);
        var details = await GetDetailsAsync(host, "?type=Cancel&range=today");
        Assert.Equal(t0, details.DataUpdatedAt);
        Assert.Equal(1, details.Total);

        // 10 秒后才查 Summary：槽已由 Details 建好 → Summary 的 DataUpdatedAt 仍是 slot 的（不是现在）
        clock.Advance(TimeSpan.FromSeconds(10));
        var summary = await GetSummaryAsync(host, "?range=today");
        Assert.Equal(t0, summary.DataUpdatedAt);
        Assert.Equal(1m, summary.Kpis.CancelledQty);
        Assert.NotEqual(TruncateToSeconds(clock.GetLocalNow()), summary.DataUpdatedAt);
    }

    // ── export=csv 不走快照 ────────────────────────────────────────────────────

    [Fact]
    public async Task Export_csv_is_not_cached_and_uses_current_generation_time()
    {
        var clock = new MutableClock(Now);
        await using var host = await StartHostAsync(clock);
        var created = At(Today, 11, 0);
        var (orderId, tableId) = await SeedOrderAsync(host, Today, "RS-CSV-001", created);
        await SeedDetailAsync(host, orderId, tableId, Today, 1, CancelSpec("第一行", created.AddMinutes(1), 10m), created);

        var t0 = TruncateToSeconds(Now);
        var first = await GetDetailsAsync(host, "?type=Cancel&range=today");
        Assert.Equal(1, first.Total);
        Assert.Equal(t0, first.DataUpdatedAt);

        // 窗口内新增一行
        await SeedDetailAsync(host, orderId, tableId, Today, 2, CancelSpec("第二行", created.AddMinutes(2), 20m), created);

        // CSV 直接查（全量、不走快照）：看到新增行；X-Kds-DataUpdatedAt = 当次生成时刻
        var csv1 = await GetCsvAsync(host, "?type=Cancel&range=today&export=csv");
        Assert.Equal(3, csv1.Lines.Length);   // 表头 + 2 数据行
        Assert.Equal(t0, csv1.DataUpdatedAt);

        clock.Advance(TimeSpan.FromSeconds(3));
        var t2 = TruncateToSeconds(clock.GetLocalNow());
        var csv2 = await GetCsvAsync(host, "?type=Cancel&range=today&export=csv");
        Assert.Equal(3, csv2.Lines.Length);
        Assert.Equal(t2, csv2.DataUpdatedAt);

        // JSON 仍命中旧快照（TTL 未到），且快照里没有任何 csv 键
        var second = await GetDetailsAsync(host, "?type=Cancel&range=today");
        Assert.Equal(1, second.Total);
        Assert.Equal(t0, second.DataUpdatedAt);
        Assert.DoesNotContain(CacheKeys(host), key => key.Contains("csv", StringComparison.OrdinalIgnoreCase));
    }

    // ── Invalidate(storeId)（测试可调失效）──────────────────────────────────────

    [Fact]
    public async Task Invalidate_removes_slot_and_subkeys_for_the_store_only()
    {
        var clock = new MutableClock(Now);
        await using var host = await StartHostAsync(clock);
        var created = At(Today, 11, 0);
        var (orderId, tableId) = await SeedOrderAsync(host, Today, "RS-INV-001", created);
        await SeedDetailAsync(host, orderId, tableId, Today, 1, CancelSpec("第一行", created.AddMinutes(1), 10m), created);

        var t0 = TruncateToSeconds(Now);
        var storeId = SnapshotStoreId(host);
        var summary = await GetSummaryAsync(host, "?range=today");
        var details = await GetDetailsAsync(host, "?type=Cancel&range=today");
        Assert.Equal(t0, summary.DataUpdatedAt);
        Assert.Equal(t0, details.DataUpdatedAt);
        Assert.Equal(1m, summary.Kpis.CancelledQty);

        // 另一门店的 slot 不该被本次 Invalidate 波及
        var store = host.Services.GetRequiredService<ReportSnapshotStore>();
        var otherSlotKey = ReportSnapshotStore.BuildSlotKey("S-OTHER", Today, Today, null);
        var otherSlot = store.GetOrCreateSlot(otherSlotKey);

        await SeedDetailAsync(host, orderId, tableId, Today, 2, CancelSpec("第二行", created.AddMinutes(2), 20m), created);
        clock.Advance(TimeSpan.FromSeconds(5));
        var cached = await GetSummaryAsync(host, "?range=today");
        Assert.Equal(t0, cached.DataUpdatedAt);
        Assert.Equal(1m, cached.Kpis.CancelledQty);

        store.Invalidate(storeId);

        var keysAfter = CacheKeys(host);
        Assert.DoesNotContain(keysAfter, key => key.StartsWith("rpt:" + storeId + ":", StringComparison.Ordinal));
        Assert.Contains(otherSlotKey, keysAfter);
        Assert.Equal(otherSlot.DataUpdatedAt, store.GetOrCreateSlot(otherSlotKey).DataUpdatedAt);

        var t1 = TruncateToSeconds(clock.GetLocalNow());
        var refreshed = await GetSummaryAsync(host, "?range=today");
        Assert.Equal(t1, refreshed.DataUpdatedAt);
        Assert.Equal(2m, refreshed.Kpis.CancelledQty);
        var refreshedDetails = await GetDetailsAsync(host, "?type=Cancel&range=today");
        Assert.Equal(t1, refreshedDetails.DataUpdatedAt);
        Assert.Equal(2, refreshedDetails.Total);
    }

    // ── 子键：关键字归一化 + 夹取后的 page/pageSize ─────────────────────────────

    [Fact]
    public async Task Detail_subkeys_use_normalized_keyword_and_clamped_paging()
    {
        var clock = new MutableClock(Now);
        await using var host = await StartHostAsync(clock);
        var created = At(Today, 11, 0);
        var (orderId, tableId) = await SeedOrderAsync(host, Today, "RS-KW-001", created);
        await SeedDetailAsync(
            host, orderId, tableId, Today, 1,
            CancelSpec("Kung Pao 鸡丁", created.AddMinutes(1), 10m), created);

        var details = await GetDetailsAsync(
            host,
            "?type=Cancel&range=today&keyword=" + Uri.EscapeDataString("  KUNG PAO  ") + "&page=0&pageSize=500");
        Assert.Equal(1, details.Page);
        Assert.Equal(200, details.PageSize);
        Assert.Equal(1, details.Total);
        Assert.Equal("Kung Pao 鸡丁", details.Rows[0].DishName);

        var slotKey = ReportSnapshotStore.BuildSlotKey(SnapshotStoreId(host), Today, Today, null);
        var keys = CacheKeys(host);
        Assert.Contains(slotKey + ":det:Cancel:kung pao:sum", keys);
        Assert.Contains(slotKey + ":det:Cancel:kung pao:1:200", keys);

        // Trim / 大小写不同但归一化一致 → 命中同一子键（不新增键）
        var again = await GetDetailsAsync(host, "?type=Cancel&range=today&keyword=kung%20pao&page=1&pageSize=200");
        Assert.Equal(1, again.Total);
        Assert.Equal(
            2,
            CacheKeys(host).Count(key => key.StartsWith(slotKey + ":det:Cancel:kung pao:", StringComparison.Ordinal)));
        Assert.DoesNotContain(CacheKeys(host), key => key.Contains("KUNG PAO", StringComparison.Ordinal));
    }

    // ── 键格式（§8.1 逐字）────────────────────────────────────────────────────

    [Fact]
    public void Key_formats_match_contract_section_8_1()
    {
        var slot = ReportSnapshotStore.BuildSlotKey("S001", new DateOnly(2026, 7, 1), new DateOnly(2026, 7, 31), "Lunch");
        Assert.Equal("rpt:S001:20260701:20260731:Lunch", slot);
        Assert.Equal(
            "rpt:S001:20260701:20260731:All",
            ReportSnapshotStore.BuildSlotKey("S001", new DateOnly(2026, 7, 1), new DateOnly(2026, 7, 31), null));
        Assert.Equal(
            "rpt:S001:20260701:20260731:All",
            ReportSnapshotStore.BuildSlotKey("S001", new DateOnly(2026, 7, 1), new DateOnly(2026, 7, 31), "   "));

        Assert.Equal(slot + ":sum", ReportSnapshotStore.BuildSummaryKey(slot));
        Assert.Equal(slot + ":det:Cancel:-:sum", ReportSnapshotStore.BuildDetailSummaryKey(slot, "Cancel", null));
        Assert.Equal(slot + ":det:Cancel:-:2:50", ReportSnapshotStore.BuildDetailPageKey(slot, "Cancel", "   ", 2, 50));
        Assert.Equal(slot + ":det:All:宫保 a:1:200", ReportSnapshotStore.BuildDetailPageKey(slot, "All", "  宫保 A  ", 1, 200));
        Assert.Equal(slot + ":det:Void:100%_辣:sum", ReportSnapshotStore.BuildDetailSummaryKey(slot, "Void", " 100%_辣 "));

        Assert.Equal("-", ReportSnapshotStore.NormalizeKeyword(null));
        Assert.Equal("-", ReportSnapshotStore.NormalizeKeyword(string.Empty));
        Assert.Equal("-", ReportSnapshotStore.NormalizeKeyword("   "));
        Assert.Equal("abc def", ReportSnapshotStore.NormalizeKeyword("  ABC Def "));
    }

    // ── 公共辅助 ───────────────────────────────────────────────────────────────

    private static Task<KdsApiTestHost> StartHostAsync(MutableClock clock)
        => KdsApiTestHost.StartAsync(clock: clock);

    private static string SnapshotStoreId(KdsApiTestHost host)
        => host.Services.GetRequiredService<MasterSnapshot>().Store.StoreId;

    private static HashSet<string> CacheKeys(KdsApiTestHost host)
    {
        var cache = (MemoryCache)host.Services.GetRequiredService<IMemoryCache>();
        return [.. cache.Keys.OfType<string>()];
    }

    private static DateTimeOffset LocalTime(int year, int month, int day, int hour, int minute, int second, int millisecond)
    {
        var local = new DateTime(year, month, day, hour, minute, second, millisecond, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    private static DateTimeOffset At(DateOnly date, int hour, int minute)
        => LocalTime(date.Year, date.Month, date.Day, hour, minute, 0, 0);

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var offset = value.Offset;
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(offset);
    }

    private static Task<ReportSummaryDto> GetSummaryAsync(KdsApiTestHost host, string query)
        => host.GetAsync<ReportSummaryDto>(SummaryPath + query);

    private static Task<ReportDetailPageDto> GetDetailsAsync(KdsApiTestHost host, string query)
        => host.GetAsync<ReportDetailPageDto>(DetailsPath + query);

    private static async Task<(string[] Lines, DateTimeOffset DataUpdatedAt)> GetCsvAsync(KdsApiTestHost host, string query)
    {
        using var response = await host.Client.GetAsync(DetailsPath + query);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv", response.Content.Headers.ContentType?.MediaType);
        var header = Assert.Single(response.Headers.GetValues("X-Kds-DataUpdatedAt"));
        var dataUpdatedAt = DateTimeOffset.ParseExact(
            header,
            "yyyy-MM-dd'T'HH:mm:sszzz",
            CultureInfo.InvariantCulture);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]);
        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        var lines = text.Split("\r\n");
        Assert.Equal(string.Empty, lines[^1]);
        return (lines[..^1], dataUpdatedAt);
    }

    private static async Task<string> StoreIdAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        return (await db.StoreConfigs.AsNoTracking().OrderBy(row => row.Uid).FirstAsync()).StoreId;
    }

    private static async Task<(Guid OrderId, Guid TableId)> SeedOrderAsync(
        KdsApiTestHost host,
        DateOnly businessDate,
        string posOrderNo,
        DateTimeOffset orderCreateTime)
    {
        var storeId = await StoreIdAsync(host);
        var orderId = Guid.NewGuid();
        var tableId = Guid.NewGuid();
        await using var db = host.CreateDbContext();
        db.OrderHeaders.Add(new OrderHeader
        {
            OrderId = orderId,
            StoreId = storeId,
            PosOrderNo = posOrderNo,
            OrderType = OrderType.DineIn,
            GuestCount = 2,
            TableUids = tableId.ToString("D"),
            PosSource = "Tests",
            IsSharedTable = false,
            IsHeld = false,
            OrderCreateTime = orderCreateTime,
            ReceivedAt = orderCreateTime,
            BusinessDate = businessDate,
            OrderStatus = OrderStatus.Normal,
            Version = 1,
            CreatedAt = orderCreateTime,
            CreatedBy = "Tests",
            UpdatedAt = orderCreateTime,
            UpdatedBy = "Tests",
        });
        db.OrderTableRels.Add(new OrderTableRel
        {
            Uid = Guid.NewGuid(),
            OrderId = orderId,
            TableId = tableId,
            TableCodeSnapshot = "T01",
            SortOrderSnapshot = 1,
            AreaNameSnapshot = "一楼大厅",
            Status = "Active",
            OpenedAt = orderCreateTime,
            CreatedAt = orderCreateTime,
            CreatedBy = "Tests",
            UpdatedAt = orderCreateTime,
            UpdatedBy = "Tests",
        });
        await db.SaveChangesAsync();
        return (orderId, tableId);
    }

    private static async Task SeedDetailAsync(
        KdsApiTestHost host,
        Guid orderId,
        Guid tableId,
        DateOnly businessDate,
        int lineNo,
        DetailSpec spec,
        DateTimeOffset createdAt)
    {
        await using var db = host.CreateDbContext();
        db.OrderDetails.Add(new OrderDetail
        {
            DetailId = Guid.NewGuid(),
            OrderId = orderId,
            TableId = tableId,
            LineNo = lineNo,
            DishItemId = null,
            DishName = spec.DishName,
            Qty = spec.Qty,
            CompletedQty = spec.Qty - spec.CancelledQty,
            CancelledQty = spec.CancelledQty,
            QtyStepSnapshot = 1m,
            Unit = "份",
            TableNo = spec.TableNo,
            TableSortOrder = 1,
            IsGift = false,
            GiftQty = 0m,
            IsCancel = spec.CancelledQty > 0m,
            IsRemind = false,
            IsTimeout = false,
            TimeoutSeconds = null,
            RemindCount = 0,
            CancelAt = spec.CancelAt,
            CancelBy = spec.CancelBy,
            CancelReason = spec.CancelReason,
            VoidQty = 0m,
            WaiterName = spec.WaiterName,
            UnitPrice = spec.Amount,
            Amount = spec.Amount,
            WorkflowStage = WorkflowStage.Done,
            StageStatus = StageStatus.Waiting,
            StagePathSnapshot = "Prep,Cook,Expo",
            StatusUpdatedAt = createdAt,
            TotalWaitBeginTime = createdAt,
            TotalTimeoutSeconds = 900,
            TotalTimeoutSource = TimeoutSource.Store,
            ProducedAt = createdAt.AddSeconds(120),
            ProducedSeconds = 120,
            BusinessDate = businessDate,
            MealPeriod = spec.Meal,
            Version = 1,
            CreatedAt = createdAt,
            CreatedBy = "Tests",
            UpdatedAt = createdAt,
            UpdatedBy = "Tests",
            IsDeleted = false,
        });
        await db.SaveChangesAsync();
    }

    private static DetailSpec CancelSpec(
        string dishName,
        DateTimeOffset cancelAt,
        decimal amount,
        MealPeriod meal = MealPeriod.Lunch,
        decimal cancelledQty = 1m)
        => new()
        {
            DishName = dishName,
            TableNo = "T01",
            WaiterName = "张服务",
            Qty = cancelledQty,
            CancelledQty = cancelledQty,
            Amount = amount,
            CancelAt = cancelAt,
            CancelBy = "PosEvent:Item.Remove",
            CancelReason = "客人不要了",
            Meal = meal,
        };

    /// <summary>明细造数规格（只保留快照用例用到的字段）。</summary>
    private sealed class DetailSpec
    {
        public string DishName { get; init; } = "宫保鸡丁";

        public string? TableNo { get; init; } = "T01";

        public string? WaiterName { get; init; } = "张服务";

        public decimal Qty { get; init; } = 1m;

        public decimal CancelledQty { get; init; }

        public decimal? Amount { get; init; } = 10m;

        public DateTimeOffset? CancelAt { get; init; }

        public string? CancelBy { get; init; }

        public string? CancelReason { get; init; }

        public MealPeriod? Meal { get; init; } = MealPeriod.Lunch;
    }

    /// <summary>可推时钟（测试用）：UTC 与本地时区偏移固定，<see cref="Advance"/> 推时间验证 TTL。</summary>
    private sealed class MutableClock : TimeProvider
    {
        private readonly TimeZoneInfo _zone;
        private long _utcTicks;

        public MutableClock(DateTimeOffset now)
        {
            _utcTicks = now.UtcTicks;
            _zone = TimeZoneInfo.CreateCustomTimeZone(
                "KdsReportSnapshotTestFixed",
                now.Offset,
                "KdsReportSnapshotTestFixed",
                "KdsReportSnapshotTestFixed");
        }

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

        public override TimeZoneInfo LocalTimeZone => _zone;

        public void Advance(TimeSpan delta) => Interlocked.Add(ref _utcTicks, delta.Ticks);
    }
}
