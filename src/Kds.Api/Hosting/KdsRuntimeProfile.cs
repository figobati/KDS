namespace Kds.Api.Hosting;

using System.Text.Json;
using Microsoft.Extensions.Configuration;

/// <summary>运行 profile：由 SCM 拉起的 Windows 服务（Service）或开发/命令行控制台（Console）。</summary>
public enum KdsRuntimeProfileKind
{
    /// <summary>Windows 服务 profile：数据根 <c>%ProgramData%\Kds</c>。</summary>
    Service,

    /// <summary>控制台 profile：数据根 = exe 目录（开发现状）。</summary>
    Console,
}

/// <summary>profile 路径派生结果（全部为绝对路径）。</summary>
public sealed class KdsRuntimePaths
{
    /// <summary>解析后的运行 profile。</summary>
    public required KdsRuntimeProfileKind Profile { get; init; }

    /// <summary>exe 目录（<see cref="AppContext.BaseDirectory"/>）。</summary>
    public required string BaseDirectory { get; init; }

    /// <summary>数据根：Service=<c>%ProgramData%\Kds</c>；Console=exe 目录。</summary>
    public required string DataRoot { get; init; }

    /// <summary>数据库缺省路径（相对 <c>Kds:DatabasePath</c> 按 DataRoot 解析）。</summary>
    public required string DatabasePath { get; init; }

    /// <summary>备份根（<c>Kds:BackupPath</c> 缺省 <c>&lt;DataRoot&gt;\backup</c>）。</summary>
    public required string BackupPath { get; init; }

    /// <summary>文件日志根（<c>Kds:LogsPath</c> 缺省 <c>&lt;DataRoot&gt;\logs</c>）。</summary>
    public required string LogsPath { get; init; }

    /// <summary>站点配置文件（<c>Kds:SiteConfigPath</c> 缺省 <c>&lt;DataRoot&gt;\config\kds.json</c>）。</summary>
    public required string SiteConfigPath { get; init; }

    /// <summary>崩溃日志目录（<c>&lt;LogsPath&gt;\crash</c>）。</summary>
    public string CrashPath => Path.Combine(LogsPath, "crash");
}

/// <summary>
/// 运行 profile 解析 + 路径派生（架构方案 v2-windows-service-wpf-shell §3.1.2）。
/// </summary>
public static class KdsRuntimeProfile
{
    /// <summary>配置键：运行 profile（<c>Auto|Service|Console</c>，只在引导配置生效）。</summary>
    public const string RuntimeProfileKey = "Kds:RuntimeProfile";

    /// <summary>配置键：数据根。</summary>
    public const string DataRootKey = "Kds:DataRoot";

    /// <summary>配置键：站点配置文件路径。</summary>
    public const string SiteConfigPathKey = "Kds:SiteConfigPath";

    /// <summary>配置值：自动（SCM 拉起则 Service，否则 Console）。</summary>
    public const string AutoValue = "Auto";

    /// <summary>配置值：Windows 服务。</summary>
    public const string ServiceValue = "Service";

    /// <summary>配置值：控制台。</summary>
    public const string ConsoleValue = "Console";

    /// <summary>数据根目录名（<c>%ProgramData%\Kds</c>）。</summary>
    public const string DataRootFolderName = "Kds";

    /// <summary>
    /// 解析运行 profile：<c>Auto</c>（缺省）= 由 <paramref name="isWindowsService"/> 决定；
    /// 显式 <c>Service</c>/<c>Console</c> 优先。
    /// </summary>
    /// <param name="configured"><c>Kds:RuntimeProfile</c> 原始值。</param>
    /// <param name="isWindowsService">是否由 SCM 拉起（<c>WindowsServiceHelpers.IsWindowsService()</c>）。</param>
    public static KdsRuntimeProfileKind ResolveProfile(string? configured, bool isWindowsService)
    {
        var value = string.IsNullOrWhiteSpace(configured) ? AutoValue : configured.Trim();
        if (string.Equals(value, AutoValue, StringComparison.OrdinalIgnoreCase))
        {
            return isWindowsService ? KdsRuntimeProfileKind.Service : KdsRuntimeProfileKind.Console;
        }

        if (string.Equals(value, ServiceValue, StringComparison.OrdinalIgnoreCase))
        {
            return KdsRuntimeProfileKind.Service;
        }

        if (string.Equals(value, ConsoleValue, StringComparison.OrdinalIgnoreCase))
        {
            return KdsRuntimeProfileKind.Console;
        }

        throw new InvalidOperationException(
            $"Kds:RuntimeProfile 非法：'{configured}'（允许 Auto | Service | Console）。");
    }

