namespace Kds.Api.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Api.Services;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Printing.Queue;
using Kds.Printing.Snapshot;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>打印端点测试夹具：种子终端 / 打印机 / 任务 / 模板、设备鉴权请求、错误信封断言。</summary>
internal static class PrintTestKit
{
    /// <summary>测试终端默认 deviceKey。</summary>
    public const string DeviceKey = "device-key-1";

    /// <summary>当前时刻（秒级）。</summary>
    public static DateTimeOffset Now() => Truncate(DateTimeOffset.Now);

    /// <summary>截断到秒。</summary>
    public static DateTimeOffset Truncate(DateTimeOffset value)
        => new(value.Year, value.Month, value.Day, value.Hour, value.Minute, value.Second, value.Offset);

    /// <summary>库内插入一个可执行打印的终端（含 <c>DeviceKey</c> / <c>EnablePrint</c> / <c>EnableReprint</c>）。</summary>
    public static async Task<TerminalConfig> SeedTerminalAsync(
        KdsApiTestHost host,
        bool enablePrint = true,
        bool enableReprint = false,
        string? deviceKey = DeviceKey,
        string staffName = "kkn",
        bool isEnabled = true)
    {
        await using var db = host.CreateDbContext();
        var now = Now();
        var terminal = new TerminalConfig
        {
            Uid = Guid.NewGuid(),
            StoreId = host.Options.StoreId,
            TerminalCode = "PRT-" + Guid.NewGuid().ToString("N")[..8],
            TerminalName = "打印终端",
            TerminalType = TerminalType.Station,
            Role = Stage.Prep,
            VisibleStages = "Prep",
            StationIds = null,
            TableIds = null,
            TableAreaIds = null,
            BaseGroupMode = "TableMode",
            DefaultView = "BaseGroupView",
            LastActiveView = null,
            CurrentLang = "zh-CN",
            PageSize = 20,
            ItemView_DetailMode = "SinglePortion",
            ItemView_SortMode = "TableFirst",
            SingleView_SortMode = "WaitDuration",
            SingleView_HideCancelled = false,
            TableView_SortMode = "TableOrder",
            FixDishPosition = false,
            CardSize = "S",
            CardRows = 0,
            DishSortMode = "OrderSeq",
            ShowCompleted = true,
            ConfirmWholeTable = true,
            CallRepeatCount = 1,
            Merge_DiffOrder = true,
            Merge_DiffFlavor = true,
            Merge_DineInTakeaway = true,
            Merge_ComboAndNormal = true,
            Merge_Timeout = true,
            Merge_Rush = true,
            Merge_Hold = true,
            Merge_Topping_Expo = true,
            EnableOperate = true,
            IsEnabled = isEnabled,
            EnablePrint = enablePrint,
            EnableReprint = enableReprint,
            PrintPriority = 0,
            StaffName = staffName,
            PaneLayout = "Single",
            DeviceKey = deviceKey,
            ConfigVersion = 1,
            CreatedAt = now,
            CreatedBy = "Tests",
            UpdatedAt = now,
            UpdatedBy = "Tests",
            IsDeleted = false,
        };
        db.TerminalConfigs.Add(terminal);
        await db.SaveChangesAsync();
        return terminal;
    }

    /// <summary>取种子默认模板。</summary>
    public static async Task<PrintTemplate> DefaultTemplateAsync(KdsApiTestHost host, string templateKind)
    {
        await using var db = host.CreateDbContext();
        return await db.PrintTemplates.AsNoTracking()
            .FirstAsync(t => t.StoreId == host.Options.StoreId && t.TemplateKind == templateKind && t.IsDefault && !t.IsDeleted);
    }

