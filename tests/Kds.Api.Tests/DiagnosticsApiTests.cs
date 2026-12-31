namespace Kds.Api.Tests;

using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Api.Health;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 归档/营业日/日志-卡10：<c>GET /api/Admin/Logs</c> / <c>GET /api/Admin/Diagnostics/Package</c> /
/// <c>GET /api/Admin/Db/Status</c> + 统一脱敏 + selfcheck 4 类汇总。覆盖设计
/// <c>docs/Design/archive-businessday-logs.md</c> §10.1 / §10.3–§10.6 与边界用例 B35 / B36 / B37 / B38。
/// </summary>
public sealed class DiagnosticsApiTests
{
    private const string Password = "Passw0rd!2026";
    private static readonly TimeSpan Offset = TimeSpan.FromHours(8);
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 10, 0, 0, Offset);
    private static readonly DateOnly Today = new(2026, 12, 29);
    private static readonly DateOnly Yesterday = new(2026, 12, 28);

    // ── B35 诊断包脱敏 + 结构 ────────────────────────────────────────────────────

    [Fact]
    public async Task B35_DiagnosticsPackage_RedactsSecrets_AndContainsExpectedEntries()
    {
        var logsRoot = CreateTempDirectory("kds-diag-logs-");
        var backupRoot = CreateTempDirectory("kds-diag-backup-");
        try
        {
            await using var host = await KdsApiTestHost.StartAsync(
                clock: new ArchiveFixedClock(Now),
                logsPath: logsRoot,
                backupPath: backupRoot);

            string adminName;
            string terminalCode;
            await using (var db = host.CreateDbContext())
            {
                var store = await db.StoreConfigs.OrderBy(row => row.Uid).FirstAsync();
                store.HqStoreToken = "SECRET-T";
                store.HqEndpoint = "https://svc:ENDPOINT-PW@hq.example.com/kds";
                var terminal = await db.TerminalConfigs.OrderBy(row => row.Uid).FirstAsync();
                terminal.DeviceKey = "DEV-KEY-1";
                terminalCode = terminal.TerminalCode;
                adminName = (await db.UserAccounts.SingleAsync(x => x.UserName == SeedIdentifiers.AdminUserName)).UserName;

                // 种子一行 OperationLog（db-meta 表行数 > 0 且审计行单独断言）
                db.OperationLogs.Add(NewOperation(
                    store.StoreId,
                    Guid.Parse("10000000-0000-0000-0000-000000000001"),
                    Today,
                    Now.AddHours(-1),
                    "StageComplete",
                    "Success",
                    "seed"));
                await db.SaveChangesAsync();
            }

            WriteLog(logsRoot, "app", $"kds-app-{Today:yyyyMMdd}.log",
                "{\"ts\":\"2026-12-29T09:00:00+08:00\",\"lvl\":\"Info\",\"cat\":\"Kds.Test\",\"msg\":\"token=SECRET-T\","
                + "\"attrs\":{\"deviceKey\":\"DEV-KEY-1\",\"password\":\"p\"}}\n");
            WriteLog(logsRoot, "db", $"kds-db-{Yesterday:yyyyMMdd}.log",
                "connection Password=SECRET-T;Pwd=DEV-KEY-1; Authorization: Bearer TOKEN-ABC\n");
            WriteLog(logsRoot, "app", $"kds-app-{Today.AddDays(-10):yyyyMMdd}.log", "old\n");
            WriteLog(logsRoot, "archive", $"kds-app-{Today:yyyyMMdd}.zip", "archive-should-not-be-included\n");

            using var response = await host.Client.GetAsync("/api/Admin/Diagnostics/Package");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("application/zip", response.Content.Headers.ContentType?.MediaType);
            var disposition = response.Content.Headers.ContentDisposition?.ToString() ?? string.Empty;
            Assert.Contains("attachment", disposition);
            Assert.Contains("kds-diag-", disposition);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var zipBytes = await response.Content.ReadAsByteArrayAsync();
            Assert.InRange(zipBytes.Length, 1, 50 * 1024 * 1024);

            // 全 zip 字节搜索不得出现原值
            var zipText = Encoding.UTF8.GetString(zipBytes);
            Assert.DoesNotContain("SECRET-T", zipText, StringComparison.Ordinal);
            Assert.DoesNotContain("DEV-KEY-1", zipText, StringComparison.Ordinal);

            var entries = ReadZipEntries(zipBytes);
            Assert.Contains("health.json", entries.Keys);
            Assert.Contains("config-snapshot.json", entries.Keys);
            Assert.Contains("db-meta.json", entries.Keys);
            Assert.Contains("manifest.txt", entries.Keys);
            Assert.Contains($"logs/app/kds-app-{Today:yyyyMMdd}.log", entries.Keys);
            Assert.Contains($"logs/db/kds-db-{Yesterday:yyyyMMdd}.log", entries.Keys);
            Assert.DoesNotContain($"logs/app/kds-app-{Today.AddDays(-10):yyyyMMdd}.log", entries.Keys);
            Assert.DoesNotContain(entries.Keys, name => name.Contains("connection.json", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(entries.Keys, name => name.StartsWith("logs/archive/", StringComparison.OrdinalIgnoreCase));

            foreach (var pair in entries)
            {
                var text = Encoding.UTF8.GetString(pair.Value);
                Assert.DoesNotContain("SECRET-T", text, StringComparison.Ordinal);
                Assert.DoesNotContain("DEV-KEY-1", text, StringComparison.Ordinal);
            }

            // config-snapshot.json 两字段 ***
            using (var snapshot = JsonDocument.Parse(entries["config-snapshot.json"]))
            {
                var root = snapshot.RootElement;
                Assert.Equal("***", root.GetProperty("StoreConfig").GetProperty("HqStoreToken").GetString());
                var endpoint = root.GetProperty("StoreConfig").GetProperty("HqEndpoint").GetString() ?? string.Empty;
                Assert.DoesNotContain("ENDPOINT-PW", endpoint, StringComparison.Ordinal);
                var terminals = root.GetProperty("TerminalConfigs").EnumerateArray().ToList();
                Assert.NotEmpty(terminals);
                Assert.All(terminals, item => Assert.Equal("***", item.GetProperty("DeviceKey").GetString()));
                Assert.True(root.GetProperty("Stations").GetArrayLength() >= 1);
            }

            // 日志文本二次脱敏
            var appLog = Encoding.UTF8.GetString(entries[$"logs/app/kds-app-{Today:yyyyMMdd}.log"]);
            Assert.Contains("token=***", appLog, StringComparison.Ordinal);
            Assert.Contains("\"deviceKey\":\"***\"", appLog, StringComparison.Ordinal);

            // health.json 与 Health/SelfCheck 同源（路由自检-卡4 §8.2：同一 HealthSelfCheckAggregator 产出）
            var healthFromPackage = JsonSerializer.Deserialize<HealthSelfCheckResponse>(
                Encoding.UTF8.GetString(entries["health.json"]), ApiJson.Options);
            Assert.NotNull(healthFromPackage);
            var liveHealth = await host.GetAsync<HealthSelfCheckResponse>("/api/Admin/Health/SelfCheck");
            Assert.Equal(
                liveHealth.Categories.Select(category => category.Category).ToArray(),
                healthFromPackage!.Categories.Select(category => category.Category).ToArray());
            // §8.3：只比类别名数组 + 每类 Errors/Warnings（两次调用间隔内若有探测抖动，不逐条比 Detail）
            Assert.Equal(
                liveHealth.Categories.Select(category => (category.Errors, category.Warnings)).ToArray(),
                healthFromPackage.Categories.Select(category => (category.Errors, category.Warnings)).ToArray());
            Assert.All(healthFromPackage.Categories, category =>
            {
                Assert.Equal(category.Errors, category.Items.Count(item => item.Level == "Error"));
                Assert.Equal(category.Warnings, category.Items.Count(item => item.Level == "Warn"));
                Assert.All(category.Items, item => Assert.Equal(category.Category, item.Category));
            });

            // db-meta.json：Db/Status 同构 + 8 张表 COUNT
            using (var dbMeta = JsonDocument.Parse(entries["db-meta.json"]))
            {
                var root = dbMeta.RootElement;
                Assert.Equal("Sqlite", root.GetProperty("Engine").GetString());
                Assert.True(root.GetProperty("FileSizeBytes").GetInt64() > 0);
                Assert.True(root.GetProperty("PageSizeBytes").GetInt64() > 0);
                var counts = root.GetProperty("TableCounts");
                foreach (var table in new[]
                         {
                             "OrderHeader", "OrderDetail", "OperationLog", "EventLog",
                             "OutboxMessage", "ArchiveVolume", "DailyStoreStat", "DailyDimStat",
                         })
                {
                    Assert.True(counts.TryGetProperty(table, out _), $"db-meta 缺表行数：{table}");
                }

                Assert.True(counts.GetProperty("OperationLog").GetInt64() >= 1);
            }

            // manifest.txt：版本 / 终端清单 / 导出时刻
            var manifest = Encoding.UTF8.GetString(entries["manifest.txt"]);
            Assert.Contains("KdsVersion:", manifest, StringComparison.Ordinal);
            Assert.Contains("OS:", manifest, StringComparison.Ordinal);
            Assert.Contains("RuntimeProfile:", manifest, StringComparison.Ordinal);
            Assert.Contains("Engine: Sqlite", manifest, StringComparison.Ordinal);
            Assert.Contains("ExportTime:", manifest, StringComparison.Ordinal);
            Assert.Contains(terminalCode, manifest, StringComparison.Ordinal);

            // 审计：写 1 行 DiagnosticsExport
            await using (var db = host.CreateDbContext())
            {
                var audit = await db.OperationLogs.AsNoTracking()
                    .SingleAsync(log => log.Action == "DiagnosticsExport");
                Assert.Equal(adminName, audit.OperatorName);
                Assert.Equal("Success", audit.Result);
                Assert.StartsWith("Diag:", audit.AfterState, StringComparison.Ordinal);
                Assert.Contains("bytes", audit.AfterState!, StringComparison.Ordinal);
            }
        }
        finally
        {
            DeleteDirectory(logsRoot);
            DeleteDirectory(backupRoot);
        }
    }

    // ── B36 上限 50MB + TRUNCATED + 权限 ────────────────────────────────────────

    [Fact]
    public async Task B36_DiagnosticsPackage_TruncatesOver50Mb_KeepsCoreFiles_AndMarksManifest()
    {
        var logsRoot = CreateTempDirectory("kds-diag-big-");
        try
        {
            await using var host = await KdsApiTestHost.StartAsync(
                clock: new ArchiveFixedClock(Now),
                logsPath: logsRoot);

            WriteSizedLog(logsRoot, "app", $"kds-app-{Today:yyyyMMdd}-01.log", 10 * 1024 * 1024);
            WriteSizedLog(logsRoot, "app", $"kds-app-{Today:yyyyMMdd}-02.log", 10 * 1024 * 1024);
            WriteSizedLog(logsRoot, "app", $"kds-app-{Yesterday:yyyyMMdd}.log", 10 * 1024 * 1024);
            WriteSizedLog(logsRoot, "http", $"kds-http-{Today:yyyyMMdd}.log", 10 * 1024 * 1024);
            WriteSizedLog(logsRoot, "db", $"kds-db-{Today:yyyyMMdd}.log", 10 * 1024 * 1024);

            using var response = await host.Client.GetAsync("/api/Admin/Diagnostics/Package");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var bytes = await response.Content.ReadAsByteArrayAsync();
            Assert.True(bytes.Length <= 50 * 1024 * 1024, $"zip must be <= 50MB but was {bytes.Length}");

            var entries = ReadZipEntries(bytes);
            Assert.Contains("health.json", entries.Keys);
            Assert.Contains("config-snapshot.json", entries.Keys);
            Assert.Contains("db-meta.json", entries.Keys);
            Assert.Contains("manifest.txt", entries.Keys);
            var manifest = Encoding.UTF8.GetString(entries["manifest.txt"]);
            Assert.Contains("TRUNCATED", manifest, StringComparison.Ordinal);
            var logCount = entries.Keys.Count(name => name.StartsWith("logs/", StringComparison.OrdinalIgnoreCase));
            Assert.InRange(logCount, 1, 4);
        }
        finally
        {
            DeleteDirectory(logsRoot);
        }
    }

    [Fact]
    public async Task B36_DiagnosticsPackage_SingleLogOver10Mb_IsCappedAndMarkedTruncated()
    {
        var logsRoot = CreateTempDirectory("kds-diag-cap-");
        try
        {
            await using var host = await KdsApiTestHost.StartAsync(
                clock: new ArchiveFixedClock(Now),
                logsPath: logsRoot);
            WriteSizedLog(logsRoot, "app", $"kds-app-{Today:yyyyMMdd}.log", 11 * 1024 * 1024);

            using var response = await host.Client.GetAsync("/api/Admin/Diagnostics/Package");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var bytes = await response.Content.ReadAsByteArrayAsync();
            var entries = ReadZipEntries(bytes);
            var logEntry = entries[$"logs/app/kds-app-{Today:yyyyMMdd}.log"];
            Assert.True(logEntry.Length <= 10 * 1024 * 1024, "single log must be capped at 10MB");
            var manifest = Encoding.UTF8.GetString(entries["manifest.txt"]);
            Assert.Contains("TRUNCATED", manifest, StringComparison.Ordinal);
            Assert.Contains($"truncated:logs/app/kds-app-{Today:yyyyMMdd}.log", manifest, StringComparison.Ordinal);
        }
        finally
        {
            DeleteDirectory(logsRoot);
        }
    }

    [Fact]
    public async Task B36_ThreeEndpoints_PermissionGate_Viewer403_And_Anonymous401()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await host.SeedAccountAsync("diagviewer", Password, accountType: "Admin", role: "Viewer");

        var endpoints = new[] { "/api/Admin/Logs", "/api/Admin/Diagnostics/Package", "/api/Admin/Db/Status" };

        using (var anonymous = host.CreateAnonymousClient())
        {
            foreach (var endpoint in endpoints)
            {
                using var response = await anonymous.GetAsync(endpoint);
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
                var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
                Assert.Equal("AUTH_REQUIRED", error.ErrorCode);
            }
        }

        using (var viewer = host.CreateAnonymousClient())
        {
            viewer.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
            using var loginRequest = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/Login")
            {
                Content = JsonContent.Create(new AuthLoginRequest("diagviewer", Password)),
            };
            loginRequest.Headers.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
            using var loginResponse = await viewer.SendAsync(loginRequest);
            Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);

            foreach (var endpoint in endpoints)
            {
                using var response = await viewer.GetAsync(endpoint);
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
                Assert.Equal("FORBIDDEN", error.ErrorCode);
                Assert.Equal("MissingPermission:DIAGNOSTICS_EXPORT", error.Reason);
            }
        }
    }

    // ── B37 Logs 查询契约 ───────────────────────────────────────────────────────

    [Fact]
    public async Task B37_Logs_Operation_Contract_Sorting_Filters_And_Reasons()
    {
        await using var host = await KdsApiTestHost.StartAsync(clock: new ArchiveFixedClock(Now));
        string storeId;
        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.OrderBy(row => row.Uid).FirstAsync();
            store.BusinessDayStartHour = 6;
            storeId = store.StoreId;

            var opTieFirst = Guid.Parse("20000000-0000-0000-0000-000000000001");
            var opTieSecond = Guid.Parse("20000000-0000-0000-0000-000000000002");
            var opEarly = Guid.Parse("20000000-0000-0000-0000-000000000003");
            var opYesterday = Guid.Parse("20000000-0000-0000-0000-000000000004");
            var opOutside = Guid.Parse("20000000-0000-0000-0000-000000000005");

            db.OperationLogs.Add(NewOperation(storeId, opEarly, Today, At(Today, 9, 0), "StageComplete", "Success", "alice", "alpha"));
            db.OperationLogs.Add(NewOperation(storeId, opTieSecond, Today, At(Today, 9, 5), "StageComplete", "Success", "bob", "beta"));
            db.OperationLogs.Add(NewOperation(storeId, opTieFirst, Today, At(Today, 9, 5), "StageComplete", "Rejected", "carol", "gamma"));
            db.OperationLogs.Add(NewOperation(storeId, opYesterday, Yesterday, At(Yesterday, 8, 0), "StageComplete", "Success", "dave", "delta"));
            db.OperationLogs.Add(NewOperation(storeId, opOutside, new DateOnly(2026, 12, 20), At(new DateOnly(2026, 12, 20), 8, 0), "StageComplete", "Success", "eve", "omega"));
            await db.SaveChangesAsync();
        }

        // 排序 BusinessDate DESC, CreatedAt DESC, Uid ASC
        var filtered = await host.GetAsync<AdminLogsResponse<AdminOperationLogDto>>(
            "/api/Admin/Logs?kind=Operation&from=2026-12-28&to=2026-12-29&action=stagecomplete&page=1&pageSize=50");
        Assert.Equal("OK", filtered.ErrorCode);
        Assert.Equal("Operation", filtered.Kind);
        Assert.Equal("2026-12-28", filtered.FromDate);
        Assert.Equal("2026-12-29", filtered.ToDate);
        Assert.Equal(1, filtered.Page);
        Assert.Equal(50, filtered.PageSize);
        Assert.Equal(4, filtered.Total);
        Assert.Equal(
            new[]
            {
                Guid.Parse("20000000-0000-0000-0000-000000000001"),
                Guid.Parse("20000000-0000-0000-0000-000000000002"),
                Guid.Parse("20000000-0000-0000-0000-000000000003"),
                Guid.Parse("20000000-0000-0000-0000-000000000004"),
            },
            filtered.Items.Select(item => item.Uid).ToArray());
        var first = filtered.Items[0];
        Assert.Equal(Today, first.BusinessDate);
        Assert.Equal(At(Today, 9, 5), first.CreatedAt);
        Assert.Equal("StageComplete", first.Action);
        Assert.Equal("Rejected", first.Result);
        Assert.Equal("carol", first.OperatorName);
        Assert.Equal("gamma", first.Remark);
        Assert.Equal("After:gamma", first.AfterState);

        // 默认值：kind=Operation, from=to=今日, page=1, pageSize=50
        var defaults = await host.GetAsync<AdminLogsResponse<AdminOperationLogDto>>("/api/Admin/Logs");
        Assert.Equal("Operation", defaults.Kind);
        Assert.Equal("2026-12-29", defaults.FromDate);
        Assert.Equal("2026-12-29", defaults.ToDate);
        Assert.Equal(1, defaults.Page);
        Assert.Equal(50, defaults.PageSize);
        // 3 条业务日志 + 2 条启动自检固定日志（语言包 I18nSelfCheck + 路由 RoutingSelfCheck；routing-selfcheck §7.3 / stage-no-station-degradation §4.6）
        Assert.Equal(5, defaults.Total);

        // pageSize > 200 夹 200；分页
        var clamped = await host.GetAsync<AdminLogsResponse<AdminOperationLogDto>>(
            "/api/Admin/Logs?kind=Operation&from=2026-12-28&to=2026-12-29&action=StageComplete&pageSize=500");
        Assert.Equal(200, clamped.PageSize);
        var page2 = await host.GetAsync<AdminLogsResponse<AdminOperationLogDto>>(
            "/api/Admin/Logs?kind=Operation&from=2026-12-28&to=2026-12-29&action=StageComplete&page=2&pageSize=2");
        Assert.Equal(2, page2.Items.Count);
        Assert.Equal(Guid.Parse("20000000-0000-0000-0000-000000000003"), page2.Items[0].Uid);
        Assert.Equal(4, page2.Total);

        // keyword：OperatorName / Remark；result 过滤；traceId 在 Operation 无列 → 0
        var keywordOperator = await host.GetAsync<AdminLogsResponse<AdminOperationLogDto>>(
            "/api/Admin/Logs?from=2026-12-29&to=2026-12-29&keyword=alice");
        Assert.Equal(1, keywordOperator.Total);
        var keywordRemark = await host.GetAsync<AdminLogsResponse<AdminOperationLogDto>>(
            "/api/Admin/Logs?from=2026-12-29&to=2026-12-29&keyword=gamma");
        Assert.Equal(1, keywordRemark.Total);
        var rejectedOnly = await host.GetAsync<AdminLogsResponse<AdminOperationLogDto>>(
            "/api/Admin/Logs?from=2026-12-28&to=2026-12-29&result=Rejected");
        // carol 的业务日志 + 启动路由自检行（种子配置自检有 Error → Result=Rejected；stage-no-station-degradation §4.6）
        Assert.Equal(2, rejectedOnly.Total);
        Assert.Contains(rejectedOnly.Items, item => item.Action == "RoutingSelfCheck" && item.Remark == "startup");
        Assert.Contains(rejectedOnly.Items, item => item.Action == "StageComplete" && item.OperatorName == "carol");
        var traceOnOperation = await host.GetAsync<AdminLogsResponse<AdminOperationLogDto>>(
            "/api/Admin/Logs?from=2026-12-29&to=2026-12-29&traceId=trace-abc");
        Assert.Equal(0, traceOnOperation.Total);

        // 31 天边界允许；32+ 天 → DateRangeTooLarge
        var allowed31 = await host.GetAsync<AdminLogsResponse<AdminOperationLogDto>>(
            "/api/Admin/Logs?from=2026-11-29&to=2026-12-29");
        Assert.Equal("2026-11-29", allowed31.FromDate);

        await AssertValidationReasonAsync(host, "/api/Admin/Logs?kind=Foo", "InvalidKind");
        await AssertValidationReasonAsync(host, "/api/Admin/Logs?action=Nope", "InvalidAction");
        await AssertValidationReasonAsync(host, "/api/Admin/Logs?result=Weird", "InvalidResult");
        await AssertValidationReasonAsync(host, "/api/Admin/Logs?page=0", "InvalidPage");
        await AssertValidationReasonAsync(host, "/api/Admin/Logs?pageSize=0", "InvalidPageSize");
        await AssertValidationReasonAsync(host, "/api/Admin/Logs?from=2026-13-01", "InvalidFrom");
        await AssertValidationReasonAsync(host, "/api/Admin/Logs?to=bad", "InvalidTo");
        await AssertValidationReasonAsync(host, "/api/Admin/Logs?from=2026-12-29&to=2026-12-28", "InvalidDateRange");
        await AssertValidationReasonAsync(host, "/api/Admin/Logs?from=2026-11-27&to=2026-12-29", "DateRangeTooLarge");
    }

    [Fact]
    public async Task B37_Logs_Event_Contract_Payload_Trace_Sorting_And_BusinessDayWindow()
    {
        await using var host = await KdsApiTestHost.StartAsync(clock: new ArchiveFixedClock(Now));
        string storeId;
        var event1 = Guid.Parse("30000000-0000-0000-0000-000000000001");
        var event2 = Guid.Parse("30000000-0000-0000-0000-000000000002");
        var event3 = Guid.Parse("30000000-0000-0000-0000-000000000003");
        var event4 = Guid.Parse("30000000-0000-0000-0000-000000000004");
        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.OrderBy(row => row.Uid).FirstAsync();
            store.BusinessDayStartHour = 6;
            storeId = store.StoreId;

            db.EventLogs.Add(NewEvent(
                storeId,
                event1,
                Guid.Parse("41000000-0000-0000-0000-000000000001"),
                "Order.Create",
                "Failed",
                At(Today, 9, 30),
                "trace-abc",
                "{\"msg\":\"token=SECRET-X\",\"pad\":\"" + new string('x', 9000) + "\"}"));
            db.EventLogs.Add(NewEvent(
                storeId,
                event2,
                Guid.Parse("40000000-0000-0000-0000-000000000002"),
                "Order.Update",
                "Processed",
                At(Today, 9, 40),
                "trace-def",
                "{\"ok\":true}"));
            db.EventLogs.Add(NewEvent(
                storeId,
                event3,
                Guid.Parse("40000000-0000-0000-0000-000000000003"),
                "Order.Create",
                "Failed",
                At(Yesterday, 7, 0),
                "trace-abc2",
                "{}"));
            // 12-29 03:00 早于营业日起点 6 点 → 属营业日 12-28
            db.EventLogs.Add(NewEvent(
                storeId,
                event4,
                Guid.Parse("40000000-0000-0000-0000-000000000004"),
                "Order.Create",
                "Failed",
                new DateTimeOffset(2026, 12, 29, 3, 0, 0, Offset),
                "trace-early",
                "{}"));
            await db.SaveChangesAsync();
        }

        // processStatus=Failed 且默认不含 Payload
        using (var response = await host.Client.GetAsync(
                   "/api/Admin/Logs?kind=Event&from=2026-12-29&to=2026-12-29&processStatus=Failed"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var raw = await response.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(raw);
            Assert.Equal("Event", document.RootElement.GetProperty("Kind").GetString());
            Assert.Equal(1, document.RootElement.GetProperty("Total").GetInt64());
            var item = document.RootElement.GetProperty("Items")[0];
            Assert.Equal("Failed", item.GetProperty("ProcessStatus").GetString());
            Assert.False(
                item.TryGetProperty("Payload", out var payload) && payload.ValueKind != JsonValueKind.Null,
                "Payload must be omitted unless includePayload=true");
            var matched = KdsApiTestHost.Parse<AdminLogsResponse<AdminEventLogDto>>(raw);
            Assert.Equal(event1, matched.Items[0].Uid);
            Assert.Equal("Order.Create", matched.Items[0].EventType);
            Assert.Equal("trace-abc", matched.Items[0].TraceId);
            Assert.Null(matched.Items[0].Payload);
        }

        // includePayload=true → 含 Payload 且 ≤8KB、脱敏
        var withPayload = await host.GetAsync<AdminLogsResponse<AdminEventLogDto>>(
            "/api/Admin/Logs?kind=Event&from=2026-12-29&to=2026-12-29&processStatus=Failed&includePayload=true");
        var redactedPayload = withPayload.Items[0].Payload;
        Assert.NotNull(redactedPayload);
        Assert.True(Encoding.UTF8.GetByteCount(redactedPayload!) <= 8 * 1024, "Payload must be truncated to 8KB");
        Assert.Contains("token=***", redactedPayload, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET-X", redactedPayload, StringComparison.Ordinal);
        Assert.Contains("\"pad\"", redactedPayload, StringComparison.Ordinal);

        // 默认 from/to = 今日（营业日）：e4 属 12-28 不在内；按 ReceivedAt DESC
        var todayEvents = await host.GetAsync<AdminLogsResponse<AdminEventLogDto>>("/api/Admin/Logs?kind=Event");
        Assert.Equal(2, todayEvents.Total);
        Assert.Equal(new[] { event2, event1 }, todayEvents.Items.Select(item => item.Uid).ToArray());

        // 12-28..12-29：4 行按 ReceivedAt DESC
        var ranged = await host.GetAsync<AdminLogsResponse<AdminEventLogDto>>(
            "/api/Admin/Logs?kind=Event&from=2026-12-28&to=2026-12-29");
        Assert.Equal(4, ranged.Total);
        Assert.Equal(new[] { event2, event1, event4, event3 }, ranged.Items.Select(item => item.Uid).ToArray());

        // TraceId 精确过滤
        var byTrace = await host.GetAsync<AdminLogsResponse<AdminEventLogDto>>(
            "/api/Admin/Logs?kind=Event&from=2026-12-29&to=2026-12-29&traceId=trace-abc");
        Assert.Equal(1, byTrace.Total);
        Assert.Equal(event1, byTrace.Items[0].Uid);

        // eventType 精确过滤
        var byType = await host.GetAsync<AdminLogsResponse<AdminEventLogDto>>(
            "/api/Admin/Logs?kind=Event&from=2026-12-28&to=2026-12-29&eventType=Order.Update");
        Assert.Equal(1, byType.Total);
        Assert.Equal(event2, byType.Items[0].Uid);

        // keyword：EventId 前缀 / TraceId
        var byEventIdPrefix = await host.GetAsync<AdminLogsResponse<AdminEventLogDto>>(
            "/api/Admin/Logs?kind=Event&from=2026-12-29&to=2026-12-29&keyword=41000000");
        Assert.Contains(byEventIdPrefix.Items, item => item.Uid == event1);
        var byTraceKeyword = await host.GetAsync<AdminLogsResponse<AdminEventLogDto>>(
            "/api/Admin/Logs?kind=Event&from=2026-12-28&to=2026-12-29&keyword=trace-def");
        Assert.Equal(1, byTraceKeyword.Total);
        Assert.Equal(event2, byTraceKeyword.Items[0].Uid);

        await AssertValidationReasonAsync(host, "/api/Admin/Logs?kind=Event&processStatus=Bad", "InvalidProcessStatus");
        await AssertValidationReasonAsync(host, "/api/Admin/Logs?kind=Event&from=2026-11-27&to=2026-12-29", "DateRangeTooLarge");
    }

    // ── B38 Db/Status：只读不改库 + 字段 + 权限（权限在 B36 用例）──────────────────

    [Fact]
    public async Task B38_DbStatus_Sqlite_Fields_And_ReadOnly_PageCountUnchanged()
    {
        var backupRoot = CreateTempDirectory("kds-dbstatus-empty-");
        try
        {
            await using var host = await KdsApiTestHost.StartAsync(
                clock: new ArchiveFixedClock(Now),
                backupPath: backupRoot);

            var pageCountBefore = await ReadPageCountAsync(host.Options.ConnectionString);
            var status = await host.GetAsync<DbStatusResponse>("/api/Admin/Db/Status");
            var pageCountAfter = await ReadPageCountAsync(host.Options.ConnectionString);

            Assert.Equal("OK", status.ErrorCode);
            Assert.Equal("Sqlite", status.Engine);
            Assert.False(string.IsNullOrWhiteSpace(status.ProviderVersion));
            Assert.False(string.IsNullOrWhiteSpace(status.DatabaseName));
            Assert.False(string.IsNullOrWhiteSpace(status.DataFilePath));
            Assert.True(status.FileSizeBytes > 0);
            Assert.Equal(4096, status.PageSizeBytes);
            Assert.True(status.PageCount is > 0);
            Assert.Equal(pageCountBefore, pageCountAfter);
            Assert.Equal(pageCountBefore, status.PageCount);
            Assert.True(status.FreePageCount >= 0);
            Assert.True(status.FragmentationPercent >= 0);
            Assert.Equal("wal", status.JournalMode);
            Assert.True(status.WalSizeBytes >= 0);
            Assert.NotNull(status.AutoVacuum);
            Assert.Null(status.RecoveryMode);
            Assert.Null(status.LdfSizeBytes);
            Assert.Null(status.LdfSpaceUsedPercent);
            Assert.Null(status.LogReuseWaitDesc);
            Assert.Null(status.LastBackupAt);
            Assert.Equal(0, status.BackupFileCount);
        }
        finally
        {
            DeleteDirectory(backupRoot);
        }
    }

    [Fact]
    public async Task B38_DbStatus_LastBackupAt_FromNewestBackupFile()
    {
        var backupRoot = CreateTempDirectory("kds-dbstatus-backup-");
        try
        {
            var oldBackup = Path.Combine(backupRoot, "old.bak");
            var newBackup = Path.Combine(backupRoot, "new.db");
            var preMigrate = Path.Combine(backupRoot, "pre-migrate-1.db");
            await File.WriteAllTextAsync(oldBackup, "old");
            await File.WriteAllTextAsync(newBackup, "new");
            await File.WriteAllTextAsync(preMigrate, "pre");
            await File.WriteAllTextAsync(Path.Combine(backupRoot, "notes.txt"), "ignore");
            File.SetLastWriteTimeUtc(oldBackup, new DateTime(2026, 12, 20, 1, 0, 0, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(newBackup, new DateTime(2026, 12, 27, 3, 30, 0, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(preMigrate, new DateTime(2026, 12, 25, 2, 0, 0, DateTimeKind.Utc));

            await using var host = await KdsApiTestHost.StartAsync(
                clock: new ArchiveFixedClock(Now),
                backupPath: backupRoot);
            var status = await host.GetAsync<DbStatusResponse>("/api/Admin/Db/Status");

            Assert.Equal(3, status.BackupFileCount);
            Assert.Equal(new DateTimeOffset(2026, 12, 27, 3, 30, 0, TimeSpan.Zero), status.LastBackupAt);
        }
        finally
        {
            DeleteDirectory(backupRoot);
        }
    }

    // ── selfcheck 4 类汇总（§10.6 / 卡 3/6/7 各自已加）──────────────────────────

    [Fact]
    public async Task SelfCheck_ContainsAllFourDiagnosticsCategories_WithUnifiedShape()
    {
        await using var host = await KdsApiTestHost.StartAsync(clock: new ArchiveFixedClock(Now));
        var health = await host.GetAsync<HealthSelfCheckResponse>("/api/Admin/Health/SelfCheck");

        Assert.NotEqual(default, health.CheckedAt);
        var names = health.Categories.Select(category => category.Category).ToArray();

        // 路由自检-卡4+卡7（设计 §8.3 / §8.1）：类别清单 = HealthSelfCheckAggregator.CategoryOrder 全等
        // （替代原「逐项 Contains 4 类」：固定 8 类含 Voice / Routing / Printing / I18n，顺序固定）
        Assert.Equal(HealthSelfCheckAggregator.CategoryOrder, names);
        foreach (var expected in new[] { "Archive", "CrossDay", "Logs", "Database" })
        {
            Assert.Contains(expected, names);
        }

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
        });
    }

    // ── 辅助 ─────────────────────────────────────────────────────────────────────

    private static DateTimeOffset At(DateOnly date, int hour, int minute)
        => new(date.Year, date.Month, date.Day, hour, minute, 0, Offset);

    private static OperationLog NewOperation(
        string storeId,
        Guid uid,
        DateOnly businessDate,
        DateTimeOffset createdAt,
        string action,
        string result,
        string operatorName,
        string? remark = null)
        => new()
        {
            Uid = uid,
            StoreId = storeId,
            OperatorName = operatorName,
            Action = action,
            Result = result,
            BusinessDate = businessDate,
            OccurredAt = createdAt,
            CreatedAt = createdAt,
            Remark = remark,
            AfterState = $"After:{remark ?? operatorName}",
            BeforeState = "Before",
            TerminalId = Guid.Parse("50000000-0000-0000-0000-000000000001"),
            Stage = WorkflowStage.Cook,
            FromStage = WorkflowStage.Prep,
            ToStage = WorkflowStage.Cook,
            Qty = 1m,
            VersionAt = 1,
        };

    private static EventLog NewEvent(
        string storeId,
        Guid uid,
        Guid eventId,
        string eventType,
        string processStatus,
        DateTimeOffset receivedAt,
        string? traceId,
        string payload)
        => new()
        {
            Uid = uid,
            StoreId = storeId,
            EventId = eventId,
            EventType = eventType,
            PosSource = "Tests",
            ProtocolVersion = "1.0",
            Payload = payload,
            SourceTimestamp = receivedAt,
            TraceId = traceId,
            ProcessStatus = processStatus,
            ErrorCode = processStatus == "Failed" ? "VALIDATION_FAILED" : null,
            ErrorMessage = processStatus == "Failed" ? "boom" : null,
            ReceivedAt = receivedAt,
            ProcessedAt = processStatus == "Pending" ? null : receivedAt.AddSeconds(1),
            CreatedAt = receivedAt,
        };

    private static void WriteLog(string logsRoot, string category, string fileName, string content)
    {
        var directory = Path.Combine(logsRoot, category);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, fileName), content, new UTF8Encoding(false));
    }

    private static void WriteSizedLog(string logsRoot, string category, string fileName, int bytes)
    {
        var directory = Path.Combine(logsRoot, category);
        Directory.CreateDirectory(directory);
        using var stream = File.Create(Path.Combine(directory, fileName));
        stream.SetLength(bytes);
    }

    private static Dictionary<string, byte[]> ReadZipEntries(byte[] zipBytes)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using var memory = new MemoryStream(zipBytes);
        using var archive = new ZipArchive(memory, ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            using var entryStream = entry.Open();
            using var buffer = new MemoryStream();
            entryStream.CopyTo(buffer);
            result[entry.FullName] = buffer.ToArray();
        }

        return result;
    }

    private static async Task<long> ReadPageCountAsync(string connectionString)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA page_count;";
        var value = await command.ExecuteScalarAsync();
        return Convert.ToInt64(value);
    }

    private static async Task AssertValidationReasonAsync(KdsApiTestHost host, string path, string expectedReason)
    {
        using var response = await host.Client.GetAsync(path);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Equal(expectedReason, error.Reason);
    }

    private static string CreateTempDirectory(string prefix)
    {
        var directory = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void DeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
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
