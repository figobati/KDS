namespace Kds.Infrastructure.Tests;

using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

/// <summary>
/// 打印子系统数据层增量（设计 §9.4）：3 表列/索引增删 + 迁移升级路径 + <c>PrintRule.Stage="*"</c> 落库口径。
/// </summary>
public sealed class PrintDataLayerTests
{
    /// <summary>升级前置版本（本次增量之前的最后一个迁移）。</summary>
    private const string PreviousMigration = "20261224183938_AddNoticeName";

    [Fact]
    public async Task UX_PrintTemplate_Default_AllowsOnlyOneDefaultPerKind()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();
        await context.Database.MigrateAsync();

        context.PrintTemplates.Add(Template("s1", "ItemSlip", isDefault: true));
        await context.SaveChangesAsync();

        // 同类再来一条默认 → 撞过滤唯一索引
        context.PrintTemplates.Add(Template("s1", "ItemSlip", isDefault: true));
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        // 非默认行不受限；其它类别的默认行不受限
        context.ChangeTracker.Clear();
        context.PrintTemplates.Add(Template("s1", "ItemSlip", isDefault: false));
        context.PrintTemplates.Add(Template("s1", "OrderSummary", isDefault: true));
        await context.SaveChangesAsync();

        Assert.Equal(3, await context.PrintTemplates.CountAsync());
    }

    [Fact]
    public async Task UX_PrintTemplate_Default_IgnoresSoftDeletedDefaults()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();
        await context.Database.MigrateAsync();

        var deleted = Template("s1", "ItemSlip", isDefault: true);
        deleted.IsDeleted = true;
        context.PrintTemplates.Add(deleted);
        await context.SaveChangesAsync();

        // 过滤条件 IsDefault = 1 AND IsDeleted = 0：软删的默认行不占位，可以再建一条默认
        context.PrintTemplates.Add(Template("s1", "ItemSlip", isDefault: true));
        await context.SaveChangesAsync();

        Assert.Equal(2, await context.PrintTemplates.CountAsync());
    }

    [Fact]
    public async Task PrintRule_StageWildcard_AndWorkflowStage_RoundtripThroughDatabase()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();
        await context.Database.MigrateAsync();

        var twoStateStation = Guid.NewGuid();
        var threeStateStation = Guid.NewGuid();

        context.PrintRules.Add(Rule("s1", twoStateStation, "*"));
        context.PrintRules.Add(Rule("s1", threeStateStation, "Cook"));
        await context.SaveChangesAsync();

        context.ChangeTracker.Clear();

        var rules = await context.PrintRules.OrderBy(x => x.Stage).ToListAsync();
        Assert.Equal(["*", "Cook"], rules.Select(x => x.Stage).ToList());
        Assert.Equal(twoStateStation, rules.Single(x => x.Stage == "*").StationId);

        // 唯一索引 UX_PrintRule_Station_Stage 不变：同档口同阶段不能建第二条
        context.PrintRules.Add(Rule("s1", twoStateStation, "*"));
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    [Fact]
    public async Task Migration_UpgradesLegacyPrintTables_RenameDropAddColumns_AndRestoresIndexes()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();

        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync(PreviousMigration);

        // 上一版 schema：PrintTemplate 有 BodyHtml + Lang，索引 IX_PrintTemplate_Kind 三列。
        // Uid 用 SqliteParameter 传 Guid（EF SQLite 的 Guid 存储格式由 provider 决定，不能自己拼字符串）。
        var legacyTemplate = SeedIdentifiers.PrintTemplate("ItemSlip");
        const string legacyHtml = "<div class=\"slip\">{{DishName}}</div>";
        await context.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO PrintTemplate (Uid, StoreId, TemplateName, TemplateKind, TasteLayout, Lang, BodyHtml, Version, IsDefault, CreatedAt, UpdatedAt, IsDeleted)
            VALUES ($uid, $storeId, '划菜单（单条明细）', 'ItemSlip', 'OwnLine', 'zh-CN', $bodyHtml, 1, 1, '2026-12-01T00:00:00+08:00', '2026-12-01T00:00:00+08:00', 0);
            """,
            new SqliteParameter("$uid", legacyTemplate),
            new SqliteParameter("$storeId", SeedIdentifiers.StoreId),
            new SqliteParameter("$bodyHtml", legacyHtml));

        // 迁移到本版（打印子系统数据层增量）
        await migrator.MigrateAsync();

        // 1) Lang 列已删；BodyHtml → BodyJson 更名后旧正文原样保留（RenameColumn，不是删列重建）
        Assert.Equal(0, await ScalarAsync(context, "SELECT COUNT(*) FROM pragma_table_info('PrintTemplate') WHERE name = 'Lang';"));
        Assert.Equal(1, await ScalarAsync(context, "SELECT COUNT(*) FROM pragma_table_info('PrintTemplate') WHERE name = 'BodyJson';"));
        Assert.Equal(0, await ScalarAsync(context, "SELECT COUNT(*) FROM pragma_table_info('PrintTemplate') WHERE name = 'BodyHtml';"));
        Assert.Equal(legacyHtml, await ScalarStringAsync(context, "SELECT BodyJson FROM PrintTemplate;"));

        // 2) PrintTemplate 新增 3 列（语言落点已移到 PrintRule：PrimaryLang/SecondaryLang 不在模板上）
        Assert.Equal(3, await CountColumnsAsync(context, "PrintTemplate", "FontBindingsJson", "LangMode", "DualLayout"));
        Assert.Equal(0, await CountColumnsAsync(context, "PrintTemplate", "PrimaryLang", "SecondaryLang"));
        Assert.Equal("{}", await ScalarStringAsync(context, "SELECT FontBindingsJson FROM PrintTemplate;"));
        Assert.Equal("Single", await ScalarStringAsync(context, "SELECT LangMode FROM PrintTemplate;"));
        Assert.Equal("SecondLine", await ScalarStringAsync(context, "SELECT DualLayout FROM PrintTemplate;"));

        // 2b) PrintRule +2 列（语言在打印机绑定层选）；存量行默认 NULL
        Assert.Equal(2, await CountColumnsAsync(context, "PrintRule", "PrimaryLang", "SecondaryLang"));
        Assert.Equal(0, await ScalarAsync(context, "SELECT COUNT(*) FROM PrintRule WHERE PrimaryLang IS NOT NULL OR SecondaryLang IS NOT NULL;"));

        // 3) PrinterConfig +2 列、PrintJob +8 列
        Assert.Equal(2, await CountColumnsAsync(context, "PrinterConfig", "FallbackPrinterId", "QueueClearedAt"));
        Assert.Equal(
            8,
            await CountColumnsAsync(
                context,
                "PrintJob",
                "SourceJobId",
                "LastPrinterId",
                "ErrorCode",
                "ElapsedMs",
                "RenderModeSource",
                "TableId",
                "TableCodeSnapshot",
                "ItemNameSnapshot"));

        // 4) 索引：删 1 建 1 + 新建 3 → 全库 75（契约测试同口径）
        Assert.Equal(
            2,
            await CountIndexesAsync(context, "PrintTemplate", "IX_PrintTemplate_Kind", "UX_PrintTemplate_Default"));
        var kindIndexSql = await ScalarStringAsync(
            context,
            "SELECT sql FROM sqlite_master WHERE type = 'index' AND name = 'IX_PrintTemplate_Kind';");
        Assert.DoesNotContain("Lang", kindIndexSql, StringComparison.Ordinal);
        Assert.Contains("\"StoreId\", \"TemplateKind\"", kindIndexSql, StringComparison.Ordinal);

        // 5) 升级后跑种子：旧默认行已存在 → 本类不再补种（不动既有行正文），另两类补上 §4.2 种子树
        await new KdsDatabaseInitializer(context).InitializeAsync();

        var templates = await context.PrintTemplates.AsNoTracking().ToListAsync();
        Assert.Equal(3, templates.Count);

        // 存量默认行的正文不重写（本卡只做列迁移，不改存量数据）
        var legacy = templates.Single(x => x.Uid == legacyTemplate);
        Assert.Equal(legacyHtml, legacy.BodyJson);
        Assert.Equal("ItemSlip", legacy.TemplateKind);
        Assert.True(legacy.IsDefault);

        // 新种的两条：BodyJson 为模板树（SchemaVersion 1），默认列按契约
        CheckSeededDefault(templates.Single(x => x.TemplateKind == "OrderSummary"), "print.title.orderSummary");
        CheckSeededDefault(templates.Single(x => x.TemplateKind == "ItemSummary"), "print.title.itemSummary");
    }

    private static void CheckSeededDefault(PrintTemplate template, string titleKey)
    {
        Assert.True(template.IsDefault);
        Assert.Equal(1, template.Version);
        Assert.Equal("OwnLine", template.TasteLayout);
        Assert.Equal("{}", template.FontBindingsJson);
        Assert.Equal("Single", template.LangMode);
        Assert.Equal("SecondLine", template.DualLayout);
        Assert.Contains("\"SchemaVersion\": 1", template.BodyJson, StringComparison.Ordinal);
        Assert.Contains(titleKey, template.BodyJson, StringComparison.Ordinal);
    }

    private static PrintTemplate Template(string storeId, string kind, bool isDefault)
        => new()
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            TemplateName = "t",
            TemplateKind = kind,
            TasteLayout = "OwnLine",
            BodyJson = """{ "SchemaVersion": 1, "Root": { "Type": "Column", "Children": [] } }""",
            Version = 1,
            IsDefault = isDefault,
            CreatedAt = DateTimeOffset.Now,
            UpdatedAt = DateTimeOffset.Now,
        };

    private static PrintRule Rule(string storeId, Guid stationId, string stage)
        => new()
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            StationId = stationId,
            Stage = stage,
            Trigger = "OnStageComplete",
            Copies = 1,
            IsEnabled = true,
            CreatedAt = DateTimeOffset.Now,
            UpdatedAt = DateTimeOffset.Now,
        };

    private static async Task<int> CountColumnsAsync(KdsDbContext context, string table, params string[] columns)
    {
        var list = string.Join(", ", columns.Select(c => $"'{c}'"));
        return await ScalarAsync(
            context,
            $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name IN ({list});");
    }

    private static async Task<int> CountIndexesAsync(KdsDbContext context, string table, params string[] names)
    {
        var list = string.Join(", ", names.Select(n => $"'{n}'"));
        return await ScalarAsync(
            context,
            $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND tbl_name = '{table}' AND name IN ({list});");
    }

    private static async Task<int> ScalarAsync(KdsDbContext context, string sql)
    {
        var connection = context.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync();
        }

        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<string> ScalarStringAsync(KdsDbContext context, string sql)
    {
        var connection = context.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync();
        }

        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }
}
