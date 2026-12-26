namespace Kds.Infrastructure.Tests;

using System.Text.Json;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 种子数据测试：门店跑起来所需的最小数据齐全（工序/档口/桌台带厅面/屏配置/账号），且按业务键幂等。
/// </summary>
public sealed class SeedDataTests
{
    [Fact]
    public async Task Initialize_SeedsSingleStoreConfig_WithWorkflowOnAndAutoFlow()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();
        await new KdsDatabaseInitializer(context).InitializeAsync();

        var storeConfig = await context.StoreConfigs.SingleAsync();

        Assert.Equal(SeedIdentifiers.StoreCode, storeConfig.StoreCode);
        Assert.Equal(SeedIdentifiers.StoreName, storeConfig.StoreName);
        Assert.True(storeConfig.EnableWorkflowState);
        Assert.Equal("Auto", storeConfig.FlowMode.ToString());
        Assert.Equal(120, storeConfig.UndoWindowSeconds);
        Assert.Equal(6, storeConfig.BusinessDayStartHour);
        Assert.Equal("zh-CN", storeConfig.MainLang);
    }

    [Fact]
    public async Task Initialize_SeedsStagePathForEveryDishType()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();
        await new KdsDatabaseInitializer(context).InitializeAsync();

        var dishTypes = await context.DishTypes.OrderBy(x => x.SortOrder).ToListAsync();
        var workflows = await context.Workflows.ToListAsync();

        Assert.Equal(5, dishTypes.Count);
        Assert.All(dishTypes, t => Assert.Equal("Prep,Cook,Expo", t.DefaultStagePath));
        Assert.Equal(5, workflows.Count);
        Assert.All(workflows, w =>
        {
            Assert.Equal("Type", w.Scope);
            Assert.Equal("Prep,Cook,Expo", w.StagePath);
            Assert.Contains("Prep", w.StageStandardSeconds!, StringComparison.Ordinal);
        });
        Assert.All(dishTypes, t => Assert.Contains(workflows, w => w.ScopeId == t.Uid));
    }

    [Fact]
    public async Task Initialize_SeedsStationsWithD1TypeWhitelistFormat()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();
        await new KdsDatabaseInitializer(context).InitializeAsync();

        var stations = await context.Stations.OrderBy(x => x.SortOrder).ToListAsync();

        Assert.Equal(7, stations.Count);
        Assert.Contains(stations, s => s.StationCode == "ST-EXPO01");

        var hotPrep = stations.Single(s => s.StationCode == "ST-HTP01");
        Assert.NotNull(hotPrep.IncludeTypeIds);

        // D1 规范格式 ",g1,g2,"（PRD 07 §9.9 / §9.10）
        Assert.StartsWith(",", hotPrep.IncludeTypeIds, StringComparison.Ordinal);
        Assert.EndsWith(",", hotPrep.IncludeTypeIds, StringComparison.Ordinal);
        var ids = hotPrep.IncludeTypeIds.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(Guid.Parse)
            .ToList();
        Assert.Equal([SeedIdentifiers.DishType("HT")], ids);

        // 档口名是 LocalizedText JSON（PRD 07 §9.16）
        var name = JsonSerializer.Deserialize<Dictionary<string, string>>(hotPrep.Name)!;
        Assert.Equal("热菜切配1", name["zh-CN"]);
    }

    [Fact]
    public async Task Initialize_SeedsDiningTablesCoveringThreeAreas()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();
        await new KdsDatabaseInitializer(context).InitializeAsync();

        var tables = await context.DiningTables.OrderBy(x => x.SortOrder).ToListAsync();

        Assert.Equal(12, tables.Count);
        Assert.Equal(
            [SeedIdentifiers.AreaFirstFloorHall, SeedIdentifiers.AreaSecondFloorRoom, SeedIdentifiers.AreaTerrace],
            tables.Select(x => x.AreaName!).Distinct().Order(StringComparer.Ordinal).ToList());
        Assert.All(tables, t =>
        {
            Assert.False(string.IsNullOrWhiteSpace(t.TableCode));
            Assert.True(t.IsEnabled);
            var name = JsonSerializer.Deserialize<Dictionary<string, string>>(t.TableName!)!;
            Assert.False(string.IsNullOrWhiteSpace(name["zh-CN"]));
        });

        // 演示口径：桌台编码 ka001~（原型 app.html）
        Assert.Equal("ka001", tables[0].TableCode);
        Assert.Equal("ka012", tables[^1].TableCode);
    }

    [Fact]
    public async Task Initialize_SeedsTerminalConfigs_IncludingCompositeScreenWithAllStages()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();
        await new KdsDatabaseInitializer(context).InitializeAsync();

        var screens = await context.TerminalConfigs.OrderBy(x => x.TerminalCode).ToListAsync();
        Assert.Equal(5, screens.Count);

        var composite = screens.Single(s => s.TerminalCode == "SCR-ALL-01");
        Assert.Equal("Composite", composite.TerminalType.ToString());
        Assert.Equal("Prep,Cook,Expo", composite.VisibleStages);
        Assert.Null(composite.Role);
        Assert.Equal(SeedIdentifiers.AreaFirstFloorHall, composite.TableAreaIds);
        Assert.Null(composite.TableIds); // 空 = 桌台维不限

        // 合并条件 7 项默认全开（PRD §2.3.2）
        Assert.True(composite.Merge_DiffOrder);
        Assert.True(composite.Merge_DiffFlavor);
        Assert.True(composite.Merge_DineInTakeaway);
        Assert.True(composite.Merge_ComboAndNormal);
        Assert.True(composite.Merge_Timeout);
        Assert.True(composite.Merge_Rush);
        Assert.True(composite.Merge_Hold);
        Assert.True(composite.Merge_Topping_Expo);
        Assert.False(composite.Merge_Topping_Prep);

        // 单工序屏需绑定到已存在的档口
        var prepScreen = screens.Single(s => s.TerminalCode == "SCR-PREP-01");
        Assert.Equal("Prep", prepScreen.Role!.Value.ToString());
        var stationIds = prepScreen.StationIds!.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(Guid.Parse)
            .ToList();
        var existingStations = await context.Stations.Select(s => s.Uid).ToListAsync();
        Assert.NotEmpty(stationIds);
        Assert.All(stationIds, id => Assert.Contains(id, existingStations));
    }

    [Fact]
    public async Task Initialize_SeedsAccountsWithoutPlaintextPassword()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();
        await new KdsDatabaseInitializer(context).InitializeAsync();

        var accounts = await context.UserAccounts.OrderBy(x => x.UserName).ToListAsync();

        Assert.Equal(2, accounts.Count);

        var admin = accounts.Single(a => a.UserName == SeedIdentifiers.AdminUserName);
        Assert.Equal("Admin", admin.AccountType);
        Assert.Equal("Owner", admin.Role);
        Assert.True(admin.MustChangePassword);
        Assert.Null(admin.PasswordHash); // 口令只由向导/登录流程写（PRD §13.11.8）
        Assert.True(admin.IsEnabled);

        var operatorAccount = accounts.Single(a => a.UserName == SeedIdentifiers.OperatorUserName);
        Assert.Equal("Operator", operatorAccount.AccountType);
        Assert.Equal("张师傅", operatorAccount.DisplayName);
        Assert.True(operatorAccount.IsRosterVisible);
    }

    [Fact]
    public async Task Initialize_SeedsVoiceAndPrintTemplates_PerPrdDefaults()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();
        await new KdsDatabaseInitializer(context).InitializeAsync();

        var voiceTemplates = await context.VoiceTemplates.OrderBy(x => x.TemplateKind).ToListAsync();
        Assert.Equal(5, voiceTemplates.Count);
        Assert.Equal(
            ["AllDone", "Call", "Remind", "SoldOut", "Timeout"],
            voiceTemplates.Select(x => x.TemplateKind).ToList());
        Assert.Equal("{TableNo}桌，菜品已好", voiceTemplates.Single(x => x.TemplateKind == "Call").Body);

        var printTemplates = await context.PrintTemplates.OrderBy(x => x.TemplateKind).ToListAsync();
        Assert.Equal(3, printTemplates.Count);
        Assert.Equal(
            ["ItemSlip", "ItemSummary", "OrderSummary"],
            printTemplates.Select(x => x.TemplateKind).ToList());
        Assert.All(printTemplates, t => Assert.True(t.IsDefault));
        Assert.All(printTemplates, t => Assert.Equal(1, t.Version));
        Assert.All(printTemplates, t => Assert.Equal("Single", t.LangMode));
        Assert.All(printTemplates, t => Assert.Equal("SecondLine", t.DualLayout));
        Assert.All(printTemplates, t => Assert.Equal("{}", t.FontBindingsJson));
        // 模板语言无关（设计 D5）：语言在 PrintRule 绑定层选，模板实体不再有 PrimaryLang/SecondaryLang
        Assert.Null(typeof(Kds.Infrastructure.Persistence.Entities.PrintTemplate).GetProperty("PrimaryLang"));
        Assert.Null(typeof(Kds.Infrastructure.Persistence.Entities.PrintTemplate).GetProperty("SecondaryLang"));

        // BodyJson = 设计 §4.2 的三棵种子树（SchemaVersion 1 + Root Column），照抄原样落库、本卡不解析
        Assert.All(printTemplates, t => Assert.Contains("\"SchemaVersion\": 1", t.BodyJson, StringComparison.Ordinal));
        Assert.All(printTemplates, t => Assert.Contains("\"Root\": { \"Type\": \"Column\"", t.BodyJson, StringComparison.Ordinal));
        Assert.Contains("print.title.itemSlip", printTemplates.Single(t => t.TemplateKind == "ItemSlip").BodyJson, StringComparison.Ordinal);
        Assert.Contains("print.title.itemSummary", printTemplates.Single(t => t.TemplateKind == "ItemSummary").BodyJson, StringComparison.Ordinal);
        Assert.Contains("print.title.orderSummary", printTemplates.Single(t => t.TemplateKind == "OrderSummary").BodyJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Initialize_StoresLocalizedTextAsReadableUtf8Json()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();
        await new KdsDatabaseInitializer(context).InitializeAsync();

        var station = await context.Stations.SingleAsync(s => s.StationCode == "ST-HTP01");
        var table = await context.DiningTables.SingleAsync(t => t.TableCode == "ka001");
        var item = await context.DishItems.SingleAsync(i => i.ItemCode == "d_kungpao");

        // PRD 07 §9.16 示例是中文原文；落库若被转成 \u70ED… 则人工排查/报表不可读
        Assert.Contains("热菜切配1", station.Name, StringComparison.Ordinal);
        Assert.Contains("A 区 1 号桌", table.TableName!, StringComparison.Ordinal);
        Assert.Contains("宫保鸡丁", item.ItemName, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u", station.Name, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u", item.ItemName, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Initialize_ReportsSeedRowCountMatchingRowsActuallyWritten()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();

        var report = await new KdsDatabaseInitializer(context).InitializeAsync();

        // 报告行数必须等于 10 张种子表真实写入的行数之和（含 StoreConfig 那 1 行），
        // 否则日志/健康检查会低报门店初始化结果。表一旦扩展，等式两侧同步变化。
        var written = (await context.StoreConfigs.CountAsync())
            + (await context.DishTypes.CountAsync())
            + (await context.DishItems.CountAsync())
            + (await context.Stations.CountAsync())
            + (await context.DiningTables.CountAsync())
            + (await context.Workflows.CountAsync())
            + (await context.TerminalConfigs.CountAsync())
            + (await context.VoiceTemplates.CountAsync())
            + (await context.PrintTemplates.CountAsync())
            + (await context.UserAccounts.CountAsync());

        Assert.True(written > 0);
        Assert.Equal(written, report.SeedInsertedRows);
    }

    [Fact]
    public async Task Seed_WhenRunTwice_DoesNotDuplicateRows()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();
        await new KdsDatabaseInitializer(context).InitializeAsync();

        var before = new
        {
            Stores = await context.StoreConfigs.CountAsync(),
            DishTypes = await context.DishTypes.CountAsync(),
            DishItems = await context.DishItems.CountAsync(),
            Stations = await context.Stations.CountAsync(),
            Tables = await context.DiningTables.CountAsync(),
            Workflows = await context.Workflows.CountAsync(),
            Screens = await context.TerminalConfigs.CountAsync(),
            Voices = await context.VoiceTemplates.CountAsync(),
            Prints = await context.PrintTemplates.CountAsync(),
            Accounts = await context.UserAccounts.CountAsync(),
        };

        var secondRun = await SeedData.SeedAsync(context);

        Assert.Equal(0, secondRun.InsertedRows);
        Assert.True(secondRun.AlreadySeeded);
        Assert.Equal(before.Stores, await context.StoreConfigs.CountAsync());
        Assert.Equal(before.DishTypes, await context.DishTypes.CountAsync());
        Assert.Equal(before.DishItems, await context.DishItems.CountAsync());
        Assert.Equal(before.Stations, await context.Stations.CountAsync());
        Assert.Equal(before.Tables, await context.DiningTables.CountAsync());
        Assert.Equal(before.Workflows, await context.Workflows.CountAsync());
        Assert.Equal(before.Screens, await context.TerminalConfigs.CountAsync());
        Assert.Equal(before.Voices, await context.VoiceTemplates.CountAsync());
        Assert.Equal(before.Prints, await context.PrintTemplates.CountAsync());
        Assert.Equal(before.Accounts, await context.UserAccounts.CountAsync());
    }
}
