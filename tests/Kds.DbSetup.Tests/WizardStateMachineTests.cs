namespace Kds.DbSetup.Tests;

using Kds.DbSetup.ViewModels;
using Kds.Infrastructure.Setup;
using Xunit;

/// <summary>
/// 路由自检-卡11 / 设计 §11.2：五步状态机（S1–S5）转移合法/非法、守卫（Error 阻断 / Warn 需勾选）、回退与可重入。
/// </summary>
public sealed class WizardStateMachineTests
{
    [Fact]
    public async Task S1_StartupState_IsSelectProvider_NextBlocked()
    {
        var h = new Harness();

        Assert.Equal(WizardStates.SelectProvider, h.Vm.State);
        Assert.Null(h.Vm.SelectedProvider);
        Assert.False(h.Vm.CanGoNext);
        Assert.False(string.IsNullOrWhiteSpace(h.Vm.NextBlockedReason));

        // 未选类型不能下一步
        Assert.False(await h.Vm.GoNextAsync());
        Assert.Equal(WizardStates.SelectProvider, h.Vm.State);
        Assert.Empty(h.Probe.Calls);
    }

    [Fact]
    public void S1_SelectProvider_EntersConnectionParams()
    {
        var h = new Harness();

        Assert.True(h.Vm.SelectProvider(KdsApiProviderNames.SqlServer));
        Assert.Equal(WizardStates.ConnectionParams, h.Vm.State);
        Assert.Equal(KdsApiProviderNames.SqlServer, h.Vm.SelectedProvider);

        var h2 = new Harness();
        Assert.True(h2.Vm.SelectProvider(KdsApiProviderNames.Sqlite));
        Assert.Equal(WizardStates.ConnectionParams, h2.Vm.State);
        Assert.Equal(KdsApiProviderNames.Sqlite, h2.Vm.SelectedProvider);
    }

    [Fact]
    public void S1_IllegalTransitions_AreRejected()
    {
        var h = new Harness();

        // 非法类型
        Assert.False(h.Vm.SelectProvider("Oracle"));
        Assert.Equal(WizardStates.SelectProvider, h.Vm.State);
        Assert.Null(h.Vm.SelectedProvider);

        // 起始状态不能回退
        Assert.False(h.Vm.GoBack());
        Assert.Equal(WizardStates.SelectProvider, h.Vm.State);
    }

    [Fact]
    public async Task S2_GoNext_RunsProbeAndEntersDetect()
    {
        var h = new Harness();
        h.SelectSqlServer();

        Assert.True(await h.Vm.GoNextAsync());
        Assert.Equal(WizardStates.Detect, h.Vm.State);
        Assert.Single(h.Probe.Calls);
        var call = h.Probe.Calls[0];
        Assert.Equal(KdsApiProviderNames.SqlServer, call.Request.Provider);
        Assert.Equal(@".\SQLEXPRESS", call.Request.Server);
        Assert.Equal("Kds_S001", call.Request.Database);
        Assert.Equal(DbAuthModes.SqlLogin, call.Request.AuthMode);
        Assert.Equal("kds_user", call.Request.User);
        Assert.Equal("S3cret!", call.Request.Password);
        Assert.True(call.Request.Encrypt);
        Assert.False(call.Request.TrustServerCertificate);
        Assert.Equal(Harness.DataRoot, call.Options.DataRoot);
        Assert.Equal(12, h.Vm.Checks.Count);
        Assert.NotNull(h.Vm.Report);
    }

    [Fact]
    public async Task S2_Validation_ServerRequired_BlocksNext()
    {
        var h = new Harness();
        h.SelectSqlServer();
        h.Vm.Server = "   ";

        Assert.False(await h.Vm.GoNextAsync());
        Assert.Equal(WizardStates.ConnectionParams, h.Vm.State);
        Assert.Equal(DbProbeRequestValidator.ServerRequired, h.Vm.ValidationErrorCode);
        Assert.Contains("服务器", h.Vm.ValidationError);
        Assert.Empty(h.Probe.Calls);
    }

    [Fact]
    public async Task S2_Validation_DatabaseNameRegex_BlocksNext()
    {
        var h = new Harness();
        h.SelectSqlServer();
        h.Vm.Database = "1bad name";

        Assert.False(await h.Vm.GoNextAsync());
        Assert.Equal(WizardStates.ConnectionParams, h.Vm.State);
        Assert.Equal(DbProbeRequestValidator.DatabaseNameInvalid, h.Vm.ValidationErrorCode);
        Assert.Contains("数据库名", h.Vm.ValidationError);
    }

