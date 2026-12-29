namespace Kds.Api.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using Kds.Api.Contracts;
using Kds.Api.Printing;
using Kds.Api.Realtime;
using Kds.Core.Ports;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Printing.Fonts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// 打印自检（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §6.1–§6.5 / §13 D 组 B47–B59）：
/// <see cref="PrintSelfCheckService"/> + <see cref="PrinterProbeCache"/> + <c>GET /api/Admin/Print/SelfCheck</c>。
/// 7 项核心 + 7 个扩展项（共 14 项，同一 <c>Printing</c> 类；见 <c>docs/Design/terminal-direct-printing.md</c> §6.4）；
/// 连通性只做 TCP connect+close（绝不发送任何字节）。
/// </summary>
public sealed class PrintSelfCheckTests
{
    private const string SelfCheckPath = "/api/Admin/Print/SelfCheck";
    private const string ProbeFalsePath = SelfCheckPath + "?probe=false";
    private static readonly TimeSpan Offset = TimeSpan.FromHours(8);
    private static readonly DateTimeOffset SeedTime = new(2026, 12, 29, 10, 0, 0, Offset);

    // ── B47 全通过基线 ────────────────────────────────────────────────────────

    [Fact]
    public async Task B47_Baseline_seed_database_reports_no_problems()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var result = await GetSelfCheckAsync(host);

