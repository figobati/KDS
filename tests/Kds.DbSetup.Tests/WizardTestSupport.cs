namespace Kds.DbSetup.Tests;

using Kds.DbSetup.ViewModels;
using Kds.Infrastructure.Setup;
using Xunit;

/// <summary>12 项检测报告造数（设计 §11.3：Error = 1/2/3/5/7，Warn = 4/8/9/10/11/12，Info = 6）。</summary>
internal static class ReportBuilder
{
    public static DbProbeReport Healthy(params (string Code, string Level)[] overrides)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (code, level) in overrides)
        {
            map[code] = level;
        }

        var checks = new List<DbProbeCheck>();
        foreach (var definition in DbProbeCatalog.Items)
        {
            var level = map.TryGetValue(definition.Code, out var overridden)
                ? overridden
                : (definition.No == 6 ? DbProbeLevels.Info : DbProbeLevels.Ok);
            checks.Add(new DbProbeCheck
            {
                No = definition.No,
                Code = definition.Code,
                Level = level,
                Title = definition.Title,
                Measured = "measured-" + definition.No,
                Message = "message-" + definition.No,
            });
        }

        return new DbProbeReport
        {
            TestedAt = new DateTimeOffset(2026, 12, 29, 16, 30, 45, TimeSpan.FromHours(8)),
            DurationMs = 321,
            Summary = new DbProbeSummary(
                checks.Count(c => c.Level == DbProbeLevels.Error),
                checks.Count(c => c.Level == DbProbeLevels.Warn),
                checks.Count(c => c.Level == DbProbeLevels.Ok)),
            Checks = checks,
        };
    }
}

internal sealed class FakeProbeRunner(List<string> log) : IDbProbeRunner
{
    private readonly Queue<DbProbeReport> _queued = new();

    public List<(DbProbeRequest Request, DbProbeOptions Options)> Calls { get; } = [];

    public DbProbeReport DefaultReport { get; set; } = ReportBuilder.Healthy();

    public void Enqueue(DbProbeReport report) => _queued.Enqueue(report);

    public Task<DbProbeReport> ProbeAsync(
        DbProbeRequest request, DbProbeOptions options, CancellationToken cancellationToken = default)
    {
        log.Add("Probe");
        Calls.Add((request, options));
        var report = _queued.Count > 0 ? _queued.Dequeue() : DefaultReport;
        return Task.FromResult(report);
    }
}

internal sealed class FakeBootstrapRunner(List<string> log) : IDbBootstrapRunner
{
    public int RunCount { get; private set; }

    public int EnableRcsiCount { get; private set; }

    public int SetSimpleCount { get; private set; }

    public List<BootstrapRequest> Requests { get; } = [];

    public Func<BootstrapRequest, CancellationToken, Task<BootstrapResult>>? RunHandler { get; set; }

    public Task<BootstrapResult> RunAsync(BootstrapRequest request, CancellationToken cancellationToken = default)
    {
        RunCount++;
        Requests.Add(request);
        log.Add("Bootstrap");
        return RunHandler is not null
            ? RunHandler(request, cancellationToken)
            : Task.FromResult(BuildResult(request, success: true));
    }

    public Task<BootstrapActionRecord> EnableRcsiAsync(
        DbProbeRequest request, BootstrapOptions? options = null, CancellationToken cancellationToken = default)
    {
        EnableRcsiCount++;
        log.Add("EnableRcsi");
        return Task.FromResult(new BootstrapActionRecord
        {
            Success = true,
            Executed = true,
            Code = "ENABLE_RCSI",
            Database = request.Database ?? string.Empty,
            Sql = "ALTER DATABASE [x] SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE",
            Message = "已开启读已提交快照",
            ElapsedMs = 15,
        });
    }

    public Task<BootstrapActionRecord> SetSimpleAsync(
        DbProbeRequest request, BootstrapOptions? options = null, CancellationToken cancellationToken = default)
    {
        SetSimpleCount++;
        log.Add("SetSimple");
        return Task.FromResult(new BootstrapActionRecord
        {
            Success = true,
            Executed = true,
            Code = "SET_RECOVERY_SIMPLE",
            Database = request.Database ?? string.Empty,
            Sql = "ALTER DATABASE [x] SET RECOVERY SIMPLE",
            Message = "已改为简单模式",
            ElapsedMs = 15,
        });
    }

