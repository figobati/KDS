namespace Kds.DbSetup.ViewModels;

using Kds.DbSetup.Core;
using Kds.Infrastructure.Setup;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// 12 项检测（卡9 <c>DbProbeService</c>）的薄适配口——ViewModel 单测注入替身，生产走 <c>Services.DbProbeRunner</c>。
/// </summary>
public interface IDbProbeRunner
{
    /// <summary>跑一次只读检测（§11.3）。</summary>
    /// <param name="request">连接参数。</param>
    /// <param name="options">超时 / 模式 / DataRoot。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<DbProbeReport> ProbeAsync(DbProbeRequest request, DbProbeOptions options, CancellationToken cancellationToken = default);
}

/// <summary>
/// 建库/迁移/种子（卡10 <c>DbBootstrapService</c>）的薄适配口——ViewModel 单测注入替身。
/// </summary>
public interface IDbBootstrapRunner
{
    /// <summary>六步自动建库 / 已有库分支（§11.4 / §11.5）。</summary>
    /// <param name="request">建库请求。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<BootstrapResult> RunAsync(BootstrapRequest request, CancellationToken cancellationToken = default);

    /// <summary>#11 一键开启 RCSI（S3 的 Warn 写动作，§11.3）。</summary>
    /// <param name="request">连接参数。</param>
    /// <param name="options">选项。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<BootstrapActionRecord> EnableRcsiAsync(
        DbProbeRequest request, BootstrapOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>#12 一键改为简单模式（S3 的 Warn 写动作，§11.3）。</summary>
    /// <param name="request">连接参数。</param>
    /// <param name="options">选项。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<BootstrapActionRecord> SetSimpleAsync(
        DbProbeRequest request, BootstrapOptions? options = null, CancellationToken cancellationToken = default);
}

/// <summary><c>connection.json</c> 写入口（卡8 <c>ConnectionFileStore.Write</c> 的薄适配口，测试断言写入次数）。</summary>
public interface IConnectionFileWriter
{
    /// <summary>原子写 + ACL（§10.4）。</summary>
    /// <param name="path">目标文件绝对路径。</param>
    /// <param name="file">文件模型（密码已加密）。</param>
    /// <param name="applyAcl">是否写后收紧 ACL。</param>
    void Write(string path, ConnectionFile file, bool applyAcl = true);
}

/// <summary>确认框（S4 执行前「将停止 KdsMaster 服务并修改数据库配置…」）。</summary>
public interface IUserPrompt
{
    /// <summary>是/否确认。</summary>
    /// <param name="message">提示文案。</param>
    bool Confirm(string message);
}

/// <summary>向导运行环境（数据根 / connection.json 路径 / 服务名 / 时钟）。</summary>
public sealed record WizardEnvironment
{
    /// <summary>数据根（Service profile = <c>%ProgramData%\Kds</c>）。</summary>
    public string DataRoot { get; init; } = WizardPaths.DefaultDataRoot;

    /// <summary><c>connection.json</c> 路径；留空 = <c>&lt;DataRoot&gt;\connection.json</c>。</summary>
    public string ConnectionFilePath { get; init; } = string.Empty;

    /// <summary>Master 服务名（<c>KdsMaster</c>）。</summary>
    public string ServiceName { get; init; } = ConnectionFileStore.MasterServiceName;

    /// <summary><c>configuredBy</c>（DbSetup = <c>SETUP-TOOL</c>）。</summary>
    public string ConfiguredBy { get; init; } = ConnectionFile.ConfiguredBySetupTool;

    /// <summary>时钟（configuredAt 秒级带时区；测试注入固定时钟）。</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>实际写入路径。</summary>
    public string EffectiveConnectionFilePath => string.IsNullOrWhiteSpace(ConnectionFilePath)
        ? WizardPaths.ResolveConnectionFilePath(DataRoot)
        : ConnectionFilePath;
}

/// <summary>ViewModel 依赖集合（全部可注入替身 → 纯逻辑可单测）。</summary>
public sealed record WizardDependencies
{
    /// <summary>12 项检测。</summary>
    public required IDbProbeRunner Probe { get; init; }

    /// <summary>建库/迁移/种子 + 一键动作。</summary>
    public required IDbBootstrapRunner Bootstrap { get; init; }

    /// <summary>KdsMaster 服务控制（卡10 <c>IServiceControl</c>）。</summary>
    public required IServiceControl ServiceControl { get; init; }

    /// <summary><c>connection.json</c> 写入。</summary>
    public required IConnectionFileWriter ConnectionFileWriter { get; init; }

