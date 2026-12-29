namespace Kds.Api.Tests;

using System.Net;
using System.Text.Json;
using Kds.Api.Snapshot;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 路由追溯 / 矩阵验收（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §4 / §5 / §13 B 组 B28–B46）
/// 的共享夹具与 JSON 断言辅助。
/// </summary>
/// <remarks>
/// 与 <c>RoutingSelfCheckTests</c> 同样：全部走真宿主（真 SQLite 迁移 + 真种子 + 真 Kestrel），不依赖运行中的 :5000；
/// 每个用例先软删种子配置（隔离）→ 造最小配置 → 重载 <see cref="MasterSnapshot"/> → 调端点。
/// 断言一律读原始 JSON（<see cref="JsonDocument"/>）锁字段名，不依赖 DTO 形状。
/// </remarks>
internal static class RoutingTestSupport
{
    /// <summary><c>GET /api/Admin/Routing/Trace</c>。</summary>
    public const string TracePath = "/api/Admin/Routing/Trace";

    /// <summary><c>GET /api/Admin/Routing/Matrix</c>。</summary>
    public const string MatrixPath = "/api/Admin/Routing/Matrix";

    /// <summary><c>GET /api/Admin/Routing/Matrix/Export</c>。</summary>
    public const string ExportPath = "/api/Admin/Routing/Matrix/Export";

    /// <summary>测试账号口令。</summary>
    public const string Password = "Passw0rd!2026";

    /// <summary>起隔离宿主并清空种子配置（软删，隔离；用例随后自行造最小配置 → 重载投影）。</summary>
    public static async Task<KdsApiTestHost> StartConfiguredAsync()
    {
        var host = await KdsApiTestHost.StartAsync();
        try
        {
            await using (var db = host.CreateDbContext())
            {
                await db.TerminalPanes.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsDeleted, true));
                await db.TerminalConfigs.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsDeleted, true));
                await db.Stations.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsDeleted, true));
                await db.DishItems.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsDeleted, true));
                await db.DishTypes.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsDeleted, true));
                await db.DiningTables.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsDeleted, true));
            }

            await ReloadSnapshotAsync(host);
            return host;
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    /// <summary>重载 <see cref="MasterSnapshot"/>（推进 <c>ConfigRevision</c> → 路由缓存下次访问真重建）。</summary>
    public static async Task ReloadSnapshotAsync(KdsApiTestHost host)
    {
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        await using var db = host.CreateDbContext();
        snapshot.Load(await SnapshotLoader.LoadAsync(db, DateTimeOffset.Now));
    }

    /// <summary>GET + 断言状态码 + 解析原始 JSON（调用方 <see cref="JsonDocument"/> 负责 Dispose）。</summary>
    public static async Task<JsonDocument> GetJsonAsync(HttpClient client, string path, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == expected,
            $"GET {path} 期望 {(int)expected}，实际 {(int)response.StatusCode}：{body}");
        return JsonDocument.Parse(body);
    }

    /// <summary>GET 并按 <see cref="ApiJson"/> 口径反序列化失败信封（400 / 404 / 401 / 403）。</summary>
    public static async Task<Kds.Api.Contracts.ApiError> GetErrorAsync(HttpClient client, string path, HttpStatusCode expected)
    {
        using var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == expected,
            $"GET {path} 期望 {(int)expected}，实际 {(int)response.StatusCode}：{body}");
        return KdsApiTestHost.Parse<Kds.Api.Contracts.ApiError>(body);
    }

    /// <summary>URL 编码查询参数值。</summary>
    public static string Enc(string value) => Uri.EscapeDataString(value);

    /// <summary>GUID 集合 → 逗号分隔原文（含首尾逗号，与库里格式一致）。</summary>
    public static string Csv(params Guid[] ids) =>
        "," + string.Join(",", ids.Select(x => x.ToString("D"))) + ",";

    public static DateTimeOffset Timestamp() => new(2026, 12, 29, 12, 0, 0, TimeSpan.FromHours(8));

    public static DishType NewType(
        string storeId,
        Guid uid,
        string code,
        string? stagePath,
        int sortOrder = 0,
        string? typeName = null) => new()
    {
        Uid = uid,
        StoreId = storeId,
        TypeCode = code,
        TypeName = typeName ?? $"品类{code}",
        SortOrder = sortOrder,
        DefaultStagePath = stagePath,
        CreatedAt = Timestamp(),
        UpdatedAt = Timestamp(),
        IsDeleted = false,
    };

    public static DishItem NewDish(
        string storeId,
        Guid uid,
        string code,
        Guid? typeId,
        bool enabled = true,
        bool soldOut = false,
        string? name = null,
        bool deleted = false) => new()
    {
        Uid = uid,
        StoreId = storeId,
        ItemCode = code,
        ItemName = name ?? $"品项{code}",
        DishTypeId = typeId,
        SaleMode = SaleMode.ByPiece,
        QtyStep = 1m,
        IsEnabled = enabled,
        IsSoldOut = soldOut,
        CreatedAt = Timestamp(),
        UpdatedAt = Timestamp(),
        IsDeleted = deleted,
    };

    public static Station NewStation(
        string storeId,
        Guid uid,
        string code,
        string? includeTypeIds = null,
        string? excludeItemIds = null,
        string? includeItemIds = null,
        bool enabled = true,
        int sortOrder = 0,
        string? name = null) => new()
    {
        Uid = uid,
        StoreId = storeId,
        StationCode = code,
        Name = name ?? $"档口{code}",
        SortOrder = sortOrder,
        IncludeTypeIds = includeTypeIds,
        ExcludeItemIds = excludeItemIds,
        IncludeItemIds = includeItemIds,
        IsEnabled = enabled,
        EnableVoice = true,
        CreatedAt = Timestamp(),
        UpdatedAt = Timestamp(),
        IsDeleted = false,
    };

    public static TerminalConfig NewScreen(
        string storeId,
        Guid uid,
        string code,
        TerminalType type,
        Stage? role,
        string? visibleStages,
        Guid[]? stationIds = null,
        Guid[]? tableIds = null,
        string? areaIds = null,
        bool enabled = true,
        string paneLayout = "Single",
        string? name = null)
    {
        var timestamp = Timestamp();
        return new TerminalConfig
        {
            Uid = uid,
            StoreId = storeId,
            TerminalCode = code,
            TerminalName = name ?? $"屏{code}",
            TerminalType = type,
            Role = role,
            VisibleStages = visibleStages,
            StationIds = stationIds is null || stationIds.Length == 0 ? null : Csv(stationIds),
            TableIds = tableIds is null || tableIds.Length == 0 ? null : Csv(tableIds),
            TableAreaIds = areaIds,
            BaseGroupMode = "TableMode",
            DefaultView = "BaseGroupView",
            CurrentLang = "zh-CN",
            PageSize = 20,
            ItemView_DetailMode = "SinglePortion",
            ItemView_SortMode = "TableFirst",
            SingleView_SortMode = "WaitDuration",
            TableView_SortMode = "TableOrder",
            CardSize = "S",
            CardRows = 0,
            DishSortMode = "OrderSeq",
            Merge_DiffOrder = true,
            Merge_DiffFlavor = true,
            Merge_DineInTakeaway = true,
            Merge_ComboAndNormal = true,
            Merge_Timeout = true,
            Merge_Rush = true,
            Merge_Hold = true,
            EnableOperate = true,
            IsEnabled = enabled,
            EnableCall = true,
            EnableVoice = true,
            CallRepeatCount = 1,
            PaneLayout = paneLayout,
            ConfigVersion = 1,
            AppliedConfigVersion = 0,
            CreatedAt = timestamp,
            CreatedBy = "Tests",
            UpdatedAt = timestamp,
            UpdatedBy = "Tests",
            IsDeleted = false,
        };
    }

    public static DiningTable NewTable(
        string storeId,
        Guid uid,
        string code,
        string? areaName,
        bool enabled = true,
        bool autoCreated = false,
        int sortOrder = 0,
        string? tableName = null) => new()
    {
        Uid = uid,
        StoreId = storeId,
        TableCode = code,
        TableName = tableName ?? $"桌台{code}",
        AreaName = areaName,
        SortOrder = sortOrder,
        IsEnabled = enabled,
        IsAutoCreated = autoCreated,
        CreatedAt = Timestamp(),
        UpdatedAt = Timestamp(),
        IsDeleted = false,
    };
}