    /// <summary>默认成功结果：6 步全 Success + 复检通过（同步把进度事件回报给调用方）。</summary>
    public static BootstrapResult BuildResult(BootstrapRequest request, bool success, string? errorMessage = null)
    {
        var steps = new List<BootstrapStepResult>();
        foreach (var definition in BootstrapSteps.All)
        {
            request.ProgressCallback?.Report(new SetupProgress(
                definition.StepNo, definition.Code, definition.Name, BootstrapStepStates.Running));
            var state = success || definition.StepNo < 6
                ? BootstrapStepStates.Success
                : BootstrapStepStates.Failed;
            request.ProgressCallback?.Report(new SetupProgress(
                definition.StepNo, definition.Code, definition.Name, state, ElapsedMs: 12));
            steps.Add(new BootstrapStepResult
            {
                StepNo = definition.StepNo,
                Code = definition.Code,
                Name = definition.Name,
                State = state,
                Message = state == BootstrapStepStates.Failed ? errorMessage : null,
                ElapsedMs = 12,
                ErrorCode = state == BootstrapStepStates.Failed ? BootstrapErrorCodes.SeedFailed : null,
            });
        }

        return new BootstrapResult
        {
            Success = success,
            InitMode = request.InitMode,
            Provider = request.Connection.Provider ?? KdsApiProviderNames.SqlServer,
            Database = request.Connection.Database ?? "kds.db",
            ErrorCode = success ? null : BootstrapErrorCodes.SeedFailed,
            ErrorMessage = success ? null : errorMessage,
            Steps = steps,
            Probe = ReportBuilder.Healthy(),
            Recheck = new BootstrapRecheckResult
            {
                Applicable = true,
                RcsiOn = true,
                RecoveryModel = "SIMPLE",
                Passed = true,
            },
            ExecutedSql = success ? ["CREATE DATABASE [Kds_S001]"] : [],
            StartedAt = new DateTimeOffset(2026, 12, 29, 16, 30, 45, TimeSpan.FromHours(8)),
            FinishedAt = new DateTimeOffset(2026, 12, 29, 16, 30, 50, TimeSpan.FromHours(8)),
            LogPath = success ? @"C:\KdsTestData\logs\setup\db-setup-20261229-163050.log" : string.Empty,
        };
    }
}

internal sealed class FakeServiceControl(List<string> log) : IServiceControl
{
    public List<string> Calls { get; } = [];

    public string State { get; set; } = SetupServiceStates.Running;

    public bool StopWaitSucceeds { get; set; } = true;

    public bool StartWaitSucceeds { get; set; } = true;

    public bool ThrowOnStart { get; set; }

    public Task<string> GetStatusAsync(string serviceName, CancellationToken cancellationToken = default)
    {
        Calls.Add("GetStatus");
        log.Add("GetStatus");
        return Task.FromResult(State);
    }

    public Task StopAsync(string serviceName, CancellationToken cancellationToken = default)
    {
        Calls.Add("Stop");
        log.Add("Stop");
        State = SetupServiceStates.Stopped;
        return Task.CompletedTask;
    }

    public Task StartAsync(string serviceName, CancellationToken cancellationToken = default)
    {
        Calls.Add("Start");
        log.Add("Start");
        if (ThrowOnStart)
        {
            throw new InvalidOperationException("服务启动被拒绝");
        }

        State = SetupServiceStates.Running;
        return Task.CompletedTask;
    }

    public Task<bool> WaitForStatusAsync(
        string serviceName, string targetState, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var call = "Wait" + targetState;
        Calls.Add(call);
        log.Add(call);
        var ok = targetState == SetupServiceStates.Stopped ? StopWaitSucceeds : StartWaitSucceeds;
        if (ok)
        {
            State = targetState;
        }

        return Task.FromResult(ok);
    }
}

internal sealed class FakeConnectionFileWriter(List<string> log) : IConnectionFileWriter
{
    public List<(string Path, ConnectionFile File, bool ApplyAcl)> Writes { get; } = [];

    public Exception? ThrowOnWrite { get; set; }

