using System.Text.RegularExpressions;

namespace Kds.App.Core;

/// <summary>Kds.App 进程退出码（设计 §3.3）。</summary>
public static class ExitCodes
{
    /// <summary>正常退出。</summary>
    public const int Ok = 0;

    /// <summary>未预期的致命错误（未处理异常、配置读取失败等）。</summary>
    public const int FatalError = 1;

    /// <summary>命令行参数非法。</summary>
    public const int InvalidCommandLine = 2;

    /// <summary>WebView2 Runtime 缺失或初始化失败。</summary>
    public const int WebView2Missing = 3;
}

/// <summary>Kds.App 运行模式（单 exe 三模式，设计 §3.3）。</summary>
public enum AppMode
{
    /// <summary>作业屏 kiosk。</summary>
    Screen,

    /// <summary>管理端普通窗口。</summary>
    Admin,

    /// <summary>屏配置向导（原生 WPF）。</summary>
    Setup,
}

/// <summary>profile 命名与缺省值口径（设计 §3.3 / §3.4）。</summary>
public static class ProfileRules
{
    /// <summary>screen 模式缺省 profile 名。</summary>
    public const string DefaultProfile = "screen-1";

    /// <summary>缺省 Master 地址。</summary>
    public const string DefaultServerBaseUrl = "http://localhost:5000";

    private static readonly Regex NamePattern = new(@"^[a-z0-9][a-z0-9-]{0,31}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>profile 名是否匹配 <c>[a-z0-9][a-z0-9-]{0,31}</c>。</summary>
    public static bool IsValidName(string? name) => !string.IsNullOrEmpty(name) && NamePattern.IsMatch(name);

    /// <summary>校验 profile 名；合法返回 null，否则返回中文原因。</summary>
    public static string? ValidateName(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return "profile 名不能为空";
        }

        if (!IsValidName(name))
        {
            return $"profile 名非法：{name}（需匹配 [a-z0-9][a-z0-9-]{{0,31}}）";
        }

        return null;
    }
}

/// <summary>已校验的命令行参数（设计 §3.3）。</summary>
public sealed record CliOptions
{
    public AppMode Mode { get; init; } = AppMode.Screen;

    /// <summary>--profile 原始名；未指定为 null。</summary>
    public string? Profile { get; init; }

    /// <summary>--monitor 原始取值（1 基序号或 \\.\DISPLAYn）；未指定为 null。</summary>
    public string? Monitor { get; init; }

    /// <summary>已规范化的 --server；未指定为 null。</summary>
    public string? Server { get; init; }

    /// <summary>--terminal 覆盖值；未指定为 null。</summary>
    public Guid? Terminal { get; init; }

    /// <summary>--windowed（仅 screen）。</summary>
    public bool Windowed { get; init; }

    /// <summary>--devtools。</summary>
    public bool Devtools { get; init; }

    /// <summary>screen 模式生效的 profile 名（缺省 screen-1）；admin 返回 null；setup 返回预填值（可能为 null）。</summary>
    public string? EffectiveProfile => Mode switch
    {
        AppMode.Screen => Profile ?? ProfileRules.DefaultProfile,
        AppMode.Admin => null,
        _ => Profile,
    };
}

/// <summary>命令行解析结果：成功带 Options，失败带中文 Error。</summary>
public sealed record CliParseResult(CliOptions? Options, string? Error)
{
    public bool IsValid => Options is not null;

    public static CliParseResult Success(CliOptions options) => new(options, null);

    public static CliParseResult Fail(string error) => new(null, error);
}

/// <summary>命令行解析器（设计 §3.3，纯逻辑、可单测）。</summary>
public static class CliParser
{
    public static CliParseResult Parse(IReadOnlyList<string> args)
    {
        var mode = AppMode.Screen;
        string? profile = null;
        string? monitor = null;
        string? server = null;
        Guid? terminal = null;
        var windowed = false;
        var devtools = false;

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i] ?? string.Empty;
            if (arg.Length == 0)
            {
                return CliParseResult.Fail("命令行包含空参数");
            }

