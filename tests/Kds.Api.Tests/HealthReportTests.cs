namespace Kds.Api.Tests;

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Kds.Api;
using Kds.Api.Auth;
using Kds.Api.Configuration;
using Kds.Api.Contracts;
using Kds.Api.Health;
using Kds.Api.I18n;
using Kds.Api.Printing;
using Kds.Api.Routing;
using Kds.Api.Snapshot;
using Kds.Core.Auth;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 路由自检-卡7：统一健康检查 5→8 类 + <c>GET /api/Admin/Health/SelfCheck/Report</c>(CSV) + <c>Action</c> 字段
/// （设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §8.1–§8.4 / §13 F 组 B76–B83 / §14 卡7）。
/// </summary>
/// <remarks>
/// 全部走真宿主（<see cref="KdsApiTestHost"/>：真 SQLite 迁移 + 真种子 + 真 Kestrel）或与
/// <c>Program</c> 同一条装配路径（<see cref="KdsApiHost.Build"/> + <see cref="KdsApiHost.InitializeAsync"/>）。
/// </remarks>
public sealed class HealthReportTests
{
    private const string Password = "Passw0rd!2026";
    private const string HealthPath = "/api/Admin/Health/SelfCheck";
    private const string ReportPath = "/api/Admin/Health/SelfCheck/Report";
    private const string RoutingSelfCheckPath = "/api/Admin/Routing/SelfCheck";
    private const string PrintSelfCheckPath = "/api/Admin/Print/SelfCheck";
    private const string I18nSelfCheckPath = "/api/Admin/I18n/SelfCheck";

    private static readonly TimeSpan Offset = TimeSpan.FromHours(8);

