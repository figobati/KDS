namespace Kds.Api.Tests;

using System.Text.Json;
using Kds.Api;
using Kds.Api.Configuration;
using Kds.Api.Contracts;
using Kds.Api.Outbox;
using Kds.Api.Snapshot;
using Kds.Core.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

/// <summary>
/// 沽清/报损卡 2（设计 <c>docs/Design/sold-out-void.md</c> §5.6 / §9.3 / D9 / C7）：
/// 5 个新错误码 + <see cref="PosCapabilities"/> options + <c>StoreState.SoldOutMode</c> 快照字段 +
/// <see cref="TerminalConfigResponse"/> 追加 4 字段（带默认值，向后兼容）。
/// </summary>
public sealed class SoldOutVoidConfigTests
{
    // ── §5.6 错误码 ────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(ErrorCode.SoldOutNotFound, "SOLD_OUT_NOT_FOUND", 404, "沽清记录不存在")]
    [InlineData(ErrorCode.SoldOutInvalidTransition, "SOLD_OUT_INVALID_TRANSITION", 409, "沽清记录当前状态不允许该操作")]
    [InlineData(ErrorCode.PosCapabilityUnsupported, "POS_CAPABILITY_UNSUPPORTED", 409, "POS 未声明该能力")]
    [InlineData(ErrorCode.DetailVoided, "DETAIL_VOIDED", 409, "该明细已整行报损")]
    [InlineData(ErrorCode.VoidNotFound, "VOID_NOT_FOUND", 409, "该明细没有报损可归因")]
    public void New_error_codes_map_to_wire_name_text_and_http_status(
        ErrorCode code,
        string expectedWire,
        int expectedStatus,
        string expectedText)
    {
        Assert.Equal(expectedWire, code.ToWireName());
        Assert.Equal(expectedStatus, ErrorCodeHttpStatus.Map(expectedWire));
        Assert.NotEqual(code.ToString(), ErrorCodeText.Describe(code));
        Assert.Equal(expectedText, ErrorCodeText.Describe(code));
        Assert.Equal(expectedStatus, ApiError.From(code).HttpStatus);
    }

    [Fact]
    public void SoldOutNotFound_is_explicit_404_while_other_new_codes_stay_409()
    {
        // 兜底分支是 _ => 409：SOLD_OUT_NOT_FOUND 必须显式进 404 行，否则会误回 409
        Assert.Equal(404, ErrorCodeHttpStatus.Map("SOLD_OUT_NOT_FOUND"));
        Assert.Equal(409, ErrorCodeHttpStatus.Map("SOLD_OUT_INVALID_TRANSITION"));
        Assert.Equal(409, ErrorCodeHttpStatus.Map("POS_CAPABILITY_UNSUPPORTED"));
        Assert.Equal(409, ErrorCodeHttpStatus.Map("DETAIL_VOIDED"));
        Assert.Equal(409, ErrorCodeHttpStatus.Map("VOID_NOT_FOUND"));

        // 既有 404 / 409 行不被新码挤掉
        Assert.Equal(404, ErrorCodeHttpStatus.Map("ORDER_NOT_FOUND"));
        Assert.Equal(404, ErrorCodeHttpStatus.Map("DETAIL_NOT_FOUND"));
        Assert.Equal(409, ErrorCodeHttpStatus.Map("VOICE_TEMPLATE_NO_PREVIOUS"));
    }

    [Fact]
    public void SoldOutPosOnly_stays_on_fallback_409_and_is_not_added_to_enum()
    {
        // §5.6 注：SOLD_OUT_POS_ONLY 维持既有写法（new ApiError("SOLD_OUT_POS_ONLY", …)），不入枚举
        Assert.Equal(409, ErrorCodeHttpStatus.Map("SOLD_OUT_POS_ONLY"));
        Assert.False(Enum.TryParse("SoldOutPosOnly", ignoreCase: false, out ErrorCode _));
    }

    // ── §9.3 / D9 PosCapabilities options ───────────────────────────────────────────────────────

    [Fact]
    public void PosCapabilities_defaults_are_all_enabled()
    {
        var capabilities = new PosCapabilities();
        Assert.True(capabilities.SupportsUnableToCook);
        Assert.True(capabilities.SupportsSoldOut);
    }