    [Fact]
    public async Task S2_Validation_SqlLogin_NeedsUserAndPassword()
    {
        var h = new Harness();
        h.SelectSqlServer();
        h.Vm.User = string.Empty;

        Assert.False(await h.Vm.GoNextAsync());
        Assert.Equal(DbProbeRequestValidator.UserRequired, h.Vm.ValidationErrorCode);

        h.Vm.User = "kds_user";
        h.Vm.Password = null;
        Assert.False(await h.Vm.GoNextAsync());
        Assert.Equal(DbProbeRequestValidator.PasswordRequired, h.Vm.ValidationErrorCode);
    }

    [Fact]
    public async Task S2_Validation_RememberPasswordMustBeChecked_ForSqlLogin()
    {
        var h = new Harness();
        h.SelectSqlServer();
        h.Vm.RememberPassword = false;

        Assert.False(await h.Vm.GoNextAsync());
        Assert.Equal(WizardStates.ConnectionParams, h.Vm.State);
        Assert.Contains("记住密码", h.Vm.ValidationError);
        Assert.Empty(h.Probe.Calls);
    }

    [Fact]
    public async Task S2_Validation_WindowsAuth_DoesNotNeedUserAndPassword()
    {
        var h = new Harness();
        h.SelectSqlServer();
        h.Vm.AuthMode = DbAuthModes.Windows;
        h.Vm.User = string.Empty;
        h.Vm.Password = string.Empty;

        Assert.True(await h.Vm.GoNextAsync());
        Assert.Equal(WizardStates.Detect, h.Vm.State);
        var request = h.Probe.Calls[0].Request;
        Assert.Equal(DbAuthModes.Windows, request.AuthMode);
        Assert.Null(request.User);
        Assert.Null(request.Password);
    }

    [Fact]
    public async Task S2_Sqlite_NeedsNoServerParams()
    {
        var h = new Harness();
        Assert.True(h.Vm.SelectProvider(KdsApiProviderNames.Sqlite));

        Assert.True(await h.Vm.GoNextAsync());
        Assert.Equal(WizardStates.Detect, h.Vm.State);
        var request = h.Probe.Calls[0].Request;
        Assert.Equal(KdsApiProviderNames.Sqlite, request.Provider);
        Assert.Null(request.Server);
        Assert.Null(request.Database);
        Assert.Null(request.SqlitePath);
    }

    [Fact]
    public async Task S3_Error_BlocksNext_WithReason()
    {
        var h = new Harness();
        h.Probe.DefaultReport = ReportBuilder.Healthy((DbProbeCodes.CreateDbPermission, DbProbeLevels.Error));
        await h.GotoDetectAsync();

        Assert.True(h.Vm.Report!.Summary.ErrorCount == 1);
        Assert.False(h.Vm.CanGoNext);
        Assert.Contains("请先解决上面的错误", h.Vm.NextBlockedReason);
        Assert.False(await h.Vm.GoNextAsync());
        Assert.Equal(WizardStates.Detect, h.Vm.State);

        // 勾选也救不了 Error
        h.Vm.WarnAcknowledged = true;
        Assert.False(h.Vm.CanGoNext);
        Assert.False(await h.Vm.GoNextAsync());
        Assert.Equal(WizardStates.Detect, h.Vm.State);
    }

    [Fact]
    public async Task S3_Warn_NeedsAcknowledgement_ThenNext()
    {
        var h = new Harness();
        h.Probe.DefaultReport = ReportBuilder.Healthy(
            (DbProbeCodes.RcsiState, DbProbeLevels.Warn),
            (DbProbeCodes.RecoveryMode, DbProbeLevels.Warn));
        await h.GotoDetectAsync();

        Assert.Equal(2, h.Vm.Report!.Summary.WarnCount);
        Assert.False(h.Vm.CanGoNext);
        Assert.Contains("我已知晓", h.Vm.NextBlockedReason);
        Assert.False(await h.Vm.GoNextAsync());
        Assert.Equal(WizardStates.Detect, h.Vm.State);

        h.Vm.WarnAcknowledged = true;
        Assert.True(h.Vm.CanGoNext);
        Assert.True(await h.Vm.GoNextAsync());
        Assert.Equal(WizardStates.InitMode, h.Vm.State);
    }

    [Fact]
    public async Task S3_AllOkAndInfo_GoesStraightToInitMode()
    {
        var h = new Harness();
        await h.GotoDetectAsync();

        Assert.Equal(0, h.Vm.Report!.Summary.ErrorCount);
        Assert.Equal(0, h.Vm.Report!.Summary.WarnCount);
        Assert.True(h.Vm.CanGoNext);
        Assert.Null(h.Vm.NextBlockedReason);
        Assert.True(await h.Vm.GoNextAsync());
        Assert.Equal(WizardStates.InitMode, h.Vm.State);
    }

