namespace Kds.Infrastructure.Setup;

using System.ComponentModel;
using System.Net.Http;
using System.Runtime.Versioning;
using System.ServiceProcess;
using Microsoft.Extensions.Logging;

/// <summary>Windows 服务状态字符串闭集（<c>IServiceControl</c> 返回值；<see cref="NotInstalled"/> 表示未安装）。</summary>
public static class SetupServiceStates
{
    /// <summary>服务未安装（或非 Windows 平台）。</summary>
    public const string NotInstalled = "NotInstalled";

    /// <summary>运行中。</summary>
    public const string Running = "Running";

    /// <summary>已停止。</summary>
    public const string Stopped = "Stopped";

    /// <summary>正在启动。</summary>
    public const string StartPending = "StartPending";

    /// <summary>正在停止。</summary>
    public const string StopPending = "StopPending";

    /// <summary>已暂停。</summary>
    public const string Paused = "Paused";

    /// <summary>未知状态（查询失败）。</summary>
    public const string Unknown = "Unknown";
}

/// <summary>
/// Windows 服务控制抽象（设计 §11.8 / B109）：生产实现 <see cref="SetupServiceControl"/> 包 <c>ServiceController</c>；
/// 测试注入记录调用序的替身。
/// </summary>
public interface IServiceControl
{
    /// <summary>查询服务当前状态（见 <see cref="SetupServiceStates"/>；未安装返回 <see cref="SetupServiceStates.NotInstalled"/>）。</summary>
    /// <param name="serviceName">服务名（如 <c>KdsMaster</c>）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<string> GetStatusAsync(string serviceName, CancellationToken cancellationToken = default);

    /// <summary>发出「停止」命令（不等待到位；等待由 <see cref="WaitForStatusAsync"/> 负责，B109 序列 Stop → WaitStopped）。</summary>
    /// <param name="serviceName">服务名。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task StopAsync(string serviceName, CancellationToken cancellationToken = default);

    /// <summary>发出「启动」命令（不等待到位；等待由 <see cref="WaitForStatusAsync"/> 负责，B109 序列 Start → WaitRunning）。</summary>
    /// <param name="serviceName">服务名。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task StartAsync(string serviceName, CancellationToken cancellationToken = default);

    /// <summary>等待服务到达目标状态；超时返回 <see langword="false"/>。</summary>
    /// <param name="serviceName">服务名。</param>
    /// <param name="targetState">目标状态（见 <see cref="SetupServiceStates"/>）。</param>
    /// <param name="timeout">等待超时。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<bool> WaitForStatusAsync(
        string serviceName, string targetState, TimeSpan timeout, CancellationToken cancellationToken = default);
}

/// <summary>
/// <c>KdsMaster</c> 服务控制（设计 §11.8，§11.1）：Windows 用 <c>System.ServiceProcess.ServiceController</c> 查询/停/启；
/// 非 Windows 平台一律视为「未安装」（跳过停/启，配置保存后手动重启）。
/// </summary>
public sealed class SetupServiceControl : IServiceControl
{
    /// <inheritdoc />
    public Task<string> GetStatusAsync(string serviceName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        return Task.FromResult(OperatingSystem.IsWindows() ? GetStatusWindows(serviceName) : SetupServiceStates.NotInstalled);
    }