/// <summary>原始 JSON 断言（字段名以响应原文为准）。</summary>
internal static class RoutingJson
{
    public static JsonElement Prop(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value))
        {
            return value;
        }

        throw new Xunit.Sdk.XunitException($"JSON 缺少字段 {name}：{element}");
    }

    public static string Text(JsonElement element, string name) => Prop(element, name).GetString() ?? string.Empty;

    public static string? NullableText(JsonElement element, string name)
    {
        var value = Prop(element, name);
        return value.ValueKind == JsonValueKind.Null ? null : value.GetString();
    }

    public static bool Flag(JsonElement element, string name) => Prop(element, name).GetBoolean();

    public static int Int(JsonElement element, string name) => Prop(element, name).GetInt32();

    public static long Long(JsonElement element, string name) => Prop(element, name).GetInt64();

    public static Guid Uid(JsonElement element, string name) => Guid.Parse(Text(element, name));

    public static List<string> Strings(JsonElement element, string name) =>
        Prop(element, name).EnumerateArray().Select(x => x.GetString() ?? string.Empty).ToList();

    public static List<JsonElement> Items(JsonElement element, string name) =>
        Prop(element, name).EnumerateArray().Select(x => x.Clone()).ToList();

    /// <summary>按 <c>StationId</c> 取矩阵行里的一格。</summary>
    public static JsonElement CellFor(JsonElement row, Guid stationId)
    {
        foreach (var cell in Items(row, "Cells"))
        {
            if (Uid(cell, "StationId") == stationId)
            {
                return cell;
            }
        }

        throw new Xunit.Sdk.XunitException($"行 {Text(row, "ItemCode")} 没有档口 {stationId} 的 Cell");
    }
}
