namespace Kds.DbSetup.Tests;

using System.IO;
using Kds.DbSetup.ViewModels;
using Kds.Infrastructure.Setup;
using Xunit;

/// <summary>
/// 路由自检-卡11 / 设计 §11.2 / §11.4 / §11.8 / B109 / B112：
/// 计划/执行页（保存 connection.json 时机、服务协同、取消、重试幂等、Done/Failed 页）。
/// </summary>
public sealed class WizardExecuteTests
{
    [Fact]
    public async Task S1ToS4_NeverWritesConnectionJson()
    {
        var h = new Harness();
        await h.GotoInitModeWithAutoCreateAsync();

        h.Prompt.Answer = false;
        await h.Vm.GoNextAsync(); // 确认被拒：不进 S5
        Assert.Equal(WizardStates.InitMode, h.Vm.State);

        Assert.Empty(h.Writer.Writes);
        Assert.Equal(0, h.Bootstrap.RunCount);
    }

    [Fact]
    public async Task S5_Success_Running_SequenceAndConnectionFile()
    {
        var h = new Harness();
        await h.GotoInitModeWithAutoCreateAsync();
        h.Log.Clear();

        Assert.True(await h.Vm.GoNextAsync());

        Assert.Equal(WizardStates.Done, h.Vm.State);
        Assert.Equal(
            ["GetStatus", "Stop", "WaitStopped", "Bootstrap", "Write", "Start", "WaitRunning"],
            h.Log);

        // 建库请求与表单一致 + 自动建库
        var request = Assert.Single(h.Bootstrap.Requests);
        Assert.Equal(DbProbeInitModes.AutoCreate, request.InitMode);
        Assert.Equal(@".\SQLEXPRESS", request.Connection.Server);
        Assert.Equal("Kds_S001", request.Connection.Database);
        Assert.Equal("S3cret!", request.Connection.Password);
        Assert.Equal(Harness.DataRoot, request.Options.DataRoot);

        // connection.json 仅此处写，且字段齐全
        var write = Assert.Single(h.Writer.Writes);
        Assert.Equal(Harness.ConnectionPath, write.Path);
        Assert.True(write.ApplyAcl);
        var file = write.File;
        Assert.Equal(ConnectionFile.CurrentSchemaVersion, file.SchemaVersion);
        Assert.Equal(KdsApiProviderNames.SqlServer, file.Provider);
        Assert.Equal(@".\SQLEXPRESS", file.Server);
        Assert.Equal("Kds_S001", file.Database);
        Assert.Equal(DbAuthModes.SqlLogin, file.AuthMode);
        Assert.Equal("kds_user", file.User);
        Assert.False(string.IsNullOrEmpty(file.PasswordProtected));
        Assert.True(DbConnectionProtection.TryUnprotect(file.PasswordProtected, out var plain, out _));
        Assert.Equal("S3cret!", plain);
        Assert.True(file.Encrypt);
        Assert.False(file.TrustServerCertificate);
        Assert.Equal(ConnectionFile.ConfiguredBySetupTool, file.ConfiguredBy);
        Assert.Equal("2026-12-29T16:30:45+08:00", file.ConfiguredAt);
        Assert.Null(file.SqlitePath);

        // 进度 6 行全 Success + Done 页信息
        Assert.Equal(6, h.Vm.Steps.Count);
        Assert.All(h.Vm.Steps, step => Assert.Equal(BootstrapStepStates.Success, step.State));
        Assert.Equal(@"C:\KdsTestData\logs\setup\db-setup-20261229-163050.log", h.Vm.LogPath);
        Assert.NotNull(h.Vm.Recheck);
        Assert.True(h.Vm.Recheck!.Passed);
        Assert.Null(h.Vm.FailureMessage);
        Assert.False(h.Vm.GoBack()); // Done 不可回退
    }

    [Fact]
    public async Task S5_Sqlite_WritesSqliteConnectionFile()
    {
        var h = new Harness();
        Assert.True(h.Vm.SelectProvider(KdsApiProviderNames.Sqlite));
        h.Vm.SqlitePath = @"custom\k.db";
        Assert.True(await h.Vm.GoNextAsync());
        Assert.True(await h.Vm.GoNextAsync());
        Assert.True(h.Vm.SetInitMode(DbProbeInitModes.AutoCreate));

        Assert.True(await h.Vm.GoNextAsync());
        Assert.Equal(WizardStates.Done, h.Vm.State);

        var file = Assert.Single(h.Writer.Writes).File;
        Assert.Equal(KdsApiProviderNames.Sqlite, file.Provider);
        Assert.Equal(@"custom\k.db", file.SqlitePath);
        Assert.Null(file.Server);
        Assert.Null(file.Database);
        Assert.Null(file.AuthMode);
        Assert.Null(file.User);
        Assert.Null(file.PasswordProtected);
        Assert.Equal("2026-12-29T16:30:45+08:00", file.ConfiguredAt);
    }