            var name = arg;
            string? inline = null;
            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                var eq = arg.IndexOf('=');
                if (eq > 2)
                {
                    name = arg[..eq];
                    inline = arg[(eq + 1)..];
                }
            }

            switch (name)
            {
                case "--windowed":
                    if (inline is not null)
                    {
                        return CliParseResult.Fail("--windowed 不接受取值");
                    }

                    windowed = true;
                    break;

                case "--devtools":
                    if (inline is not null)
                    {
                        return CliParseResult.Fail("--devtools 不接受取值");
                    }

                    devtools = true;
                    break;

                case "--mode":
                    if (!TryTakeValue("--mode", inline, args, ref i, out var modeValue, out var modeError))
                    {
                        return CliParseResult.Fail(modeError!);
                    }

                    switch (modeValue!.ToLowerInvariant())
                    {
                        case "screen":
                            mode = AppMode.Screen;
                            break;
                        case "admin":
                            mode = AppMode.Admin;
                            break;
                        case "setup":
                            mode = AppMode.Setup;
                            break;
                        default:
                            return CliParseResult.Fail($"未知 --mode：{modeValue}（可选 screen|admin|setup）");
                    }

                    break;

                case "--profile":
                    if (!TryTakeValue("--profile", inline, args, ref i, out var profileValue, out var profileError))
                    {
                        return CliParseResult.Fail(profileError!);
                    }

                    var nameError = ProfileRules.ValidateName(profileValue);
                    if (nameError is not null)
                    {
                        return CliParseResult.Fail(nameError);
                    }

                    profile = profileValue;
                    break;

                case "--monitor":
                    if (!TryTakeValue("--monitor", inline, args, ref i, out var monitorValue, out var monitorError))
                    {
                        return CliParseResult.Fail(monitorError!);
                    }

                    if (!MonitorSelection.TryParse(monitorValue, out _, out var selectorError))
                    {
                        return CliParseResult.Fail(selectorError!);
                    }

                    monitor = monitorValue!.Trim();
                    break;

                case "--server":
                    if (!TryTakeValue("--server", inline, args, ref i, out var serverValue, out var serverError))
                    {
                        return CliParseResult.Fail(serverError!);
                    }

                    if (!ServerUrl.TryNormalize(serverValue, out var normalizedServer, out var urlError))
                    {
                        return CliParseResult.Fail($"--server 非法：{urlError}");
                    }

                    server = normalizedServer;
                    break;

                case "--terminal":
                    if (!TryTakeValue("--terminal", inline, args, ref i, out var terminalValue, out var terminalError))
                    {
                        return CliParseResult.Fail(terminalError!);
                    }

                    if (!Guid.TryParse(terminalValue, out var terminalGuid))
                    {
                        return CliParseResult.Fail($"--terminal 不是合法 GUID：{terminalValue}");
                    }

                    terminal = terminalGuid;
                    break;

                default:
                    return CliParseResult.Fail($"未知参数：{arg}");
            }
        }

        if (mode != AppMode.Screen)
        {
            if (windowed)
            {
                return CliParseResult.Fail("--windowed 仅适用于 screen 模式");
            }

            if (monitor is not null)
            {
                return CliParseResult.Fail("--monitor 仅适用于 screen 模式");
            }

            if (terminal is not null)
            {
                return CliParseResult.Fail("--terminal 仅适用于 screen 模式");
            }
        }

        return CliParseResult.Success(new CliOptions
        {
            Mode = mode,
            Profile = profile,
            Monitor = monitor,
            Server = server,
            Terminal = terminal,
            Windowed = windowed,
            Devtools = devtools,
        });
    }

    private static bool TryTakeValue(string option, string? inline, IReadOnlyList<string> args, ref int index, out string? value, out string? error)
    {
        if (inline is not null)
        {
            value = inline;
            error = null;
        }
        else if (index + 1 < args.Count)
        {
            index++;
            value = args[index];
            error = null;
        }
        else
        {
            value = null;
            error = $"{option} 缺少取值";
        }

        if (error is null && string.IsNullOrEmpty(value))
        {
            error = $"{option} 取值不能为空";
        }

        return error is null;
    }
}