    [Fact]
    public async Task S3_BackToS2_ClearsDetection_AndRerunsOnNext()
    {
        var h = new Harness();
        h.Probe.DefaultReport = ReportBuilder.Healthy((DbProbeCodes.RcsiState, DbProbeLevels.Warn));
        await h.GotoDetectAsync();
        h.Vm.WarnAcknowledged = true;

        Assert.True(h.Vm.GoBack());
        Assert.Equal(WizardStates.ConnectionParams, h.Vm.State);
        Assert.Null(h.Vm.Report);
        Assert.Empty(h.Vm.Checks);
        Assert.False(h.Vm.WarnAcknowledged);
        Assert.Null(h.Vm.SelectedInitMode);

        // 改参数后回来必重跑检测
        h.Vm.Server = "10.0.0.5";
        Assert.True(await h.Vm.GoNextAsync());
        Assert.Equal(WizardStates.Detect, h.Vm.State);
        Assert.Equal(2, h.Probe.Calls.Count);
        Assert.Equal("10.0.0.5", h.Probe.Calls[1].Request.Server);
    }

    [Fact]
    public async Task S3_RetryDetect_RerunsProbe()
    {
        var h = new Harness();
        await h.GotoDetectAsync();
        Assert.Single(h.Probe.Calls);

        h.Probe.DefaultReport = ReportBuilder.Healthy((DbProbeCodes.DiskSpace, DbProbeLevels.Warn));
        Assert.True(await h.Vm.RetryDetectAsync());
        Assert.Equal(WizardStates.Detect, h.Vm.State);
        Assert.Equal(2, h.Probe.Calls.Count);
        Assert.Equal(1, h.Vm.Report!.Summary.WarnCount);
        Assert.False(h.Vm.CanGoNext);
    }

    [Fact]
    public async Task S2_BackToS1_KeepsParams_ChangingProviderClearsThem()
    {
        var h = new Harness();
        h.SelectSqlServer();
        await h.Vm.GoNextAsync();
        Assert.Equal(WizardStates.Detect, h.Vm.State);

        Assert.True(h.Vm.GoBack()); // S3 → S2
        Assert.True(h.Vm.GoBack()); // S2 → S1
        Assert.Equal(WizardStates.SelectProvider, h.Vm.State);
        Assert.Equal(@".\SQLEXPRESS", h.Vm.Server); // 同类型来回不丢已填参数

        // 换类型 → 清空参数与检测结果
        Assert.True(h.Vm.SelectProvider(KdsApiProviderNames.Sqlite));
        Assert.Equal(WizardStates.ConnectionParams, h.Vm.State);
        Assert.Equal(KdsApiProviderNames.Sqlite, h.Vm.SelectedProvider);
        Assert.True(string.IsNullOrEmpty(h.Vm.Server));
        Assert.True(string.IsNullOrEmpty(h.Vm.Database));
        Assert.True(string.IsNullOrEmpty(h.Vm.User));
        Assert.True(string.IsNullOrEmpty(h.Vm.Password));
        Assert.Null(h.Vm.Report);
        Assert.Null(h.Vm.SelectedInitMode);
    }

    [Fact]
    public async Task S3_SelectProvider_And_SetInitMode_AreRejected()
    {
        var h = new Harness();
        await h.GotoDetectAsync();

        Assert.False(h.Vm.SelectProvider(KdsApiProviderNames.Sqlite));
        Assert.Equal(WizardStates.Detect, h.Vm.State);
        Assert.Equal(KdsApiProviderNames.SqlServer, h.Vm.SelectedProvider);
        Assert.False(h.Vm.SetInitMode(DbProbeInitModes.AutoCreate));
        Assert.Equal(WizardStates.Detect, h.Vm.State);
        Assert.Null(h.Vm.SelectedInitMode);
    }

    [Fact]
    public async Task S4_NoInitMode_ExecuteBlocked()
    {
        var h = new Harness();
        await h.GotoInitModeAsync();

        Assert.Null(h.Vm.SelectedInitMode);
        Assert.False(h.Vm.CanGoNext);
        Assert.False(await h.Vm.GoNextAsync());
        Assert.Equal(WizardStates.InitMode, h.Vm.State);
        Assert.Equal(0, h.Bootstrap.RunCount);
        Assert.Empty(h.Writer.Writes);
    }