    /// <summary>按 profile 与配置派生全部路径（§3.1.2 路径派生表）。</summary>
    /// <param name="profile">已解析的运行 profile。</param>
    /// <param name="baseDirectory">exe 目录。</param>
    /// <param name="dataRoot"><c>Kds:DataRoot</c>（可选；相对按 exe 目录解析）。</param>
    /// <param name="databasePath"><c>Kds:DatabasePath</c>（可选；相对按 DataRoot 解析）。</param>
    /// <param name="logsPath"><c>Kds:LogsPath</c>（可选；相对按 DataRoot 解析）。</param>
    /// <param name="backupPath"><c>Kds:BackupPath</c>（可选；相对按 DataRoot 解析）。</param>
    /// <param name="siteConfigPath"><c>Kds:SiteConfigPath</c>（可选；相对按 exe 目录解析）。</param>
    public static KdsRuntimePaths DerivePaths(
        KdsRuntimeProfileKind profile,
        string baseDirectory,
        string? dataRoot = null,
        string? databasePath = null,
        string? logsPath = null,
        string? backupPath = null,
        string? siteConfigPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);

        var baseDir = Path.GetFullPath(baseDirectory);

        var root = string.IsNullOrWhiteSpace(dataRoot)
            ? profile == KdsRuntimeProfileKind.Service
                ? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    DataRootFolderName)
                : baseDir
            : ResolveAgainst(baseDir, dataRoot.Trim());

        var db = string.IsNullOrWhiteSpace(databasePath)
            ? Path.Combine(root, "data", "kds.db")
            : ResolveAgainst(root, databasePath.Trim());

        var logs = string.IsNullOrWhiteSpace(logsPath)
            ? Path.Combine(root, "logs")
            : ResolveAgainst(root, logsPath.Trim());

        var backup = string.IsNullOrWhiteSpace(backupPath)
            ? Path.Combine(root, "backup")
            : ResolveAgainst(root, backupPath.Trim());

        var site = string.IsNullOrWhiteSpace(siteConfigPath)
            ? Path.Combine(root, "config", "kds.json")
            : ResolveAgainst(baseDir, siteConfigPath.Trim());

        return new KdsRuntimePaths
        {
            Profile = profile,
            BaseDirectory = baseDir,
            DataRoot = root,
            DatabasePath = db,
            LogsPath = logs,
            BackupPath = backup,
            SiteConfigPath = site,
        };
    }

    /// <summary>相对路径按 <paramref name="anchor"/> 解析；绝对路径原样规范化。</summary>
    /// <param name="anchor">锚目录（绝对）。</param>
    /// <param name="path">绝对或相对路径。</param>
    public static string ResolveAgainst(string anchor, string path)
    {
        var full = Path.IsPathRooted(path) ? path : Path.Combine(anchor, path);
        return Path.GetFullPath(full);
    }
}

/// <summary>
/// 站点配置层 <c>&lt;DataRoot&gt;\config\kds.json</c> 的装载（§3.1.3）。
/// </summary>
/// <remarks>
/// 引导键 <c>Kds:RuntimeProfile</c> / <c>Kds:DataRoot</c> / <c>Kds:SiteConfigPath</c> 只在引导配置生效，
/// 站点文件里即使出现也会被剥掉（防自指）。
/// </remarks>
public static class KdsSiteConfig
{
    /// <summary>站点文件里出现也不生效的引导键。</summary>
    public static readonly string[] BootstrapKeys =
    [
        KdsRuntimeProfile.RuntimeProfileKey,
        KdsRuntimeProfile.DataRootKey,
        KdsRuntimeProfile.SiteConfigPathKey,
    ];

    /// <summary>
    /// 装载站点配置为扁平键值（<c>Kds:Port</c> 这类），剔除引导键；文件不存在返回空集合。
    /// </summary>
    /// <param name="siteConfigPath">站点配置文件绝对路径。</param>
    /// <returns>可直接交给 <c>AddInMemoryCollection</c> 的键值对。</returns>
    /// <exception cref="InvalidOperationException">文件存在但 JSON 非法。</exception>
    public static IReadOnlyList<KeyValuePair<string, string?>> LoadFlattened(string? siteConfigPath)
    {
        if (string.IsNullOrWhiteSpace(siteConfigPath) || !File.Exists(siteConfigPath))
        {
            return [];
        }

        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var stream = File.OpenRead(siteConfigPath);
            using var document = JsonDocument.Parse(stream, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            Flatten(document.RootElement, prefix: string.Empty, map);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException(
                $"站点配置 JSON 非法：{siteConfigPath}（{exception.Message}）",
                exception);
        }

        foreach (var key in BootstrapKeys)
        {
            map.Remove(key);
        }

        return [.. map];
    }

    private static void Flatten(JsonElement element, string prefix, Dictionary<string, string?> map)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    var key = string.IsNullOrEmpty(prefix) ? property.Name : $"{prefix}:{property.Name}";
                    Flatten(property.Value, key, map);
                }

                break;

            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    Flatten(item, $"{prefix}:{index}", map);
                    index++;
                }

                break;

            case JsonValueKind.String:
                map[prefix] = element.GetString();
                break;

            case JsonValueKind.Number:
                map[prefix] = element.GetRawText();
                break;

            case JsonValueKind.True:
                map[prefix] = bool.TrueString;
                break;

            case JsonValueKind.False:
                map[prefix] = bool.FalseString;
                break;

            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                break;
        }
    }
}
