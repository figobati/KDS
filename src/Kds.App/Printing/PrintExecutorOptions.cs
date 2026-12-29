namespace Kds.App.Printing;

using Kds.App.Core;

/// <summary>
/// 打印执行器启动配置（设计 §4.2 / §4.9）：<c>{ ServerBaseUrl, TerminalId, DeviceKey, PollIdleMs=1500 }</c>。
/// 纯逻辑、不碰 WPF。
/// </summary>
public sealed record PrintExecutorOptions
{
    /// <summary>Master 基地址（已规范化，无末尾斜杠）。</summary>
    public required string ServerBaseUrl { get; init; }

    /// <summary>执行终端 Uid（小写 D 格式）。</summary>
    public required string TerminalId { get; init; }

    /// <summary>DeviceKey 明文（空 = 不带头；不落日志）。</summary>
    public string DeviceKey { get; init; } = string.Empty;

    /// <summary>空闲轮询间隔（固定 1500ms，设计 §4.3）。</summary>
    public int PollIdleMs { get; init; } = 1500;

    /// <summary>
    /// 从 profile + CLI 覆盖构造执行器选项；
    /// <c>TerminalId</c> 为空/空白 → 返回 <see langword="null"/>（不启动执行器）。
    /// <c>--server</c> / <c>--terminal</c> 覆盖 profile；DeviceKeyProtected 解不了按空处理。
    /// </summary>
    public static PrintExecutorOptions? FromProfile(ScreenProfile? profile, string? serverOverride, Guid? terminalOverride)
    {
        if (profile is null)
        {
            return null;
        }

        string terminalId;
        if (terminalOverride is Guid cliTerminal && cliTerminal != Guid.Empty)
        {
            terminalId = cliTerminal.ToString("D");
        }
        else if (!string.IsNullOrWhiteSpace(profile.TerminalId) && Guid.TryParse(profile.TerminalId, out var profileTerminal) && profileTerminal != Guid.Empty)
        {
            terminalId = profileTerminal.ToString("D");
        }
        else
        {
            return null;
        }

        var server = !string.IsNullOrWhiteSpace(serverOverride) ? serverOverride : profile.ServerBaseUrl;
        var normalizedServer = ServerUrl.EnsureNormalized(server ?? string.Empty);

        var deviceKey = string.Empty;
        if (!string.IsNullOrWhiteSpace(profile.DeviceKeyProtected) &&
            DeviceKeyProtection.TryUnprotect(profile.DeviceKeyProtected, out var plain, out _))
        {
            deviceKey = plain ?? string.Empty;
        }

        return new PrintExecutorOptions
        {
            ServerBaseUrl = normalizedServer,
            TerminalId = terminalId,
            DeviceKey = deviceKey,
            PollIdleMs = 1500,
        };
    }
}
