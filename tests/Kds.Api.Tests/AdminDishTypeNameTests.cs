namespace Kds.Api.Tests;

using System.Net;
using System.Net.Http.Json;
using Kds.Api.Contracts;
using Kds.Api.Snapshot;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 管理端品项列表下发品类名（<c>GET /api/Admin/dishes</c> · <c>DishTypeName</c>）契约测试。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite + 真种子）：<c>DishTypeName</c> 取自快照里 <c>DishType.TypeName</c>
/// 的本地化解析结果（主语言优先，与 <c>SnapshotLoader.ResolveName</c> 同口径）；
/// <c>DishTypeId</c> 为空或类型不存在 → <c>null</c>；缺主语言 → 字典序第一个非空；非 JSON 原串 → 原样回落。
/// </remarks>
public sealed class AdminDishTypeNameTests
{
    [Fact]
    public async Task Admin_dishes_carry_dish_type_name_resolved_from_main_language()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var dishes = await host.GetAsync<AdminListResponse<AdminDishDto>>("/api/Admin/dishes");
        Assert.Equal("OK", dishes.ErrorCode);

        // 种子：宫保鸡丁 → 热菜（HT）；可乐 → 饮品（YP）
        var kungpao = dishes.Items.Single(item => item.ItemCode == "d_kungpao");
        Assert.Equal("热菜", kungpao.DishTypeName);
        var coke = dishes.Items.Single(item => item.ItemCode == "d_coke");
        Assert.Equal("饮品", coke.DishTypeName);

        // 有品类的品项一律下发已解析的展示名（不得把 LocalizedText JSON 原文透给前端）
        Assert.All(dishes.Items.Where(item => item.DishTypeId is not null), item =>
        {
            Assert.False(string.IsNullOrWhiteSpace(item.DishTypeName), $"{item.ItemCode} 缺少 DishTypeName");
            Assert.DoesNotContain("\"zh-CN\"", item.DishTypeName!, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Admin_dishes_dish_type_name_is_null_when_dish_type_id_is_null()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var body = new Dictionary<string, object?>
        {
            ["ItemCode"] = "d-notype-01",
            ["Name"] = "无品类菜",
            ["Names"] = null,
            ["DishTypeId"] = null,
            ["SaleMode"] = "ByPiece",
            ["QtyStep"] = 1m,
            ["Unit"] = "份",
            ["TotalTimeoutSeconds"] = null,
            ["SortOrder"] = 0,
            ["IsEnabled"] = true,
            ["StationIds"] = Array.Empty<Guid>(),
        };

        var (status, raw) = await host.PostAsync("/api/Admin/dishes", body);
        Assert.Equal(HttpStatusCode.OK, status);
        var created = KdsApiTestHost.Parse<AdminWriteResponse<AdminDishDto>>(raw);
        Assert.Equal("OK", created.ErrorCode);
        Assert.Null(created.Item.DishTypeId);
        Assert.Null(created.Item.DishTypeName);

        var dishes = await host.GetAsync<AdminListResponse<AdminDishDto>>("/api/Admin/dishes");
        var listed = dishes.Items.Single(item => item.Uid == created.Item.Uid);
        Assert.Null(listed.DishTypeId);
        Assert.Null(listed.DishTypeName);
    }

    [Fact]
    public async Task Admin_dishes_dish_type_name_falls_back_when_main_language_is_missing_or_not_localized_json()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        await using (var db = host.CreateDbContext())
        {
            // HT：本地化 JSON 缺主语言（zh-CN）→ 按 key 字典序（Ordinal）取第一个非空（en-US < ja-JP）
            var hot = await db.DishTypes.SingleAsync(type => type.TypeCode == "HT");
            hot.TypeName = "{\"en-US\":\"Hot dishes Only\",\"ja-JP\":\"熱菜\"}";

            // TP：非 JSON 纯文本 → 原样回落
            var soup = await db.DishTypes.SingleAsync(type => type.TypeCode == "TP");
            soup.TypeName = "SoupPlainText";
            await db.SaveChangesAsync();

            var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
            snapshot.Load(await SnapshotLoader.LoadAsync(db, DateTimeOffset.Now));
        }

        var dishes = await host.GetAsync<AdminListResponse<AdminDishDto>>("/api/Admin/dishes");
        var kungpao = dishes.Items.Single(item => item.ItemCode == "d_kungpao");
        Assert.Equal("Hot dishes Only", kungpao.DishTypeName);
        var soupDish = dishes.Items.Single(item => item.ItemCode == "d_soup");
        Assert.Equal("SoupPlainText", soupDish.DishTypeName);
    }
}