    [Fact]
    public async Task S5_BootstrapFailure_NoConnectionFile_StateFailed()
    {
        var h = new Harness();
        await h.GotoInitModeWithAutoCreateAsync();
        h.Bootstrap.RunHandler = (request, _) => Task.FromResult(
            FakeBootstrapRunner.BuildResult(request, success: false, errorMessage: "设置日志上限失败：拒绝访问"));

        Assert.False(await h.Vm.GoNextAsync());

        Assert.Equal(WizardStates.Failed, h.Vm.State);
        Assert.Empty(h.Writer.Writes);
        Assert.Contains("设置日志上限失败", h.Vm.FailureMessage);
        Assert.Equal(BootstrapStepStates.Failed, h.Vm.Steps[5].State);
        Assert.Equal(BootstrapStepStates.Success, h.Vm.Steps[0].State);
        Assert.Null(h.Vm.Recheck);
        Assert.Null(h.Vm.LogPath);
        Assert.NotNull(h.Vm.RetryHint);
        Assert.Contains("幂等", h.Vm.RetryHint);

        // 服务原本 Running：改失败也必须启回
        Assert.Contains("Start", h.Service.Calls);
        Assert.True(h.Vm.LastCoordinationResult!.StartedBack);
    }

    [Fact]
    public async Task S5_Failed_RetryIsIdempotent_ThenDone()
    {
        var h = new Harness();
        await h.GotoInitModeWithAutoCreateAsync();
        h.Bootstrap.RunHandler = (request, _) => Task.FromResult(
            FakeBootstrapRunner.BuildResult(request, success: false, errorMessage: "步骤③失败"));
        Assert.False(await h.Vm.GoNextAsync());
        Assert.Equal(WizardStates.Failed, h.Vm.State);

        // 修复后重试：同一请求（同 init mode / 同参数）幂等重跑，成功才写文件
        h.Bootstrap.RunHandler = null;
        Assert.True(await h.Vm.GoNextAsync());

        Assert.Equal(WizardStates.Done, h.Vm.State);
        Assert.Equal(2, h.Bootstrap.RunCount);
        Assert.Equal(h.Bootstrap.Requests[0].InitMode, h.Bootstrap.Requests[1].InitMode);
        Assert.Equal(h.Bootstrap.Requests[0].Connection.Server, h.Bootstrap.Requests[1].Connection.Server);
        Assert.All(h.Vm.Steps, step => Assert.Equal(BootstrapStepStates.Success, step.State));
        Assert.Single(h.Writer.Writes);
    }

    [Fact]
    public async Task S5_Failed_CanGoBackToS2_KeepsDatabaseNotDropped()
    {
        var h = new Harness();
        await h.GotoInitModeWithAutoCreateAsync();
        h.Bootstrap.RunHandler = (request, _) => Task.FromResult(
            FakeBootstrapRunner.BuildResult(request, success: false, errorMessage: "步骤③失败"));
        await h.Vm.GoNextAsync();
        Assert.Equal(WizardStates.Failed, h.Vm.State);

        Assert.True(h.Vm.GoBack());
        Assert.Equal(WizardStates.ConnectionParams, h.Vm.State);
        Assert.Null(h.Vm.Report);
        Assert.Null(h.Vm.SelectedInitMode);
        Assert.Equal(1, h.Bootstrap.RunCount); // 回退不重跑、不删库（无任何 DROP 调用面）
        Assert.Empty(h.Writer.Writes);
    }

    [Fact]
    public async Task S5_Execute_CannotGoBack()
    {
        var h = new Harness();
        await h.GotoInitModeWithAutoCreateAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Bootstrap.RunHandler = async (request, _) =>
        {
            entered.TrySetResult();
            await gate.Task;
            return FakeBootstrapRunner.BuildResult(request, success: true);
        };

        var running = h.Vm.GoNextAsync();
        await entered.Task;

        Assert.Equal(WizardStates.Execute, h.Vm.State);
        Assert.False(h.Vm.GoBack());
        Assert.Equal(WizardStates.Execute, h.Vm.State);
        Assert.False(h.Vm.CanGoBack);

        gate.SetResult();
        Assert.True(await running);
        Assert.Equal(WizardStates.Done, h.Vm.State);
    }