    [Fact]
    public async Task S4_HasBothModes_ForSqlServer_OnlyAutoCreateForSqlite()
    {
        var h = new Harness();
        await h.GotoInitModeAsync();

        Assert.Equal(new[] { DbProbeInitModes.AutoCreate, DbProbeInitModes.UseExisting }, h.Vm.AvailableInitModes);
        Assert.False(h.Vm.SetInitMode("SomethingElse"));
        Assert.Null(h.Vm.SelectedInitMode);
        Assert.True(h.Vm.SetInitMode(DbProbeInitModes.UseExisting));
        Assert.Equal(DbProbeInitModes.UseExisting, h.Vm.SelectedInitMode);

        var sqlite = new Harness();
        Assert.True(sqlite.Vm.SelectProvider(KdsApiProviderNames.Sqlite));
        Assert.True(await sqlite.Vm.GoNextAsync());
        Assert.True(await sqlite.Vm.GoNextAsync());
        Assert.Equal(WizardStates.InitMode, sqlite.Vm.State);
        Assert.Equal(new[] { DbProbeInitModes.AutoCreate }, sqlite.Vm.AvailableInitModes);
        Assert.False(sqlite.Vm.SetInitMode(DbProbeInitModes.UseExisting));
        Assert.True(sqlite.Vm.SetInitMode(DbProbeInitModes.AutoCreate));
    }

    [Fact]
    public async Task S4_BackToS3_KeepsDetectionReport()
    {
        var h = new Harness();
        await h.GotoInitModeAsync();
        h.Vm.SetInitMode(DbProbeInitModes.AutoCreate);

        Assert.True(h.Vm.GoBack());
        Assert.Equal(WizardStates.Detect, h.Vm.State);
        Assert.NotNull(h.Vm.Report);
        Assert.Equal(12, h.Vm.Checks.Count);
        Assert.Single(h.Probe.Calls);
    }

    [Fact]
    public async Task S4_ConfirmDeclined_StaysInS4_NoServiceCalls()
    {
        var h = new Harness();
        await h.GotoInitModeWithAutoCreateAsync();
        h.Prompt.Answer = false;

        Assert.False(await h.Vm.GoNextAsync());
        Assert.Equal(WizardStates.InitMode, h.Vm.State);
        Assert.Single(h.Prompt.Messages);
        Assert.Contains("停止 KdsMaster 服务", h.Prompt.Messages[0]);
        Assert.Empty(h.Service.Calls);
        Assert.Equal(0, h.Bootstrap.RunCount);
        Assert.Empty(h.Writer.Writes);
    }

    [Fact]
    public async Task S4_PlanItems_FollowInitMode()
    {
        var h = new Harness();
        await h.GotoInitModeWithAutoCreateAsync();

        var auto = h.Vm.PlanItems;
        Assert.Equal(4, auto.Count);
        Assert.All(auto, item => Assert.True(item.Included));
        Assert.Contains(auto, item => item.Text.Contains("恢复模式"));
        Assert.Contains(auto, item => item.Text.Contains("日志"));
        Assert.Contains(auto, item => item.Text.Contains("RCSI"));
        Assert.Contains(auto, item => item.Text.Contains("迁移"));

        Assert.True(h.Vm.SetInitMode(DbProbeInitModes.UseExisting));
        var existing = h.Vm.PlanItems;
        Assert.Equal(4, existing.Count);
        Assert.Equal(2, existing.Count(item => item.Included));
        Assert.Contains(existing, item => item.Included && item.Text.Contains("迁移"));
        Assert.Contains(existing, item => !item.Included && item.Text.Contains("恢复模式"));
        Assert.Contains(existing, item => !item.Included && item.Text.Contains("RCSI"));
    }

    [Fact]
    public async Task Detect_OneClickActions_OnlyWhenWarnPresent()
    {
        var h = new Harness();
        h.Probe.DefaultReport = ReportBuilder.Healthy(
            (DbProbeCodes.RcsiState, DbProbeLevels.Warn),
            (DbProbeCodes.RecoveryMode, DbProbeLevels.Warn));
        await h.GotoDetectAsync();

        Assert.True(h.Vm.CanEnableRcsiAction);
        Assert.True(h.Vm.CanSetSimpleAction);

        // 执行后必重跑检测（现状变了）
        h.Probe.DefaultReport = ReportBuilder.Healthy();
        var rcsi = await h.Vm.EnableRcsiActionAsync();
        Assert.NotNull(rcsi);
        Assert.True(rcsi!.Success);
        Assert.Equal(1, h.Bootstrap.EnableRcsiCount);
        Assert.Equal(2, h.Probe.Calls.Count);
        Assert.Equal(WizardStates.Detect, h.Vm.State);

        // 报告已变成全 Ok → #12 Warn 消失 → 一键动作不再可用
        Assert.False(h.Vm.CanSetSimpleAction);
        Assert.Null(await h.Vm.SetSimpleActionAsync());
        Assert.Equal(0, h.Bootstrap.SetSimpleCount);
    }
}
