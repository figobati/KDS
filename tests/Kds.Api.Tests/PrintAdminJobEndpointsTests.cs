namespace Kds.Api.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kds.Api.Contracts;
using Kds.Core.Auth;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Printing.Queue;
using Kds.Printing.Snapshot;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 管理端打印任务端点 A8–A12（设计 §9.6 / §9.7）：预览不写任务、Dapper 记录查询与分页、
/// 详情 + 补打链（一次查询 / 父任务被清容错）、补打（ReRender=false 逐字复制 / ReRender=true 重建 / 权限点）、自检全项。
/// </summary>
public sealed class PrintAdminJobEndpointsTests
{
    // ───────────────────────── A8 预览 ─────────────────────────

    [Fact]
    public async Task A8_preview_returns_deterministic_png_and_does_not_write_print_job()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var defaultSlip = await PrintTestKit.DefaultTemplateAsync(host, "ItemSlip");

        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(0, await db.PrintJobs.CountAsync());
        }

        var (status, body) = await host.PostAsync("/api/Admin/Print/Preview", new PrintPreviewRequest
        {
            TemplateId = defaultSlip.Uid,
            PaperWidth = "Mm58",
            Sample = "Default",
        });
        Assert.Equal(HttpStatusCode.OK, status);
        var preview = KdsApiTestHost.Parse<PrintPreviewResponse>(body);
        Assert.Equal("OK", preview.ErrorCode);
        Assert.Equal(384, preview.WidthDots);
        Assert.True(preview.HeightDots > 0);
        Assert.Equal("Image", preview.RenderMode);
        Assert.NotNull(preview.Warnings);
        var png = Convert.FromBase64String(preview.PngBase64);
        Assert.True(png.Length > 8);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);

        // 同一请求两次字节一致（B24 确定性）
        var (status2, body2) = await host.PostAsync("/api/Admin/Print/Preview", new PrintPreviewRequest
        {
            TemplateId = defaultSlip.Uid,
            PaperWidth = "Mm58",
            Sample = "Default",
        });
        Assert.Equal(HttpStatusCode.OK, status2);
        var preview2 = KdsApiTestHost.Parse<PrintPreviewResponse>(body2);
        Assert.Equal(preview.PngBase64, preview2.PngBase64);

        // 不写 PrintJob（B24）
        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(0, await db.PrintJobs.CountAsync());
        }

        // 双语覆盖：显式绑定 Builtin（不触发 ForcedByFont）后 LangMode=Dual → ForcedByLang
        // （无打印机时按 EscPos 假设跑裁决，暴露降级原因）
        var (dualCreateStatus, dualCreateBody) = await host.PostAsync("/api/Admin/Print/Templates", new PrintTemplateRequest
        {
            TemplateName = "内置字库单语模板",
            TemplateKind = "ItemSlip",
            TasteLayout = "OwnLine",
            BodyJson = ParseJson(defaultSlip.BodyJson),
            FontBindingsJson = ParseJson("{\"*\":\"Builtin\"}"),
            IsDefault = false,
        });
        Assert.Equal(HttpStatusCode.OK, dualCreateStatus);
        var builtinTemplate = KdsApiTestHost.Parse<PrintTemplateWriteResponse>(dualCreateBody).Item;

        (status, body) = await host.PostAsync("/api/Admin/Print/Preview", new PrintPreviewRequest
        {
            TemplateId = builtinTemplate.Uid,
            PaperWidth = "Mm58",
            LangMode = "Dual",
            PrimaryLang = "zh-CN",
            SecondaryLang = "en-US",
        });
        Assert.Equal(HttpStatusCode.OK, status);
        var dual = KdsApiTestHost.Parse<PrintPreviewResponse>(body);
        Assert.Equal("Image", dual.RenderMode);
        Assert.Equal("ForcedByLang", dual.RenderModeSource);
        Assert.NotEmpty(dual.PngBase64);

        // 单语 + Builtin 绑定在无打印机假设下 → EscPos 生效（裁决校验）
        (status, body) = await host.PostAsync("/api/Admin/Print/Preview", new PrintPreviewRequest
        {
            TemplateId = builtinTemplate.Uid,
            PaperWidth = "Mm58",
        });
        Assert.Equal(HttpStatusCode.OK, status);
        var esc = KdsApiTestHost.Parse<PrintPreviewResponse>(body);
        Assert.Equal("EscPos", esc.RenderMode);
        Assert.Equal("Printer", esc.RenderModeSource);
        Assert.NotEmpty(esc.PngBase64);   // 预览恒出位图 PNG

        // 负向
        async Task AssertPreviewInvalid(PrintPreviewRequest request, string expectedReason)
        {
            var (s, b) = await host.PostAsync("/api/Admin/Print/Preview", request);
            PrintTestKit.AssertError(s, b, HttpStatusCode.BadRequest, "VALIDATION_FAILED", expectedReason);
        }

        await AssertPreviewInvalid(new PrintPreviewRequest { TemplateId = Guid.NewGuid() }, "TemplateNotFound:");
        await AssertPreviewInvalid(new PrintPreviewRequest { TemplateKind = "Foo" }, "TemplateKindInvalid:Foo");
        await AssertPreviewInvalid(new PrintPreviewRequest { TemplateId = defaultSlip.Uid, Sample = "Custom" }, "SampleNotSupported:Custom");
        await AssertPreviewInvalid(new PrintPreviewRequest { TemplateId = defaultSlip.Uid, PaperWidth = "Mm99" }, "PaperWidthInvalid");
        await AssertPreviewInvalid(new PrintPreviewRequest { TemplateId = defaultSlip.Uid, LangMode = "Dual" }, "SecondaryLangRequired");
        await AssertPreviewInvalid(new PrintPreviewRequest { TemplateId = defaultSlip.Uid, PrinterId = Guid.NewGuid() }, "PrinterNotFound:");

        // TemplateId 空 + TemplateKind 无默认模板 → TemplateNotFoundForKind
        await using (var db = host.CreateDbContext())
        {
            var table = await db.PrintTemplates.SingleAsync(t => t.TemplateKind == "ItemSummary" && t.IsDefault && !t.IsDeleted);
            table.IsDefault = false;
            await db.SaveChangesAsync();
        }

        await AssertPreviewInvalid(new PrintPreviewRequest { TemplateKind = "ItemSummary" }, "TemplateNotFoundForKind");
    }

    // ───────────────────────── A9 记录列表 ─────────────────────────

    [Fact]
    public async Task A9_jobs_query_filters_paginates_and_orders_by_created_at_desc()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var printer = await PrintTestKit.CreateNetworkPrinterAsync(host, "打印机", "192.168.1.100");
        var terminal = await PrintTestKit.SeedTerminalAsync(host, enablePrint: true);
        var now = PrintTestKit.Now();

        var j1 = await PrintTestKit.SeedJobAsync(host, printer.Uid, executorTerminalId: terminal.Uid, status: PrintJobStatuses.Success,
            trigger: "OnStageComplete", printIndex: 1, createdAt: now.AddSeconds(-180), tableCodeSnapshot: "A01", itemNameSnapshot: "黑胡椒牛肉粒");
        var j2 = await PrintTestKit.SeedJobAsync(host, printer.Uid, status: PrintJobStatuses.Failed,
            trigger: "OnRemind", printIndex: 2, createdAt: now.AddSeconds(-120), tableCodeSnapshot: "B02", itemNameSnapshot: "宫保鸡丁");
        var j3 = await PrintTestKit.SeedJobAsync(host, printer.Uid, status: PrintJobStatuses.Pending,
            trigger: "OnOrderDone", printIndex: 1, createdAt: now.AddSeconds(-60), tableCodeSnapshot: "A01", itemNameSnapshot: "鱼香肉丝");

        var all = await host.GetAsync<PrintJobListResponse>("/api/Admin/Print/Jobs");
        Assert.Equal("OK", all.ErrorCode);
        Assert.Equal(3, all.Total);
        Assert.Equal(1, all.Page);
        Assert.Equal(50, all.PageSize);
        Assert.Equal([j3.Uid, j2.Uid, j1.Uid], all.Items.Select(i => i.Uid).ToArray());

        var byStatus = await host.GetAsync<PrintJobListResponse>("/api/Admin/Print/Jobs?status=Success");
        Assert.Equal(1, byStatus.Total);
        Assert.Equal(j1.Uid, byStatus.Items[0].Uid);
        Assert.Equal("A01", byStatus.Items[0].TableCodeSnapshot);
        Assert.Equal("黑胡椒牛肉粒", byStatus.Items[0].ItemNameSnapshot);

        var byMultiStatus = await host.GetAsync<PrintJobListResponse>("/api/Admin/Print/Jobs?status=Success,Cancelled");
        Assert.Equal(1, byMultiStatus.Total);

        var byTable = await host.GetAsync<PrintJobListResponse>("/api/Admin/Print/Jobs?tableNo=A01");
        Assert.Equal(2, byTable.Total);

        var byDish = await host.GetAsync<PrintJobListResponse>("/api/Admin/Print/Jobs?dish=" + Uri.EscapeDataString("鸡丁"));
        Assert.Equal(1, byDish.Total);
        Assert.Equal(j2.Uid, byDish.Items[0].Uid);

        var byPrinter = await host.GetAsync<PrintJobListResponse>($"/api/Admin/Print/Jobs?printerId={printer.Uid}");
        Assert.Equal(3, byPrinter.Total);

        var byTerminal = await host.GetAsync<PrintJobListResponse>($"/api/Admin/Print/Jobs?terminalId={terminal.Uid}");
        Assert.Equal(1, byTerminal.Total);
        Assert.Equal(j1.Uid, byTerminal.Items[0].Uid);

        var byPrintIndex = await host.GetAsync<PrintJobListResponse>("/api/Admin/Print/Jobs?printIndex=2");
        Assert.Equal(1, byPrintIndex.Total);
        Assert.Equal(j2.Uid, byPrintIndex.Items[0].Uid);

        var byTrigger = await host.GetAsync<PrintJobListResponse>("/api/Admin/Print/Jobs?trigger=OnOrderDone");
        Assert.Equal(1, byTrigger.Total);
        Assert.Equal(j3.Uid, byTrigger.Items[0].Uid);

        var fromIso = Uri.EscapeDataString(now.AddSeconds(-150).ToString("O"));
        var byFrom = await host.GetAsync<PrintJobListResponse>($"/api/Admin/Print/Jobs?from={fromIso}");
        Assert.Equal(2, byFrom.Total);

        var page1 = await host.GetAsync<PrintJobListResponse>("/api/Admin/Print/Jobs?page=1&pageSize=2");
        Assert.Equal(3, page1.Total);
        Assert.Equal(2, page1.PageSize);
        Assert.Equal(2, page1.Items.Count);
        Assert.Equal([j3.Uid, j2.Uid], page1.Items.Select(i => i.Uid).ToArray());

        var page2 = await host.GetAsync<PrintJobListResponse>("/api/Admin/Print/Jobs?page=2&pageSize=2");
        Assert.Equal(2, page2.Page);
        Assert.Equal(j1.Uid, Assert.Single(page2.Items).Uid);

        // 非法状态 / 非法时间 → 400
        var (status, body) = await PrintTestKit.SendDeviceAsync(host, HttpMethod.Get, "/api/Admin/Print/Jobs?status=Bogus", PrintTestKit.DeviceKey);
        PrintTestKit.AssertError(status, body, HttpStatusCode.Unauthorized, "AUTH_REQUIRED");

        using (var response = await host.Client.GetAsync("/api/Admin/Print/Jobs?status=Bogus"))
        {
            PrintTestKit.AssertError(response.StatusCode, await response.Content.ReadAsStringAsync(), HttpStatusCode.BadRequest, "VALIDATION_FAILED", "StatusInvalid:Bogus");
        }

        using (var response = await host.Client.GetAsync("/api/Admin/Print/Jobs?from=not-a-date"))
        {
            PrintTestKit.AssertError(response.StatusCode, await response.Content.ReadAsStringAsync(), HttpStatusCode.BadRequest, "VALIDATION_FAILED", "FromInvalid");
        }
    }

    // ───────────────────────── A10 详情 + 补打链 ─────────────────────────

    [Fact]
    public async Task A10_detail_builds_reprint_chain_once_and_tolerates_deleted_parent()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var printer = await PrintTestKit.CreateNetworkPrinterAsync(host, "打印机", "192.168.1.110");
        var now = PrintTestKit.Now();
        var key = "IS:" + Guid.NewGuid().ToString("N") + ":Prep:OnStageComplete";
        var snapshotA = PrintTestKit.BuildSnapshotJson(host);
        var snapshotB = PrintTestKit.BuildSnapshotJson(host, storeName: "另一门店");

        // 链：root(idx1, null) ← child(idx2, root, 同快照) ← grandchild(idx3, child, 不同快照 → ReRender=true)
        var root = await PrintTestKit.SeedJobAsync(host, printer.Uid, status: PrintJobStatuses.Success, printIndex: 1,
            idempotencyKey: key, contentSnapshot: snapshotA, createdAt: now.AddSeconds(-30));
        var child = await PrintTestKit.SeedJobAsync(host, printer.Uid, status: PrintJobStatuses.Success, printIndex: 2,
            sourceJobId: root.Uid, idempotencyKey: key, contentSnapshot: snapshotA, createdAt: now.AddSeconds(-20));
        var grandchild = await PrintTestKit.SeedJobAsync(host, printer.Uid, status: PrintJobStatuses.Cancelled, printIndex: 3,
            sourceJobId: child.Uid, idempotencyKey: key, contentSnapshot: snapshotB, createdAt: now.AddSeconds(-10), errorCode: "QUEUE_CLEARED");

        var detail = await host.GetAsync<PrintJobDetailDto>($"/api/Admin/Print/Jobs/{grandchild.Uid}");
        Assert.Equal(grandchild.Uid, detail.Uid);
        Assert.Equal(3, detail.PrintIndex);
        Assert.Equal(child.Uid, detail.SourceJobId);
        Assert.Equal(JsonValueKind.Object, detail.ContentSnapshot.ValueKind);
        Assert.Equal(root.Uid, detail.ReprintChain.RootJobId);
        Assert.Equal([root.Uid, child.Uid, grandchild.Uid], detail.ReprintChain.Jobs.Select(j => j.Uid).ToArray());
        Assert.Equal([1, 2, 3], detail.ReprintChain.Jobs.Select(j => j.PrintIndex).ToArray());
        Assert.Equal([false, false, true], detail.ReprintChain.Jobs.Select(j => j.ReRender).ToArray());
        Assert.Equal("Success", detail.ReprintChain.Jobs[0].Status);
        Assert.Equal("Cancelled", detail.ReprintChain.Jobs[2].Status);

        // 从链中任一点查都得到同一条链
        var fromRoot = await host.GetAsync<PrintJobDetailDto>($"/api/Admin/Print/Jobs/{root.Uid}");
        Assert.Equal(root.Uid, fromRoot.ReprintChain.RootJobId);
        Assert.Equal(3, fromRoot.ReprintChain.Jobs.Count);

        // 父任务 60 天被清（SourceJobId 指向不存在的行）→ 只列存在的，RootJobId 取链上最早存在者
        var orphanKey = "IS:" + Guid.NewGuid().ToString("N") + ":Prep:OnStageComplete";
        var orphanChild = await PrintTestKit.SeedJobAsync(host, printer.Uid, status: PrintJobStatuses.Success, printIndex: 2,
            sourceJobId: Guid.NewGuid(), idempotencyKey: orphanKey, contentSnapshot: snapshotA);
        var orphanGrandchild = await PrintTestKit.SeedJobAsync(host, printer.Uid, status: PrintJobStatuses.Success, printIndex: 3,
            sourceJobId: orphanChild.Uid, idempotencyKey: orphanKey, contentSnapshot: snapshotA);

        var orphanDetail = await host.GetAsync<PrintJobDetailDto>($"/api/Admin/Print/Jobs/{orphanGrandchild.Uid}");
        Assert.Equal(orphanChild.Uid, orphanDetail.ReprintChain.RootJobId);
        Assert.Equal([orphanChild.Uid, orphanGrandchild.Uid], orphanDetail.ReprintChain.Jobs.Select(j => j.Uid).ToArray());

        // 任务不存在 → 404 PRINT_JOB_NOT_FOUND
        using var response = await host.Client.GetAsync($"/api/Admin/Print/Jobs/{Guid.NewGuid()}");
        PrintTestKit.AssertError(response.StatusCode, await response.Content.ReadAsStringAsync(), HttpStatusCode.NotFound, "PRINT_JOB_NOT_FOUND");
    }

    // ───────────────────────── A11 补打 ─────────────────────────

    [Fact]
    public async Task A11_reprint_copies_snapshot_verbatim_bumps_print_index_and_enforces_permissions()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminal = await PrintTestKit.SeedTerminalAsync(host, enablePrint: true);
        var printer = await PrintTestKit.CreateUsbPrinterAsync(host, "本地机", terminal.Uid);
        var key = "IS:" + Guid.NewGuid().ToString("N") + ":Prep:OnStageComplete";
        var snapshot = PrintTestKit.BuildSnapshotJson(host);
        var root = await PrintTestKit.SeedJobAsync(host, printer.Uid, executorTerminalId: terminal.Uid, status: PrintJobStatuses.Success,
            idempotencyKey: key, contentSnapshot: snapshot, completedAt: DateTimeOffset.Now);
        var pending = await PrintTestKit.SeedJobAsync(host, printer.Uid, executorTerminalId: terminal.Uid, status: PrintJobStatuses.Pending);

        // Viewer 无 REPRINT 权限 → 403 FORBIDDEN MissingPermission:REPRINT
        await host.SeedAccountAsync("viewer-print", "Passw0rd!2026", role: AdminRoles.Viewer);
        using (var viewer = await PrintTestKit.LoginAsync(host, "viewer-print", "Passw0rd!2026"))
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/Admin/Print/Jobs/{root.Uid}/Reprint");
            request.Content = JsonContent.Create(new PrintReprintRequest());
            using var response = await viewer.SendAsync(request);
            PrintTestKit.AssertError(response.StatusCode, await response.Content.ReadAsStringAsync(), HttpStatusCode.Forbidden, "FORBIDDEN", "MissingPermission:REPRINT");

            // 写配置同理：Viewer 无 CONFIG_EDIT
            using var printerRequest = new HttpRequestMessage(HttpMethod.Post, "/api/Admin/Print/Printers");
            printerRequest.Content = JsonContent.Create(new PrintPrinterRequest { PrinterName = "x", ConnectionType = "Network", PrinterHost = "127.0.0.1" });
            using var printerResponse = await viewer.SendAsync(printerRequest);
            PrintTestKit.AssertError(printerResponse.StatusCode, await printerResponse.Content.ReadAsStringAsync(), HttpStatusCode.Forbidden, "FORBIDDEN", "MissingPermission:CONFIG_EDIT");
        }

        // 第一次补打（body 省略 → ReRender=false）
        var (status, body) = await host.PostAsync($"/api/Admin/Print/Jobs/{root.Uid}/Reprint", new PrintReprintRequest());
        Assert.Equal(HttpStatusCode.OK, status);
        var first = KdsApiTestHost.Parse<AdminWriteResponse<PrintJobDto>>(body);
        Assert.Equal("OK", first.ErrorCode);
        Assert.Equal(2, first.Item.PrintIndex);
        Assert.Equal(root.Uid, first.Item.SourceJobId);
        Assert.Equal(PrintJobStatuses.Pending, first.Item.Status);
        Assert.Equal(printer.Uid, first.Item.PrinterId);
        Assert.Equal(terminal.Uid, first.Item.ExecutorTerminalId);
        Assert.Equal(root.RenderMode, first.Item.RenderMode);
        Assert.Equal(root.RenderModeSource, first.Item.RenderModeSource);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Uid == first.Item.Uid);
            Assert.Equal(snapshot, row.ContentSnapshot);   // 逐字复制（不读库、不重解析）
            Assert.Equal(90, row.Priority);
            Assert.Equal(key, row.IdempotencyKey);
            Assert.Equal(root.TemplateId, row.TemplateId);
            Assert.Equal(root.TableCodeSnapshot, row.TableCodeSnapshot);
            Assert.Equal(root.ItemNameSnapshot, row.ItemNameSnapshot);
        }

        // 再补打原任务 → PrintIndex = MAX+1 = 3
        (status, body) = await host.PostAsync($"/api/Admin/Print/Jobs/{root.Uid}/Reprint", new PrintReprintRequest { ReRender = false });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(3, KdsApiTestHost.Parse<AdminWriteResponse<PrintJobDto>>(body).Item.PrintIndex);

        // 仍在队列中的任务（Pending/Printing）→ 409 PRINT_JOB_STATE_INVALID StatusNotPrintable
        (status, body) = await host.PostAsync($"/api/Admin/Print/Jobs/{pending.Uid}/Reprint", new PrintReprintRequest());
        PrintTestKit.AssertError(status, body, HttpStatusCode.Conflict, "PRINT_JOB_STATE_INVALID", "StatusNotPrintable");

        // 不存在 → 404 PRINT_JOB_NOT_FOUND
        (status, body) = await host.PostAsync($"/api/Admin/Print/Jobs/{Guid.NewGuid()}/Reprint", new PrintReprintRequest());
        PrintTestKit.AssertError(status, body, HttpStatusCode.NotFound, "PRINT_JOB_NOT_FOUND");

        // 目标打印机停用 → 400 VALIDATION_FAILED PrinterUnavailable
        await PrintTestKit.PutAsync(host, $"/api/Admin/Print/Printers/{printer.Uid}", new PrintPrinterRequest
        {
            PrinterName = "本地机",
            ConnectionType = "Usb",
            ExecutorTerminalId = terminal.Uid,
            IsEnabled = false,
        });
        (status, body) = await host.PostAsync($"/api/Admin/Print/Jobs/{root.Uid}/Reprint", new PrintReprintRequest());
        PrintTestKit.AssertError(status, body, HttpStatusCode.BadRequest, "VALIDATION_FAILED", "PrinterUnavailable");
    }

    [Fact]
    public async Task A11_reprint_rerender_rebuilds_snapshot_from_current_order_data_and_template()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var station = await PrintTestKit.FirstStationAsync(host);
        var terminal = await PrintTestKit.SeedTerminalAsync(host, enablePrint: true);
        var template = await PrintTestKit.DefaultTemplateAsync(host, "ItemSlip");
        var printer = await PrintTestKit.CreateUsbPrinterAsync(host, "本地机", terminal.Uid, ownerStationId: station.Uid);

        var (ruleStatus, _) = await host.PostAsync("/api/Admin/Print/Rules", new PrintRuleRequest
        {
            StationId = station.Uid,
            Stage = "Prep",
            Trigger = "OnStageComplete",
            TemplateId = template.Uid,
            PrinterId = printer.Uid,
        });
        Assert.Equal(HttpStatusCode.OK, ruleStatus);

        // 用真实演示订单明细经 IPrintTaskSink 产出自动任务（真实快照）
        OrderDetail detail;
        await using (var db = host.CreateDbContext())
        {
            detail = await db.OrderDetails.AsNoTracking().OrderBy(d => d.DetailId).FirstAsync();
        }

        var now = PrintTestKit.Now();
        using (var scope = host.Services.CreateScope())
        {
            var sink = scope.ServiceProvider.GetRequiredService<IPrintTaskSink>();
            await sink.EnqueueAsync(
            [
                new PrintTaskHint
                {
                    Kind = PrintHintKind.Print,
                    OrderId = detail.OrderId,
                    DetailId = detail.DetailId,
                    StationId = station.Uid,
                    Stage = "Prep",
                    Trigger = "OnStageComplete",
                    Qty = 1m,
                    OperatorName = "kkn",
                    OccurredAt = now,
                },
            ]);
        }

        PrintJob original;
        await using (var db = host.CreateDbContext())
        {
            original = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.IdempotencyKey == $"IS:{detail.DetailId:N}:Prep:OnStageComplete");
            Assert.Equal(PrintJobStatuses.Pending, original.Status);
            var tracked = await db.PrintJobs.SingleAsync(j => j.Uid == original.Uid);
            tracked.Status = PrintJobStatuses.Success;
            tracked.CompletedAt = now;
            await db.SaveChangesAsync();
        }

        // POS 事后改名（当前数据变了）
        await using (var db = host.CreateDbContext())
        {
            var tracked = await db.OrderDetails.SingleAsync(d => d.DetailId == detail.DetailId);
            tracked.DishName = "{\"zh-CN\":\"改名后的黑胡椒牛肉粒\",\"en-US\":\"Renamed Beef\"}";
            await db.SaveChangesAsync();
        }

        var (status, body) = await host.PostAsync($"/api/Admin/Print/Jobs/{original.Uid}/Reprint", new PrintReprintRequest { ReRender = true });
        Assert.Equal(HttpStatusCode.OK, status);
        var reprint = KdsApiTestHost.Parse<AdminWriteResponse<PrintJobDto>>(body).Item;
        Assert.Equal(2, reprint.PrintIndex);
        Assert.Equal(original.Uid, reprint.SourceJobId);
        Assert.Equal(PrintJobStatuses.Pending, reprint.Status);
        Assert.Equal(template.Uid, reprint.TemplateId);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Uid == reprint.Uid);
            Assert.NotEqual(original.ContentSnapshot, row.ContentSnapshot);
            Assert.Contains("改名后的黑胡椒牛肉粒", row.ContentSnapshot, StringComparison.Ordinal);
            var rebuilt = ContentSnapshotJson.Deserialize(row.ContentSnapshot);
            Assert.NotNull(rebuilt);
            Assert.Equal(2, rebuilt!.Meta.PrintIndex);   // Meta.PrintIndex = 新值
            Assert.Equal(90, row.Priority);
            Assert.Equal(original.IdempotencyKey, row.IdempotencyKey);
            Assert.Equal(terminal.Uid, row.ExecutorTerminalId);
        }
    }

    // ───────────────────────── A12 自检 ─────────────────────────

    [Fact]
    public async Task A12_self_check_reports_all_print_checks_with_levels_and_category()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = host.Options.StoreId;
        var station = await PrintTestKit.FirstStationAsync(host);
        var now = PrintTestKit.Now();
        var closedPort = PrintTestKit.GetClosedPort();

        // ① 网络机 TCP 不通 → PRINTER_UNREACHABLE
        var unreachable = await PrintTestKit.CreateNetworkPrinterAsync(host, "不可达打印机", "127.0.0.1", closedPort);
        // ② 编码非 GB18030 → ENCODING_MISMATCH；顺便作为 QUEUE_BACKLOG / RENDER_MODE_DOWNGRADED 的载体
        var mismatch = await PrintTestKit.CreateNetworkPrinterAsync(host, "编码异常打印机", "192.168.1.200", renderMode: "EscPos");
        await using (var db = host.CreateDbContext())
        {
            var row = await db.PrinterConfigs.SingleAsync(p => p.Uid == mismatch.Uid);
            row.Encoding = "UTF-8";
            await db.SaveChangesAsync();

            // ③ 本地机未指定执行终端 → PRINTER_NO_EXECUTOR
            db.PrinterConfigs.Add(new PrinterConfig
            {
                Uid = Guid.NewGuid(),
                StoreId = storeId,
                PrinterName = "无执行终端本地机",
                ConnectionType = "Usb",
                ExecutorTerminalId = null,
                PaperWidth = "Mm58",
                Encoding = "GB18030",
                RenderMode = "Image",
                IsEnabled = true,
                CreatedAt = now,
                UpdatedAt = now,
                IsDeleted = false,
            });
            await db.SaveChangesAsync();
        }

        // ④ 启用规则缺模板/缺打印机（绕过 A5 校验直插，模拟历史坏数据）
        await using (var db = host.CreateDbContext())
        {
            db.PrintRules.Add(new PrintRule
            {
                Uid = Guid.NewGuid(),
                StoreId = storeId,
                StationId = station.Uid,
                Stage = "Cook",
                Trigger = "OnStageComplete",
                TemplateId = null,
                PrinterId = Guid.NewGuid(),
                Copies = 1,
                IsEnabled = true,
                CreatedAt = now,
                UpdatedAt = now,
                IsDeleted = false,
            });
            await db.SaveChangesAsync();
        }

        // ⑤ 模板含 V1 不支持节点 → TEMPLATE_NODE_UNSUPPORTED；字体语言不支持 → FONT_LANG_UNSUPPORTED
        var seedSlip = await PrintTestKit.DefaultTemplateAsync(host, "ItemSlip");
        var barcodeTemplateUid = Guid.NewGuid();
        var fontLangTemplateUid = Guid.NewGuid();
        await using (var db = host.CreateDbContext())
        {
            db.PrintTemplates.Add(new PrintTemplate
            {
                Uid = barcodeTemplateUid,
                StoreId = storeId,
                TemplateName = "含条码节点模板",
                TemplateKind = "ItemSlip",
                TasteLayout = "OwnLine",
                BodyJson = """{ "SchemaVersion": 1, "Root": { "Type": "Column", "Children": [ { "Type": "Barcode", "Props": {} } ] } }""",
                FontBindingsJson = "{}",
                LangMode = "Single",
                DualLayout = "SecondLine",
                Version = 1,
                IsDefault = false,
                CreatedAt = now,
                UpdatedAt = now,
                IsDeleted = false,
            });
            db.PrintTemplates.Add(new PrintTemplate
            {
                Uid = fontLangTemplateUid,
                StoreId = storeId,
                TemplateName = "字体语言不支持模板",
                TemplateKind = "ItemSlip",
                TasteLayout = "OwnLine",
                BodyJson = seedSlip.BodyJson,
                FontBindingsJson = "{\"zh-TW\":\"SimHei\"}",
                LangMode = "Single",
                DualLayout = "SecondLine",
                Version = 1,
                IsDefault = false,
                CreatedAt = now,
                UpdatedAt = now,
                IsDeleted = false,
            });

            // 自检只扫「被启用规则引用或默认」的模板 → 各挂一条启用规则让两份坏模板进入扫描面
            db.PrintRules.Add(new PrintRule
            {
                Uid = Guid.NewGuid(),
                StoreId = storeId,
                StationId = station.Uid,
                Stage = "Prep",
                Trigger = "OnStageComplete",
                TemplateId = barcodeTemplateUid,
                PrinterId = mismatch.Uid,
                Copies = 1,
                IsEnabled = true,
                CreatedAt = now,
                UpdatedAt = now,
                IsDeleted = false,
            });
            db.PrintRules.Add(new PrintRule
            {
                Uid = Guid.NewGuid(),
                StoreId = storeId,
                StationId = station.Uid,
                Stage = "Expo",
                Trigger = "OnStageComplete",
                TemplateId = fontLangTemplateUid,
                PrinterId = mismatch.Uid,
                Copies = 1,
                IsEnabled = true,
                CreatedAt = now,
                UpdatedAt = now,
                IsDeleted = false,
            });
            await db.SaveChangesAsync();
        }

        // ⑥ QUEUE_BACKLOG（同一打印机 > 50 条 Pending）+ DEAD_LETTER + RENDER_MODE_DOWNGRADED + SECONDARY_LANG_MISSING
        var snapshotJson = PrintTestKit.BuildSnapshotJson(host, now);
        var secondaryMissingJson = snapshotJson.Replace("\"Warnings\":[]", "\"Warnings\":[\"SecondaryMissing:en-US\"]", StringComparison.Ordinal);
        Assert.Contains("SecondaryMissing:en-US", secondaryMissingJson, StringComparison.Ordinal);

        await using (var db = host.CreateDbContext())
        {
            for (var i = 0; i < 51; i++)
            {
                db.PrintJobs.Add(new PrintJob
                {
                    Uid = Guid.NewGuid(),
                    StoreId = storeId,
                    Trigger = "OnStageComplete",
                    PrinterId = mismatch.Uid,
                    RenderMode = "Image",
                    RenderModeSource = i == 0 ? "ForcedByFont" : "Printer",
                    ContentSnapshot = i == 1 ? secondaryMissingJson : snapshotJson,
                    PrintIndex = 1,
                    IdempotencyKey = $"BG:{i:D3}:{Guid.NewGuid():N}:Prep:OnStageComplete",
                    Status = PrintJobStatuses.Pending,
                    Priority = 10,
                    RetryCount = 0,
                    CreatedAt = now,
                    UpdatedAt = now,
                });
            }

            db.PrintJobs.Add(new PrintJob
            {
                Uid = Guid.NewGuid(),
                StoreId = storeId,
                Trigger = "OnStageComplete",
                PrinterId = unreachable.Uid,
                RenderMode = "Image",
                RenderModeSource = "Printer",
                ContentSnapshot = snapshotJson,
                PrintIndex = 1,
                IdempotencyKey = $"DL:{Guid.NewGuid():N}:Prep:OnStageComplete",
                Status = PrintJobStatuses.DeadLetter,
                Priority = 80,
                RetryCount = 5,
                CreatedAt = now,
                UpdatedAt = now,
            });
            await db.SaveChangesAsync();
        }

        var selfCheckEnvelope = await host.GetAsync<AdminWriteResponse<PrintSelfCheckResponse>>("/api/Admin/Print/SelfCheck");
        Assert.Equal("OK", selfCheckEnvelope.ErrorCode);
        var selfCheck = selfCheckEnvelope.Item;
        Assert.NotEmpty(selfCheck.Items);
        Assert.All(selfCheck.Items, item =>
        {
            Assert.Equal("Printing", item.Category);
            Assert.Contains(item.Level, new[] { "Error", "Warn", "Info" });
            Assert.False(string.IsNullOrWhiteSpace(item.Message));
        });

        var codes = selfCheck.Items.Select(i => i.Code).Distinct().ToList();
        Assert.Contains("PRINTER_UNREACHABLE", codes);
        Assert.Contains("PRINTER_NO_EXECUTOR", codes);
        Assert.Contains("RULE_WITHOUT_PRINTER", codes);
        Assert.Contains("RULE_WITHOUT_TEMPLATE", codes);
        Assert.Contains("TEMPLATE_NODE_UNSUPPORTED", codes);
        Assert.Contains("FONT_LANG_UNSUPPORTED", codes);
        Assert.Contains("RENDER_MODE_DOWNGRADED", codes);
        Assert.Contains("ENCODING_MISMATCH", codes);
        Assert.Contains("QUEUE_BACKLOG", codes);
        Assert.Contains("DEAD_LETTER", codes);
        Assert.Contains("SECONDARY_LANG_MISSING", codes);

        // 级别校验（统一结果模型 Error / Warn / Info 各有命中；关联对象走 Refs）
        var unreachableItem = selfCheck.Items.Single(i => i.Code == "PRINTER_UNREACHABLE" && i.Refs.Any(r => r.Uid == unreachable.Uid));
        Assert.Equal("Error", unreachableItem.Level);
        Assert.Equal("Warn", selfCheck.Items.First(i => i.Code == "ENCODING_MISMATCH").Level);
        Assert.Equal("Info", selfCheck.Items.First(i => i.Code == "SECONDARY_LANG_MISSING").Level);
        Assert.Contains(unreachableItem.Refs, r => r.Uid == unreachable.Uid);

        // 正常打印机配置不会误报规则引用（template 未引用任何规则，不产生 RULE_WITHOUT_* 之外的噪音）
        var backlog = selfCheck.Items.First(i => i.Code == "QUEUE_BACKLOG");
        Assert.Contains(backlog.Refs, r => r.Uid == mismatch.Uid);
        Assert.Contains("50", backlog.Message, StringComparison.Ordinal);
    }

    private static JsonElement ParseJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
