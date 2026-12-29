namespace Kds.Api.Tests;

using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Kds.Api.Contracts;
using Kds.Core.Domain.Enums;
using Kds.Printing.Queue;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 管理端打印配置端点 A1–A7（设计 §9.6）：打印机列表/校验/软删引用冲突、A3 TCP 探测 409 与测试任务、
/// A4 清空队列、A5 规则 CRUD + 唯一键/软删撞索引、A6 模板 §4.4 校验 + 字体语言校验 + 版本递增 + 默认位互斥、A7 字体目录。
/// </summary>
public sealed class PrintAdminConfigEndpointsTests
{
    // ───────────────────────── A1 / A2 打印机 ─────────────────────────

    [Fact]
    public async Task A1_list_requires_session_and_exposes_pending_count()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminal = await PrintTestKit.SeedTerminalAsync(host, enablePrint: true);
        var printer = await PrintTestKit.CreateUsbPrinterAsync(host, "本地打印机", terminal.Uid);
        await PrintTestKit.SeedJobAsync(host, printer.Uid, executorTerminalId: terminal.Uid, status: PrintJobStatuses.Pending);

        // 无会话 → 401 AUTH_REQUIRED（读端点也要有效管理端会话）
        using (var anon = host.CreateAnonymousClient())
        {
            using var response = await anon.GetAsync("/api/Admin/Print/Printers");
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("AUTH_REQUIRED", error.ErrorCode);
        }