    /// <summary>取种子第一个档口。</summary>
    public static async Task<Station> FirstStationAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        return await db.Stations.AsNoTracking()
            .Where(s => s.StoreId == host.Options.StoreId && !s.IsDeleted)
            .OrderBy(s => s.StationCode)
            .FirstAsync();
    }

    /// <summary>建网络打印机（经 A2 端点）。</summary>
    public static async Task<PrintPrinterDto> CreateNetworkPrinterAsync(
        KdsApiTestHost host,
        string printerName,
        string printerHost = "127.0.0.1",
        int printerPort = 9100,
        string renderMode = "Image",
        Guid? fallbackPrinterId = null,
        string paperWidth = "Mm58",
        Guid? ownerStationId = null,
        bool isEnabled = true)
    {
        var (status, body) = await host.PostAsync("/api/Admin/Print/Printers", new PrintPrinterRequest
        {
            PrinterName = printerName,
            ConnectionType = "Network",
            PrinterHost = printerHost,
            PrinterPort = printerPort,
            RenderMode = renderMode,
            FallbackPrinterId = fallbackPrinterId,
            PaperWidth = paperWidth,
            OwnerStationId = ownerStationId,
            IsEnabled = isEnabled,
        });
        Assert.Equal(HttpStatusCode.OK, status);
        return KdsApiTestHost.Parse<AdminWriteResponse<PrintPrinterDto>>(body).Item;
    }

    /// <summary>建 USB 打印机（经 A2 端点）。</summary>
    public static async Task<PrintPrinterDto> CreateUsbPrinterAsync(
        KdsApiTestHost host,
        string printerName,
        Guid executorTerminalId,
        Guid? ownerStationId = null,
        string renderMode = "Image",
        string paperWidth = "Mm58",
        bool isEnabled = true)
    {
        var (status, body) = await host.PostAsync("/api/Admin/Print/Printers", new PrintPrinterRequest
        {
            PrinterName = printerName,
            ConnectionType = "Usb",
            ExecutorTerminalId = executorTerminalId,
            RenderMode = renderMode,
            PaperWidth = paperWidth,
            OwnerStationId = ownerStationId,
            IsEnabled = isEnabled,
        });
        Assert.Equal(HttpStatusCode.OK, status);
        return KdsApiTestHost.Parse<AdminWriteResponse<PrintPrinterDto>>(body).Item;
    }

    /// <summary>构造一个可渲染的内置测试快照 JSON（OrderSummary + print.test.sample）。</summary>
    public static string BuildSnapshotJson(KdsApiTestHost host, DateTimeOffset? at = null, string storeName = "测试门店")
    {
        var samples = host.Services.GetRequiredService<PrintSampleSnapshots>();
        var snapshot = samples.BuildTestSnapshot(
            storeName,
            "zh-CN",
            "热菜档口",
            "Mm58",
            Truncate(at ?? Now()),
            out _);
        return ContentSnapshotJson.Serialize(snapshot);
    }

    /// <summary>库内插一条 PrintJob（默认内置可渲染快照）。</summary>
    public static async Task<PrintJob> SeedJobAsync(
        KdsApiTestHost host,
        Guid printerId,
        Guid? executorTerminalId = null,
        string status = PrintJobStatuses.Pending,
        string trigger = "OnStageComplete",
        int printIndex = 1,
        Guid? sourceJobId = null,
        string? idempotencyKey = null,
        DateTimeOffset? createdAt = null,
        DateTimeOffset? updatedAt = null,
        DateTimeOffset? leaseUntil = null,
        string? contentSnapshot = null,
        int retryCount = 0,
        string renderMode = "Image",
        string renderModeSource = "Printer",
        Guid? templateId = null,
        int? templateVersion = null,
        string? tableCodeSnapshot = "A01",
        string? itemNameSnapshot = "黑胡椒牛肉粒",
        Guid? detailId = null,
        Guid? orderId = null,
        Guid? stationId = null,
        string? stage = null,
        string? errorCode = null,
        string? errorMessage = null,
        int? elapsedMs = null,
        DateTimeOffset? completedAt = null)
    {
        await using var db = host.CreateDbContext();
        var now = Truncate(createdAt ?? Now());
        var job = new PrintJob
        {
            Uid = Guid.NewGuid(),
            StoreId = host.Options.StoreId,
            DetailId = detailId,
            OrderId = orderId,
            StationId = stationId,
            Stage = stage is null ? null : Enum.Parse<Stage>(stage),
            Trigger = trigger,
            PrinterId = printerId,
            ExecutorTerminalId = executorTerminalId,
            TemplateId = templateId,
            TemplateVersion = templateVersion,
            RenderMode = renderMode,
            RenderModeSource = renderModeSource,
            ContentSnapshot = contentSnapshot ?? BuildSnapshotJson(host, now),
            PrintIndex = printIndex,
            IdempotencyKey = idempotencyKey ?? $"IS:{Guid.NewGuid():N}:Prep:OnStageComplete",
            Status = status,
            Priority = 80,
            RetryCount = retryCount,
            LeaseUntil = leaseUntil,
            ErrorCode = errorCode,
            ErrorMessage = errorMessage,
            LastPrinterId = null,
            ElapsedMs = elapsedMs,
            SourceJobId = sourceJobId,
            TableId = null,
            TableCodeSnapshot = tableCodeSnapshot,
            ItemNameSnapshot = itemNameSnapshot,
            CompletedAt = completedAt,
            CreatedAt = now,
            UpdatedAt = Truncate(updatedAt ?? now),
        };
        db.PrintJobs.Add(job);
        await db.SaveChangesAsync();
        return job;
    }

    /// <summary>执行端请求（无会话 Cookie；按需带 <c>X-Kds-DeviceKey</c>）。</summary>
    public static async Task<(HttpStatusCode Status, string Body)> SendDeviceAsync(
        KdsApiTestHost host,
        HttpMethod method,
        string path,
        string? deviceKey = null,
        object? body = null)
    {
        using var client = host.CreateAnonymousClient();
        using var request = new HttpRequestMessage(method, path);
        if (deviceKey is not null)
            request.Headers.Add("X-Kds-DeviceKey", deviceKey);
        if (body is not null)
            request.Content = JsonContent.Create(body, options: ApiJson.Options);
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text);
    }

    /// <summary>管理端 PUT（带会话 + CSRF）。</summary>
    public static async Task<(HttpStatusCode Status, string Body)> PutAsync(KdsApiTestHost host, string path, object? body = null)
    {
        using var content = body is null ? null : JsonContent.Create(body, options: ApiJson.Options);
        using var response = body is null
            ? await host.Client.PutAsync(path, null)
            : await host.Client.PutAsync(path, content);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text);
    }

    /// <summary>管理端 DELETE（带会话 + CSRF）。</summary>
    public static async Task<(HttpStatusCode Status, string Body)> DeleteAsync(KdsApiTestHost host, string path)
    {
        using var response = await host.Client.DeleteAsync(path);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text);
    }

    /// <summary>管理端 POST 原始 JSON 字符串（模板树等 JsonElement 载荷）。</summary>
    public static async Task<(HttpStatusCode Status, string Body)> PostRawAsync(KdsApiTestHost host, string path, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await host.Client.PostAsync(path, content);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text);
    }

    /// <summary>断言失败信封（HTTP 状态 + 错误码 + 可选 Reason 前缀/包含）。</summary>
    public static ApiError AssertError(HttpStatusCode status, string body, HttpStatusCode expectedStatus, string expectedCode, string? reason = null)
    {
        Assert.Equal(expectedStatus, status);
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal(expectedCode, error.ErrorCode);
        if (reason is not null)
        {
            Assert.NotNull(error.Reason);
            Assert.True(
                error.Reason == reason || error.Reason!.Contains(reason, StringComparison.Ordinal),
                $"Reason 期望包含 '{reason}'，实际 '{error.Reason}'");
        }

        return error;
    }

    /// <summary>取一个当前空闲的本地端口（先占后放）。</summary>
    public static int GetClosedPort()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>登录指定账号并返回带会话 Cookie + CSRF 头的客户端（调用方负责 Dispose）。</summary>
    public static async Task<HttpClient> LoginAsync(KdsApiTestHost host, string userName, string password)
    {
        var client = host.CreateAnonymousClient();
        client.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        using var response = await client.PostAsJsonAsync("/api/Auth/Login", new AuthLoginRequest(userName, password));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return client;
    }
}