    /// <summary>确认框。</summary>
    public required IUserPrompt Prompt { get; init; }

    /// <summary>运行环境。</summary>
    public WizardEnvironment Environment { get; init; } = new();

    /// <summary>服务协同日志（缺省 <see cref="NullLogger{T}"/>）。</summary>
    public ILogger<SetupServiceCoordinator>? CoordinatorLogger { get; init; }

    /// <summary>服务协同选项（超时 / 本机端口探测注入；缺省 30s 超时 + 探 127.0.0.1:5000）。</summary>
    public SetupServiceCoordinationOptions? CoordinationOptions { get; init; }

    /// <summary>UI 同步上下文（WPF 用 Dispatcher 上下文；测试为 <see langword="null"/> → 进度回调同步应用）。</summary>
    public SynchronizationContext? UiContext { get; init; }
}

/// <summary>12 项检测结果行（界面直接绑定）。</summary>
/// <param name="No">序号 1..12（SQLite 1..2）。</param>
/// <param name="Code">Code。</param>
/// <param name="Level">Ok / Error / Warn / Info。</param>
/// <param name="Title">中文标题。</param>
/// <param name="Measured">实测值。</param>
/// <param name="Message">可读提示。</param>
/// <param name="Detail">技术细节（脱敏）。</param>
public sealed record ProbeCheckRow(
    int No, string Code, string Level, string Title, string Measured, string Message, string? Detail)
{
    /// <summary>C-02 样式图标：✓ / ✗ / ⚠ / ℹ。</summary>
    public string StatusText => Level switch
    {
        DbProbeLevels.Ok => "✓",
        DbProbeLevels.Error => "✗",
        DbProbeLevels.Warn => "⚠",
        _ => "ℹ",
    };

    /// <summary>「实测 {Measured}」展示串。</summary>
    public string MeasuredText => string.IsNullOrWhiteSpace(Measured) ? string.Empty : $"实测 {Measured}";
}

/// <summary>执行页 6 行进度（设计 §11.4：等待 / 执行中 / ✓ / 跳过 / ✗）。</summary>
public sealed class BootstrapStepRow : ObservableObject
{
    private string _state = BootstrapStepStates.Pending;
    private string? _message;
    private long _elapsedMs;

    /// <summary>按步骤定义建一行（初始 Pending）。</summary>
    /// <param name="stepNo">步骤序号 1..6。</param>
    /// <param name="code">步骤 Code。</param>
    /// <param name="name">步骤中文名。</param>
    public BootstrapStepRow(int stepNo, string code, string name)
    {
        StepNo = stepNo;
        Code = code;
        Name = name;
    }

    /// <summary>步骤序号（1..6）。</summary>
    public int StepNo { get; }

    /// <summary>步骤 Code。</summary>
    public string Code { get; }

    /// <summary>步骤中文名。</summary>
    public string Name { get; }

    /// <summary>见 <see cref="BootstrapStepStates"/>。</summary>
    public string State
    {
        get => _state;
        set
        {
            if (SetProperty(ref _state, value))
            {
                OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    /// <summary>进度/失败提示。</summary>
    public string? Message
    {
        get => _message;
        set => SetProperty(ref _message, value);
    }

    /// <summary>耗时毫秒。</summary>
    public long ElapsedMs
    {
        get => _elapsedMs;
        set
        {
            if (SetProperty(ref _elapsedMs, value))
            {
                OnPropertyChanged(nameof(ElapsedText));
            }
        }
    }

    /// <summary>等待 / 执行中 / ✓ / 跳过 / ✗。</summary>
    public string StatusText => State switch
    {
        BootstrapStepStates.Pending => "等待",
        BootstrapStepStates.Running => "执行中",
        BootstrapStepStates.Success => "✓",
        BootstrapStepStates.Skipped => "跳过",
        BootstrapStepStates.Failed => "✗",
        _ => State,
    };

    /// <summary>耗时展示串（未结束为空）。</summary>
    public string ElapsedText => ElapsedMs > 0 ? $"{ElapsedMs} ms" : string.Empty;

    /// <summary>回到初始 Pending。</summary>
    public void Reset()
    {
        State = BootstrapStepStates.Pending;
        Message = null;
        ElapsedMs = 0;
    }
}

/// <summary>S4「执行计划」一行（设计 §11.2 S4 的 4 个复选项 = 将要做的事；<see cref="Included"/> 表示本次是否会做）。</summary>
/// <param name="Text">文案。</param>
/// <param name="Included">本次执行是否会做（自动建库全做；使用已有库只做迁移 + 种子）。</param>
public sealed record PlanItem(string Text, bool Included);