    /// <summary>固定当前时刻：<c>2026-12-29 10:15:00 +08</c>。</summary>
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 10, 15, 0, Offset);

    /// <summary>§8.1 固定 8 类顺序。</summary>
    private static readonly string[] EightCategories =
    [
        "Voice", "Archive", "Logs", "Database", "CrossDay", "Routing", "Printing", "I18n",
    ];

    // ── B76：8 类数量与顺序（端点级） ─────────────────────────────────────────────

    [Fact]
    public async Task B76_HealthEndpoint_ReturnsEightCategories_InFixedOrder_WithUnifiedShape()
    {
        await using var host = await KdsApiTestHost.StartAsync(clock: new ArchiveFixedClock(Now));

        var health = await host.GetAsync<HealthSelfCheckResponse>(HealthPath);

        Assert.Equal(Now, health.CheckedAt);
        Assert.Equal(EightCategories, health.Categories.Select(category => category.Category).ToArray());
        Assert.All(health.Categories, category =>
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
    }

    // ── B77：单类异常不拖垮（新接入类 Printing 抛异常） ─────────────────────────────

    [Fact]
    public async Task B77_NewCategoryThrows_ReportsErrorItemForThatCategoryOnly()
    {
        await using var host = await KdsApiTestHost.StartAsync(clock: new ArchiveFixedClock(Now));
        var clock = host.Services.GetRequiredService<TimeProvider>();

        await using var healthyScope = host.Services.CreateAsyncScope();
        var healthy = await healthyScope.ServiceProvider
            .GetRequiredService<HealthSelfCheckAggregator>()
            .BuildAsync();

        // 故障注入：从独立 scope 解析 PrintSelfCheckService 后释放该 scope（其 KdsDbContext 随之 Dispose）
        // → 打印自检读取待打印任务时抛 ObjectDisposedException；其它 7 类照常输出。
        var brokenPrint = await ResolveThenDisposeScopeAsync<PrintSelfCheckService>(host.Services);
        var aggregator = new HealthSelfCheckAggregator(
            healthyScope.ServiceProvider.GetRequiredService<Kds.Infrastructure.Voice.VoiceSelfCheckService>(),
            healthyScope.ServiceProvider.GetRequiredService<Kds.Api.Archive.ArchiveSelfCheckService>(),
            healthyScope.ServiceProvider.GetRequiredService<Kds.Api.Maintenance.MaintenanceSelfCheckService>(),
            healthyScope.ServiceProvider.GetRequiredService<Kds.Api.CrossDay.CrossDayScanService>(),
            healthyScope.ServiceProvider.GetRequiredService<RoutingSelfCheckService>(),
            brokenPrint,
            healthyScope.ServiceProvider.GetRequiredService<I18nSelfCheckService>(),
            clock);

        var response = await aggregator.BuildAsync();

        // 8 类一个不少、顺序不变
        Assert.Equal(EightCategories, response.Categories.Select(category => category.Category).ToArray());

        // 故障类：恰好 1 条 Error 聚合项，Code = PrintingSelfCheckFailed
        var printing = response.Categories.Single(category => category.Category == "Printing");
        Assert.Equal(1, printing.Errors);
        Assert.Equal(0, printing.Warnings);
        var failure = Assert.Single(printing.Items);
        Assert.Equal("PrintingSelfCheckFailed", failure.Code);
        Assert.Equal("Error", failure.Level);
        Assert.Equal("Printing", failure.Category);
        Assert.False(string.IsNullOrWhiteSpace(failure.Detail));

        // 其余 7 类正常输出（与健康聚合器的结果同构）
        foreach (var name in new[] { "Voice", "Archive", "Logs", "Database", "CrossDay", "Routing", "I18n" })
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
    }

    // ── B79：Database 类新增连接异常项（Console 降级） ─────────────────────────────

    [Fact]
    public async Task B79_BadConnectionFile_ConsoleDegrade_DatabaseCategoryHasDbConnectionFileInvalid_WithSetupAction()
    {
        var root = Path.Combine(Path.GetTempPath(), "kds-health-b79-" + Guid.NewGuid().ToString("N"));
        var dataRoot = Path.Combine(root, "root");
        var logsPath = Path.Combine(root, "logs");
        Directory.CreateDirectory(dataRoot);
        try
        {
            // Console profile + 坏 connection.json → 启动降级到临时本地 SQLite（设计 §10.6）
            var badFile = Path.Combine(dataRoot, "connection.json");
            await File.WriteAllTextAsync(badFile, "{bad", new UTF8Encoding(false));

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Kds:RuntimeProfile"] = "Console",
                    ["Kds:DataRoot"] = dataRoot,
                    ["Kds:LogsPath"] = logsPath,
                    ["Kds:Logging:FileEnabled"] = "false",
                    ["Kds:Port"] = "0",
                    ["Kds:ListenLoopbackOnly"] = "true",
                    ["Kds:UseWindowsService"] = "false",
                    ["Kds:SeedDemoOrders"] = "false",
                    ["Kds:ServeStaticFiles"] = "false",
                    ["Kds:RunOutboxPump"] = "false",
                })
                .Build();

            var options = KdsApiOptions.FromConfiguration(
                configuration,
                AppContext.BaseDirectory,
                isWindowsService: false,
                environment: _ => null);
            Assert.Equal("Invalid", options.ConnectionFileStatus);
            Assert.Equal("Sqlite", options.DatabaseProvider);

            // 进程正常运行：Build + InitializeAsync + StartAsync 全部成功
            await using var app = KdsApiHost.Build(options, configuration);
            await KdsApiHost.InitializeAsync(app);
            await app.StartAsync();

            // 文件未被改写/删除（降级只读）
            Assert.Equal("{bad", await File.ReadAllTextAsync(badFile));

            await using var scope = app.Services.CreateAsyncScope();
            var aggregator = scope.ServiceProvider.GetRequiredService<HealthSelfCheckAggregator>();
            var health = await aggregator.BuildAsync();

            Assert.Equal(EightCategories, health.Categories.Select(category => category.Category).ToArray());
            var database = health.Categories.Single(category => category.Category == "Database");
            var item = Assert.Single(database.Items, entry => entry.Code == "DbConnectionFileInvalid");
            Assert.Equal("Error", item.Level);
            Assert.Equal("Database", item.Category);
            Assert.Equal("Setup.DbSetup", item.Action);
            Assert.Contains("临时本地数据库", item.Detail!, StringComparison.Ordinal);
            Assert.True(database.Errors >= 1);

            await app.StopAsync();
        }
        finally
        {
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    // ── B80：Health 项 Action（Routing 造 STATION_NO_SCREEN；既有 5 类旧项为 null） ──

    [Fact]
    public async Task B80_HealthItem_Action_RoutingConfigStation_AndLegacyFiveStayNull()
    {
        await using var host = await StartConfiguredAsync();
        var storeId = host.Options.StoreId;
        var stationId = Guid.NewGuid();
        await using (var db = host.CreateDbContext())
        {
            db.Stations.Add(NewStation(storeId, stationId, "S1", name: "热菜制作2"));
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);

        var health = await host.GetAsync<HealthSelfCheckResponse>(HealthPath);
        Assert.Equal(EightCategories, health.Categories.Select(category => category.Category).ToArray());

        // STATION_NO_SCREEN → Routing 类 1 条汇总项，Action=Config.Station
        var routing = health.Categories.Single(category => category.Category == "Routing");
        var item = Assert.Single(routing.Items, entry => entry.Code == "STATION_NO_SCREEN");
        Assert.Equal("Error", item.Level);
        Assert.Equal("Routing", item.Category);
        Assert.Equal("Config.Station", item.Action);
        Assert.Contains("热菜制作2", item.Detail!, StringComparison.Ordinal);
        Assert.Contains("没有配置任何屏幕", item.Detail!, StringComparison.Ordinal);
        Assert.Equal(1, routing.Errors);

        // 既有 5 类旧项 Action 恒 null（不破旧构造/序列化）
        foreach (var name in new[] { "Voice", "Archive", "Logs", "Database", "CrossDay" })
        {
            var category = health.Categories.Single(entry => entry.Category == name);
            Assert.All(category.Items, entry => Assert.Null(entry.Action));
        }
    }

    [Fact]
    public async Task B80b_PrintingSummary_ItemsArePerCode_AndCarryActionMapping()
    {
        await using var host = await KdsApiTestHost.StartAsync(clock: new ArchiveFixedClock(Now));
        var storeId = host.Options.StoreId;

        // 造 1 台启用的本地打印机（非 Network）且未指定执行屏幕 → PRINTER_NO_EXECUTOR（Error，Print.Printer）
        await using (var db = host.CreateDbContext())
        {
            db.PrinterConfigs.Add(new PrinterConfig
            {
                Uid = Guid.NewGuid(),
                StoreId = storeId,
                PrinterName = "本地票据打印机",
                ConnectionType = "Usb",
                PrinterHost = null,
                PrinterPort = null,
                ExecutorTerminalId = null,
                PaperWidth = "Mm58",
                Encoding = "GB18030",
                RenderMode = "Image",
                IsEnabled = true,
                CreatedAt = Now.ToUniversalTime(),
                CreatedBy = "Tests",
                UpdatedAt = Now.ToUniversalTime(),
                UpdatedBy = "Tests",
            });
            await db.SaveChangesAsync();
        }

        var health = await host.GetAsync<HealthSelfCheckResponse>(HealthPath);
        var printing = health.Categories.Single(category => category.Category == "Printing");

        // 每失败 Code 只 1 条汇总项
        Assert.Equal(
            printing.Items.Select(entry => entry.Code).Distinct(StringComparer.Ordinal).Count(),
            printing.Items.Count);

        var item = Assert.Single(printing.Items, entry => entry.Code == "PRINTER_NO_EXECUTOR");
        Assert.Equal("Error", item.Level);
        Assert.Equal("Printing", item.Category);
        Assert.Equal("Print.Printer", item.Action);
        Assert.Contains("本地票据打印机", item.Detail!, StringComparison.Ordinal);
    }

    // ── B81：CSV 报告（列 / 编码 / BOM / 头尾 / 响应头 / 留痕） ─────────────────────

    [Fact]
    public async Task B81_Report_Csv_HasBomCrlfHeadersRowsSignOff_AndWritesOneAuditLog()
    {
        await using var host = await KdsApiTestHost.StartAsync(clock: new ArchiveFixedClock(Now));

        using var response = await host.Client.GetAsync($"{ReportPath}?format=csv");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        var disposition = response.Content.Headers.ContentDisposition?.ToString()
            ?? response.Headers.GetValues("Content-Disposition").Single();
        Assert.Contains("attachment", disposition, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("selfcheck-report-20261229-101500.csv", disposition, StringComparison.Ordinal);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var bytes = await response.Content.ReadAsByteArrayAsync();

        // UTF-8 BOM（EF BB BF）+ CRLF
        Assert.True(bytes.Length > 3);
        Assert.Equal(0xEF, bytes[0]);
        Assert.Equal(0xBB, bytes[1]);
        Assert.Equal(0xBF, bytes[2]);
        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.Contains("\r\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", text.Replace("\r\n", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);

        var lines = text.Split("\r\n", StringSplitOptions.None).ToList();
        if (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        // 头 4 行 + 列头 + 数据行 + 签收末行
        Assert.True(lines.Count >= 6, "报告至少应含头 4 行 + 列头 + 签收行");
        Assert.Equal("#KDS 自检报告", lines[0]);
        Assert.Equal("#导出时间,2026-12-29T10:15:00+08:00", lines[1]);
        Assert.Equal("#门店,思乐餐厅朝阳店", lines[2]);
        Assert.StartsWith("#汇总,Error=", lines[3], StringComparison.Ordinal);
        Assert.Equal("类别,级别,代码,说明", lines[4]);
        Assert.Equal("#签收,门店负责人：____________,日期：____________", lines[^1]);

        var dataLines = lines.Skip(5).Take(lines.Count - 6).ToList();
        Assert.All(dataLines, line =>
        {
            var columns = line.Split(',');
            Assert.True(columns.Length >= 4, $"CSV 数据行列数不足：{line}");
            Assert.Contains(columns[0], EightCategories);
            Assert.Contains(columns[1], new[] { "Error", "Warn", "Info" });
            Assert.False(string.IsNullOrWhiteSpace(columns[2]));
        });
        // 8 类全都出现在报告里（即便该类 0 条，也应有空汇总行？——按当前口径只输出条目行；
        // 因此这里断言「至少包含 Routing/Printing/I18n 或接口响应中的类别集合」由下方响应校验保证）
        Assert.Equal(
            int.Parse(response.Headers.GetValues("X-Kds-ItemCount").Single(), CultureInfo.InvariantCulture),
            dataLines.Count);

        // 响应头计数与 #汇总 行一致
        var summaryParts = lines[3].Split(',');
        var errorCount = int.Parse(summaryParts[1]["Error=".Length..], CultureInfo.InvariantCulture);
        var warnCount = int.Parse(summaryParts[2]["Warn=".Length..], CultureInfo.InvariantCulture);
        var infoCount = int.Parse(summaryParts[3]["Info=".Length..], CultureInfo.InvariantCulture);
        Assert.Equal(
            int.Parse(response.Headers.GetValues("X-Kds-ErrorCount").Single(), CultureInfo.InvariantCulture),
            errorCount);
        Assert.Equal(
            int.Parse(response.Headers.GetValues("X-Kds-WarnCount").Single(), CultureInfo.InvariantCulture),
            warnCount);
        Assert.Equal(errorCount, dataLines.Count(line => line.Split(',')[1] == "Error"));
        Assert.Equal(warnCount, dataLines.Count(line => line.Split(',')[1] == "Warn"));
        Assert.Equal(infoCount, dataLines.Count(line => line.Split(',')[1] == "Info"));

        // 留痕：1 行 OperationLog(Action="SelfCheckReport")，当前登录账号
        await using (var db = host.CreateDbContext())
        {
            var logs = await db.OperationLogs.AsNoTracking()
                .Where(log => log.Action == HealthReportService.ActionName)
                .ToListAsync();
            var log = Assert.Single(logs);
            Assert.Equal("Success", log.Result);
            Assert.Equal($"E:{errorCount};W:{warnCount}", log.AfterState);
            Assert.Equal("format:csv", log.Remark);
            Assert.False(string.IsNullOrWhiteSpace(log.OperatorName));
            Assert.NotNull(log.BusinessDate);
        }
    }

    [Fact]
    public async Task B81b_Report_FormatDefaultAndCaseInsensitive_AreCsv()
    {
        await using var host = await KdsApiTestHost.StartAsync(clock: new ArchiveFixedClock(Now));

        using (var noFormat = await host.Client.GetAsync(ReportPath))
        {
            Assert.Equal(HttpStatusCode.OK, noFormat.StatusCode);
            Assert.Equal("text/csv; charset=utf-8", noFormat.Content.Headers.ContentType?.ToString());
            var bytes = await noFormat.Content.ReadAsByteArrayAsync();
            Assert.Equal(0xEF, bytes[0]);
            Assert.Equal(0xBB, bytes[1]);
            Assert.Equal(0xBF, bytes[2]);
        }

        using (var upper = await host.Client.GetAsync($"{ReportPath}?format=CSV"))
        {
            Assert.Equal(HttpStatusCode.OK, upper.StatusCode);
            Assert.Equal("text/csv; charset=utf-8", upper.Content.Headers.ContentType?.ToString());
        }

        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(
                2,
                await db.OperationLogs.AsNoTracking().CountAsync(log => log.Action == HealthReportService.ActionName));
        }
    }

    // ── B82：非法格式 → 400 VALIDATION_FAILED Reason=InvalidFormat，不写留痕 ──────────

    [Fact]
    public async Task B82_Report_PdfOrOtherFormat_Returns400InvalidFormat_WithoutAuditLog()
    {
        await using var host = await KdsApiTestHost.StartAsync(clock: new ArchiveFixedClock(Now));

        foreach (var format in new[] { "pdf", "PDF", "xlsx" })
        {
            using var response = await host.Client.GetAsync($"{ReportPath}?format={format}");
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Equal("InvalidFormat", error.Reason);
            Assert.Equal("当前版本支持导出 CSV 报告", error.ErrorMessage);
        }

        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(
                0,
                await db.OperationLogs.AsNoTracking().CountAsync(log => log.Action == HealthReportService.ActionName));
        }
    }

    // ── B83：权限（匿名 401；Viewer / Owner 200） ────────────────────────────────

    [Fact]
    public async Task B83_ReadOnlySelfCheckAndReportEndpoints_RequireAdminSession()
    {
        await using var host = await KdsApiTestHost.StartAsync(clock: new ArchiveFixedClock(Now));
        await host.SeedAccountAsync("viewer-b83", Password, accountType: "Admin", role: "Viewer");

        var routes = new[]
        {
            HealthPath,
            $"{ReportPath}?format=csv",
            RoutingSelfCheckPath,
            PrintSelfCheckPath,
            I18nSelfCheckPath,
        };

        // 匿名 → 401 AUTH_REQUIRED
        using var anonymous = host.CreateAnonymousClient();
        foreach (var route in routes)
        {
            using var response = await anonymous.GetAsync(route);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("AUTH_REQUIRED", error.ErrorCode);
        }

        // Viewer → 200（只读端点均 RequireAdminSession）
        using var viewer = host.CreateAnonymousClient();
        viewer.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        var login = await LoginAsync(viewer, "viewer-b83", Password);
        Assert.Equal(HttpStatusCode.OK, login.Status);
        foreach (var route in routes)
        {
            using var response = await viewer.GetAsync(route);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        // Owner（测试宿主预置会话）→ 200
        foreach (var route in routes)
        {
            using var response = await host.Client.GetAsync(route);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    // ── 夹具 ─────────────────────────────────────────────────────────────────────

    /// <summary>起隔离宿主并清空种子配置（软删，隔离；用例随后自行造最小配置 → 重载投影）。</summary>
    private static async Task<KdsApiTestHost> StartConfiguredAsync()
    {
        var host = await KdsApiTestHost.StartAsync(clock: new ArchiveFixedClock(Now));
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

    private static async Task ReloadSnapshotAsync(KdsApiTestHost host)
    {
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        await using var db = host.CreateDbContext();
        snapshot.Load(await SnapshotLoader.LoadAsync(db, Now));
    }

    private static async Task<T> ResolveThenDisposeScopeAsync<T>(IServiceProvider services)
        where T : notnull
    {
        var scope = services.CreateAsyncScope();
        var instance = scope.ServiceProvider.GetRequiredService<T>();
        await scope.DisposeAsync();
        return instance;
    }

    private static Station NewStation(
        string storeId,
        Guid uid,
        string code,
        string? includeTypeIds = null,
        string? name = null) => new()
    {
        Uid = uid,
        StoreId = storeId,
        StationCode = code,
        Name = name ?? $"档口{code}",
        SortOrder = 0,
        IncludeTypeIds = includeTypeIds,
        IsEnabled = true,
        EnableVoice = true,
        CreatedAt = Now.ToUniversalTime(),
        UpdatedAt = Now.ToUniversalTime(),
        IsDeleted = false,
    };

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
