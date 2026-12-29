namespace Kds.Api.Tests;

using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Kds.Api.Archive;
using Kds.Api.Contracts;
using Kds.Api.CrossDay;
using Kds.Api.Endpoints;
using Kds.Api.Health;
using Kds.Api.I18n;
using Kds.Api.Maintenance;
using Kds.Api.Printing;
using Kds.Api.Routing;
using Kds.Core.Routing;
using Kds.Infrastructure.Voice;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 路由自检-卡4+卡7：统一健康检查聚合器 <see cref="HealthSelfCheckAggregator"/>（设计
/// <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §8.1–§8.3 / §13 B76–B81 / §14 卡4+卡7）。
/// <para>
/// 固定 8 类：<c>Voice, Archive, Logs, Database, CrossDay, Routing, Printing, I18n</c>；
/// 端点 <c>GET /api/Admin/Health/SelfCheck</c> 与诊断包 <c>health.json</c> 同源（同一聚合器）。
/// </para>
/// </summary>
public sealed class HealthSelfCheckAggregatorTests
{
    private static readonly string[] ExpectedAll =
    [
        "Voice", "Archive", "Logs", "Database", "CrossDay", "Routing", "Printing", "I18n",
    ];

    // ── 类别名 / 顺序（§8.1 固定 8 类，只增不改顺序） ──────────────────────────────

    [Fact]
    public void CategoryOrder_IsFixedEightCategories()
    {
        Assert.Equal(ExpectedAll, HealthSelfCheckAggregator.CategoryOrder);

        // 名称常量与契约字面量一致（类别名是稳定契约，只增不改）
        Assert.Equal("Voice", HealthCategoryNames.Voice);
        Assert.Equal("Archive", HealthCategoryNames.Archive);
        Assert.Equal("Logs", HealthCategoryNames.Logs);
        Assert.Equal("Database", HealthCategoryNames.Database);
        Assert.Equal("CrossDay", HealthCategoryNames.CrossDay);
        Assert.Equal("Routing", HealthCategoryNames.Routing);
        Assert.Equal("Printing", HealthCategoryNames.Printing);
        Assert.Equal("I18n", HealthCategoryNames.I18n);

        // 8 类常量与既有服务/端点公开常量不漂移
        Assert.Equal(ArchiveSelfCheckService.CategoryArchive, HealthCategoryNames.Archive);
        Assert.Equal(CrossDayScanService.HealthCategory, HealthCategoryNames.CrossDay);
        Assert.Equal(RoutingSelfCheckCodes.Category, HealthCategoryNames.Routing);
        Assert.Equal(PrintSelfCheckService.CategoryPrinting, HealthCategoryNames.Printing);
        Assert.Equal(I18nSelfCheckService.CategoryI18n, HealthCategoryNames.I18n);
        Assert.Equal(HealthCategoryNames.Voice, VoiceEndpoints.HealthCategoryVoice);
        Assert.Equal(HealthCategoryNames.Archive, VoiceEndpoints.HealthCategoryArchive);
        Assert.Equal(HealthCategoryNames.Logs, VoiceEndpoints.HealthCategoryLogs);
        Assert.Equal(HealthCategoryNames.Database, VoiceEndpoints.HealthCategoryDatabase);
        Assert.Equal(HealthCategoryNames.CrossDay, VoiceEndpoints.HealthCategoryCrossDay);
    }

    // ── B76：8 类数量 / 顺序 / 字段形状不变 ──────────────────────────────────────

    [Fact]
    public async Task B76_BuildAsync_ReturnsEightCategories_InFixedOrder_WithUnifiedShape()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var aggregator = scope.ServiceProvider.GetRequiredService<HealthSelfCheckAggregator>();

        var response = await aggregator.BuildAsync();