    [Fact]
    public async Task PosCapabilities_binds_Kds_Pos_Capabilities_and_defaults_all_enabled_when_absent()
    {
        var directory = CreateTempDirectory();
        try
        {
            // 缺节（KDS:Pos:Capabilities 不存在）→ 默认全开（C7 / Q3）
            File.WriteAllText(Path.Combine(directory, "appsettings.json"), "{}");
            await using (var app = KdsApiHost.Build(CreateOptions(directory)))
            {
                var options = app.Services.GetRequiredService<IOptions<PosCapabilities>>().Value;
                Assert.True(options.SupportsUnableToCook);
                Assert.True(options.SupportsSoldOut);
            }

            // 显式 false 才降级（逐项独立绑定）
            File.WriteAllText(
                Path.Combine(directory, "appsettings.json"),
                """
                {
                  "Kds": {
                    "Pos": {
                      "Capabilities": {
                        "SupportsUnableToCook": false,
                        "SupportsSoldOut": true
                      }
                    }
                  }
                }
                """);
            await using (var app = KdsApiHost.Build(CreateOptions(directory)))
            {
                var options = app.Services.GetRequiredService<IOptions<PosCapabilities>>().Value;
                Assert.False(options.SupportsUnableToCook);
                Assert.True(options.SupportsSoldOut);
            }
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task Shipped_appsettings_keeps_pos_capabilities_all_enabled()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var options = host.Services.GetRequiredService<IOptions<PosCapabilities>>().Value;
        Assert.True(options.SupportsUnableToCook);
        Assert.True(options.SupportsSoldOut);
    }

    // ── §9.3 StoreState.SoldOutMode 快照字段 ───────────────────────────────────────────────────

    [Fact]
    public async Task Snapshot_loader_fills_sold_out_mode_from_store_config_row()
    {
        Assert.Equal("PosConfirm", StoreState.Empty.SoldOutMode);

        await using var host = await KdsApiTestHost.StartAsync();
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();

        // 种子 StoreConfig.SoldOutMode = "PosConfirm"
        Assert.Equal("PosConfirm", snapshot.Store.SoldOutMode);

        await UpdateSoldOutModeAsync(host, snapshot, "PosOnly");
        Assert.Equal("PosOnly", snapshot.Store.SoldOutMode);

        await UpdateSoldOutModeAsync(host, snapshot, "KdsDirect");
        Assert.Equal("KdsDirect", snapshot.Store.SoldOutMode);

        // 空白值按保守默认 PosConfirm 回退（不把空白串当合法模式）
        await UpdateSoldOutModeAsync(host, snapshot, "   ");
        Assert.Equal("PosConfirm", snapshot.Store.SoldOutMode);
    }

    // ── §9.3 TerminalConfigResponse 追加 4 字段（带默认值，向后兼容） ───────────────────────────

    [Fact]
    public void TerminalConfigResponse_new_fields_have_backward_compatible_defaults()
    {
        var terminalId = Guid.NewGuid();

        // 既有 6 个位置参数构造原样可编译，新 4 字段取默认值
        var legacy = new TerminalConfigResponse("OK", terminalId, 3, true, true, 2);
        Assert.Equal("OK", legacy.ErrorCode);
        Assert.Equal(terminalId, legacy.TerminalId);
        Assert.Equal(3, legacy.ConfigVersion);
        Assert.True(legacy.IsEnabled);
        Assert.True(legacy.EnableScreenWindowControls);
        Assert.Equal(2, legacy.CardRows);
        Assert.False(legacy.EnableOperate);
        Assert.Equal("PosConfirm", legacy.SoldOutMode);
        Assert.True(legacy.SupportsUnableToCook);
        Assert.True(legacy.SupportsSoldOut);

        // 新 4 字段按位置显式传入
        var full = new TerminalConfigResponse("OK", terminalId, 4, true, false, 1, true, "PosOnly", false, false);
        Assert.True(full.EnableOperate);
        Assert.Equal("PosOnly", full.SoldOutMode);
        Assert.False(full.SupportsUnableToCook);
        Assert.False(full.SupportsSoldOut);

        // 线形 JSON（PascalCase）含新字段
        var json = JsonSerializer.Serialize(full, new JsonSerializerOptions { PropertyNamingPolicy = null });
        Assert.Contains("\"EnableOperate\":true", json, StringComparison.Ordinal);
        Assert.Contains("\"SoldOutMode\":\"PosOnly\"", json, StringComparison.Ordinal);
        Assert.Contains("\"SupportsUnableToCook\":false", json, StringComparison.Ordinal);
        Assert.Contains("\"SupportsSoldOut\":false", json, StringComparison.Ordinal);
    }

    // ── 夹具 ──────────────────────────────────────────────────────────────────────────────────────

    private static async Task UpdateSoldOutModeAsync(KdsApiTestHost host, MasterSnapshot snapshot, string mode)
    {
        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.OrderBy(x => x.Uid).FirstAsync();
            store.SoldOutMode = mode;
            await db.SaveChangesAsync();
        }

        await using (var db = host.CreateDbContext())
        {
            snapshot.Load(await SnapshotLoader.LoadAsync(db, DateTimeOffset.Now));
        }
    }

    private static KdsApiOptions CreateOptions(string contentRoot) => new()
    {
        ConnectionString = "Data Source=" + Path.Combine(contentRoot, "kds.db"),
        DatabaseProvider = KdsApiOptions.ProviderSqlite,
        Port = 0,
        UseWindowsService = false,
        SeedDemoOrders = false,
        ServeStaticFiles = false,
        ContentRootPath = contentRoot,
    };

    private static string CreateTempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "kds-soldout-cfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void DeleteDirectory(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // 临时目录清理失败不影响断言结果
        }
    }
}