    [Fact]
    public async Task S5_Cancel_TakesEffectAtStepBoundary_NotDone_NoFile()
    {
        var h = new Harness();
        await h.GotoInitModeWithAutoCreateAsync();
        h.Bootstrap.RunHandler = (request, token) =>
        {
            var progress = request.ProgressCallback!;
            ReportStep(progress, 1, BootstrapStepStates.Running);
            ReportStep(progress, 1, BootstrapStepStates.Success);
            ReportStep(progress, 2, BootstrapStepStates.Running);

            h.Vm.RequestCancel(); // 步骤 2 执行中用户点取消：不中断当前步骤
            Assert.True(h.Vm.CancelRequested);
            Assert.Equal(WizardStates.Execute, h.Vm.State);

            ReportStep(progress, 2, BootstrapStepStates.Success); // 步骤 2 结束 → 边界生效
            token.ThrowIfCancellationRequested(); // 下一步开始前停止（不中断正在跑的步骤）
            return Task.FromResult(FakeBootstrapRunner.BuildResult(request, success: true));
        };

        Assert.False(await h.Vm.GoNextAsync());

        Assert.Equal(WizardStates.Cancelled, h.Vm.State);
        Assert.Empty(h.Writer.Writes); // 取消不写 connection.json
        Assert.Equal(BootstrapStepStates.Success, h.Vm.Steps[0].State);
        Assert.Equal(BootstrapStepStates.Success, h.Vm.Steps[1].State);
        Assert.All(h.Vm.Steps.Skip(2), step => Assert.Equal(BootstrapStepStates.Pending, step.State));
        Assert.Equal(1, h.Bootstrap.RunCount); // 不重跑、不删库
        Assert.Contains("Start", h.Service.Calls); // 原本 Running：取消后服务仍启回
    }

    [Fact]
    public async Task Cancel_OutsideExecute_HasNoEffect()
    {
        var h = new Harness();
        await h.GotoInitModeWithAutoCreateAsync();

        h.Vm.RequestCancel();
        Assert.False(h.Vm.CancelRequested);
        Assert.Equal(WizardStates.InitMode, h.Vm.State);
    }

    [Fact]
    public async Task S5_ServiceOriginallyStopped_DoesNotAutoStart_ManualStartButton()
    {
        var h = new Harness();
        h.Service.State = SetupServiceStates.Stopped;
        await h.GotoInitModeWithAutoCreateAsync();

        Assert.True(await h.Vm.GoNextAsync());

        Assert.Equal(WizardStates.Done, h.Vm.State);
        Assert.DoesNotContain("Stop", h.Service.Calls);
        Assert.DoesNotContain("Start", h.Service.Calls);
        Assert.False(h.Vm.LastCoordinationResult!.WasRunning);
        Assert.False(h.Vm.LastCoordinationResult!.StartedBack);
        Assert.Equal(SetupServiceStates.Stopped, h.Vm.LastCoordinationResult!.FinalState);
        Assert.Contains("请自行启动", h.Vm.ServiceWarning);
        Assert.True(h.Vm.CanStartMasterService);

        // Done 页手动按钮
        var start = await h.Vm.StartMasterServiceAsync();
        Assert.True(start.Success);
        Assert.False(start.AlreadyRunning);
        Assert.Contains("Start", h.Service.Calls);
        Assert.Contains("WaitRunning", h.Service.Calls);
        Assert.Equal(WizardStates.Done, h.Vm.State);
    }

    [Fact]
    public async Task S5_ServiceNotInstalled_SkipsStopAndStart_WithWarning()
    {
        var h = new Harness();
        h.Service.State = SetupServiceStates.NotInstalled;
        await h.GotoInitModeWithAutoCreateAsync();
        h.Log.Clear();

        Assert.True(await h.Vm.GoNextAsync());

        Assert.Equal(WizardStates.Done, h.Vm.State);
        Assert.Equal(["GetStatus", "Bootstrap", "Write"], h.Log);
        Assert.Contains("未检测到 KdsMaster 服务", h.Vm.ServiceWarning);
        Assert.Single(h.Writer.Writes);
        Assert.False(h.Vm.LastCoordinationResult!.ServiceInstalled);
    }

