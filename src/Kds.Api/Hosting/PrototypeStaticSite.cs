namespace Kds.Api.Hosting;

using Kds.Api.Configuration;
using Kds.Infrastructure.I18n;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;

/// <summary>
/// 作业屏原型（<c>docs/ProtoType</c>）的静态托管：让浏览器直接打开 <c>http://localhost:5000/app.html</c>。
/// </summary>
/// <remarks>
/// <para>
/// <b>只加不改</b>：本类只在宿主装配阶段往管道里插 <c>UseDefaultFiles</c> / <c>UseStaticFiles</c>，
/// 不触碰任何 API 端点的语义与错误码；找不到原型目录时整段跳过（服务照跑，<c>/app.html</c> 就是 404）。
/// </para>
/// <para>
/// <b>解析顺序（架构方案 §3.6 / D14）</b>：显式配置 <c>Kds:StaticRoot</c>（相对按 exe 目录）→
/// <c>&lt;exe 目录&gt;\prototype</c>（随发布复制，含 <c>app.html</c>）→ 沿目录树向上找 <c>docs/ProtoType/app.html</c>（开发）。
/// <c>/admin</c> 与 <c>/admin/</c> 302 → <c>/admin.html</c>（保留 query，仅宿主层）。
/// </para>
/// </remarks>
public static class PrototypeStaticSite
{
    /// <summary>原型入口文件名（探测存在性用）。</summary>
    public const string EntryFile = "app.html";

    /// <summary>管理端入口（<c>/admin</c> 别名重定向目标）。</summary>
    public const string AdminEntryFile = "admin.html";

    /// <summary>发布布局下随二进制复制的原型目录名。</summary>
    public const string PublishedPrototypeFolder = "prototype";

    /// <summary>原型目录相对仓库根的路径片段。</summary>
    private static readonly string[] RelativeSegments = ["docs", "ProtoType"];

    /// <summary>向上探测的最大层数（bin/Release/net10.0 → 仓库根约 5 层，留余量）。</summary>
    private const int MaxDepth = 8;

    /// <summary>
    /// 解析原型目录的绝对路径。
    /// </summary>
    /// <param name="configured">显式配置的目录（<c>Kds:StaticRoot</c>；相对按 exe 目录解析）；空 = 自动探测。</param>
    /// <param name="contentRootPath">宿主内容根（通常是 exe 目录）。</param>
    /// <returns>含 <see cref="EntryFile"/> 的绝对目录；找不到返回 <see langword="null"/>。</returns>
    public static string? ResolveRoot(string? configured, string? contentRootPath)
    {
        var baseDirectory = string.IsNullOrWhiteSpace(contentRootPath)
            ? AppContext.BaseDirectory
            : contentRootPath;

        if (!string.IsNullOrWhiteSpace(configured))
        {
            var anchored = Path.IsPathRooted(configured)
                ? configured
                : Path.Combine(baseDirectory, configured);
            var full = Path.GetFullPath(anchored);
            return HasEntry(full) ? full : null;
        }

        // 发布布局：<exe>\prototype（csproj Content CopyToPublishDirectory，不进 bin）
        foreach (var start in CandidateStarts(contentRootPath))
        {
            var prototype = Path.Combine(Path.GetFullPath(start), PublishedPrototypeFolder);
            if (HasEntry(prototype))
            {
                return Path.GetFullPath(prototype);
            }
        }

        // 开发期：沿目录树向上找 docs/ProtoType/app.html
        foreach (var start in CandidateStarts(contentRootPath))
        {
            var found = ProbeUpwards(start);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>
    /// 把原型目录挂成静态站点（入口 <c>app.html</c>，<c>/</c> 落到 <c>index.html</c>），
    /// 并注册 <c>/admin</c> / <c>/admin/</c> → <c>/admin.html</c> 的 302 别名。
    /// </summary>
    /// <param name="app">已装配的宿主。</param>
    /// <param name="options">宿主参数。</param>
    /// <returns>实际挂载的绝对目录；未挂载返回 <see langword="null"/>。</returns>
    public static string? MapPrototypeSite(this WebApplication app, KdsApiOptions options)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(options);

        if (!options.ServeStaticFiles)
        {
            app.Logger.LogInformation("原型静态托管：已按配置关闭（Kds:ServeStaticFiles=false）");
            return null;
        }

        // PRD §13.8.1 ② 的管理端地址口径：/admin 与 /admin/ → 302 /admin.html（保留 query）
        app.Use(AdminAliasRedirectAsync);

        var root = ResolveRoot(options.StaticRootPath, options.ContentRootPath);
        if (root is null)
        {
            app.Logger.LogWarning(
                "原型静态托管：未找到 {Entry}（contentRoot={ContentRoot}，已探测 prototype/ 与 docs/ProtoType），/app.html 将返回 404；" +
                "可用 Kds:StaticRoot 显式指定目录",
                EntryFile,
                options.ContentRootPath);
            return null;
        }

        var provider = new PhysicalFileProvider(root);

        // 原型的相对引用（css/、js/）都相对该目录，所以两份中间件的 FileProvider 同一个根
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = provider });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = provider,
            ServeUnknownFileTypes = false,
            OnPrepareResponse = context => context.Context.Response.Headers.CacheControl = "no-cache",
        });

        // 三语语言包只读静态托管（前端卡 §8.5：管理端三语页面直接消费 docs/Design/lang → /lang/*.json，不另抄译文）。
        // 仅只读静态文件，不新增 API、不触碰任何判定逻辑；找不到语言包目录时跳过（页面回退显示 key 并记入缺失表）。
        var langRoot = new LanguagePackCatalog(options.I18nPackDir).PackDirectory;
        if (langRoot is not null)
        {
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = new PhysicalFileProvider(langRoot),
                RequestPath = "/lang",
                ServeUnknownFileTypes = false,
                OnPrepareResponse = context => context.Context.Response.Headers.CacheControl = "no-cache",
            });
        }

        app.Logger.LogInformation("原型静态托管：root={Root}（入口 /{Entry}，别名 /admin → /{Admin}）", root, EntryFile, AdminEntryFile);
        return root;
    }

    private static Task AdminAliasRedirectAsync(HttpContext context, RequestDelegate next)
    {
        if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
        {
            var path = context.Request.Path;
            if (path.Equals("/admin", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/admin/", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.Redirect("/" + AdminEntryFile + context.Request.QueryString.Value, permanent: false);
                return Task.CompletedTask;
            }
        }

        return next(context);
    }

    private static IEnumerable<string> CandidateStarts(string? contentRootPath)
    {
        if (!string.IsNullOrWhiteSpace(contentRootPath))
        {
            yield return contentRootPath;
        }

        yield return AppContext.BaseDirectory;
        yield return Directory.GetCurrentDirectory();
    }

    private static string? ProbeUpwards(string start)
    {
        var current = new DirectoryInfo(Path.GetFullPath(start));
        for (var depth = 0; current is not null && depth < MaxDepth; depth++, current = current.Parent)
        {
            var candidate = Path.Combine([current.FullName, .. RelativeSegments]);
            if (HasEntry(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return null;
    }

    private static bool HasEntry(string directory)
    {
        try
        {
            return Directory.Exists(directory) && File.Exists(Path.Combine(directory, EntryFile));
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
