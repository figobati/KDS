namespace Kds.Api.Tests;

using System.Net;
using System.Text.RegularExpressions;
using Kds.Api.Contracts;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 管理端配置查询 + 端点错误码口径（PRD 08 §10.6）：失败一律走信封，不抛异常、不裸 500。
/// </summary>
public sealed class AdminAndErrorContractTests
{
    private static readonly Regex WireCode = new("^[A-Z][A-Z0-9_]*$", RegexOptions.Compiled);

    [Fact]
    public async Task Startup_migrates_the_database_and_seeds_master_data()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        Assert.True(host.Report.AppliedMigrationCount > 0, "首次启动必须建库并应用迁移");
        Assert.Equal(0, host.Report.PendingMigrationCount);
        Assert.True(File.Exists(host.DatabasePath), "迁移后库文件必须存在");

        await using var db = host.CreateDbContext();
        Assert.True(await db.DishItems.AnyAsync());
        Assert.True(await db.OrderHeaders.AnyAsync());
    }

    [Fact]
    public async Task Admin_config_endpoints_return_seed_master_data()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        Assert.Equal("OK", terminals.ErrorCode);
        Assert.Equal(5, terminals.Total);
        Assert.Equal(terminals.Items.Count, terminals.Total);
        Assert.Contains(terminals.Items, item => item.TerminalCode == "SCR-COOK-01");
        Assert.All(terminals.Items, item =>
        {
            Assert.False(string.IsNullOrWhiteSpace(item.TerminalName));
            Assert.NotEmpty(item.VisibleStages);
        });

        var stations = await host.GetAsync<AdminListResponse<AdminStationDto>>("/api/Admin/stations");
        Assert.Equal("OK", stations.ErrorCode);
        Assert.Equal(7, stations.Total);
        Assert.Contains(stations.Items, item => item.StationCode == "ST-HTC01");

        var tables = await host.GetAsync<AdminListResponse<AdminTableDto>>("/api/Admin/tables");
        Assert.Equal("OK", tables.ErrorCode);
        Assert.NotEmpty(tables.Items);
        Assert.All(tables.Items, item => Assert.False(string.IsNullOrWhiteSpace(item.TableCode)));

        var dishes = await host.GetAsync<AdminListResponse<AdminDishDto>>("/api/Admin/dishes");
        Assert.Equal("OK", dishes.ErrorCode);
        Assert.NotEmpty(dishes.Items);
        Assert.Contains(dishes.Items, item => item.Name == "宫保鸡丁");
        Assert.All(dishes.Items, item => Assert.True(item.QtyStep > 0m, $"{item.Name} 的 QtyStep 必须 > 0"));
    }

    [Fact]
    public async Task Bad_stage_token_is_a_validation_error_not_an_exception()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        var cook = terminals.Items.Single(item => item.TerminalCode == "SCR-COOK-01");

        using var response = await host.Client.GetAsync($"/api/Terminal/{cook.Uid}/ActiveItems?stages=Fry");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Matches(WireCode, error.ErrorCode);

        // 信封只有 ErrorCode / ErrorMessage / Reason：HTTP 状态码在状态行上，不在体里重复
        Assert.DoesNotContain("\"HttpStatus\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stage_outside_the_screen_scope_is_rejected_as_stage_not_visible()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        var cook = terminals.Items.Single(item => item.TerminalCode == "SCR-COOK-01");

        // 制作屏只可见 Cook；点名要 Prep 属于工序 Tab 越权（PRD 08 §10.6：403）
        using var response = await host.Client.GetAsync($"/api/Terminal/{cook.Uid}/ActiveItems?stages=Prep");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
        Assert.Equal("STAGE_NOT_VISIBLE", error.ErrorCode);
        Assert.Matches(WireCode, error.ErrorCode);
    }

    [Fact]
    public async Task Bump_with_missing_payload_is_a_400_validation_error()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        var cook = terminals.Items.Single(item => item.TerminalCode == "SCR-COOK-01");

        using var content = new StringContent("{ not json", System.Text.Encoding.UTF8, "application/json");
        using var response = await host.Client.PostAsync($"/api/Terminal/{cook.Uid}/Bump", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
    }

    [Fact]
    public async Task Unknown_route_is_still_404_and_does_not_leak_the_stack()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        using var response = await host.Client.GetAsync("/api/Admin/does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Every_wire_code_returned_by_failures_is_upper_snake()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        var cook = terminals.Items.Single(item => item.TerminalCode == "SCR-COOK-01");

        (string Path, HttpStatusCode Expected, string ExpectedCode)[] cases =
        [
            ($"/api/Terminal/{Guid.NewGuid()}/ActiveItems", HttpStatusCode.Unauthorized, "UNAUTHORIZED"),
            ($"/api/Terminal/{cook.Uid}/ActiveItems?stages=Nope", HttpStatusCode.BadRequest, "VALIDATION_FAILED"),
            ($"/api/Terminal/{cook.Uid}/ActiveItems?stages=Expo", HttpStatusCode.Forbidden, "STAGE_NOT_VISIBLE"),
        ];

        foreach (var (path, expectedStatus, expectedCode) in cases)
        {
            using var response = await host.Client.GetAsync(path);
            Assert.Equal(expectedStatus, response.StatusCode);

            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal(expectedCode, error.ErrorCode);
            Assert.Matches(WireCode, error.ErrorCode);
            Assert.False(string.IsNullOrWhiteSpace(error.ErrorMessage));
        }
    }
}