    [Fact]
    public async Task S5_ServiceNotInstalled_ButLocalKdsRunning_BlocksExecution()
    {
        var h = new Harness(localKdsPortResponding: true);
        h.Service.State = SetupServiceStates.NotInstalled;
        await h.GotoInitModeWithAutoCreateAsync();

        Assert.False(await h.Vm.GoNextAsync());

        Assert.Equal(WizardStates.Failed, h.Vm.State);
        Assert.Contains("检测到 Kds 正在运行", h.Vm.FailureMessage);
        Assert.Equal(0, h.Bootstrap.RunCount);
        Assert.Empty(h.Writer.Writes);
        Assert.True(h.Vm.LastCoordinationResult!.Aborted);
    }

    [Fact]
    public async Task S5_StopTimeout_Aborts_NoBootstrap_NoFile()
    {
        var h = new Harness();
        h.Service.StopWaitSucceeds = false;
        await h.GotoInitModeWithAutoCreateAsync();

        Assert.False(await h.Vm.GoNextAsync());

        Assert.Equal(WizardStates.Failed, h.Vm.State);
        Assert.Contains("服务停止超时", h.Vm.FailureMessage);
        Assert.Equal(0, h.Bootstrap.RunCount);
        Assert.Empty(h.Writer.Writes);
        Assert.Equal(["GetStatus", "Stop", "WaitStopped"], h.Service.Calls);
    }

    [Fact]
    public async Task S5_StartFailed_ReportsExplicitly_FileAlreadyWritten()
    {
        var h = new Harness();
        h.Service.StartWaitSucceeds = false;
        await h.GotoInitModeWithAutoCreateAsync();

        Assert.False(await h.Vm.GoNextAsync());

        Assert.Equal(WizardStates.Failed, h.Vm.State);
        Assert.Contains("服务启动失败", h.Vm.FailureMessage);
        Assert.True(h.Vm.LastCoordinationResult!.StartFailed);
        Assert.Single(h.Writer.Writes); // 修改阶段已成功：connection.json 已写
        Assert.NotNull(h.Vm.Recheck);
    }

    [Fact]
    public async Task S5_ConnectionFileWriteFails_StateFailed()
    {
        var h = new Harness();
        await h.GotoInitModeWithAutoCreateAsync();
        h.Writer.ThrowOnWrite = new IOException("磁盘只读");

        Assert.False(await h.Vm.GoNextAsync());

        Assert.Equal(WizardStates.Failed, h.Vm.State);
        Assert.Contains("connection.json", h.Vm.FailureMessage);
        Assert.Contains("磁盘只读", h.Vm.FailureMessage);
        Assert.Empty(h.Writer.Writes);
        Assert.Equal(1, h.Bootstrap.RunCount);
    }

    [Fact]
    public async Task Done_AgainDetect_Reprobes_StaysDone()
    {
        var h = new Harness();
        await h.GotoInitModeWithAutoCreateAsync();
        Assert.True(await h.Vm.GoNextAsync());
        Assert.Equal(WizardStates.Done, h.Vm.State);
        Assert.Single(h.Probe.Calls); // 执行阶段不重复探测（建库服务内部自查）
        Assert.Equal(DbProbeLevels.Ok, h.Vm.Checks[10].Level);

        h.Probe.DefaultReport = ReportBuilder.Healthy((DbProbeCodes.RcsiState, DbProbeLevels.Warn));
        Assert.True(await h.Vm.AgainDetectAsync());

        Assert.Equal(WizardStates.Done, h.Vm.State);
        Assert.Equal(2, h.Probe.Calls.Count);
        Assert.Equal(DbProbeLevels.Warn, h.Vm.Checks[10].Level);
    }

    [Fact]
    public async Task Done_StartMasterService_OnlyAfterDone()
    {
        var h = new Harness();
        await h.GotoInitModeWithAutoCreateAsync();

        // 未到 Done：按钮不可用（不调服务）
        Assert.False(h.Vm.CanStartMasterService);
        var blocked = await h.Vm.StartMasterServiceAsync();
        Assert.False(blocked.Success);
        Assert.Empty(h.Service.Calls);
    }

    private static void ReportStep(IProgress<SetupProgress> progress, int stepNo, string state)
    {
        var definition = BootstrapSteps.All[stepNo - 1];
        progress.Report(new SetupProgress(definition.StepNo, definition.Code, definition.Name, state, ElapsedMs: 5));
    }
}
