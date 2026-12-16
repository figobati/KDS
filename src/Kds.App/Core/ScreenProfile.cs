using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Kds.App.Core;

/// <summary>屏 profile（设计 §3.4）。JSON PascalCase，字段顺序与契约示例一致。</summary>
public sealed class ScreenProfile
{
    /// <summary>当前 schema 版本。</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>
    /// schema 版本：缺省 0（JSON 缺字段时保持 0 → 校验拒绝；合法 profile 必须显式写 1）。
    /// </summary>
    public int SchemaVersion { get; set; }

    public string Profile { get; set; } = string.Empty;

    public string ServerBaseUrl { get; set; } = ProfileRules.DefaultServerBaseUrl;

    public string? MonitorDeviceName { get; set; }

    public int? MonitorIndex { get; set; }

    public bool Fullscreen { get; set; } = true;

    public bool Kiosk { get; set; } = true;

    public string? TerminalId { get; set; }

    public string? DeviceKeyProtected { get; set; } = string.Empty;

    public string? Operator { get; set; } = string.Empty;

    public int? PollMilliseconds { get; set; }
}

/// <summary>profile 校验（纯逻辑）。</summary>
public static class ProfileValidator
{
    /// <summary>校验 profile 字段；返回空列表表示合法。</summary>
    public static IReadOnlyList<string> Validate(ScreenProfile? profile, string expectedName)
    {
        var errors = new List<string>();
        if (profile is null)
        {
            errors.Add("profile 内容为空");
            return errors;
        }

        if (profile.SchemaVersion != ScreenProfile.CurrentSchemaVersion)
        {
            errors.Add($"SchemaVersion 必须为 {ScreenProfile.CurrentSchemaVersion}（实际为 {profile.SchemaVersion}）");
        }

        if (!ProfileRules.IsValidName(profile.Profile))
        {
            errors.Add($"Profile 名非法：\"{profile.Profile}\"（需匹配 [a-z0-9][a-z0-9-]{{0,31}}）");
        }
        else if (!string.Equals(profile.Profile, expectedName, StringComparison.Ordinal))
        {
            errors.Add($"Profile 与文件名不一致（文件名 {expectedName}，内容 {profile.Profile}）");
        }

        if (!ServerUrl.TryNormalize(profile.ServerBaseUrl, out _, out var urlError))
        {
            errors.Add($"ServerBaseUrl 非法：{urlError}");
        }

        if (!string.IsNullOrWhiteSpace(profile.MonitorDeviceName) && !MonitorSelection.IsDeviceName(profile.MonitorDeviceName))
        {
            errors.Add($"MonitorDeviceName 格式非法：{profile.MonitorDeviceName}（需形如 \\\\.\\DISPLAY1）");
        }

        if (profile.MonitorIndex is < 1)
        {
            errors.Add($"MonitorIndex 必须 >= 1（实际为 {profile.MonitorIndex}）");
        }

        if (!string.IsNullOrWhiteSpace(profile.TerminalId) && !Guid.TryParse(profile.TerminalId, out _))
        {
            errors.Add($"TerminalId 不是合法 GUID：{profile.TerminalId}");
        }

        return errors;
    }
}

/// <summary>profile 加载状态。</summary>
public enum ProfileLoadStatus
{
    /// <summary>加载并校验通过。</summary>
    Loaded,

    /// <summary>文件不存在（screen 模式直接进向导）。</summary>
    NotFound,

    /// <summary>JSON 非法或字段校验失败（弹原生错误框：路径 + 原因）。</summary>
    Invalid,
}

/// <summary>profile 加载结果。</summary>
public sealed record ProfileLoadResult(ProfileLoadStatus Status, ScreenProfile? Profile, string? Error, string Path);