    /// <inheritdoc />
    public Task StopAsync(string serviceName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        if (OperatingSystem.IsWindows())
        {
            StopWindows(serviceName);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StartAsync(string serviceName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        if (OperatingSystem.IsWindows())
        {
            StartWindows(serviceName);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<bool> WaitForStatusAsync(
        string serviceName, string targetState, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        return Task.FromResult(
            OperatingSystem.IsWindows() && WaitWindows(serviceName, targetState, timeout));
    }

    [SupportedOSPlatform("windows")]
    private static string GetStatusWindows(string serviceName)
    {
        try
        {
            using var controller = new ServiceController(serviceName);
            return MapStatus(controller.Status);
        }
        catch (InvalidOperationException)
        {
            return SetupServiceStates.NotInstalled;
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1060)
        {
            return SetupServiceStates.NotInstalled;
        }
        catch (Exception)
        {
            return SetupServiceStates.Unknown;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void StopWindows(string serviceName)
    {
        using var controller = new ServiceController(serviceName);
        controller.Refresh();
        if (controller.Status is ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending)
        {
            return;
        }

        controller.Stop();
    }

    [SupportedOSPlatform("windows")]
    private static void StartWindows(string serviceName)
    {
        using var controller = new ServiceController(serviceName);
        controller.Refresh();
        if (controller.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending)
        {
            return;
        }

        controller.Start();
    }

    [SupportedOSPlatform("windows")]
    private static bool WaitWindows(string serviceName, string targetState, TimeSpan timeout)
    {
        try
        {
            using var controller = new ServiceController(serviceName);
            controller.WaitForStatus(ToControllerStatus(targetState), timeout);
            return true;
        }
        catch (System.ServiceProcess.TimeoutException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static string MapStatus(ServiceControllerStatus status) => status switch
    {
        ServiceControllerStatus.Running => SetupServiceStates.Running,
        ServiceControllerStatus.Stopped => SetupServiceStates.Stopped,
        ServiceControllerStatus.StartPending => SetupServiceStates.StartPending,
        ServiceControllerStatus.StopPending => SetupServiceStates.StopPending,
        ServiceControllerStatus.Paused => SetupServiceStates.Paused,
        _ => SetupServiceStates.Unknown,
    };

    [SupportedOSPlatform("windows")]
    private static ServiceControllerStatus ToControllerStatus(string state) => state switch
    {
        SetupServiceStates.Running => ServiceControllerStatus.Running,
        SetupServiceStates.Stopped => ServiceControllerStatus.Stopped,
        SetupServiceStates.Paused => ServiceControllerStatus.Paused,
        SetupServiceStates.StartPending => ServiceControllerStatus.StartPending,
        SetupServiceStates.StopPending => ServiceControllerStatus.StopPending,
        _ => ServiceControllerStatus.Stopped,
    };
}

/// <summary>服务启停协同选项（超时 / 未安装时本机端口探测注入）。</summary>
public sealed record SetupServiceCoordinationOptions
{
    /// <summary>等停超时（缺省 30 秒，§11.8）。</summary>
    public TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>等启超时（缺省 30 秒，§11.8）。</summary>
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 未安装服务时探测本机是否已有 Kds 在运行（§11.8 第 5 条：有响应 → 阻断执行）；
    /// 缺省探 <c>http://127.0.0.1:5000/</c>；测试注入返回固定值。
    /// </summary>
    public Func<CancellationToken, Task<bool>>? LocalPortRespondingProbe { get; init; }
}

/// <summary>停→改→启协同结果（B109）。</summary>
public sealed record SetupServiceCoordinationResult
{
    /// <summary>整体是否成功（停或启失败、修改失败均为 <see langword="false"/>）。</summary>
    public required bool Success { get; init; }

    /// <summary>服务名。</summary>
    public required string ServiceName { get; init; }

    /// <summary>进入时的服务状态（见 <see cref="SetupServiceStates"/>）。</summary>
    public required string InitialState { get; init; }

    /// <summary>结束时的服务状态（未知为 <see langword="null"/>）。</summary>
    public string? FinalState { get; init; }

    /// <summary>服务是否已安装。</summary>
    public bool ServiceInstalled { get; init; }

    /// <summary>原本是否 Running（本工具停的才必须启回）。</summary>
    public bool WasRunning { get; init; }

    /// <summary>是否由本工具停止。</summary>
    public bool StoppedBySetup { get; init; }

    /// <summary>是否已启回 Running。</summary>
    public bool StartedBack { get; init; }

    /// <summary>修改阶段（建库/迁移/写 connection.json）是否已执行成功。</summary>
    public bool ModifyExecuted { get; init; }

    /// <summary>修改阶段是否失败。</summary>
    public bool ModifyFailed { get; init; }

    /// <summary>启回服务是否失败（此时库/配置已好，只差服务）。</summary>
    public bool StartFailed { get; init; }

    /// <summary>是否中止（停止超时 / 未安装但本机已有 Kds 在跑）——中止时不执行修改、不写文件。</summary>
    public bool Aborted { get; init; }

    /// <summary>非阻断提示（未安装 / 原本 Stopped 不自动启）。</summary>
    public string? Warning { get; init; }

    /// <summary>失败原因（已脱敏；成功为 <see langword="null"/>）。</summary>
    public string? ErrorMessage { get; init; }
}

/// <summary>Done 页「手动启动 KdsMaster 服务」按钮结果（Q10）。</summary>
public sealed record SetupServiceStartResult
{
    /// <summary>是否启动成功或已在运行。</summary>
    public required bool Success { get; init; }

    /// <summary>调用时是否已在运行（无需启动）。</summary>
    public required bool AlreadyRunning { get; init; }

    /// <summary>剩余状态（见 <see cref="SetupServiceStates"/>）。</summary>
    public required string State { get; init; }

    /// <summary>可读提示。</summary>
    public string? Message { get; init; }
}

/// <summary>
/// 与 Windows 服务 <c>KdsMaster</c> 的「停 → 改 → 启」协同（设计 §11.8 / §13 B109）。
/// </summary>
/// <remarks>
/// <para>
/// 序列：<c>GetStatus → (Running 时) Stop → WaitStopped → 修改（建库 + 写 connection.json）→ Start → WaitRunning</c>。
/// </para>
/// <para>
/// <b>Q10 默认</b>：原本 <c>Stopped</c> → 不自动启动（Done 页给 <see cref="StartServiceAsync"/> 按钮）；
/// 原本 <c>Running</c>（本工具停的）→ <b>必须启回</b>（即使修改阶段失败也尝试启回；启回失败显式报）。
/// </para>
/// <para>
/// 未安装服务 → 跳过停/启并在结果 <see cref="SetupServiceCoordinationResult.Warning"/> 标注；
/// 但若探测到 <c>http://127.0.0.1:5000</c> 有响应（Console/开发实例占用），按 §11.8 第 5 条阻断执行。
/// </para>
/// </remarks>
public sealed class SetupServiceCoordinator(IServiceControl serviceControl, ILogger<SetupServiceCoordinator> logger)
{
    /// <summary>默认服务名（<c>KdsMaster</c>）。</summary>
    public const string DefaultServiceName = ConnectionFileStore.MasterServiceName;

    /// <summary>未安装服务时的本机运行探测地址（§11.8 第 5 条）。</summary>
    public const string LocalKdsProbeUrl = "http://127.0.0.1:5000/";

    /// <summary>执行「停 → 改 → 启」协同。</summary>
    /// <param name="serviceName">服务名（<c>KdsMaster</c>）。</param>
    /// <param name="modifyAsync">修改阶段（建库/迁移/种子 + 写 connection.json + ACL）；中止时不会调用。</param>
    /// <param name="options">超时 / 端口探测注入；缺省 30s 超时。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<SetupServiceCoordinationResult> RunAsync(
        string serviceName,
        Func<CancellationToken, Task> modifyAsync,
        SetupServiceCoordinationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        ArgumentNullException.ThrowIfNull(modifyAsync);
        options ??= new SetupServiceCoordinationOptions();

        var initialState = await serviceControl.GetStatusAsync(serviceName, cancellationToken).ConfigureAwait(false);

        if (string.Equals(initialState, SetupServiceStates.NotInstalled, StringComparison.Ordinal))
        {
            if (await IsLocalKdsRespondingAsync(options, cancellationToken).ConfigureAwait(false))
            {
                const string blocked = "检测到 Kds 正在运行，请先关闭后再修改数据库配置";
                logger.LogWarning("{Message}", blocked);
                return new SetupServiceCoordinationResult
                {
                    Success = false,
                    ServiceName = serviceName,
                    InitialState = initialState,
                    ServiceInstalled = false,
                    Aborted = true,
                    ErrorMessage = blocked,
                };
            }

            var notInstalledModify = await TryModifyAsync(modifyAsync, cancellationToken).ConfigureAwait(false);
            const string notInstalledWarning = "未检测到 KdsMaster 服务（可能是开发/控制台运行），配置保存后请手动重启";
            logger.LogWarning("{Warning}", notInstalledWarning);
            return new SetupServiceCoordinationResult
            {
                Success = notInstalledModify.Ok,
                ServiceName = serviceName,
                InitialState = initialState,
                ServiceInstalled = false,
                ModifyExecuted = notInstalledModify.Ok,
                ModifyFailed = !notInstalledModify.Ok,
                Warning = notInstalledWarning,
                ErrorMessage = notInstalledModify.Error,
            };
        }

        if (string.Equals(initialState, SetupServiceStates.Stopped, StringComparison.Ordinal))
        {
            // Q10：原本 Stopped → 不自动启动（尊重手动停服），执行完仍保持 Stopped
            var stoppedModify = await TryModifyAsync(modifyAsync, cancellationToken).ConfigureAwait(false);
            const string stoppedWarning = "服务当前是停止状态，完成后请自行启动（不自动启动）";
            logger.LogInformation("KdsMaster 原本为 Stopped：仅执行修改阶段，不自动启动。");
            return new SetupServiceCoordinationResult
            {
                Success = stoppedModify.Ok,
                ServiceName = serviceName,
                InitialState = initialState,
                FinalState = SetupServiceStates.Stopped,
                ServiceInstalled = true,
                WasRunning = false,
                StoppedBySetup = false,
                StartedBack = false,
                ModifyExecuted = stoppedModify.Ok,
                ModifyFailed = !stoppedModify.Ok,
                Warning = stoppedWarning,
                ErrorMessage = stoppedModify.Error,
            };
        }

        // Running（或 Pending/Paused 等活动态）：本工具停 → 改 → 必须启回
        var wasRunning = string.Equals(initialState, SetupServiceStates.Running, StringComparison.Ordinal);
        await serviceControl.StopAsync(serviceName, cancellationToken).ConfigureAwait(false);
        var stopped = await serviceControl
            .WaitForStatusAsync(serviceName, SetupServiceStates.Stopped, options.StopTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (!stopped)
        {
            const string stopTimeoutMessage = "服务停止超时，请先在服务管理器停止 KdsMaster 后重试";
            logger.LogError("{Message}", stopTimeoutMessage);
            return new SetupServiceCoordinationResult
            {
                Success = false,
                ServiceName = serviceName,
                InitialState = initialState,
                FinalState = SetupServiceStates.Running,
                ServiceInstalled = true,
                WasRunning = wasRunning,
                StoppedBySetup = false,
                Aborted = true,
                ErrorMessage = stopTimeoutMessage,
            };
        }

        var modify = await TryModifyAsync(modifyAsync, cancellationToken).ConfigureAwait(false);

        var started = false;
        string? startError = null;
        try
        {
            await serviceControl.StartAsync(serviceName, cancellationToken).ConfigureAwait(false);
            started = await serviceControl
                .WaitForStatusAsync(serviceName, SetupServiceStates.Running, options.StartTimeout, cancellationToken)
                .ConfigureAwait(false);
            if (!started)
            {
                startError = "等待服务进入 Running 超时";
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            startError = $"{exception.GetType().Name}: {exception.Message}";
        }

        var finalState = started ? SetupServiceStates.Running : null;

        string? error = modify.Ok ? null : modify.Error;
        var success = modify.Ok && started;
        if (!started)
        {
            const string startFailedMessage =
                "数据库已配置成功，但服务启动失败，请查看服务日志（%ProgramData%\\Kds\\logs\\app）并检查 KdsMaster 服务状态";
            error = string.IsNullOrEmpty(error)
                ? startFailedMessage
                : error + "；另外，" + startFailedMessage;
            if (!string.IsNullOrEmpty(startError))
            {
                error += $"（{startError}）";
            }
        }

        return new SetupServiceCoordinationResult
        {
            Success = success,
            ServiceName = serviceName,
            InitialState = initialState,
            FinalState = finalState,
            ServiceInstalled = true,
            WasRunning = wasRunning,
            StoppedBySetup = true,
            StartedBack = started,
            ModifyExecuted = modify.Ok,
            ModifyFailed = !modify.Ok,
            StartFailed = !started,
            ErrorMessage = error,
        };
    }

    /// <summary>Done 页手动「启动 KdsMaster 服务」（Q10）；已在运行视为成功（幂等）。</summary>
    /// <param name="serviceName">服务名。</param>
    /// <param name="timeout">等待 Running 超时（缺省 30 秒）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<SetupServiceStartResult> StartServiceAsync(
        string serviceName, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        var waitTimeout = timeout ?? TimeSpan.FromSeconds(30);
        var state = await serviceControl.GetStatusAsync(serviceName, cancellationToken).ConfigureAwait(false);
        if (string.Equals(state, SetupServiceStates.NotInstalled, StringComparison.Ordinal))
        {
            return new SetupServiceStartResult
            {
                Success = false,
                AlreadyRunning = false,
                State = state,
                Message = "未检测到 KdsMaster 服务",
            };
        }

        if (string.Equals(state, SetupServiceStates.Running, StringComparison.Ordinal))
        {
            return new SetupServiceStartResult
            {
                Success = true,
                AlreadyRunning = true,
                State = state,
                Message = "服务已在运行",
            };
        }

        try
        {
            await serviceControl.StartAsync(serviceName, cancellationToken).ConfigureAwait(false);
            var running = await serviceControl
                .WaitForStatusAsync(serviceName, SetupServiceStates.Running, waitTimeout, cancellationToken)
                .ConfigureAwait(false);
            return new SetupServiceStartResult
            {
                Success = running,
                AlreadyRunning = false,
                State = running
                    ? SetupServiceStates.Running
                    : (await TryGetStateAsync(serviceName, cancellationToken).ConfigureAwait(false) ?? SetupServiceStates.Unknown),
                Message = running ? "服务已启动" : "服务启动超时",
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new SetupServiceStartResult
            {
                Success = false,
                AlreadyRunning = false,
                State = SetupServiceStates.Unknown,
                Message = $"{exception.GetType().Name}: {exception.Message}",
            };
        }
    }

    private async Task<(bool Ok, string? Error)> TryModifyAsync(
        Func<CancellationToken, Task> modifyAsync, CancellationToken cancellationToken)
    {
        try
        {
            await modifyAsync(cancellationToken).ConfigureAwait(false);
            return (true, null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var error = $"{exception.GetType().Name}: {exception.Message}";
            logger.LogError("数据库配置修改阶段失败：{Error}", error);
            return (false, error);
        }
    }

    private async Task<string?> TryGetStateAsync(string serviceName, CancellationToken cancellationToken)
    {
        try
        {
            return await serviceControl.GetStatusAsync(serviceName, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return SetupServiceStates.Unknown;
        }
    }

    private static async Task<bool> IsLocalKdsRespondingAsync(
        SetupServiceCoordinationOptions options, CancellationToken cancellationToken)
    {
        if (options.LocalPortRespondingProbe is { } probe)
        {
            return await probe(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromMilliseconds(500) };
            using var request = new HttpRequestMessage(HttpMethod.Get, LocalKdsProbeUrl);
            using var response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }
}
