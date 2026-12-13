namespace Kds.Api.Tests;

using System.Net;
using System.Text;
using Kds.Api.Hosting;
using Xunit;

/// <summary>
/// 作业屏可视化闭环的「可复现验收检查」：原型静态托管 + 开发期 CORS + 页面已接上三个终端端点。
/// </summary>
/// <remarks>
/// 走的还是真宿主（<see cref="KdsApiTestHost"/>：真 Kestrel + 真 SQLite 迁移 + 真种子），
/// 断言的都是「浏览器实际能拿到什么」，不是内部实现细节。
/// </remarks>
public sealed class PrototypeHostingTests
{
    /// <summary>种子「大厅综合屏」终端 <c>Uid</c>（<c>SeedIdentifiers.TerminalConfig("SCR-ALL-01")</c>）。</summary>
    private const string HallTerminalId = "2cc4e7cb-dc62-5a7b-80ee-d6242bca3f9a";

    /// <summary>静态根探测契约：沿目录树向上找到含 <c>app.html</c> 的 <c>docs/ProtoType</c>。</summary>
    [Fact]
    public void Static_root_resolves_to_a_directory_that_actually_has_app_html()
    {
        var root = PrototypeStaticSite.ResolveRoot(null, AppContext.BaseDirectory);

        Assert.NotNull(root);
        Assert.True(File.Exists(Path.Combine(root!, PrototypeStaticSite.EntryFile)), "resolved root must contain app.html");
        Assert.True(Directory.Exists(Path.Combine(root!, "css")), "resolved root must contain the css/ dependencies");
    }

    /// <summary>浏览器打开 <c>http://localhost:5000/app.html</c> 拿到的就是接了 API 的那一页。</summary>
    [Fact]
    public async Task Prototype_page_is_served_and_wired_to_the_terminal_api()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        using var response = await host.Client.GetAsync("/app.html");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);

        var html = Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync());

        // 数据接入层的三个动作都在页面上
        Assert.Contains("/ActiveItems", html, StringComparison.Ordinal);
        Assert.Contains("/Bump", html, StringComparison.Ordinal);
        Assert.Contains("/Undo", html, StringComparison.Ordinal);

        // 默认终端 = 种子「大厅综合屏」，且只在这一个常量里写死
        Assert.Contains(HallTerminalId, html, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(html, HallTerminalId));
    }

    /// <summary>页面的相对依赖（css / js）同样能拿到，否则浏览器里是白页。</summary>
    [Fact]
    public async Task Prototype_dependencies_are_served_with_their_real_content_types()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var css = await host.Client.GetAsync("/css/app.css");
        Assert.Equal(HttpStatusCode.OK, css.StatusCode);
        Assert.Equal("text/css", css.Content.Headers.ContentType?.MediaType);
        Assert.True((await css.Content.ReadAsByteArrayAsync()).Length > 1000);

        var script = await host.Client.GetAsync("/js/i18n.js");
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        Assert.Contains("javascript", script.Content.Headers.ContentType?.MediaType ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>根路径走默认文件（<c>UseDefaultFiles</c>），不是 404。</summary>
    [Fact]
    public async Task Root_path_falls_back_to_the_prototype_index()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        using var response = await host.Client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
    }

    /// <summary>开发期 CORS：带 Origin 的浏览器请求拿得到 <c>Access-Control-Allow-Origin: *</c>。</summary>
    [Fact]
    public async Task Api_answers_cross_origin_browser_calls()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/Terminal/{HallTerminalId}/ActiveItems");
        request.Headers.Add("Origin", "http://localhost:8080");

        using var response = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.TryGetValues("Access-Control-Allow-Origin", out var origins));
        Assert.Contains("*", origins!);
    }

    /// <summary>预检（OPTIONS + 自定义头）也要放行，否则 <c>POST /Bump</c> 的 <c>Content-Type: application/json</c> 会被拦。</summary>
    [Fact]
    public async Task Api_preflight_allows_post_with_json_content_type()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        using var request = new HttpRequestMessage(HttpMethod.Options, $"/api/Terminal/{HallTerminalId}/Bump");
        request.Headers.Add("Origin", "http://localhost:8080");
        request.Headers.Add("Access-Control-Request-Method", "POST");
        request.Headers.Add("Access-Control-Request-Headers", "content-type");

        using var response = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.True(response.Headers.TryGetValues("Access-Control-Allow-Methods", out var methods));
        Assert.Contains(methods!, m => m.Contains("POST", StringComparison.OrdinalIgnoreCase));
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = text.IndexOf(value, StringComparison.Ordinal);
        while (index >= 0)
        {
            count++;
            index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal);
        }

        return count;
    }
}