        Assert.Equal(0, result.Summary.Errors);
        Assert.Equal(0, result.Summary.Warnings);
        Assert.Equal(0, result.Summary.Infos);
        Assert.Empty(result.Items);
        Assert.Empty(result.Summary.ByCode);
        Assert.Equal(0, result.Scale.Printers);
        Assert.Equal(0, result.Scale.Rules);
        Assert.Equal(3, result.Scale.Templates);
        Assert.Equal(0, result.Scale.PendingJobs);
        Assert.Equal(0, result.Scale.DeadLetterJobs);
        Assert.True(result.DurationMs >= 0);
        Assert.Equal(Offset, result.CheckedAt.Offset);
    }

    // ── B48 RULE_WITHOUT_PRINTER ──────────────────────────────────────────────

    [Fact]
    public async Task B48_Rule_without_printer_reports_error_with_station_and_stage()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var disabledPrinterId = await SeedPrinterAsync(host, printer => printer.IsEnabled = false);
        var enabledPrinterId = await SeedPrinterAsync(host, printer => printer.PrinterName = "备打打印机");
        var ruleId = await SeedRuleAsync(host, printerId: null, stage: "Cook");

        // 1) PrinterId 为空 → Error
        var result = await GetSelfCheckAsync(host, ProbeFalsePath);
        var item = Assert.Single(result.Items, i => i.Code == "RULE_WITHOUT_PRINTER");
        Assert.Equal("Error", item.Level);
        Assert.Equal("Printing", item.Category);
        Assert.Contains(ruleId, item.Refs.Select(r => r.Uid));
        Assert.Contains("热菜制作1", item.Message);
        Assert.Contains("制作", item.Message);
        Assert.Equal(1, result.Summary.Errors);

        // 2) 指向已停用打印机（无可用备打）→ Error
        await UpdateRulePrinterAsync(host, ruleId, disabledPrinterId);
        result = await GetSelfCheckAsync(host, ProbeFalsePath);
        item = Assert.Single(result.Items, i => i.Code == "RULE_WITHOUT_PRINTER");
        Assert.Equal("Error", item.Level);

        // 3) 停用打印机的 FallbackPrinterId 指向启用打印机 → 规则可用，不报
        await SetPrinterFallbackAsync(host, disabledPrinterId, enabledPrinterId);
        result = await GetSelfCheckAsync(host, ProbeFalsePath);
        Assert.DoesNotContain(result.Items, i => i.Code == "RULE_WITHOUT_PRINTER");

        // 4) 规则直接指向启用打印机 → 不报
        await UpdateRulePrinterAsync(host, ruleId, enabledPrinterId);
        result = await GetSelfCheckAsync(host, ProbeFalsePath);
        Assert.DoesNotContain(result.Items, i => i.Code == "RULE_WITHOUT_PRINTER");
    }

    // ── B49 PRINTER_UNREACHABLE（不通）────────────────────────────────────────

    [Fact]
    public async Task B49_Unreachable_network_printer_reports_error_with_host_port_within_3s()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var printerId = await SeedPrinterAsync(host, printer =>
        {
            printer.PrinterName = "热菜打印机";
            printer.PrinterHost = "127.0.0.1";
            printer.PrinterPort = 1;
        });

        var result = await GetSelfCheckAsync(host);

        var item = Assert.Single(result.Items, i => i.Code == "PRINTER_UNREACHABLE");
        Assert.Equal("Error", item.Level);
        Assert.Equal("Printing", item.Category);
        Assert.Contains("127.0.0.1:1", item.Message);
        Assert.Contains("请检查打印机是否开机", item.Message);
        Assert.Contains(printerId, item.Refs.Select(r => r.Uid));
        Assert.True(result.DurationMs <= 3000, $"DurationMs={result.DurationMs} 应 ≤ 3000");
        Assert.Equal(1, result.Summary.Errors);
    }

    // ── B50 可达打印机：0 字节 ─────────────────────────────────────────────────

    [Fact]
    public async Task B50_Reachable_printer_reports_ok_and_receives_zero_bytes()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        await using var host = await KdsApiTestHost.StartAsync();
        await SeedPrinterAsync(host, printer =>
        {
            printer.PrinterHost = "127.0.0.1";
            printer.PrinterPort = port;
        });

        var acceptTask = listener.AcceptTcpClientAsync();
        var result = await GetSelfCheckAsync(host);

        Assert.DoesNotContain(result.Items, i => i.Code == "PRINTER_UNREACHABLE");
        using var accepted = await acceptTask.WaitAsync(TimeSpan.FromSeconds(5));
        using var stream = accepted.GetStream();
        var buffer = new byte[16];
        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var read = await stream.ReadAsync(buffer, readCts.Token);
        Assert.Equal(0, read);

        listener.Stop();
    }

    // ── B51 连通性缓存 ────────────────────────────────────────────────────────

    [Fact]
    public async Task B51_Probe_cache_avoids_reconnect_within_30s_and_reprobes_after()
    {
        var clock = new MutableClock(SeedTime);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var acceptCount = 0;
        using var acceptCts = new CancellationTokenSource();
        var acceptLoop = Task.Run(async () =>
        {
            while (!acceptCts.IsCancellationRequested)
            {
                try
                {
                    using var client = await listener.AcceptTcpClientAsync(acceptCts.Token);
                    Interlocked.Increment(ref acceptCount);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        });

        await using var host = await KdsApiTestHost.StartAsync(clock: clock);
        await SeedPrinterAsync(host, printer =>
        {
            printer.PrinterHost = "127.0.0.1";
            printer.PrinterPort = port;
        });

        // 第一次：真探测（1 次连接）
        var first = await GetSelfCheckAsync(host);
        Assert.DoesNotContain(first.Items, i => i.Code == "PRINTER_UNREACHABLE");
        await WaitUntilAsync(() => Volatile.Read(ref acceptCount) >= 1, TimeSpan.FromSeconds(2));
        Assert.Equal(1, Volatile.Read(ref acceptCount));

        // 第二次（< 30s）：命中缓存，不再建连
        var second = await GetSelfCheckAsync(host);
        Assert.DoesNotContain(second.Items, i => i.Code == "PRINTER_UNREACHABLE");
        Assert.Equal(1, Volatile.Read(ref acceptCount));

        // 关掉监听并推进时钟 31s → 缓存过期，重探测 → 失败
        acceptCts.Cancel();
        listener.Stop();
        await acceptLoop;
        clock.Advance(TimeSpan.FromSeconds(31));

        var third = await GetSelfCheckAsync(host);
        Assert.Single(third.Items, i => i.Code == "PRINTER_UNREACHABLE" && i.Level == "Error");
    }

    [Fact]
    public async Task ProbeCache_zero_seconds_disables_cache_and_invalidate_forces_reprobe()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var acceptCount = 0;
        using var acceptCts = new CancellationTokenSource();
        var acceptLoop = Task.Run(async () =>
        {
            while (!acceptCts.IsCancellationRequested)
            {
                try
                {
                    using var client = await listener.AcceptTcpClientAsync(acceptCts.Token);
                    Interlocked.Increment(ref acceptCount);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        });

        var clock = new MutableClock(SeedTime);
        var printerId = Guid.NewGuid();
        var target = new PrinterProbeTarget(printerId, "127.0.0.1", port);

        // ProbeCacheSeconds=0 → 每次重探测
        var noCacheConfig = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Kds:Printing:ProbeCacheSeconds"] = "0",
        });
        var noCache = new PrinterProbeCache(noCacheConfig, clock, NullLogger<PrinterProbeCache>.Instance);
        var first = await noCache.ProbeAsync([target]);
        var second = await noCache.ProbeAsync([target]);
        Assert.True(first[printerId]);
        Assert.True(second[printerId]);
        await WaitUntilAsync(() => Volatile.Read(ref acceptCount) >= 2, TimeSpan.FromSeconds(2));
        Assert.Equal(2, Volatile.Read(ref acceptCount));

        // 默认 30s 缓存：第二次不建连；Invalidate 后重探测
        var cachedConfig = BuildConfiguration(new Dictionary<string, string?>());
        var cached = new PrinterProbeCache(cachedConfig, clock, NullLogger<PrinterProbeCache>.Instance);
        Assert.True((await cached.ProbeAsync([target]))[printerId]);
        Assert.True((await cached.ProbeAsync([target]))[printerId]);
        await WaitUntilAsync(() => Volatile.Read(ref acceptCount) >= 3, TimeSpan.FromSeconds(2));
        Assert.Equal(3, Volatile.Read(ref acceptCount));

        cached.Invalidate(printerId);
        Assert.True((await cached.ProbeAsync([target]))[printerId]);
        await WaitUntilAsync(() => Volatile.Read(ref acceptCount) >= 4, TimeSpan.FromSeconds(2));
        Assert.Equal(4, Volatile.Read(ref acceptCount));

        acceptCts.Cancel();
        listener.Stop();
        await acceptLoop;
    }

    // ── B52 PRINTER_NO_EXECUTOR ───────────────────────────────────────────────

    [Fact]
    public async Task B52_Non_network_printer_without_valid_online_executor_reports_error()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var printerId = await SeedPrinterAsync(host, printer =>
        {
            printer.ConnectionType = "Usb";
            printer.PrinterHost = null;
            printer.PrinterPort = null;
            printer.ExecutorTerminalId = null;
        });

        var terminalId = await GetSeedTerminalIdAsync(host, "SCR-COOK-01");

        // 1) ExecutorTerminalId 为空 → Error
        var result = await GetSelfCheckAsync(host, ProbeFalsePath);
        var item = Assert.Single(result.Items, i => i.Code == "PRINTER_NO_EXECUTOR");
        Assert.Equal("Error", item.Level);
        Assert.Contains(printerId, item.Refs.Select(r => r.Uid));

        // 2) 指向 EnablePrint=false 终端 → Error
        await UpdateTerminalAsync(host, terminalId, isEnabled: true, enablePrint: false);
        await SetPrinterExecutorAsync(host, printerId, terminalId);
        result = await GetSelfCheckAsync(host, ProbeFalsePath);
        Assert.Contains(result.Items, i => i.Code == "PRINTER_NO_EXECUTOR");

        // 3) 指向已停用终端 → Error
        await UpdateTerminalAsync(host, terminalId, isEnabled: false, enablePrint: true);
        result = await GetSelfCheckAsync(host, ProbeFalsePath);
        Assert.Contains(result.Items, i => i.Code == "PRINTER_NO_EXECUTOR");

        // 4) 启用 + EnablePrint=true 但离线（无 SignalR 连接）→ Error
        await UpdateTerminalAsync(host, terminalId, isEnabled: true, enablePrint: true);
        result = await GetSelfCheckAsync(host, ProbeFalsePath);
        Assert.Contains(result.Items, i => i.Code == "PRINTER_NO_EXECUTOR");

        // 5) 启用 + EnablePrint=true + 在线 → 不报
        var presence = host.Services.GetRequiredService<TerminalPresenceService>();
        presence.Register("conn-b52", terminalId);
        result = await GetSelfCheckAsync(host, ProbeFalsePath);
        Assert.DoesNotContain(result.Items, i => i.Code == "PRINTER_NO_EXECUTOR");
    }

    // ── B53 TEMPLATE_RENDER_FAIL ──────────────────────────────────────────────

    [Fact]
    public async Task B53_Invalid_template_body_reports_render_fail()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var templateId = await UpdateTemplateBodyAsync(host, "ItemSlip", """{"SchemaVersion":1,"Root":{"Type":"Nope"}}""");

        var result = await GetSelfCheckAsync(host, ProbeFalsePath);

        var item = Assert.Single(result.Items, i => i.Code == "TEMPLATE_RENDER_FAIL");
        Assert.Equal("Error", item.Level);
        Assert.Contains(templateId, item.Refs.Select(r => r.Uid));
        Assert.NotEmpty(item.Message);
        // 另两个种子模板正常 → 只报 1 条
        Assert.Single(result.Items, i => i.Code == "TEMPLATE_RENDER_FAIL");
    }

    // ── B54 TEMPLATE_NODE_UNSUPPORTED（扩展）─────────────────────────────────

    [Fact]
    public async Task B54_Barcode_node_reports_node_unsupported()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var templateId = await UpdateTemplateBodyAsync(
            host,
            "ItemSlip",
            """{"SchemaVersion":1,"Root":{"Type":"Column","Children":[{"Type":"Barcode","Props":{}}]}}""");

        var result = await GetSelfCheckAsync(host, ProbeFalsePath);

        var item = Assert.Single(result.Items, i => i.Code == "TEMPLATE_NODE_UNSUPPORTED");
        Assert.Equal("Error", item.Level);
        Assert.Contains(templateId, item.Refs.Select(r => r.Uid));
    }

    // ── B55 FONT_MISSING（扩展）+ FONT_LANG_UNSUPPORTED ──────────────────────

    [Fact]
    public async Task B55_Missing_font_reports_font_missing_and_render_still_succeeds()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var templateId = await UpdateTemplateFontBindingsAsync(host, "ItemSlip", """{"zh-CN":"LiSu"}""");
        var missingResolver = new FontResolver(string.Empty, string.Empty, string.Empty);

        await using (var db = host.CreateDbContext())
        {
            var service = CreateService(
                db,
                host.Services.GetRequiredService<TerminalPresenceService>(),
                host.Services.GetRequiredService<TimeProvider>(),
                resolver: missingResolver);
            var result = await service.CheckAsync(probe: false);

            var item = Assert.Single(
                result.Items,
                i => i.Code == "FONT_MISSING" && i.Refs.Any(r => r.Uid == templateId));
            Assert.Equal("Error", item.Level);
            // 渲染仍成功（回退 Noto/SKTypeface.Default）→ 该模板不进 TEMPLATE_RENDER_FAIL
            Assert.DoesNotContain(
                result.Items,
                i => i.Code == "TEMPLATE_RENDER_FAIL" && i.Refs.Any(r => r.Uid == templateId));
        }

        await using (var db = host.CreateDbContext())
        {
            // 本机字体可用（FontResolver.Default）→ 不报 FONT_MISSING
            var service = CreateService(
                db,
                host.Services.GetRequiredService<TerminalPresenceService>(),
                host.Services.GetRequiredService<TimeProvider>());
            var result = await service.CheckAsync(probe: false);
            Assert.DoesNotContain(result.Items, i => i.Code == "FONT_MISSING");
        }
    }

    [Fact]
    public async Task Font_lang_unsupported_reports_warning()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var templateId = await UpdateTemplateFontBindingsAsync(host, "ItemSlip", """{"zh-TW":"SimHei"}""");

        await using var db = host.CreateDbContext();
        var service = CreateService(
            db,
            host.Services.GetRequiredService<TerminalPresenceService>(),
            host.Services.GetRequiredService<TimeProvider>());
        var result = await service.CheckAsync(probe: false);

        var item = Assert.Single(
            result.Items,
            i => i.Code == "FONT_LANG_UNSUPPORTED" && i.Refs.Any(r => r.Uid == templateId));
        Assert.Equal("Warn", item.Level);
    }

    // ── B56 ENCODING_MISMATCH ─────────────────────────────────────────────────

    [Fact]
    public async Task B56_Encoding_mismatch_warn_and_suppression_variants()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var printerId = await SeedPrinterAsync(host, printer =>
        {
            printer.ConnectionType = "Network";
            printer.RenderMode = "EscPos";
            printer.Encoding = "UTF8";
        });
        await SeedRuleAsync(host, printerId: printerId, stage: "Cook", primaryLang: null);

        // 主语言 zh-CN（种子默认）→ Warn
        var result = await GetSelfCheckAsync(host, ProbeFalsePath);
        var item = Assert.Single(result.Items, i => i.Code == "ENCODING_MISMATCH");
        Assert.Equal("Warn", item.Level);
        Assert.Equal("Printing", item.Category);
        Assert.Contains(printerId, item.Refs.Select(r => r.Uid));
        Assert.Contains("不支持中文的编码", item.Message);

        // RenderMode=Image → 不报
        await UpdatePrinterAsync(host, printerId, printer => printer.RenderMode = "Image");
        result = await GetSelfCheckAsync(host, ProbeFalsePath);
        Assert.DoesNotContain(result.Items, i => i.Code == "ENCODING_MISMATCH");

        // Encoding=GB18030 → 不报
        await UpdatePrinterAsync(host, printerId, printer =>
        {
            printer.RenderMode = "EscPos";
            printer.Encoding = "GB18030";
        });
        result = await GetSelfCheckAsync(host, ProbeFalsePath);
        Assert.DoesNotContain(result.Items, i => i.Code == "ENCODING_MISMATCH");

        // 主语言 en-US（规则 PrimaryLang 空）→ 不报
        await UpdatePrinterAsync(host, printerId, printer => printer.Encoding = "UTF8");
        await UpdateStoreMainLangAsync(host, "en-US");
        result = await GetSelfCheckAsync(host, ProbeFalsePath);
        Assert.DoesNotContain(result.Items, i => i.Code == "ENCODING_MISMATCH");
    }

    // ── B57 QUEUE_BACKLOG ─────────────────────────────────────────────────────

    [Fact]
    public async Task B57_Queue_backlog_over_threshold_and_configurable()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var printerId = await SeedPrinterAsync(host);
        for (var i = 0; i < 51; i++)
            await SeedJobAsync(host, printerId, status: "Pending", idempotencyKey: $"backlog-{i}");

        var result = await GetSelfCheckAsync(host, ProbeFalsePath);
        var item = Assert.Single(result.Items, i => i.Code == "QUEUE_BACKLOG");
        Assert.Equal("Warn", item.Level);
        Assert.Contains(printerId, item.Refs.Select(r => r.Uid));
        Assert.Contains("超过 50 条", item.Message);
        Assert.Equal(51, result.Scale.PendingJobs);

        // 50 条 → 不报（> 50 才报）
        await using (var db = host.CreateDbContext())
        {
            var extra = await db.PrintJobs.FirstAsync(j => j.PrinterId == printerId);
            db.PrintJobs.Remove(extra);
            await db.SaveChangesAsync();
        }

        result = await GetSelfCheckAsync(host, ProbeFalsePath);
        Assert.DoesNotContain(result.Items, i => i.Code == "QUEUE_BACKLOG");

        // 阈值配置 Kds:Printing:QueueBacklogThreshold 生效：50 条 + 阈值 40 → Warn
        await using (var db = host.CreateDbContext())
        {
            var service = CreateService(
                db,
                host.Services.GetRequiredService<TerminalPresenceService>(),
                host.Services.GetRequiredService<TimeProvider>(),
                new Dictionary<string, string?> { ["Kds:Printing:QueueBacklogThreshold"] = "40" });
            var custom = await service.CheckAsync(probe: false);
            var customItem = Assert.Single(custom.Items, i => i.Code == "QUEUE_BACKLOG");
            Assert.Contains("超过 40 条", customItem.Message);
        }
    }

    // ── B58 DEAD_LETTER ───────────────────────────────────────────────────────

    [Fact]
    public async Task B58_Dead_letter_warn_and_disappears_after_resolved()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var printerId = await SeedPrinterAsync(host);
        var jobId = await SeedJobAsync(host, printerId, status: "DeadLetter", idempotencyKey: "dead-1");

        var result = await GetSelfCheckAsync(host, ProbeFalsePath);
        var item = Assert.Single(result.Items, i => i.Code == "DEAD_LETTER");
        Assert.Equal("Warn", item.Level);
        Assert.Contains("1", item.Message);
        Assert.Contains("已彻底失败", item.Message);
        Assert.Contains(jobId, item.Refs.Select(r => r.Uid));
        Assert.Equal(1, result.Scale.DeadLetterJobs);

        // 补打/关闭后消失
        await using (var db = host.CreateDbContext())
        {
            var job = await db.PrintJobs.FirstAsync(j => j.Uid == jobId);
            job.Status = "Success";
            await db.SaveChangesAsync();
        }

        result = await GetSelfCheckAsync(host, ProbeFalsePath);
        Assert.DoesNotContain(result.Items, i => i.Code == "DEAD_LETTER");
        Assert.Equal(0, result.Scale.DeadLetterJobs);
    }

    // ── B59 自检不写库 / 0 打印 ────────────────────────────────────────────────

    [Fact]
    public async Task B59_SelfCheck_has_zero_db_writes_and_zero_print_side_effects()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var printerId = await SeedPrinterAsync(host);
        await SeedJobAsync(host, printerId, status: "Pending", idempotencyKey: "b59-1");

        int jobsBefore, logsBefore;
        await using (var db = host.CreateDbContext())
        {
            jobsBefore = await db.PrintJobs.CountAsync();
            logsBefore = await db.OperationLogs.CountAsync();
        }

        _ = await GetSelfCheckAsync(host, ProbeFalsePath);

        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(jobsBefore, await db.PrintJobs.CountAsync());
            Assert.Equal(logsBefore, await db.OperationLogs.CountAsync());
        }

        // 自检服务不依赖任何打印执行端口：用计数替身验证整个检查过程 0 次打印调用
        //（注：设计文案里的 IPrintExecutor 在本仓库不存在，唯一的打印副作用端口是 IPrintTaskSink）
        var spy = new CountingPrintTaskSink();
        var configuration = BuildConfiguration(new Dictionary<string, string?>());
        var clock = host.Services.GetRequiredService<TimeProvider>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(clock);
        services.AddSingleton(host.Services.GetRequiredService<TerminalPresenceService>());
        services.AddScoped(_ => host.CreateDbContext());
        services.AddSingleton<PrinterProbeCache>();
        services.AddSingleton<IPrintTaskSink>(spy);
        services.AddScoped<PrintSelfCheckService>();

        using var provider = services.BuildServiceProvider();
        using (var scope = provider.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<PrintSelfCheckService>();
            var result = await service.CheckAsync(probe: false);
            Assert.NotNull(result);
        }

        Assert.Equal(0, spy.EnqueueCalls);
    }

    // ── 扩展项：RULE_WITHOUT_TEMPLATE ─────────────────────────────────────────

    [Fact]
    public async Task Rule_without_template_reports_error()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var printerId = await SeedPrinterAsync(host);
        var ruleId = await SeedRuleAsync(host, printerId: printerId, stage: "Cook", withoutTemplate: true);

        var result = await GetSelfCheckAsync(host, ProbeFalsePath);

        var item = Assert.Single(result.Items, i => i.Code == "RULE_WITHOUT_TEMPLATE" && i.Refs.Any(r => r.Uid == ruleId));
        Assert.Equal("Error", item.Level);
        Assert.DoesNotContain(result.Items, i => i.Code == "RULE_WITHOUT_PRINTER");
    }

    // ── 扩展项：RENDER_MODE_DOWNGRADED + SECONDARY_LANG_MISSING ───────────────

    [Fact]
    public async Task Render_mode_downgraded_and_secondary_lang_missing_from_recent_jobs()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var printerId = await SeedPrinterAsync(host, printer =>
        {
            printer.RenderMode = "EscPos";
            printer.Encoding = "GB18030";
        });
        await SeedRuleAsync(host, printerId: printerId, stage: "Cook");

        var downgradedJobId = await SeedJobAsync(host, printerId, status: "Success", renderMode: "Image",
            renderModeSource: "ForcedByFont", idempotencyKey: "downgraded-1", createdAt: DateTimeOffset.UtcNow);
        var secondaryJobId = await SeedJobAsync(host, printerId, status: "Success", renderMode: "Image",
            renderModeSource: "Printer", idempotencyKey: "secondary-1", createdAt: DateTimeOffset.UtcNow,
            contentSnapshot: """{"Warnings":["SecondaryMissing:en-US"]}""");

        var result = await GetSelfCheckAsync(host, ProbeFalsePath);

        var downgraded = Assert.Single(result.Items, i => i.Code == "RENDER_MODE_DOWNGRADED");
        Assert.Equal("Warn", downgraded.Level);
        Assert.Contains(printerId, downgraded.Refs.Select(r => r.Uid));

        var secondary = Assert.Single(result.Items, i => i.Code == "SECONDARY_LANG_MISSING");
        Assert.Equal("Info", secondary.Level);
        Assert.Equal(1, result.Summary.Infos);

        // 超出 24h → 不再命中
        await using (var db = host.CreateDbContext())
        {
            var old = DateTimeOffset.UtcNow.AddHours(-25);
            var jobs = await db.PrintJobs.Where(j => j.Uid == downgradedJobId || j.Uid == secondaryJobId).ToListAsync();
            foreach (var job in jobs)
                job.CreatedAt = old;
            await db.SaveChangesAsync();
        }

        result = await GetSelfCheckAsync(host, ProbeFalsePath);
        Assert.DoesNotContain(result.Items, i => i.Code == "RENDER_MODE_DOWNGRADED");
        Assert.DoesNotContain(result.Items, i => i.Code == "SECONDARY_LANG_MISSING");
    }

    // ── 14 项：EXECUTOR_WITHOUT_PRINTER（低）+ PRINTER_NO_EXECUTOR 含 EnablePrint ──

    [Fact]
    public async Task Executor_without_printer_reports_info_for_enable_print_terminal_without_local_printer()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminalId = await GetSeedTerminalIdAsync(host, "SCR-COOK-01");
        var presence = host.Services.GetRequiredService<TerminalPresenceService>();

        Assert.Equal(14, PrintSelfCheckService.CheckItemCount);

        // 1) 启用 + EnablePrint=true，但名下没有任何本地机 → 1 条 Info（低），RefUid = 该终端 Uid
        await UpdateTerminalAsync(host, terminalId, isEnabled: true, enablePrint: true);
        var result = await GetSelfCheckAsync(host, ProbeFalsePath);
        var item = Assert.Single(result.Items, i => i.Code == "EXECUTOR_WITHOUT_PRINTER");
        Assert.Equal("Info", item.Level);
        Assert.Equal("Printing", item.Category);
        var refDto = Assert.Single(item.Refs);
        Assert.Equal(terminalId, refDto.Uid);
        Assert.Contains("已开启本地打印，但没有绑定本地（USB/蓝牙）打印机", item.Message);
        Assert.Equal(1, result.Summary.Infos);

        // 2) 仅绑定一台「停用」的本地机 → 不算已绑定，仍报低
        var printerId = await SeedPrinterAsync(host, printer =>
        {
            printer.ConnectionType = "Usb";
            printer.PrinterHost = null;
            printer.PrinterPort = null;
            printer.ExecutorTerminalId = terminalId;
            printer.IsEnabled = false;
        });
        result = await GetSelfCheckAsync(host, ProbeFalsePath);
        Assert.Single(result.Items, i => i.Code == "EXECUTOR_WITHOUT_PRINTER");

        // 3) 启用该本地机 + 执行终端在线 → 不报 EXECUTOR_WITHOUT_PRINTER，也不报 PRINTER_NO_EXECUTOR
        presence.Register("conn-exec-1", terminalId);
        await UpdatePrinterAsync(host, printerId, printer => printer.IsEnabled = true);
        result = await GetSelfCheckAsync(host, ProbeFalsePath);
        Assert.DoesNotContain(result.Items, i => i.Code == "EXECUTOR_WITHOUT_PRINTER");
        Assert.DoesNotContain(result.Items, i => i.Code == "PRINTER_NO_EXECUTOR");

        // 4) 关掉 EnablePrint → 不再报 EXECUTOR_WITHOUT_PRINTER，转为 PRINTER_NO_EXECUTOR 高
        await UpdateTerminalAsync(host, terminalId, isEnabled: true, enablePrint: false);
        result = await GetSelfCheckAsync(host, ProbeFalsePath);
        Assert.DoesNotContain(result.Items, i => i.Code == "EXECUTOR_WITHOUT_PRINTER");
        Assert.Contains(result.Items, i => i.Code == "PRINTER_NO_EXECUTOR");

        // 5) EnablePrint=true 但终端停用 → 不报 EXECUTOR_WITHOUT_PRINTER
        await UpdateTerminalAsync(host, terminalId, isEnabled: false, enablePrint: true);
        result = await GetSelfCheckAsync(host, ProbeFalsePath);
        Assert.DoesNotContain(result.Items, i => i.Code == "EXECUTOR_WITHOUT_PRINTER");
    }

    [Fact]
    public async Task Printer_no_executor_reports_high_when_online_enabled_executor_has_enable_print_off()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminalId = await GetSeedTerminalIdAsync(host, "SCR-COOK-01");
        var presence = host.Services.GetRequiredService<TerminalPresenceService>();
        presence.Register("conn-enable-print-off", terminalId);

        await UpdateTerminalAsync(host, terminalId, isEnabled: true, enablePrint: false);
        var printerId = await SeedPrinterAsync(host, printer =>
        {
            printer.ConnectionType = "Usb";
            printer.PrinterHost = null;
            printer.PrinterPort = null;
            printer.ExecutorTerminalId = terminalId;
        });

        // 终端在线且启用，但 EnablePrint=false → PRINTER_NO_EXECUTOR 高，文案「未开启本地打印」
        var result = await GetSelfCheckAsync(host, ProbeFalsePath);
        var item = Assert.Single(result.Items, i => i.Code == "PRINTER_NO_EXECUTOR");
        Assert.Equal("Error", item.Level);
        Assert.Equal("Printing", item.Category);
        Assert.Contains(printerId, item.Refs.Select(r => r.Uid));
        Assert.Contains("未开启本地打印", item.Message);
        Assert.Equal(1, result.Summary.Errors);

        // 开回 EnablePrint（终端仍在线）→ 不报
        await UpdateTerminalAsync(host, terminalId, isEnabled: true, enablePrint: true);
        result = await GetSelfCheckAsync(host, ProbeFalsePath);
        Assert.DoesNotContain(result.Items, i => i.Code == "PRINTER_NO_EXECUTOR");
    }

    // ── Scale / ?probe=false / 权限 ───────────────────────────────────────────

    [Fact]
    public async Task Scale_counts_and_probe_false_skips_tcp()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var printerId = await SeedPrinterAsync(host, printer =>
        {
            printer.PrinterHost = "127.0.0.1";
            printer.PrinterPort = 1;
        });
        await SeedRuleAsync(host, printerId: printerId, stage: "Cook");
        await SeedJobAsync(host, printerId, status: "Pending", idempotencyKey: "scale-p1");
        await SeedJobAsync(host, printerId, status: "Pending", idempotencyKey: "scale-p2");
        await SeedJobAsync(host, printerId, status: "DeadLetter", idempotencyKey: "scale-d1");

        // probe=false：跳过 TCP 探测 → 不报 PRINTER_UNREACHABLE
        var skipped = await GetSelfCheckAsync(host, ProbeFalsePath);
        Assert.DoesNotContain(skipped.Items, i => i.Code == "PRINTER_UNREACHABLE");
        Assert.Equal(1, skipped.Scale.Printers);
        Assert.Equal(1, skipped.Scale.Rules);
        Assert.Equal(3, skipped.Scale.Templates);
        Assert.Equal(2, skipped.Scale.PendingJobs);
        Assert.Equal(1, skipped.Scale.DeadLetterJobs);

        // 默认 probe=true → 探测并报不可达
        var probed = await GetSelfCheckAsync(host);
        Assert.Contains(probed.Items, i => i.Code == "PRINTER_UNREACHABLE" && i.Level == "Error");
        var byCode = probed.Summary.ByCode.Single(x => x.Code == "PRINTER_UNREACHABLE");
        Assert.Equal("Error", byCode.Level);
        Assert.Equal(1, byCode.Count);
    }

    [Fact]
    public async Task Anonymous_request_is_rejected_with_auth_required()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        using var anonymous = host.CreateAnonymousClient();

        using var response = await anonymous.GetAsync(SelfCheckPath);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
        Assert.Equal("AUTH_REQUIRED", error.ErrorCode);
    }

    // ── 夹具 ──────────────────────────────────────────────────────────────────

    private static async Task<PrintSelfCheckResponse> GetSelfCheckAsync(KdsApiTestHost host, string path = SelfCheckPath)
    {
        var envelope = await host.GetAsync<AdminWriteResponse<PrintSelfCheckResponse>>(path);
        Assert.Equal("OK", envelope.ErrorCode);
        return envelope.Item;
    }

    private static IConfiguration BuildConfiguration(IDictionary<string, string?> settings)
        => new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

    private static PrintSelfCheckService CreateService(
        KdsDbContext db,
        TerminalPresenceService presence,
        TimeProvider clock,
        IDictionary<string, string?>? settings = null,
        FontResolver? resolver = null)
    {
        var configuration = BuildConfiguration(settings ?? new Dictionary<string, string?>());
        var probeCache = new PrinterProbeCache(configuration, clock, NullLogger<PrinterProbeCache>.Instance);
        return new PrintSelfCheckService(
            db,
            probeCache,
            presence,
            configuration,
            clock,
            NullLogger<PrintSelfCheckService>.Instance,
            resolver);
    }

    private static async Task<Guid> SeedPrinterAsync(KdsApiTestHost host, Action<PrinterConfig>? configure = null)
    {
        await using var db = host.CreateDbContext();
        var storeId = await db.StoreConfigs.AsNoTracking().Select(s => s.StoreId).FirstAsync();
        var printer = new PrinterConfig
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            PrinterName = "前厨打印机",
            ConnectionType = "Network",
            PrinterHost = "127.0.0.1",
            PrinterPort = 9100,
            PaperWidth = "Mm58",
            Encoding = "GB18030",
            RenderMode = "Image",
            IsEnabled = true,
            CreatedAt = SeedTime,
            CreatedBy = "Tests",
            UpdatedAt = SeedTime,
            UpdatedBy = "Tests",
        };
        configure?.Invoke(printer);
        db.PrinterConfigs.Add(printer);
        await db.SaveChangesAsync();
        return printer.Uid;
    }

    private static async Task<Guid> SeedRuleAsync(
        KdsApiTestHost host,
        Guid? printerId,
        Guid? templateId = null,
        string stage = "Cook",
        string trigger = "OnStageComplete",
        string? primaryLang = null,
        bool isEnabled = true,
        bool withoutTemplate = false)
    {
        await using var db = host.CreateDbContext();
        var storeId = await db.StoreConfigs.AsNoTracking().Select(s => s.StoreId).FirstAsync();
        var stationId = await db.Stations.AsNoTracking()
            .Where(s => s.StoreId == storeId && s.StationCode == "ST-HTC01")
            .Select(s => s.Uid)
            .FirstAsync();
        Guid? resolvedTemplateId = null;
        if (!withoutTemplate)
        {
            resolvedTemplateId = templateId ?? await db.PrintTemplates.AsNoTracking()
                .Where(t => t.StoreId == storeId && t.TemplateKind == "ItemSlip" && t.IsDefault && !t.IsDeleted)
                .Select(t => (Guid?)t.Uid)
                .FirstAsync();
        }
        var rule = new PrintRule
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            StationId = stationId,
            Stage = stage,
            Trigger = trigger,
            TemplateId = resolvedTemplateId,
            PrinterId = printerId,
            PrimaryLang = primaryLang,
            Copies = 1,
            IsEnabled = isEnabled,
            CreatedAt = SeedTime,
            CreatedBy = "Tests",
            UpdatedAt = SeedTime,
            UpdatedBy = "Tests",
        };
        db.PrintRules.Add(rule);
        await db.SaveChangesAsync();
        return rule.Uid;
    }

    private static async Task<Guid> SeedJobAsync(
        KdsApiTestHost host,
        Guid printerId,
        string status,
        string idempotencyKey,
        string renderMode = "Image",
        string renderModeSource = "Printer",
        string? contentSnapshot = null,
        DateTimeOffset? createdAt = null)
    {
        await using var db = host.CreateDbContext();
        var storeId = await db.StoreConfigs.AsNoTracking().Select(s => s.StoreId).FirstAsync();
        var at = createdAt ?? SeedTime.UtcDateTime;
        var job = new PrintJob
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            Trigger = "OnStageComplete",
            PrinterId = printerId,
            RenderMode = renderMode,
            RenderModeSource = renderModeSource,
            ContentSnapshot = contentSnapshot ?? "{}",
            PrintIndex = 1,
            IdempotencyKey = idempotencyKey,
            Status = status,
            Priority = 0,
            RetryCount = 0,
            CreatedAt = at,
            UpdatedAt = at,
        };
        db.PrintJobs.Add(job);
        await db.SaveChangesAsync();
        return job.Uid;
    }

    private static async Task<Guid> GetSeedTerminalIdAsync(KdsApiTestHost host, string terminalCode)
    {
        await using var db = host.CreateDbContext();
        return await db.TerminalConfigs.AsNoTracking()
            .Where(t => t.TerminalCode == terminalCode)
            .Select(t => t.Uid)
            .FirstAsync();
    }

    private static async Task UpdateTerminalAsync(KdsApiTestHost host, Guid terminalId, bool isEnabled, bool enablePrint)
    {
        await using var db = host.CreateDbContext();
        var terminal = await db.TerminalConfigs.FirstAsync(t => t.Uid == terminalId);
        terminal.IsEnabled = isEnabled;
        terminal.EnablePrint = enablePrint;
        await db.SaveChangesAsync();
    }

    private static async Task SetPrinterExecutorAsync(KdsApiTestHost host, Guid printerId, Guid? executorTerminalId)
    {
        await UpdatePrinterAsync(host, printerId, printer => printer.ExecutorTerminalId = executorTerminalId);
    }

    private static async Task SetPrinterFallbackAsync(KdsApiTestHost host, Guid printerId, Guid? fallbackPrinterId)
    {
        await UpdatePrinterAsync(host, printerId, printer => printer.FallbackPrinterId = fallbackPrinterId);
    }

    private static async Task UpdatePrinterAsync(KdsApiTestHost host, Guid printerId, Action<PrinterConfig> update)
    {
        await using var db = host.CreateDbContext();
        var printer = await db.PrinterConfigs.FirstAsync(p => p.Uid == printerId);
        update(printer);
        await db.SaveChangesAsync();
    }

    private static async Task UpdateRulePrinterAsync(KdsApiTestHost host, Guid ruleId, Guid? printerId)
    {
        await using var db = host.CreateDbContext();
        var rule = await db.PrintRules.FirstAsync(r => r.Uid == ruleId);
        rule.PrinterId = printerId;
        await db.SaveChangesAsync();
    }

    private static async Task UpdateStoreMainLangAsync(KdsApiTestHost host, string mainLang)
    {
        await using var db = host.CreateDbContext();
        var store = await db.StoreConfigs.OrderBy(s => s.Uid).FirstAsync();
        store.MainLang = mainLang;
        await db.SaveChangesAsync();
    }

    private static async Task<Guid> UpdateTemplateBodyAsync(KdsApiTestHost host, string templateKind, string bodyJson)
    {
        await using var db = host.CreateDbContext();
        var template = await db.PrintTemplates.FirstAsync(t => t.TemplateKind == templateKind && t.IsDefault && !t.IsDeleted);
        template.BodyJson = bodyJson;
        await db.SaveChangesAsync();
        return template.Uid;
    }

    private static async Task<Guid> UpdateTemplateFontBindingsAsync(KdsApiTestHost host, string templateKind, string fontBindingsJson)
    {
        await using var db = host.CreateDbContext();
        var template = await db.PrintTemplates.FirstAsync(t => t.TemplateKind == templateKind && t.IsDefault && !t.IsDeleted);
        template.FontBindingsJson = fontBindingsJson;
        await db.SaveChangesAsync();
        return template.Uid;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(20);
    }

    /// <summary>可推进的时钟（本地时区固定 +08:00）。</summary>
    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        private static readonly TimeZoneInfo Zone =
            TimeZoneInfo.CreateCustomTimeZone("Test+08", TimeSpan.FromHours(8), "Test+08", "Test+08");

        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now.ToUniversalTime();

        public override TimeZoneInfo LocalTimeZone => Zone;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    /// <summary>打印入队端口计数替身（自检过程必须 0 次调用）。</summary>
    private sealed class CountingPrintTaskSink : IPrintTaskSink
    {
        public int EnqueueCalls { get; private set; }

        public Task EnqueueAsync(IReadOnlyList<PrintTaskHint> hints, CancellationToken cancellationToken = default)
        {
            EnqueueCalls++;
            return Task.CompletedTask;
        }
    }
}