    public void Write(string path, ConnectionFile file, bool applyAcl = true)
    {
        log.Add("Write");
        if (ThrowOnWrite is not null)
        {
            throw ThrowOnWrite;
        }

        Writes.Add((path, file, applyAcl));
    }
}

internal sealed class FakePrompt : IUserPrompt
{
    public bool Answer { get; set; } = true;

    public List<string> Messages { get; } = [];

    public bool Confirm(string message)
    {
        Messages.Add(message);
        return Answer;
    }
}

/// <summary>测试时钟：固定 UTC 2026-12-29 08:30:45 +08:00（configuredAt 秒级带时区可精确断言）。</summary>
internal sealed class FixedClock : TimeProvider
{
    public static readonly DateTimeOffset UtcNow = new(2026, 12, 29, 8, 30, 45, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => UtcNow;

    public override TimeZoneInfo LocalTimeZone { get; } =
        TimeZoneInfo.CreateCustomTimeZone("UTC+8", TimeSpan.FromHours(8), "UTC+8", "UTC+8");
}

/// <summary>ViewModel 测试夹具（替身全注入；日志替身共享一个 <see cref="Log"/> 以断言调用序）。</summary>
internal sealed class Harness
{
    public const string DataRoot = @"C:\KdsTestData";

    public const string ConnectionPath = @"C:\KdsTestData\connection.json";

    public Harness(bool localKdsPortResponding = false)
    {
        Probe = new FakeProbeRunner(Log);
        Bootstrap = new FakeBootstrapRunner(Log);
        Service = new FakeServiceControl(Log);
        Writer = new FakeConnectionFileWriter(Log);
        Vm = new WizardViewModel(new WizardDependencies
        {
            Probe = Probe,
            Bootstrap = Bootstrap,
            ServiceControl = Service,
            ConnectionFileWriter = Writer,
            Prompt = Prompt,
            Environment = new WizardEnvironment
            {
                DataRoot = DataRoot,
                ConnectionFilePath = ConnectionPath,
                ServiceName = "KdsMaster",
                Clock = new FixedClock(),
            },
            CoordinationOptions = new SetupServiceCoordinationOptions
            {
                LocalPortRespondingProbe = _ => Task.FromResult(localKdsPortResponding),
                StopTimeout = TimeSpan.FromMilliseconds(50),
                StartTimeout = TimeSpan.FromMilliseconds(50),
            },
        });
    }

    public List<string> Log { get; } = [];

    public FakeProbeRunner Probe { get; }

    public FakeBootstrapRunner Bootstrap { get; }

    public FakeServiceControl Service { get; }

    public FakeConnectionFileWriter Writer { get; }

    public FakePrompt Prompt { get; } = new();

    public WizardViewModel Vm { get; }

    /// <summary>走 SQL Server + SqlLogin 到 S2 并填好合法参数（停在 ConnectionParams）。</summary>
    public void FillSqlServerForm()
    {
        Vm.Server = @".\SQLEXPRESS";
        Vm.Database = "Kds_S001";
        Vm.AuthMode = DbAuthModes.SqlLogin;
        Vm.User = "kds_user";
        Vm.Password = "S3cret!";
        Vm.RememberPassword = true;
    }

    /// <summary>S1 → S2（SQL Server 已选好参数）。</summary>
    public void SelectSqlServer()
    {
        Assert.True(Vm.SelectProvider(KdsApiProviderNames.SqlServer));
        FillSqlServerForm();
    }

    /// <summary>走到 S3（已跑完检测）。默认报告全 Ok/Info。</summary>
    public async Task GotoDetectAsync()
    {
        SelectSqlServer();
        Assert.True(await Vm.GoNextAsync());
        Assert.Equal(WizardStates.Detect, Vm.State);
    }

    /// <summary>走到 S4。</summary>
    public async Task GotoInitModeAsync()
    {
        await GotoDetectAsync();
        Assert.True(await Vm.GoNextAsync());
        Assert.Equal(WizardStates.InitMode, Vm.State);
    }

    /// <summary>走到 S4 并选好自动建库，准备执行。</summary>
    public async Task GotoInitModeWithAutoCreateAsync()
    {
        await GotoInitModeAsync();
        Assert.True(Vm.SetInitMode(DbProbeInitModes.AutoCreate));
    }
}