        Assert.NotEqual(default, response.CheckedAt);
        Assert.Equal(ExpectedAll, response.Categories.Select(category => category.Category).ToArray());
        Assert.All(response.Categories, category =>
        {
            Assert.Equal(category.Errors, category.Items.Count(item => item.Level == "Error"));
            Assert.Equal(category.Warnings, category.Items.Count(item => item.Level == "Warn"));
            Assert.All(category.Items, item =>
            {
                Assert.Equal(category.Category, item.Category);
                Assert.False(string.IsNullOrWhiteSpace(item.Code));
                Assert.Contains(item.Level, new[] { "Error", "Warn", "Info" });
            });
            Assert.DoesNotContain(category.Items, item => item.Code.EndsWith("SelfCheckFailed", StringComparison.Ordinal));
        });

        // CrossDay 类实打实跑过（既有 Info 计数项在）——证明聚合器不是拼空壳
        var crossDay = response.Categories.Single(category => category.Category == "CrossDay");
        Assert.Contains(crossDay.Items, item => item.Code.StartsWith("CrossDayOpenItems:", StringComparison.Ordinal) && item.Level == "Info");

        // 新接入 3 类也实打实跑过（各自服务的真输出，不是空壳占位）
        var i18n = response.Categories.Single(category => category.Category == "I18n");
        Assert.DoesNotContain(i18n.Items, item => item.Code.EndsWith("SelfCheckFailed", StringComparison.Ordinal));
        Assert.All(i18n.Items, item => Assert.Equal("I18n", item.Category));
    }

    // ── B77：单类抛异常不拖垮其它类（每类 try-catch，既有 Archive 类） ──────────────

    [Fact]
    public async Task B77_BuildAsync_OneCategoryThrows_ReportsErrorItemForThatCategoryOnly()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var clock = host.Services.GetRequiredService<TimeProvider>();

        await using var healthyScope = host.Services.CreateAsyncScope();
        var healthyAggregator = healthyScope.ServiceProvider.GetRequiredService<HealthSelfCheckAggregator>();
        var healthy = await healthyAggregator.BuildAsync();

        // 故障注入：从独立 scope 解析真 ArchiveSelfCheckService，然后释放该 scope（其 KdsDbContext 随之 Dispose）
        // → 归档自检查询库时必抛 ObjectDisposedException；其它 7 类服务来自活 scope，照常输出。
        var brokenArchive = await ResolveThenDisposeScopeAsync<ArchiveSelfCheckService>(host.Services);

        var aggregator = new HealthSelfCheckAggregator(
            healthyScope.ServiceProvider.GetRequiredService<VoiceSelfCheckService>(),
            brokenArchive,
            healthyScope.ServiceProvider.GetRequiredService<MaintenanceSelfCheckService>(),
            healthyScope.ServiceProvider.GetRequiredService<CrossDayScanService>(),
            healthyScope.ServiceProvider.GetRequiredService<RoutingSelfCheckService>(),
            healthyScope.ServiceProvider.GetRequiredService<PrintSelfCheckService>(),
            healthyScope.ServiceProvider.GetRequiredService<I18nSelfCheckService>(),
            clock);

        var response = await aggregator.BuildAsync();

        // 8 类一个不少、顺序不变
        Assert.Equal(ExpectedAll, response.Categories.Select(category => category.Category).ToArray());

        // 故障类：恰好 1 条 Error 聚合项，Code = <X>SelfCheckFailed
        var archive = response.Categories.Single(category => category.Category == "Archive");
        Assert.Equal(1, archive.Errors);
        Assert.Equal(0, archive.Warnings);
        var failure = Assert.Single(archive.Items);
        Assert.Equal("ArchiveSelfCheckFailed", failure.Code);
        Assert.Equal("Error", failure.Level);
        Assert.Equal("Archive", failure.Category);
        Assert.False(string.IsNullOrWhiteSpace(failure.Detail));

        // 其余 7 类正常输出（与健康聚合器的条目码逐一相同，且不含失败聚合项）
        foreach (var name in new[] { "Voice", "Logs", "Database", "CrossDay", "Routing", "Printing", "I18n" })
        {
            var actual = response.Categories.Single(category => category.Category == name);
            var expected = healthy.Categories.Single(category => category.Category == name);
            Assert.Equal(expected.Errors, actual.Errors);
            Assert.Equal(expected.Warnings, actual.Warnings);
            Assert.Equal(
                expected.Items.Select(item => item.Code).ToArray(),
                actual.Items.Select(item => item.Code).ToArray());
            Assert.DoesNotContain(actual.Items, item => item.Code.EndsWith("SelfCheckFailed", StringComparison.Ordinal));
        }

        // 整个响应仍是合法统一结构（Errors/Warnings = Items 计数）
        Assert.All(response.Categories, category =>
        {
            Assert.Equal(category.Errors, category.Items.Count(item => item.Level == "Error"));
            Assert.Equal(category.Warnings, category.Items.Count(item => item.Level == "Warn"));
        });
    }

    // ── B78：诊断包 health.json 与端点同源（同一聚合器产出） ───────────────────────

    [Fact]
    public async Task B78_DiagnosticsPackage_health_json_MatchesLiveEndpoint_CategoryByCategory()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var live = await host.GetAsync<HealthSelfCheckResponse>("/api/Admin/Health/SelfCheck");

        using var response = await host.Client.GetAsync("/api/Admin/Diagnostics/Package");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var zipBytes = await response.Content.ReadAsByteArrayAsync();
        var entries = ReadZipEntries(zipBytes);
        Assert.Contains("health.json", entries.Keys);

        var fromPackage = JsonSerializer.Deserialize<HealthSelfCheckResponse>(
            Encoding.UTF8.GetString(entries["health.json"]), ApiJson.Options);
        Assert.NotNull(fromPackage);

        // 类别顺序全等（= 聚合器固定顺序 8 类）
        Assert.Equal(ExpectedAll, live.Categories.Select(category => category.Category).ToArray());
        Assert.Equal(
            live.Categories.Select(category => category.Category).ToArray(),
            fromPackage!.Categories.Select(category => category.Category).ToArray());

        // 每类 Errors/Warnings 与条目码序列一致（同源；不逐条比 Detail 文案）
        Assert.Equal(live.Categories.Count, fromPackage.Categories.Count);
        for (var index = 0; index < live.Categories.Count; index++)
        {
            var liveCategory = live.Categories[index];
            var packageCategory = fromPackage.Categories[index];
            Assert.Equal(liveCategory.Errors, packageCategory.Errors);
            Assert.Equal(liveCategory.Warnings, packageCategory.Warnings);
            Assert.Equal(
                liveCategory.Items.Select(item => item.Code).ToArray(),
                packageCategory.Items.Select(item => item.Code).ToArray());
            Assert.All(packageCategory.Items, item =>
            {
                Assert.Equal(packageCategory.Category, item.Category);
                Assert.Contains(item.Level, new[] { "Error", "Warn", "Info" });
                Assert.False(string.IsNullOrWhiteSpace(item.Code));
            });
            Assert.Equal(packageCategory.Errors, packageCategory.Items.Count(item => item.Level == "Error"));
            Assert.Equal(packageCategory.Warnings, packageCategory.Items.Count(item => item.Level == "Warn"));
        }
    }

    // ── 辅助 ─────────────────────────────────────────────────────────────────────

    private static async Task<T> ResolveThenDisposeScopeAsync<T>(IServiceProvider services)
        where T : notnull
    {
        var scope = services.CreateAsyncScope();
        var instance = scope.ServiceProvider.GetRequiredService<T>();
        await scope.DisposeAsync();
        return instance;
    }

    private static Dictionary<string, byte[]> ReadZipEntries(byte[] zipBytes)
    {
        var entries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using var zip = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
        foreach (var entry in zip.Entries)
        {
            using var stream = entry.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            entries[entry.FullName] = buffer.ToArray();
        }

        return entries;
    }
}