/// <summary>
/// profile 文件存取：<c>%LOCALAPPDATA%\Kds\App\screens\&lt;profile&gt;.json</c>，
/// UTF-8 无 BOM、PascalCase、2 空格缩进、临时文件 + File.Move 原子替换（设计 §3.4）。
/// </summary>
public sealed class ProfileStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        IndentSize = 2,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = false,
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>缺省 profile 目录（%LOCALAPPDATA%\Kds\App\screens）。</summary>
    public static string DefaultScreensDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kds", "App", "screens");

    public ProfileStore(string? screensDirectory = null)
    {
        ScreensDirectory = string.IsNullOrWhiteSpace(screensDirectory) ? DefaultScreensDirectory : screensDirectory;
    }

    public string ScreensDirectory { get; }

    public string GetProfilePath(string profileName) => Path.Combine(ScreensDirectory, profileName + ".json");

    /// <summary>序列化为契约 JSON（PascalCase、2 空格缩进、不转义中文）。</summary>
    public static string Serialize(ScreenProfile profile) => JsonSerializer.Serialize(profile, SerializerOptions);

    /// <summary>解析并校验 JSON 文本；成功后 ServerBaseUrl 已规范化、TerminalId 已规范为小写 D 格式。</summary>
    public static ProfileLoadResult Parse(string path, string expectedName, string json)
    {
        ScreenProfile? profile;
        try
        {
            profile = JsonSerializer.Deserialize<ScreenProfile>(json, SerializerOptions);
        }
        catch (JsonException ex)
        {
            return new ProfileLoadResult(ProfileLoadStatus.Invalid, null, $"JSON 语法/类型错误：{ex.Message}", path);
        }

        if (profile is null)
        {
            return new ProfileLoadResult(ProfileLoadStatus.Invalid, null, "JSON 内容为空", path);
        }

        var errors = ProfileValidator.Validate(profile, expectedName);
        if (errors.Count > 0)
        {
            return new ProfileLoadResult(ProfileLoadStatus.Invalid, null, string.Join("；", errors), path);
        }

        if (ServerUrl.TryNormalize(profile.ServerBaseUrl, out var normalizedServer, out _))
        {
            profile.ServerBaseUrl = normalizedServer;
        }

        if (!string.IsNullOrWhiteSpace(profile.TerminalId) && Guid.TryParse(profile.TerminalId, out var terminalGuid))
        {
            profile.TerminalId = terminalGuid.ToString("D");
        }

        return new ProfileLoadResult(ProfileLoadStatus.Loaded, profile, null, path);
    }

    /// <summary>读取 profile：缺失 → NotFound；JSON 非法/字段非法 → Invalid。</summary>
    public ProfileLoadResult Load(string profileName)
    {
        var path = GetProfilePath(profileName);
        try
        {
            if (!File.Exists(path))
            {
                return new ProfileLoadResult(ProfileLoadStatus.NotFound, null, null, path);
            }

            var json = File.ReadAllText(path, Encoding.UTF8);
            return Parse(path, profileName, json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new ProfileLoadResult(ProfileLoadStatus.Invalid, null, $"读取失败：{ex.Message}", path);
        }
    }

    /// <summary>校验后原子落盘：先写同目录临时文件，再 File.Move 覆盖目标。</summary>
    public void Save(ScreenProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var nameError = ProfileRules.ValidateName(profile.Profile);
        if (nameError is not null)
        {
            throw new ArgumentException(nameError, nameof(profile));
        }

        var errors = ProfileValidator.Validate(profile, profile.Profile);
        if (errors.Count > 0)
        {
            throw new ArgumentException(string.Join("；", errors), nameof(profile));
        }

        var path = GetProfilePath(profile.Profile);
        Directory.CreateDirectory(ScreensDirectory);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, Serialize(profile), Utf8NoBom);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch
            {
                // 清理临时文件失败不影响原始异常
            }

            throw;
        }
    }

    /// <summary>下一个空闲 screen-N（1 起，取最小未占用序号）。</summary>
    public string FindNextFreeProfileName(int maxScan = 9999)
    {
        for (var n = 1; n <= maxScan; n++)
        {
            var candidate = $"screen-{n}";
            if (!File.Exists(GetProfilePath(candidate)))
            {
                return candidate;
            }
        }

        return $"screen-{maxScan + 1}";
    }
}