        var list = await host.GetAsync<PrintListResponse<PrintPrinterDto>>("/api/Admin/Print/Printers");
        Assert.Equal("OK", list.ErrorCode);
        var item = Assert.Single(list.Items);
        Assert.Equal(printer.Uid, item.Uid);
        Assert.Equal(1, item.PendingCount);
        Assert.Equal("GB18030", item.Encoding);
        Assert.Equal("Usb", item.ConnectionType);
        Assert.False(item.IsOnline);   // 执行终端未连接 SignalR → 离线
        Assert.True(list.Total >= 1);
    }

    [Fact]
    public async Task A2_printer_validation_table_rejects_each_bad_field()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminal = await PrintTestKit.SeedTerminalAsync(host, enablePrint: true);
        var station = await PrintTestKit.FirstStationAsync(host);

        async Task AssertInvalid(PrintPrinterRequest request, string expectedReason)
        {
            var (status, body) = await host.PostAsync("/api/Admin/Print/Printers", request);
            PrintTestKit.AssertError(status, body, HttpStatusCode.BadRequest, "VALIDATION_FAILED", expectedReason);
        }

        await AssertInvalid(new PrintPrinterRequest { PrinterName = "", ConnectionType = "Network", PrinterHost = "127.0.0.1" }, "PrinterNameRequired");
        await AssertInvalid(new PrintPrinterRequest { PrinterName = new string('长', 201), ConnectionType = "Network", PrinterHost = "127.0.0.1" }, "PrinterNameRequired");
        await AssertInvalid(new PrintPrinterRequest { PrinterName = "P", ConnectionType = "Wifi", PrinterHost = "127.0.0.1" }, "ConnectionTypeInvalid");
        await AssertInvalid(new PrintPrinterRequest { PrinterName = "P", ConnectionType = "Network", PrinterHost = "" }, "PrinterHostRequired");
        await AssertInvalid(new PrintPrinterRequest { PrinterName = "P", ConnectionType = "Network", PrinterHost = "bad host!" }, "PrinterHostInvalid");
        await AssertInvalid(new PrintPrinterRequest { PrinterName = "P", ConnectionType = "Network", PrinterHost = "127.0.0.1", ExecutorTerminalId = terminal.Uid }, "ExecutorTerminalMustBeNull");
        await AssertInvalid(new PrintPrinterRequest { PrinterName = "P", ConnectionType = "Usb" }, "ExecutorTerminalRequired");
        await AssertInvalid(new PrintPrinterRequest { PrinterName = "P", ConnectionType = "Bluetooth", ExecutorTerminalId = Guid.NewGuid() }, "TerminalNotFound:");
        await AssertInvalid(new PrintPrinterRequest { PrinterName = "P", ConnectionType = "Network", PrinterHost = "127.0.0.1", PrinterPort = 70000 }, "PrinterPortInvalid");
        await AssertInvalid(new PrintPrinterRequest { PrinterName = "P", ConnectionType = "Network", PrinterHost = "127.0.0.1", PaperWidth = "Mm100" }, "PaperWidthInvalid");
        await AssertInvalid(new PrintPrinterRequest { PrinterName = "P", ConnectionType = "Network", PrinterHost = "127.0.0.1", RenderMode = "Bitmap" }, "RenderModeInvalid");
        await AssertInvalid(new PrintPrinterRequest { PrinterName = "P", ConnectionType = "Network", PrinterHost = "127.0.0.1", Encoding = "UTF-8" }, "EncodingNotSupported");
        await AssertInvalid(new PrintPrinterRequest { PrinterName = "P", ConnectionType = "Network", PrinterHost = "127.0.0.1", OwnerStationId = Guid.NewGuid() }, "StationNotFound:");
        await AssertInvalid(new PrintPrinterRequest { PrinterName = "P", ConnectionType = "Network", PrinterHost = "127.0.0.1", FallbackPrinterId = Guid.NewGuid() }, "PrinterNotFound:");

        // 正向：缺省端口 9100 / 编码恒 GB18030 / 档口存在
        var (okStatus, okBody) = await host.PostAsync("/api/Admin/Print/Printers", new PrintPrinterRequest
        {
            PrinterName = "热菜打印机",
            Model = "XP-Q200",
            ConnectionType = "Network",
            PrinterHost = "192.168.1.50",
            OwnerStationId = station.Uid,
            PaperWidth = "Mm80",
        });
        Assert.Equal(HttpStatusCode.OK, okStatus);
        var created = KdsApiTestHost.Parse<AdminWriteResponse<PrintPrinterDto>>(okBody).Item;
        Assert.Equal(9100, created.PrinterPort);
        Assert.Equal("GB18030", created.Encoding);
        Assert.Equal("Image", created.RenderMode);
        Assert.Equal("Mm80", created.PaperWidth);
        Assert.True(created.IsEnabled);
        Assert.False(created.IsOnline);

        // 备打：自身 → FallbackPrinterInvalid；成环 A→B→A → FallbackCycle
        var (selfStatus, selfBody) = await PrintTestKit.PutAsync(host, $"/api/Admin/Print/Printers/{created.Uid}", new PrintPrinterRequest
        {
            PrinterName = "热菜打印机",
            ConnectionType = "Network",
            PrinterHost = "192.168.1.50",
            FallbackPrinterId = created.Uid,
        });
        PrintTestKit.AssertError(selfStatus, selfBody, HttpStatusCode.BadRequest, "VALIDATION_FAILED", "FallbackPrinterInvalid");

        var printerB = await PrintTestKit.CreateNetworkPrinterAsync(host, "备打打印机", "192.168.1.51");
        var (linkStatus, _) = await PrintTestKit.PutAsync(host, $"/api/Admin/Print/Printers/{created.Uid}", new PrintPrinterRequest
        {
            PrinterName = "热菜打印机",
            ConnectionType = "Network",
            PrinterHost = "192.168.1.50",
            FallbackPrinterId = printerB.Uid,
        });
        Assert.Equal(HttpStatusCode.OK, linkStatus);

        var (cycleStatus, cycleBody) = await PrintTestKit.PutAsync(host, $"/api/Admin/Print/Printers/{printerB.Uid}", new PrintPrinterRequest
        {
            PrinterName = "备打打印机",
            ConnectionType = "Network",
            PrinterHost = "192.168.1.51",
            FallbackPrinterId = created.Uid,
        });
        PrintTestKit.AssertError(cycleStatus, cycleBody, HttpStatusCode.BadRequest, "VALIDATION_FAILED", "FallbackCycle");

        // 备打跨连接类型（D15，本地打印卡1）：网络机挂 USB 机 / USB 机挂网络机 → FallbackConnectionTypeMismatch；同类型 OK
        var usbPrinter = await PrintTestKit.CreateUsbPrinterAsync(host, "本地机", terminal.Uid);
        var usbPrinter2 = await PrintTestKit.CreateUsbPrinterAsync(host, "本地机2", terminal.Uid);

        var (netToUsbStatus, netToUsbBody) = await PrintTestKit.PutAsync(host, $"/api/Admin/Print/Printers/{created.Uid}", new PrintPrinterRequest
        {
            PrinterName = "热菜打印机",
            ConnectionType = "Network",
            PrinterHost = "192.168.1.50",
            FallbackPrinterId = usbPrinter.Uid,
        });
        PrintTestKit.AssertError(netToUsbStatus, netToUsbBody, HttpStatusCode.BadRequest, "VALIDATION_FAILED", "FallbackConnectionTypeMismatch");

        var (usbToNetStatus, usbToNetBody) = await PrintTestKit.PutAsync(host, $"/api/Admin/Print/Printers/{usbPrinter.Uid}", new PrintPrinterRequest
        {
            PrinterName = "本地机",
            ConnectionType = "Usb",
            ExecutorTerminalId = terminal.Uid,
            FallbackPrinterId = created.Uid,
        });
        PrintTestKit.AssertError(usbToNetStatus, usbToNetBody, HttpStatusCode.BadRequest, "VALIDATION_FAILED", "FallbackConnectionTypeMismatch");

        var (usbToUsbStatus, _) = await PrintTestKit.PutAsync(host, $"/api/Admin/Print/Printers/{usbPrinter.Uid}", new PrintPrinterRequest
        {
            PrinterName = "本地机",
            ConnectionType = "Usb",
            ExecutorTerminalId = terminal.Uid,
            FallbackPrinterId = usbPrinter2.Uid,
        });
        Assert.Equal(HttpStatusCode.OK, usbToUsbStatus);
    }

    [Fact]
    public async Task A2_delete_printer_blocks_when_referenced_or_has_active_jobs_then_soft_deletes()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var station = await PrintTestKit.FirstStationAsync(host);
        var template = await PrintTestKit.DefaultTemplateAsync(host, "ItemSlip");
        var terminal = await PrintTestKit.SeedTerminalAsync(host, enablePrint: true);

        var printer = await PrintTestKit.CreateNetworkPrinterAsync(host, "主打印机", "192.168.1.60");
        var fallback = await PrintTestKit.CreateNetworkPrinterAsync(host, "备打", "192.168.1.61", fallbackPrinterId: printer.Uid);
        var localPrinter = await PrintTestKit.CreateUsbPrinterAsync(host, "本地机", terminal.Uid);

        // ① 被启用规则引用 → 409 PRINT_CONFIG_IN_USE PrinterInUse:{ruleUid}
        var (ruleStatus, ruleBody) = await host.PostAsync("/api/Admin/Print/Rules", new PrintRuleRequest
        {
            StationId = station.Uid,
            Stage = "Prep",
            Trigger = "OnStageComplete",
            TemplateId = template.Uid,
            PrinterId = printer.Uid,
            IsEnabled = true,
        });
        Assert.Equal(HttpStatusCode.OK, ruleStatus);
        var rule = KdsApiTestHost.Parse<AdminWriteResponse<PrintRuleDto>>(ruleBody).Item;

        var (status, body) = await PrintTestKit.DeleteAsync(host, $"/api/Admin/Print/Printers/{printer.Uid}");
        PrintTestKit.AssertError(status, body, HttpStatusCode.Conflict, "PRINT_CONFIG_IN_USE", $"PrinterInUse:{rule.Uid}");

        // ② 停用规则后仍有另一台打印机把它当备打 → PrinterIsFallbackOf
        await PrintTestKit.DeleteAsync(host, $"/api/Admin/Print/Rules/{rule.Uid}");
        (status, body) = await PrintTestKit.DeleteAsync(host, $"/api/Admin/Print/Printers/{printer.Uid}");
        PrintTestKit.AssertError(status, body, HttpStatusCode.Conflict, "PRINT_CONFIG_IN_USE", $"PrinterIsFallbackOf:{fallback.Uid}");

        // ③ 解除备打后存在 Pending 任务 → PrinterHasActiveJobs
        await PrintTestKit.PutAsync(host, $"/api/Admin/Print/Printers/{fallback.Uid}", new PrintPrinterRequest
        {
            PrinterName = "备打",
            ConnectionType = "Network",
            PrinterHost = "192.168.1.61",
        });
        await PrintTestKit.SeedJobAsync(host, printer.Uid, executorTerminalId: null, status: PrintJobStatuses.Pending);
        (status, body) = await PrintTestKit.DeleteAsync(host, $"/api/Admin/Print/Printers/{printer.Uid}");
        PrintTestKit.AssertError(status, body, HttpStatusCode.Conflict, "PRINT_CONFIG_IN_USE", "PrinterHasActiveJobs");

        // ④ 无引用无在途 → 软删（IsDeleted=1, IsEnabled=0），历史记录保留
        (status, body) = await PrintTestKit.DeleteAsync(host, $"/api/Admin/Print/Printers/{localPrinter.Uid}");
        Assert.Equal(HttpStatusCode.OK, status);
        var deleted = KdsApiTestHost.Parse<AdminWriteResponse<PrintPrinterDto>>(body).Item;
        Assert.False(deleted.IsEnabled);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.PrinterConfigs.AsNoTracking().SingleAsync(p => p.Uid == localPrinter.Uid);
            Assert.True(row.IsDeleted);
            Assert.False(row.IsEnabled);
            Assert.Equal(1, await db.PrintJobs.CountAsync(j => j.PrinterId == printer.Uid));
        }

        // 已删打印机不在 A1 列表里
        var list = await host.GetAsync<PrintListResponse<PrintPrinterDto>>("/api/Admin/Print/Printers");
        Assert.DoesNotContain(list.Items, p => p.Uid == localPrinter.Uid);
    }

    // ───────────────────────── A3 测试页 ─────────────────────────

    [Fact]
    public async Task A3_test_probe_unreachable_returns_409_and_reachable_creates_test_job_at_master_direct()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var closedPort = PrintTestKit.GetClosedPort();
        var unreachable = await PrintTestKit.CreateNetworkPrinterAsync(host, "不可达打印机", "127.0.0.1", closedPort);

        // ① TCP 不通 → 409 PRINTER_UNREACHABLE，不建任务
        var (status, body) = await host.PostAsync($"/api/Admin/Print/Printers/{unreachable.Uid}/Test", new { });
        PrintTestKit.AssertError(status, body, HttpStatusCode.Conflict, "PRINTER_UNREACHABLE");

        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(0, await db.PrintJobs.CountAsync(j => j.PrinterId == unreachable.Uid));
        }

        // ② TCP 通 → 200 + 测试任务（Trigger=Test, Priority=10, Network → MasterDirect）；RenderMode 按 §7.2 裁决
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var reachable = await PrintTestKit.CreateNetworkPrinterAsync(host, "可达打印机", "127.0.0.1", port, renderMode: "EscPos");

            (status, body) = await host.PostAsync($"/api/Admin/Print/Printers/{reachable.Uid}/Test", new { });
            Assert.Equal(HttpStatusCode.OK, status);
            var testResponse = KdsApiTestHost.Parse<PrintPrinterTestResponse>(body);
            Assert.Equal("OK", testResponse.ErrorCode);
            Assert.True(testResponse.Reachable);
            Assert.NotEqual(Guid.Empty, testResponse.PrintJobId);
            // 默认模板字体绑定 {} → SimHei（非 Builtin）→ EscPos 打印机一律降级 Image / ForcedByFont
            Assert.Equal("Image", testResponse.RenderMode);
            Assert.Equal("ForcedByFont", testResponse.RenderModeSource);
            Assert.NotNull(testResponse.Warnings);

            await using (var db = host.CreateDbContext())
            {
                var job = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Uid == testResponse.PrintJobId);
                Assert.Equal("Test", job.Trigger);
                Assert.Equal(10, job.Priority);
                Assert.Equal(PrintJobStatuses.Pending, job.Status);
                Assert.Null(job.ExecutorTerminalId);
                Assert.Equal(1, job.PrintIndex);
                Assert.StartsWith($"TEST:{reachable.Uid:N}:", job.IdempotencyKey);
                Assert.Contains("print.test.sample", job.ContentSnapshot, StringComparison.Ordinal);
            }

            // 探测成功后 A1 IsOnline = true
            var list = await host.GetAsync<PrintListResponse<PrintPrinterDto>>("/api/Admin/Print/Printers");
            Assert.True(list.Items.Single(p => p.Uid == reachable.Uid).IsOnline);
            Assert.False(list.Items.Single(p => p.Uid == unreachable.Uid).IsOnline);
        }
        finally
        {
            listener.Stop();
        }

        // ③ Usb/Bluetooth → 测试任务进该终端队列（ExecutorTerminalId = 终端）
        var terminal = await PrintTestKit.SeedTerminalAsync(host, enablePrint: true);
        var usb = await PrintTestKit.CreateUsbPrinterAsync(host, "本地机", terminal.Uid);
        (status, body) = await host.PostAsync($"/api/Admin/Print/Printers/{usb.Uid}/Test", new { });
        Assert.Equal(HttpStatusCode.OK, status);
        var usbResponse = KdsApiTestHost.Parse<PrintPrinterTestResponse>(body);
        await using (var db = host.CreateDbContext())
        {
            var job = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Uid == usbResponse.PrintJobId);
            Assert.Equal(terminal.Uid, job.ExecutorTerminalId);
            Assert.Equal("Test", job.Trigger);
        }

        // ④ 不存在 / 停用 → 400 VALIDATION_FAILED
        (status, body) = await host.PostAsync($"/api/Admin/Print/Printers/{Guid.NewGuid()}/Test", new { });
        PrintTestKit.AssertError(status, body, HttpStatusCode.BadRequest, "VALIDATION_FAILED", "PrinterNotFound:");

        await using (var db = host.CreateDbContext())
        {
            var row = await db.PrinterConfigs.SingleAsync(p => p.Uid == usb.Uid);
            row.IsEnabled = false;
            await db.SaveChangesAsync();
        }

        (status, body) = await host.PostAsync($"/api/Admin/Print/Printers/{usb.Uid}/Test", new { });
        PrintTestKit.AssertError(status, body, HttpStatusCode.BadRequest, "VALIDATION_FAILED", "PrinterDisabled");
    }

    // ───────────────────────── A4 清空队列 ─────────────────────────

    [Fact]
    public async Task A4_clear_queue_writes_queue_cleared_at_without_deleting_and_rejects_future()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var printer = await PrintTestKit.CreateNetworkPrinterAsync(host, "网络打印机", "192.168.1.70");
        var now = PrintTestKit.Now();
        var old1 = await PrintTestKit.SeedJobAsync(host, printer.Uid, createdAt: now.AddMinutes(-10));
        var old2 = await PrintTestKit.SeedJobAsync(host, printer.Uid, createdAt: now.AddMinutes(-5));
        var future = await PrintTestKit.SeedJobAsync(host, printer.Uid, createdAt: now.AddMinutes(10));

        // ① body 空 {} → Before = 服务器 now（秒级），AffectedPendingCount = CreatedAt < now 的 2 条
        var (status, body) = await host.PostAsync($"/api/Admin/Print/Printers/{printer.Uid}/ClearQueue", new { });
        Assert.Equal(HttpStatusCode.OK, status);
        var cleared = KdsApiTestHost.Parse<AdminWriteResponse<PrintClearQueueDto>>(body).Item;
        Assert.Equal(printer.Uid, cleared.PrinterUid);
        Assert.Equal(2, cleared.AffectedPendingCount);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.PrinterConfigs.AsNoTracking().SingleAsync(p => p.Uid == printer.Uid);
            Assert.NotNull(row.QueueClearedAt);
            // 不删任务（Cancelled 在下次 claim 时惰性生效）
            Assert.Equal(3, await db.PrintJobs.CountAsync(j => j.PrinterId == printer.Uid));
            Assert.All(
                await db.PrintJobs.AsNoTracking().Where(j => j.PrinterId == printer.Uid).ToListAsync(),
                j => Assert.Equal(PrintJobStatuses.Pending, j.Status));
            Assert.True(old1.CreatedAt < row.QueueClearedAt);
            Assert.True(old2.CreatedAt < row.QueueClearedAt);
            Assert.True(future.CreatedAt > row.QueueClearedAt);
        }

        // ② Before 晚于 now → 400 VALIDATION_FAILED BeforeInFuture
        (status, body) = await host.PostAsync(
            $"/api/Admin/Print/Printers/{printer.Uid}/ClearQueue",
            new PrintClearQueueRequest { Before = DateTimeOffset.Now.AddHours(1) });
        PrintTestKit.AssertError(status, body, HttpStatusCode.BadRequest, "VALIDATION_FAILED", "BeforeInFuture");

        // ③ 显式 Before（过去）→ AffectedPendingCount 只算 CreatedAt < Before 的
        (status, body) = await host.PostAsync(
            $"/api/Admin/Print/Printers/{printer.Uid}/ClearQueue",
            new PrintClearQueueRequest { Before = now.AddMinutes(-7) });
        Assert.Equal(HttpStatusCode.OK, status);
        var earlier = KdsApiTestHost.Parse<AdminWriteResponse<PrintClearQueueDto>>(body).Item;
        Assert.Equal(1, earlier.AffectedPendingCount);

        // ④ 打印机不存在 → 400 PrinterNotFound
        (status, body) = await host.PostAsync($"/api/Admin/Print/Printers/{Guid.NewGuid()}/ClearQueue", new { });
        PrintTestKit.AssertError(status, body, HttpStatusCode.BadRequest, "VALIDATION_FAILED", "PrinterNotFound:");
    }

    // ───────────────────────── A5 规则 ─────────────────────────

    [Fact]
    public async Task A5_rules_crud_validates_values_unique_key_and_soft_deleted_collision()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var station = await PrintTestKit.FirstStationAsync(host);
        var template = await PrintTestKit.DefaultTemplateAsync(host, "ItemSlip");
        var orderTemplate = await PrintTestKit.DefaultTemplateAsync(host, "OrderSummary");
        var printer = await PrintTestKit.CreateNetworkPrinterAsync(host, "打印机", "192.168.1.80");

        // 正向创建
        var (status, body) = await host.PostAsync("/api/Admin/Print/Rules", new PrintRuleRequest
        {
            StationId = station.Uid,
            Stage = "Prep",
            Trigger = "OnStageComplete",
            TemplateId = template.Uid,
            PrinterId = printer.Uid,
        });
        Assert.Equal(HttpStatusCode.OK, status);
        var rule = KdsApiTestHost.Parse<AdminWriteResponse<PrintRuleDto>>(body).Item;
        Assert.Equal("Prep", rule.Stage);
        Assert.Equal("OnStageComplete", rule.Trigger);
        Assert.False(string.IsNullOrEmpty(rule.StationName));
        Assert.Equal(template.TemplateName, rule.TemplateName);
        Assert.Equal("打印机", rule.PrinterName);
        Assert.Equal(1, rule.Copies);

        // 唯一键冲突 → 400 RuleAlreadyExists
        (status, body) = await host.PostAsync("/api/Admin/Print/Rules", new PrintRuleRequest
        {
            StationId = station.Uid,
            Stage = "Prep",
            Trigger = "OnOrderDone",
            TemplateId = orderTemplate.Uid,
            PrinterId = printer.Uid,
        });
        PrintTestKit.AssertError(status, body, HttpStatusCode.BadRequest, "VALIDATION_FAILED", "RuleAlreadyExists");

        // Stage 值域 / 模式错配 / 非法触发点 / Copies / Trigger=None 非空
        (status, body) = await host.PostAsync("/api/Admin/Print/Rules", new PrintRuleRequest
        {
            StationId = station.Uid, Stage = "Bogus", Trigger = "OnStageComplete", TemplateId = template.Uid, PrinterId = printer.Uid,
        });
        PrintTestKit.AssertError(status, body, HttpStatusCode.BadRequest, "VALIDATION_FAILED", "StageInvalid:Bogus");

        (status, body) = await host.PostAsync("/api/Admin/Print/Rules", new PrintRuleRequest
        {
            StationId = station.Uid, Stage = "*", Trigger = "OnStageComplete", TemplateId = template.Uid, PrinterId = printer.Uid,
        });
        PrintTestKit.AssertError(status, body, HttpStatusCode.BadRequest, "VALIDATION_FAILED", "StageModeMismatch");

        (status, body) = await host.PostAsync("/api/Admin/Print/Rules", new PrintRuleRequest
        {
            StationId = station.Uid, Stage = "Cook", Trigger = "Whatever", TemplateId = template.Uid, PrinterId = printer.Uid,
        });
        PrintTestKit.AssertError(status, body, HttpStatusCode.BadRequest, "VALIDATION_FAILED", "TriggerInvalid");

        (status, body) = await host.PostAsync("/api/Admin/Print/Rules", new PrintRuleRequest
        {
            StationId = station.Uid, Stage = "Cook", Trigger = "OnStageComplete", TemplateId = template.Uid, PrinterId = printer.Uid, Copies = 2,
        });
        PrintTestKit.AssertError(status, body, HttpStatusCode.BadRequest, "VALIDATION_FAILED", "CopiesNotSupported");

        (status, body) = await host.PostAsync("/api/Admin/Print/Rules", new PrintRuleRequest
        {
            StationId = station.Uid, Stage = "Cook", Trigger = "None", TemplateId = template.Uid,
        });
        PrintTestKit.AssertError(status, body, HttpStatusCode.BadRequest, "VALIDATION_FAILED", "TriggerNoneMustBeEmpty");

        // Trigger=None 且模板/打印机为空 → 允许（静默不出单，B21）
        (status, body) = await host.PostAsync("/api/Admin/Print/Rules", new PrintRuleRequest
        {
            StationId = station.Uid, Stage = "Cook", Trigger = "None",
        });
        Assert.Equal(HttpStatusCode.OK, status);
        var noneRule = KdsApiTestHost.Parse<AdminWriteResponse<PrintRuleDto>>(body).Item;
        Assert.Null(noneRule.TemplateId);
        Assert.Null(noneRule.PrinterId);

        // Trigger != None 且启用：模板/打印机必填且存在
        (status, body) = await host.PostAsync("/api/Admin/Print/Rules", new PrintRuleRequest
        {
            StationId = station.Uid, Stage = "Expo", Trigger = "OnOrderDone", PrinterId = printer.Uid,
        });
        PrintTestKit.AssertError(status, body, HttpStatusCode.BadRequest, "VALIDATION_FAILED", "TemplateRequired");

        (status, body) = await host.PostAsync("/api/Admin/Print/Rules", new PrintRuleRequest
        {
            StationId = station.Uid, Stage = "Expo", Trigger = "OnOrderDone", TemplateId = Guid.NewGuid(), PrinterId = printer.Uid,
        });
        PrintTestKit.AssertError(status, body, HttpStatusCode.BadRequest, "VALIDATION_FAILED", "TemplateNotFound:");

        (status, body) = await host.PostAsync("/api/Admin/Print/Rules", new PrintRuleRequest
        {
            StationId = station.Uid, Stage = "Expo", Trigger = "OnOrderDone", TemplateId = orderTemplate.Uid,
        });
        PrintTestKit.AssertError(status, body, HttpStatusCode.BadRequest, "VALIDATION_FAILED", "PrinterRequired");

        (status, body) = await host.PostAsync("/api/Admin/Print/Rules", new PrintRuleRequest
        {
            StationId = station.Uid, Stage = "Expo", Trigger = "OnOrderDone", TemplateId = orderTemplate.Uid, PrinterId = Guid.NewGuid(),
        });
        PrintTestKit.AssertError(status, body, HttpStatusCode.BadRequest, "VALIDATION_FAILED", "PrinterNotFound:");

        // 更新：改触发点 + 改阶段
        (status, body) = await PrintTestKit.PutAsync(host, $"/api/Admin/Print/Rules/{rule.Uid}", new PrintRuleRequest
        {
            StationId = station.Uid, Stage = "Prep", Trigger = "OnRemind", TemplateId = template.Uid, PrinterId = printer.Uid,
        });
        Assert.Equal(HttpStatusCode.OK, status);
        var updated = KdsApiTestHost.Parse<AdminWriteResponse<PrintRuleDto>>(body).Item;
        Assert.Equal("OnRemind", updated.Trigger);

        // 软删 → 列表不含；重建同 (StationId, Stage) 撞软删行 → RuleAlreadyExistsSoftDeleted:{uid}（B25）
        (status, body) = await PrintTestKit.DeleteAsync(host, $"/api/Admin/Print/Rules/{rule.Uid}");
        Assert.Equal(HttpStatusCode.OK, status);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.PrintRules.AsNoTracking().SingleAsync(r => r.Uid == rule.Uid);
            Assert.True(row.IsDeleted);
            Assert.False(row.IsEnabled);
        }

        (status, body) = await host.PostAsync("/api/Admin/Print/Rules", new PrintRuleRequest
        {
            StationId = station.Uid, Stage = "Prep", Trigger = "OnStageComplete", TemplateId = template.Uid, PrinterId = printer.Uid,
        });
        PrintTestKit.AssertError(status, body, HttpStatusCode.BadRequest, "VALIDATION_FAILED", $"RuleAlreadyExistsSoftDeleted:{rule.Uid}");

        // 列表（只列未删除）
        var list = await host.GetAsync<PrintListResponse<PrintRuleDto>>("/api/Admin/Print/Rules");
        Assert.Equal("OK", list.ErrorCode);
        Assert.DoesNotContain(list.Items, r => r.Uid == rule.Uid);
        Assert.Contains(list.Items, r => r.Uid == noneRule.Uid);
    }

    // ───────────────────────── A6 模板 ─────────────────────────

    [Fact]
    public async Task A6_templates_validate_save_increment_version_and_enforce_default_exclusivity()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var defaultSlip = await PrintTestKit.DefaultTemplateAsync(host, "ItemSlip");
        var defaultOrder = await PrintTestKit.DefaultTemplateAsync(host, "OrderSummary");

        // 列表（轻量）+ 详情
        var list = await host.GetAsync<PrintListResponse<PrintTemplateListItemDto>>("/api/Admin/Print/Templates");
        Assert.Equal("OK", list.ErrorCode);
        Assert.True(list.Total >= 3);
        Assert.Contains(list.Items, t => t.Uid == defaultSlip.Uid && t.IsDefault && t.TemplateKind == "ItemSlip");

        var detail = await host.GetAsync<PrintTemplateDetailDto>($"/api/Admin/Print/Templates/{defaultSlip.Uid}");
        Assert.Equal(JsonValueKind.Object, detail.BodyJson.ValueKind);
        Assert.Contains("Qty", detail.Variables);
        Assert.NotNull(detail.Warnings);

        // 正向：复制种子树建新模板（字体绑定 zh-CN→SimHei 合法）
        var (status, body) = await host.PostAsync("/api/Admin/Print/Templates", new PrintTemplateRequest
        {
            TemplateName = "划菜单副本",
            TemplateKind = "ItemSlip",
            TasteLayout = "OwnLine",
            BodyJson = ParseJson(defaultSlip.BodyJson),
            FontBindingsJson = ParseJson("{\"zh-CN\":\"SimHei\"}"),
            IsDefault = false,
        });
        Assert.Equal(HttpStatusCode.OK, status);
        var created = KdsApiTestHost.Parse<PrintTemplateWriteResponse>(body);
        Assert.Equal("OK", created.ErrorCode);
        Assert.Equal(1, created.Item.Version);
        Assert.Equal("划菜单副本", created.Item.TemplateName);
        Assert.Contains("Qty", created.Item.Variables);
        Assert.Empty(created.Warnings);

        // PUT → Version + 1
        (status, body) = await PrintTestKit.PutAsync(host, $"/api/Admin/Print/Templates/{created.Item.Uid}", new PrintTemplateRequest
        {
            TemplateName = "划菜单副本v2",
            TemplateKind = "ItemSlip",
            TasteLayout = "OwnLine",
            BodyJson = ParseJson(defaultSlip.BodyJson),
            FontBindingsJson = ParseJson("{\"zh-CN\":\"SimHei\"}"),
            IsDefault = false,
        });
        Assert.Equal(HttpStatusCode.OK, status);
        var updated = KdsApiTestHost.Parse<PrintTemplateWriteResponse>(body);
        Assert.Equal(2, updated.Item.Version);
        Assert.Equal("划菜单副本v2", updated.Item.TemplateName);

        // ── 负向校验（§4.4） ────────────────────────────────────────────
        async Task AssertTemplateInvalid(PrintTemplateRequest request, string expectedReason)
        {
            var (s, b) = await host.PostAsync("/api/Admin/Print/Templates", request);
            var error = PrintTestKit.AssertError(s, b, HttpStatusCode.BadRequest, "VALIDATION_FAILED", expectedReason);
            Assert.NotNull(error.Reason);
        }

        // 1) 未知变量
        await AssertTemplateInvalid(new PrintTemplateRequest
        {
            TemplateName = "坏模板",
            TemplateKind = "ItemSlip",
            TasteLayout = "OwnLine",
            BodyJson = ParseJson("""{ "SchemaVersion": 1, "Root": { "Type": "Column", "Children": [ { "Type": "Var", "Props": { "Name": "NoSuchVar" } } ] } }"""),
        }, "TemplateVariableUnknown:NoSuchVar");

        // 2) 未知语言包 key
        await AssertTemplateInvalid(new PrintTemplateRequest
        {
            TemplateName = "坏模板",
            TemplateKind = "ItemSlip",
            TasteLayout = "OwnLine",
            BodyJson = ParseJson("""{ "SchemaVersion": 1, "Root": { "Type": "Column", "Children": [ { "Type": "Text", "Props": { "Key": "print.nope" } } ] } }"""),
        }, "TemplateKeyUnknown:print.nope");

        // 3) V1 不支持节点（Barcode）
        await AssertTemplateInvalid(new PrintTemplateRequest
        {
            TemplateName = "坏模板",
            TemplateKind = "ItemSlip",
            TasteLayout = "OwnLine",
            BodyJson = ParseJson("""{ "SchemaVersion": 1, "Root": { "Type": "Column", "Children": [ { "Type": "Barcode", "Props": {} } ] } }"""),
        }, "TemplateNodeUnsupported:Barcode");

        // 4) 列不在该 TemplateKind 允许列集内（OrderSummary 只允许 Dish/Unit/Qty）
        await AssertTemplateInvalid(new PrintTemplateRequest
        {
            TemplateName = "坏模板",
            TemplateKind = "OrderSummary",
            TasteLayout = "OwnLine",
            BodyJson = ParseJson("""{ "SchemaVersion": 1, "Root": { "Type": "Column", "Children": [ { "Type": "TableHeader", "Props": { "Columns": ["Dish", "Taste"] } } ] } }"""),
        }, "TemplateColumnNotAllowed:Taste");

        // 5) 字体语言校验反例：zh-TW 禁绑 SC 字体（§11.6 硬约束）
        await AssertTemplateInvalid(new PrintTemplateRequest
        {
            TemplateName = "坏模板",
            TemplateKind = "ItemSlip",
            TasteLayout = "OwnLine",
            BodyJson = ParseJson(defaultSlip.BodyJson),
            FontBindingsJson = ParseJson("{\"zh-TW\":\"SimHei\"}"),
        }, "FontLangUnsupported:SimHei:zh-TW");

        // 6) 未知字体
        await AssertTemplateInvalid(new PrintTemplateRequest
        {
            TemplateName = "坏模板",
            TemplateKind = "ItemSlip",
            TasteLayout = "OwnLine",
            BodyJson = ParseJson(defaultSlip.BodyJson),
            FontBindingsJson = ParseJson("{\"zh-CN\":\"NoSuchFont\"}"),
        }, "FontUnknown:NoSuchFont");

        // 7) 模板语言无关（设计 D5）：保存模板不再校验/接受 PrimaryLang/SecondaryLang，语言校验在规则保存（A5/B23）
        // ── 字体语言校验正例：zh-TW 绑 NotoSansTC 通过 ──────────────────
        (status, body) = await host.PostAsync("/api/Admin/Print/Templates", new PrintTemplateRequest
        {
            TemplateName = "繁体模板",
            TemplateKind = "ItemSlip",
            TasteLayout = "OwnLine",
            BodyJson = ParseJson(defaultSlip.BodyJson),
            FontBindingsJson = ParseJson("{\"zh-TW\":\"NotoSansTC\"}"),
            IsDefault = false,
        });
        Assert.Equal(HttpStatusCode.OK, status);

        // ── 默认位互斥（§4.4-8）：新 OrderSummary 设为默认 → 旧默认被清 ──
        (status, body) = await host.PostAsync("/api/Admin/Print/Templates", new PrintTemplateRequest
        {
            TemplateName = "整桌汇总单新默认",
            TemplateKind = "OrderSummary",
            TasteLayout = "OwnLine",
            BodyJson = ParseJson(defaultOrder.BodyJson),
            FontBindingsJson = ParseJson("{}"),
            IsDefault = true,
        });
        Assert.Equal(HttpStatusCode.OK, status);
        var newDefault = KdsApiTestHost.Parse<PrintTemplateWriteResponse>(body).Item;
        Assert.True(newDefault.IsDefault);

        await using (var db = host.CreateDbContext())
        {
            var oldDefault = await db.PrintTemplates.AsNoTracking().SingleAsync(t => t.Uid == defaultOrder.Uid);
            Assert.False(oldDefault.IsDefault);
            var defaults = await db.PrintTemplates.AsNoTracking()
                .Where(t => t.TemplateKind == "OrderSummary" && t.IsDefault && !t.IsDeleted)
                .ToListAsync();
            Assert.Single(defaults);
            Assert.Equal(newDefault.Uid, defaults[0].Uid);
        }

        // ── DELETE 被启用规则引用 → 409 PRINT_CONFIG_IN_USE TemplateInUse:{ruleUid} ──
        var station = await PrintTestKit.FirstStationAsync(host);
        var printer = await PrintTestKit.CreateNetworkPrinterAsync(host, "打印机", "192.168.1.90");
        var (ruleStatus, ruleBody) = await host.PostAsync("/api/Admin/Print/Rules", new PrintRuleRequest
        {
            StationId = station.Uid,
            Stage = "Prep",
            Trigger = "OnStageComplete",
            TemplateId = created.Item.Uid,
            PrinterId = printer.Uid,
        });
        Assert.Equal(HttpStatusCode.OK, ruleStatus);
        var rule = KdsApiTestHost.Parse<AdminWriteResponse<PrintRuleDto>>(ruleBody).Item;

        (status, body) = await PrintTestKit.DeleteAsync(host, $"/api/Admin/Print/Templates/{created.Item.Uid}");
        PrintTestKit.AssertError(status, body, HttpStatusCode.Conflict, "PRINT_CONFIG_IN_USE", $"TemplateInUse:{rule.Uid}");

        // 未被引用 → 软删
        (status, body) = await PrintTestKit.DeleteAsync(host, $"/api/Admin/Print/Templates/{newDefault.Uid}");
        Assert.Equal(HttpStatusCode.OK, status);
        await using (var db = host.CreateDbContext())
        {
            Assert.True((await db.PrintTemplates.AsNoTracking().SingleAsync(t => t.Uid == newDefault.Uid)).IsDeleted);
        }

        // 不存在的模板 → 400 TemplateNotFound
        (status, body) = await PrintTestKit.PutAsync(host, $"/api/Admin/Print/Templates/{Guid.NewGuid()}", new PrintTemplateRequest
        {
            TemplateName = "x",
            TemplateKind = "ItemSlip",
            TasteLayout = "OwnLine",
            BodyJson = ParseJson(defaultSlip.BodyJson),
        });
        PrintTestKit.AssertError(status, body, HttpStatusCode.BadRequest, "VALIDATION_FAILED", "TemplateNotFound:");
    }

    // ───────────────────────── A7 字体 ─────────────────────────

    [Fact]
    public async Task A7_fonts_lists_catalog_with_source_availability_and_default_langs()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var fonts = await host.GetAsync<PrintListResponse<PrintFontDto>>("/api/Admin/Print/Fonts");
        Assert.Equal("OK", fonts.ErrorCode);
        Assert.Equal(11, fonts.Items.Count);

        var builtin = fonts.Items.Single(f => f.FontId == "Builtin");
        Assert.Equal("Device", builtin.Source);
        Assert.True(builtin.Available);
        Assert.Null(builtin.ResolvedPath);
        Assert.Empty(builtin.DefaultForLangs);

        var simHei = fonts.Items.Single(f => f.FontId == "SimHei");
        Assert.Equal("zh-CN", Assert.Single(simHei.Langs));
        Assert.Equal("zh-CN", Assert.Single(simHei.DefaultForLangs));
        Assert.False(simHei.IsBundled);
        Assert.False(string.IsNullOrWhiteSpace(simHei.DisplayName));
        Assert.False(string.IsNullOrWhiteSpace(simHei.License));

        var notoSc = fonts.Items.Single(f => f.FontId == "NotoSansSC");
        Assert.True(notoSc.IsBundled);
        Assert.Equal("Bundled", notoSc.Source);
        Assert.True(notoSc.Available);
        Assert.NotNull(notoSc.ResolvedPath);

        var notoTc = fonts.Items.Single(f => f.FontId == "NotoSansTC");
        Assert.Equal("zh-TW", Assert.Single(notoTc.DefaultForLangs));

        var arial = fonts.Items.Single(f => f.FontId == "Arial");
        Assert.Equal("en-US", Assert.Single(arial.DefaultForLangs));

        // 每条都给出 Source ∈ 5 值闭集；Available=false 的条目仍在列表里（灰显依据）
        var allowedSources = new[] { "System", "StoreFonts", "Bundled", "Device", "Missing" };
        Assert.All(fonts.Items, f => Assert.Contains(f.Source, allowedSources));
        Assert.All(fonts.Items.Where(f => !f.Available), f => Assert.Null(f.ResolvedPath));
    }

    private static JsonElement ParseJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
