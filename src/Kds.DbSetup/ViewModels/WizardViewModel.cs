namespace Kds.DbSetup.ViewModels;

using System.Globalization;
using Kds.Infrastructure.Setup;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// 五步向导 ViewModel（设计 §11.2 / §11.4 / §11.8 / §13 B109 / B112）：
/// <c>S1 选择类型 → S2 连接参数 → S3 12 项检测 → S4 初始化方式 → S5 执行 → Done | Failed | Cancelled</c>。
/// </summary>
/// <remarks>
/// <para>
/// <b>守卫</b>：S3 有 <c>Error</c>（1/2/3/5/7）阻断下一步；有 <c>Warn</c>（4/8/9/10/11/12）需勾选「我已知晓」；
/// S4 未选初始化方式不能执行；执行前必须确认（提示会停 <c>KdsMaster</c> 服务）。
/// </para>
/// <para>
/// <b>connection.json 只在 S5 成功（建库/迁移/种子成功 + 未取消）后写一次</b>（S1–S4 全程不落盘，B112）；
/// 写入时机在建库成功之后、启服之前（§11.4 末条），写失败 → Failed（库已建好，重试只重写文件）。
/// </para>
/// <para>
/// <b>取消</b>：只在当前步骤结束后生效（不中断正在跑的 SQL/迁移）→ 停在 <see cref="WizardStates.Cancelled"/>，
/// 不进 Done、不写文件、不删库（<see cref="Cancelled"/> 置位后由进度回调在步骤终态事件上取消边界令牌）。
/// </para>
/// <para>
/// <b>重试</b>：Failed/Cancelled 的 [重试] 用同一 <see cref="BootstrapRequest"/> 幂等重跑（卡10 六步逐项 Skipped）。
/// </para>
/// <para>所有外部依赖经 <see cref="WizardDependencies"/> 注入替身 → 本类为纯逻辑，可单测（不做真 UI 自动化）。</para>
/// </remarks>
public sealed class WizardViewModel : ObservableObject, IProgress<SetupProgress>
{
    /// <summary>执行前确认框文案（设计 §11.2 S4「执行」）。</summary>
    public const string StopConfirmMessage = "将停止 KdsMaster 服务并修改数据库配置，屏幕会短暂断开，确定继续吗？";

    /// <summary>Failed / Cancelled 页的重试幂等提示。</summary>
    public const string RetryHintText = "重试将从失败步骤幂等重跑（已完成的步骤自动跳过），不会删除已创建的数据库。";

    /// <summary>Failed / Cancelled 页的「返回第 2 步」提示。</summary>
    public const string BackToParamsHintText = "返回第 2 步可修改连接参数；已创建的数据库与已完成步骤保留，再次执行时逐项幂等跳过。";

    /// <summary>S5 执行中取消的幂等提示。</summary>
    public const string CancelHintText = "取消将在当前步骤结束后生效（不中断正在执行的 SQL / 迁移），不会进入完成页，也不会删除数据库。";

    private readonly WizardDependencies _deps;
    private readonly SetupServiceCoordinator _coordinator;
    private readonly List<BootstrapStepRow> _steps;

    private string _state = WizardStates.SelectProvider;
    private string? _selectedProvider;
    private string _server = string.Empty;
    private string _database = string.Empty;
    private string _authMode = DbAuthModes.Windows;
    private string _user = string.Empty;
    private string? _password = string.Empty;
    private bool _rememberPassword = true;
    private bool _encrypt = true;
    private bool _trustServerCertificate;
    private string _sqlitePath = string.Empty;
    private DbProbeReport? _report;
    private IReadOnlyList<ProbeCheckRow> _checks = [];
    private bool _warnAcknowledged;
    private string? _selectedInitMode;
    private string? _validationError;
    private string? _validationErrorCode;
    private string? _failureMessage;
    private string? _serviceWarning;
    private string? _logPath;
    private BootstrapRecheckResult? _recheck;
    private SetupServiceCoordinationResult? _lastCoordinationResult;
    private SetupServiceStartResult? _lastStartResult;
    private BootstrapActionRecord? _lastActionRecord;
    private bool _cancelRequested;
    private string _progressText = string.Empty;
    private CancellationTokenSource? _stepBoundaryCts;
    private BootstrapResult? _pendingBootstrap;

    /// <summary>按依赖集合构造（S1 为初始状态）。</summary>
    /// <param name="dependencies">依赖（服务 / 替身 / 环境）。</param>
    public WizardViewModel(WizardDependencies dependencies)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        _deps = dependencies;
        _coordinator = new SetupServiceCoordinator(
            dependencies.ServiceControl,
            dependencies.CoordinatorLogger ?? NullLogger<SetupServiceCoordinator>.Instance);
        _steps = BootstrapSteps.All
            .Select(definition => new BootstrapStepRow(definition.StepNo, definition.Code, definition.Name))
            .ToList();
    }

    // ------------------------------------------------------------------ 状态机

    /// <summary>当前状态（见 <see cref="WizardStates"/>）。</summary>
    public string State
    {
        get => _state;
        private set
        {
            if (!SetProperty(ref _state, value))
            {
                return;
            }

            RaiseGuards();
            OnPropertyChanged(nameof(StepTitle));
            OnPropertyChanged(nameof(StepNumber));
            OnPropertyChanged(nameof(RetryHint));
            OnPropertyChanged(nameof(BackToParamsHint));
            OnPropertyChanged(nameof(CancelHint));
            OnPropertyChanged(nameof(CanStartMasterService));
        }
    }

    /// <summary>当前步骤标题（「第 N 步 / 共 5 步：…」）。</summary>
    public string StepTitle => WizardStates.Title(State);

    /// <summary>步骤条高亮序号（1..5）。</summary>
    public int StepNumber => WizardStates.StepNumber(State);

    /// <summary>是否已选好且通过的下一步条件（S3/S4 守卫；S1 恒否）。</summary>
    public bool CanGoNext => State switch
    {
        WizardStates.SelectProvider => false,
        WizardStates.ConnectionParams => true,
        WizardStates.Detect => Report is not null
            && Report.Summary.ErrorCount == 0
            && (Report.Summary.WarnCount == 0 || WarnAcknowledged),
        WizardStates.InitMode or WizardStates.Failed or WizardStates.Cancelled => SelectedInitMode is not null,
        _ => false,
    };

    /// <summary>被阻断时的可读原因（可下一步为 <see langword="null"/>）。</summary>
    public string? NextBlockedReason
    {
        get
        {
            switch (State)
            {
                case WizardStates.SelectProvider:
                    return "请先选择数据库类型";
                case WizardStates.Detect:
                    if (Report is null)
                    {
                        return "请先执行检测";
                    }

                    if (Report.Summary.ErrorCount > 0)
                    {
                        return "请先解决上面的错误（存在阻断级检测项）";
                    }

                    if (Report.Summary.WarnCount > 0 && !WarnAcknowledged)
                    {
                        return "请先勾选「我已知晓以上提示（将在实施单签收）」";
                    }

                    return null;
                case WizardStates.InitMode:
                case WizardStates.Failed:
                case WizardStates.Cancelled:
                    return SelectedInitMode is null ? "请选择初始化方式" : null;
                case WizardStates.Execute:
                    return "正在执行，请稍候…";
                case WizardStates.Done:
                    return "已完成";
                default:
                    return null;
            }
        }
    }

    /// <summary>是否可以回退（S2→S1、S3→S2、S4→S3、Failed/Cancelled→S2；S1/S5/Done 不可回退）。</summary>
    public bool CanGoBack => State is WizardStates.ConnectionParams or WizardStates.Detect or WizardStates.InitMode
        or WizardStates.Failed or WizardStates.Cancelled;

    /// <summary>S2 的「测试连接」：等价于「下一步」（本地校验通过 → 进 S3 并自动跑检测）。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default) =>
        State == WizardStates.ConnectionParams ? EnterDetectAsync(cancellationToken) : Task.FromResult(false);

    /// <summary>S3 的 [重试]：重跑 12 项检测（勾选状态清零）。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<bool> RetryDetectAsync(CancellationToken cancellationToken = default)
    {
        if (State != WizardStates.Detect)
        {
            return false;
        }

        var ok = await ProbeIntoAsync(cancellationToken).ConfigureAwait(true);
        WarnAcknowledged = false;
        return ok;
    }

    /// <summary>Done 页 [再次检测]：重跑 12 项检测并刷新结果（不回退）。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<bool> AgainDetectAsync(CancellationToken cancellationToken = default)
    {
        if (State != WizardStates.Done)
        {
            return false;
        }

        return await ProbeIntoAsync(cancellationToken).ConfigureAwait(true);
    }

    // ------------------------------------------------------------------ 表单字段（S2）

    /// <summary>当前数据库类型（<c>Sqlite</c> / <c>SqlServer</c>）。</summary>
    public string? SelectedProvider
    {
        get => _selectedProvider;
        private set
        {
            if (SetProperty(ref _selectedProvider, value))
            {
                RaiseGuards();
                OnPropertyChanged(nameof(IsSqlite));
                OnPropertyChanged(nameof(IsSqlServer));
                OnPropertyChanged(nameof(AvailableInitModes));
                OnPropertyChanged(nameof(PlanItems));
            }
        }
    }

    /// <summary>是否 SQLite。</summary>
    public bool IsSqlite => string.Equals(SelectedProvider, KdsApiProviderNames.Sqlite, StringComparison.Ordinal);

    /// <summary>是否 SQL Server。</summary>
    public bool IsSqlServer => string.Equals(SelectedProvider, KdsApiProviderNames.SqlServer, StringComparison.Ordinal);

    /// <summary>服务器（<c>主机\实例名</c> / <c>主机,端口</c>）。</summary>
    public string Server
    {
        get => _server;
        set => SetFormField(ref _server, value);
    }

    /// <summary>数据库名。</summary>
    public string Database
    {
        get => _database;
        set => SetFormField(ref _database, value);
    }

    /// <summary>认证方式（<see cref="DbAuthModes"/>）。</summary>
    public string AuthMode
    {
        get => _authMode;
        set => SetFormField(ref _authMode, value);
    }

    /// <summary>用户名（SqlLogin）。</summary>
    public string User
    {
        get => _user;
        set => SetFormField(ref _user, value);
    }

    /// <summary>明文密码（仅内存：拼连接串 / DPAPI 加密；不落日志）。</summary>
    public string? Password
    {
        get => _password;
        set => SetFormField(ref _password, value);
    }

    /// <summary>「记住密码（加密保存）」（SqlLogin 必勾：KdsMaster 服务需要该密码连接数据库）。</summary>
    public bool RememberPassword
    {
        get => _rememberPassword;
        set => SetFormField(ref _rememberPassword, value);
    }

    /// <summary>加密连接（高级）。</summary>
    public bool Encrypt
    {
        get => _encrypt;
        set => SetFormField(ref _encrypt, value);
    }

    /// <summary>信任服务器证书（仅测试环境）。</summary>
    public bool TrustServerCertificate
    {
        get => _trustServerCertificate;
        set => SetFormField(ref _trustServerCertificate, value);
    }

    /// <summary>SQLite 库文件路径（空 = 缺省 <c>&lt;DataRoot&gt;\data\kds.db</c>）。</summary>
    public string SqlitePath
    {
        get => _sqlitePath;
        set => SetFormField(ref _sqlitePath, value);
    }

    // ------------------------------------------------------------------ S3 检测结果

    /// <summary>最近一次 12 项检测报告（未检测为 <see langword="null"/>）。</summary>
    public DbProbeReport? Report
    {
        get => _report;
        private set
        {
            if (SetProperty(ref _report, value))
            {
                OnPropertyChanged(nameof(HasReport));
                OnPropertyChanged(nameof(SelectionSummaryText));
                OnPropertyChanged(nameof(CanEnableRcsiAction));
                OnPropertyChanged(nameof(CanSetSimpleAction));
            }
        }
    }

    /// <summary>是否有检测报告。</summary>
    public bool HasReport => Report is not null;

    /// <summary>检测结果行（按 No 升序；未检测为空）。</summary>
    public IReadOnlyList<ProbeCheckRow> Checks => _checks;

    /// <summary>汇总文案（「通过 x 项 · 提示 y 项 · 阻断 z 项」）。</summary>
    public string SelectionSummaryText => Report is null
        ? "尚未检测"
        : $"通过 {Report.Summary.OkCount} 项 · 提示 {Report.Summary.WarnCount} 项 · 阻断 {Report.Summary.ErrorCount} 项";

    /// <summary>「我已知晓以上提示（将在实施单签收）」（有 Warn 时必勾）。</summary>
    public bool WarnAcknowledged
    {
        get => _warnAcknowledged;
        set
        {
            if (SetProperty(ref _warnAcknowledged, value))
            {
                RaiseGuards();
            }
        }
    }

    /// <summary>#11 RCSI 现状为 Warn 且处于 S3 → 可一键开启 RCSI（写动作，仅本工具提供）。</summary>
    public bool CanEnableRcsiAction => State == WizardStates.Detect && HasCheckLevel(DbProbeCodes.RcsiState, DbProbeLevels.Warn);

    /// <summary>#12 恢复模式为 FULL（Warn）且处于 S3 → 可一键改为简单模式。</summary>
    public bool CanSetSimpleAction => State == WizardStates.Detect && HasCheckLevel(DbProbeCodes.RecoveryMode, DbProbeLevels.Warn);

    /// <summary>#11 一键开启 RCSI（执行后自动重跑检测刷新现状；条件不满足返回 <see langword="null"/>）。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<BootstrapActionRecord?> EnableRcsiActionAsync(CancellationToken cancellationToken = default)
    {
        if (!CanEnableRcsiAction)
        {
            return null;
        }

        try
        {
            var record = await _deps.Bootstrap
                .EnableRcsiAsync(BuildProbeRequest(), BuildBootstrapOptions(), cancellationToken)
                .ConfigureAwait(true);
            LastActionRecord = record;
            await ProbeIntoAsync(cancellationToken).ConfigureAwait(true);
            return record;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ValidationError = "开启读已提交快照失败：" + exception.Message;
            return new BootstrapActionRecord
            {
                Success = false,
                Executed = false,
                Code = BootstrapStepCodes.EnableRcsi,
                Database = Database,
                Sql = string.Empty,
                Message = exception.Message,
            };
        }
    }

    /// <summary>#12 一键改为简单模式（执行后自动重跑检测刷新现状；条件不满足返回 <see langword="null"/>）。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<BootstrapActionRecord?> SetSimpleActionAsync(CancellationToken cancellationToken = default)
    {
        if (!CanSetSimpleAction)
        {
            return null;
        }

        try
        {
            var record = await _deps.Bootstrap
                .SetSimpleAsync(BuildProbeRequest(), BuildBootstrapOptions(), cancellationToken)
                .ConfigureAwait(true);
            LastActionRecord = record;
            await ProbeIntoAsync(cancellationToken).ConfigureAwait(true);
            return record;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ValidationError = "改为简单模式失败：" + exception.Message;
            return new BootstrapActionRecord
            {
                Success = false,
                Executed = false,
                Code = BootstrapStepCodes.SetRecoverySimple,
                Database = Database,
                Sql = string.Empty,
                Message = exception.Message,
            };
        }
    }

    // ------------------------------------------------------------------ S4 初始化方式

    /// <summary>可选初始化方式（SQLite 只有自动建库；SQL Server 两种）。</summary>
    public IReadOnlyList<string> AvailableInitModes => IsSqlite
        ? new[] { DbProbeInitModes.AutoCreate }
        : new[] { DbProbeInitModes.AutoCreate, DbProbeInitModes.UseExisting };

    /// <summary>已选初始化方式（未选为 <see langword="null"/>）。</summary>
    public string? SelectedInitMode
    {
        get => _selectedInitMode;
        private set
        {
            if (SetProperty(ref _selectedInitMode, value))
            {
                RaiseGuards();
                OnPropertyChanged(nameof(PlanItems));
                OnPropertyChanged(nameof(IsAutoCreate));
                OnPropertyChanged(nameof(IsUseExisting));
            }
        }
    }

    /// <summary>是否选了「自动建库」。</summary>
    public bool IsAutoCreate => string.Equals(SelectedInitMode, DbProbeInitModes.AutoCreate, StringComparison.Ordinal);

    /// <summary>是否选了「使用已有库」。</summary>
    public bool IsUseExisting => string.Equals(SelectedInitMode, DbProbeInitModes.UseExisting, StringComparison.Ordinal);

    /// <summary>
    /// 执行计划（§11.2 S4 的 4 个复选项 = 本次将做的事；「使用已有库」时不改恢复模式/RCSI/日志上限、不建库，只做迁移 + 种子）。
    /// </summary>
    public IReadOnlyList<PlanItem> PlanItems =>
    [
        new("创建数据库（库已存在则跳过，不删数据）", !IsUseExisting),
        new("数据库设置：恢复模式 SIMPLE / 日志上限 4096MB / 开启 RCSI", !IsUseExisting),
        new("执行迁移（EF Core 结构升级）", true),
        new("写入种子数据", true),
    ];

    // ------------------------------------------------------------------ S5 执行 / Done / Failed

    /// <summary>6 步进度行（初始 Pending；进度回调逐行更新）。</summary>
    public IReadOnlyList<BootstrapStepRow> Steps => _steps;

    /// <summary>进度摘要文案（「第 N 步：xxx（执行中）」）。</summary>
    public string ProgressText
    {
        get => _progressText;
        private set => SetProperty(ref _progressText, value);
    }

    /// <summary>失败原因（已脱敏；成功为 <see langword="null"/>）。</summary>
    public string? FailureMessage
    {
        get => _failureMessage;
        private set => SetProperty(ref _failureMessage, value);
    }

    /// <summary>服务协同的非阻断提示（未安装 / 原本 Stopped 不自动启 / 启服失败提示）。</summary>
    public string? ServiceWarning
    {
        get => _serviceWarning;
        private set => SetProperty(ref _serviceWarning, value);
    }

    /// <summary>建库日志文件路径（<c>setup/db-setup-*.log</c>；Done 页显示）。</summary>
    public string? LogPath
    {
        get => _logPath;
        private set => SetProperty(ref _logPath, value);
    }

    /// <summary>建完复检结果（期望 SIMPLE + RCSI=1；建库成功才有）。</summary>
    public BootstrapRecheckResult? Recheck
    {
        get => _recheck;
        private set
        {
            if (SetProperty(ref _recheck, value))
            {
                OnPropertyChanged(nameof(RecheckText));
            }
        }
    }

    /// <summary>复检结果文案。</summary>
    public string RecheckText => Recheck is null
        ? string.Empty
        : Recheck.Passed
            ? $"复检通过：RCSI={(Recheck.RcsiOn ? "已开启" : "未开启")}；恢复模式 {(string.IsNullOrEmpty(Recheck.RecoveryModel) ? "未知" : Recheck.RecoveryModel)}"
            : "复检未通过：" + string.Join("；", Recheck.Warnings);

    /// <summary>服务协同结果（停 → 改 → 启）。</summary>
    public SetupServiceCoordinationResult? LastCoordinationResult
    {
        get => _lastCoordinationResult;
        private set
        {
            if (SetProperty(ref _lastCoordinationResult, value))
            {
                OnPropertyChanged(nameof(CanStartMasterService));
                OnPropertyChanged(nameof(ServiceStateText));
            }
        }
    }

    /// <summary>Done 页 [启动 KdsMaster 服务] 按钮结果。</summary>
    public SetupServiceStartResult? LastStartResult
    {
        get => _lastStartResult;
        private set
        {
            if (SetProperty(ref _lastStartResult, value))
            {
                OnPropertyChanged(nameof(ServiceStateText));
            }
        }
    }

    /// <summary>最近一次一键动作（RCSI / SIMPLE）记录。</summary>
    public BootstrapActionRecord? LastActionRecord
    {
        get => _lastActionRecord;
        private set => SetProperty(ref _lastActionRecord, value);
    }

    /// <summary>当前服务状态文案（Done 页显示）。</summary>
    public string ServiceStateText
    {
        get
        {
            if (LastStartResult is { Success: true })
            {
                return "服务状态：" + LastStartResult.State;
            }

            if (LastCoordinationResult is { } result)
            {
                if (!result.ServiceInstalled)
                {
                    return "服务状态：未安装（可能是开发/控制台运行）";
                }

                return "服务状态：" + (result.FinalState ?? result.InitialState);
            }

            return string.Empty;
        }
    }

    /// <summary>Done 页是否可点 [启动 KdsMaster 服务]（仅 Done，且服务已安装）。</summary>
    public bool CanStartMasterService => State == WizardStates.Done
        && LastCoordinationResult is { ServiceInstalled: true };

    /// <summary>S5 执行中已请求取消（仅在当前步骤结束后生效）。</summary>
    public bool CancelRequested
    {
        get => _cancelRequested;
        private set
        {
            if (SetProperty(ref _cancelRequested, value))
            {
                OnPropertyChanged(nameof(CancelHint));
            }
        }
    }

    /// <summary>Failed / Cancelled 页的重试幂等提示。</summary>
    public string? RetryHint => State is WizardStates.Failed or WizardStates.Cancelled ? RetryHintText : null;

    /// <summary>Failed / Cancelled 页的「返回第 2 步」提示。</summary>
    public string? BackToParamsHint => State is WizardStates.Failed or WizardStates.Cancelled ? BackToParamsHintText : null;

    /// <summary>S5 执行中的取消语义提示。</summary>
    public string? CancelHint => State == WizardStates.Execute ? CancelHintText : null;

    /// <summary>表单校验失败提示（S2）。</summary>
    public string? ValidationError
    {
        get => _validationError;
        private set => SetProperty(ref _validationError, value);
    }

    /// <summary>表单校验失败原因码（<see cref="DbProbeRequestValidator"/> 的 Reason 闭集 + RememberPasswordRequired）。</summary>
    public string? ValidationErrorCode
    {
        get => _validationErrorCode;
        private set => SetProperty(ref _validationErrorCode, value);
    }

    // ------------------------------------------------------------------ 转移

    /// <summary>
    /// S1 选择数据库类型（选中即进 S2）。换类型清空 S2/S3/S4（设计 §11.2）；同类型保持已填参数。
    /// </summary>
    /// <param name="provider"><c>Sqlite</c> / <c>SqlServer</c>。</param>
    public bool SelectProvider(string provider)
    {
        if (State != WizardStates.SelectProvider)
        {
            return false;
        }

        var normalized = NormalizeProvider(provider);
        if (normalized is null)
        {
            ValidationError = "请选择数据库类型：本地数据库（SQLite）或 SQL Server";
            ValidationErrorCode = DbProbeRequestValidator.ProviderInvalid;
            return false;
        }

        if (SelectedProvider is not null && !string.Equals(SelectedProvider, normalized, StringComparison.Ordinal))
        {
            ClearForm();
            ClearDetection();
        }

        ValidationError = null;
        ValidationErrorCode = null;
        SelectedProvider = normalized;
        State = WizardStates.ConnectionParams;
        return true;
    }

    /// <summary>回退（S2→S1 / S3→S2 / S4→S3 / Failed,Cancelled→S2；S5 不可回退）。</summary>
    public bool GoBack()
    {
        switch (State)
        {
            case WizardStates.ConnectionParams:
                State = WizardStates.SelectProvider;
                return true;
            case WizardStates.Detect:
                ClearDetection();
                State = WizardStates.ConnectionParams;
                return true;
            case WizardStates.InitMode:
                State = WizardStates.Detect;
                return true;
            case WizardStates.Failed:
            case WizardStates.Cancelled:
                ClearDetection();
                State = WizardStates.ConnectionParams;
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// 下一步（按状态分派）：S1 无（须先 <see cref="SelectProvider"/>）；S2 校验 → 进 S3 并自动检测；
    /// S3 守卫通过 → S4；S4 确认 → S5 执行；Failed/Cancelled → 幂等重试执行。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<bool> GoNextAsync(CancellationToken cancellationToken = default)
    {
        switch (State)
        {
            case WizardStates.SelectProvider:
                ValidationError = "请先选择数据库类型";
                return false;
            case WizardStates.ConnectionParams:
                return await EnterDetectAsync(cancellationToken).ConfigureAwait(true);
            case WizardStates.Detect:
                return EnterInitMode();
            case WizardStates.InitMode:
            case WizardStates.Failed:
            case WizardStates.Cancelled:
                return await ExecuteAsync(cancellationToken).ConfigureAwait(true);
            default:
                return false;
        }
    }

    /// <summary>S4 选择初始化方式（仅 S4 可调；SQLite 只允许自动建库）。</summary>
    /// <param name="initMode"><see cref="DbProbeInitModes"/>。</param>
    public bool SetInitMode(string initMode)
    {
        if (State != WizardStates.InitMode)
        {
            return false;
        }

        if (!AvailableInitModes.Contains(initMode, StringComparer.Ordinal))
        {
            ValidationError = "初始化方式无效（SQLite 只有「自动建库」；SQL Server 支持「自动建库」与「使用已有库」）";
            ValidationErrorCode = "InitModeInvalid";
            return false;
        }

        ValidationError = null;
        ValidationErrorCode = null;
        SelectedInitMode = initMode;
        return true;
    }

    /// <summary>S5 执行中请求取消（当前步骤结束后生效；其它状态无效）。</summary>
    public void RequestCancel()
    {
        if (State != WizardStates.Execute)
        {
            return;
        }

        CancelRequested = true;
    }

    /// <summary>Done 页 [启动 KdsMaster 服务]（Q10：原本 Stopped 不自动启，由用户点按钮；幂等——已在运行视为成功）。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<SetupServiceStartResult> StartMasterServiceAsync(CancellationToken cancellationToken = default)
    {
        if (State != WizardStates.Done)
        {
            return new SetupServiceStartResult
            {
                Success = false,
                AlreadyRunning = false,
                State = SetupServiceStates.Unknown,
                Message = "完成设置后才能启动服务",
            };
        }

        var result = await _coordinator
            .StartServiceAsync(_deps.Environment.ServiceName, null, cancellationToken)
            .ConfigureAwait(true);
        LastStartResult = result;
        return result;
    }

    /// <inheritdoc />
    void IProgress<SetupProgress>.Report(SetupProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        if (_deps.UiContext is { } uiContext)
        {
            uiContext.Post(_ => ApplyProgress(progress), null);
            return;
        }

        ApplyProgress(progress);
    }

    // ------------------------------------------------------------------ 内部实现

    private async Task<bool> EnterDetectAsync(CancellationToken cancellationToken)
    {
        if (State != WizardStates.ConnectionParams)
        {
            return false;
        }

        var validation = ValidateForm();
        if (validation is not null)
        {
            ValidationError = validation.Value.Message;
            ValidationErrorCode = validation.Value.Code;
            return false;
        }

        ValidationError = null;
        ValidationErrorCode = null;
        State = WizardStates.Detect;
        return await ProbeIntoAsync(cancellationToken).ConfigureAwait(true);
    }

    private bool EnterInitMode()
    {
        if (State != WizardStates.Detect || !CanGoNext)
        {
            return false;
        }

        ValidationError = null;
        ValidationErrorCode = null;
        State = WizardStates.InitMode;
        return true;
    }

    private async Task<bool> ProbeIntoAsync(CancellationToken cancellationToken)
    {
        try
        {
            var report = await _deps.Probe
                .ProbeAsync(BuildProbeRequest(), BuildProbeOptions(), cancellationToken)
                .ConfigureAwait(true);
            ApplyReport(report);
            WarnAcknowledged = false;
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ValidationError = "检测失败：" + exception.Message;
            return false;
        }
    }

    private void ApplyReport(DbProbeReport report)
    {
        _checks = report.Checks
            .Select(check => new ProbeCheckRow(
                check.No, check.Code, check.Level, check.Title, check.Measured, check.Message, check.Detail))
            .ToList();
        Report = report;
        OnPropertyChanged(nameof(Checks));
        OnPropertyChanged(nameof(CanEnableRcsiAction));
        OnPropertyChanged(nameof(CanSetSimpleAction));
        RaiseGuards();
    }

    private async Task<bool> ExecuteAsync(CancellationToken cancellationToken)
    {
        if (State is not (WizardStates.InitMode or WizardStates.Failed or WizardStates.Cancelled))
        {
            return false;
        }

        if (SelectedInitMode is null || !AvailableInitModes.Contains(SelectedInitMode, StringComparer.Ordinal))
        {
            ValidationError = "请选择初始化方式";
            ValidationErrorCode = "InitModeInvalid";
            return false;
        }

        if (!_deps.Prompt.Confirm(StopConfirmMessage))
        {
            return false;
        }

        State = WizardStates.Execute;
        CancelRequested = false;
        ValidationError = null;
        ValidationErrorCode = null;
        FailureMessage = null;
        ServiceWarning = null;
        LogPath = null;
        Recheck = null;
        LastCoordinationResult = null;
        LastStartResult = null;
        LastActionRecord = null;
        _pendingBootstrap = null;
        ProgressText = string.Empty;
        ResetSteps();
        RaiseGuards();

        var boundaryCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _stepBoundaryCts = boundaryCts;
        var request = BuildBootstrapRequest();
        SetupServiceCoordinationResult? coordination = null;
        string? interrupted = null;
        try
        {
            coordination = await _coordinator.RunAsync(
                    _deps.Environment.ServiceName,
                    token => ModifyAsync(request, boundaryCts.Token),
                    _deps.CoordinationOptions,
                    cancellationToken)
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            CancelRequested = true;
        }
        catch (Exception exception)
        {
            interrupted = exception.Message;
        }
        finally
        {
            _stepBoundaryCts = null;
            boundaryCts.Dispose();
        }

        LastCoordinationResult = coordination;

        if (_pendingBootstrap is { Success: true } completed)
        {
            Recheck = completed.Recheck;
            LogPath = string.IsNullOrEmpty(completed.LogPath) ? null : completed.LogPath;
        }

        if (CancelRequested)
        {
            State = WizardStates.Cancelled;
            return false;
        }

        if (coordination is null)
        {
            State = WizardStates.Failed;
            FailureMessage = interrupted ?? "执行被中断";
            return false;
        }

        ServiceWarning = coordination.Warning;
        if (coordination.Aborted || coordination.ModifyFailed || coordination.StartFailed || !coordination.Success)
        {
            State = WizardStates.Failed;
            FailureMessage = coordination.ErrorMessage ?? "执行失败";
            return false;
        }

        State = WizardStates.Done;
        return true;
    }

    /// <summary>服务协同的「修改」阶段：建库/迁移/种子 → 写 connection.json（仅此一处写，§11.4 末条）。</summary>
    private async Task ModifyAsync(BootstrapRequest request, CancellationToken boundaryToken)
    {
        if (CancelRequested)
        {
            throw new OperationCanceledException("已取消（未开始建库）", boundaryToken);
        }

        var bootstrap = await _deps.Bootstrap.RunAsync(request, boundaryToken).ConfigureAwait(true);
        _pendingBootstrap = bootstrap;
        if (!bootstrap.Success)
        {
            throw new InvalidOperationException(bootstrap.ErrorMessage ?? "建库/迁移/种子数据失败");
        }

        if (CancelRequested)
        {
            // 建库成功但用户已取消：不写 connection.json、不进 Done（由调用方落 Cancelled）
            throw new OperationCanceledException("已取消（不写 connection.json）", boundaryToken);
        }

        var path = _deps.Environment.EffectiveConnectionFilePath;
        var file = BuildConnectionFile();
        try
        {
            _deps.ConnectionFileWriter.Write(path, file, applyAcl: true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new InvalidOperationException($"写入 connection.json 失败（{path}）：{exception.Message}", exception);
        }
    }

    private void ApplyProgress(SetupProgress progress)
    {
        foreach (var row in _steps)
        {
            if (row.StepNo != progress.StepNo)
            {
                continue;
            }

            row.State = progress.State;
            row.Message = progress.Message;
            if (progress.ElapsedMs.HasValue)
            {
                row.ElapsedMs = progress.ElapsedMs.Value;
            }
        }

        ProgressText = DescribeProgress(progress);

        // 取消「仅在当前步骤结束后生效」：步骤终态事件上才取消边界令牌（不中断正在跑的 SQL/迁移）
        if (CancelRequested
            && progress.State is BootstrapStepStates.Success or BootstrapStepStates.Skipped or BootstrapStepStates.Failed)
        {
            var cts = _stepBoundaryCts;
            if (cts is not null)
            {
                try
                {
                    cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // 执行已结束
                }
            }
        }

        OnPropertyChanged(nameof(CanGoNext));
    }

    private static string DescribeProgress(SetupProgress progress)
    {
        var stateText = progress.State switch
        {
            BootstrapStepStates.Pending => "等待",
            BootstrapStepStates.Running => "执行中…",
            BootstrapStepStates.Success => "完成",
            BootstrapStepStates.Skipped => "已满足，跳过",
            BootstrapStepStates.Failed => "失败",
            _ => progress.State,
        };
        return string.IsNullOrEmpty(progress.Message)
            ? $"{progress.Name}：{stateText}"
            : $"{progress.Name}：{stateText}（{progress.Message}）";
    }

    private void ResetSteps()
    {
        foreach (var row in _steps)
        {
            row.Reset();
        }
    }

    private (string Code, string Message)? ValidateForm()
    {
        var reason = DbProbeRequestValidator.Validate(BuildProbeRequest());
        if (reason is not null)
        {
            return (reason, reason switch
            {
                DbProbeRequestValidator.ProviderInvalid => "请选择数据库类型",
                DbProbeRequestValidator.ServerRequired => "请填写服务器地址（主机\\实例名 或 主机,端口）",
                DbProbeRequestValidator.DatabaseRequired => "请填写数据库名",
                DbProbeRequestValidator.DatabaseNameInvalid => "数据库名只能含字母、数字、下划线，且不以数字开头（最长 64 位）",
                DbProbeRequestValidator.AuthModeInvalid => "请选择登录方式（Windows 身份验证 / 账号密码验证）",
                DbProbeRequestValidator.UserRequired => "请填写用户名",
                DbProbeRequestValidator.PasswordRequired => "请填写密码（空密码请留空而不要为 null）",
                DbProbeRequestValidator.SqlitePathInvalid => "数据库文件位置不合法（不能以目录分隔符结尾，不能含非法字符）",
                _ => "连接参数不完整",
            });
        }

        if (IsSqlServer
            && string.Equals(AuthMode, DbAuthModes.SqlLogin, StringComparison.OrdinalIgnoreCase)
            && !RememberPassword)
        {
            return ("RememberPasswordRequired", "请勾选「记住密码（加密保存）」：KdsMaster 服务需要该密码连接数据库");
        }

        return null;
    }

    private DbProbeRequest BuildProbeRequest()
    {
        if (IsSqlite)
        {
            return new DbProbeRequest
            {
                Provider = KdsApiProviderNames.Sqlite,
                SqlitePath = NullIfBlank(SqlitePath),
            };
        }

        var sqlLogin = string.Equals(AuthMode, DbAuthModes.SqlLogin, StringComparison.OrdinalIgnoreCase);
        return new DbProbeRequest
        {
            Provider = KdsApiProviderNames.SqlServer,
            Server = NullIfBlank(Server),
            Database = NullIfBlank(Database),
            AuthMode = NullIfBlank(AuthMode),
            User = sqlLogin ? NullIfBlank(User) : null,
            Password = sqlLogin ? Password : null,
            Encrypt = Encrypt,
            TrustServerCertificate = TrustServerCertificate,
        };
    }

    private DbProbeOptions BuildProbeOptions() => new()
    {
        TimeoutMs = 3000,
        InitMode = SelectedInitMode ?? DbProbeInitModes.AutoCreate,
        DataRoot = _deps.Environment.DataRoot,
    };

    private BootstrapOptions BuildBootstrapOptions() => new()
    {
        DataRoot = _deps.Environment.DataRoot,
        ProbeTimeoutMs = 3000,
    };

    private BootstrapRequest BuildBootstrapRequest() => new()
    {
        Connection = BuildProbeRequest(),
        InitMode = SelectedInitMode ?? DbProbeInitModes.AutoCreate,
        Options = BuildBootstrapOptions(),
        ProgressCallback = this,
    };

    private ConnectionFile BuildConnectionFile()
    {
        var configuredAt = TruncateToSeconds(_deps.Environment.Clock.GetLocalNow())
            .ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

        if (IsSqlite)
        {
            return new ConnectionFile
            {
                SchemaVersion = ConnectionFile.CurrentSchemaVersion,
                Provider = KdsApiProviderNames.Sqlite,
                SqlitePath = NullIfBlank(SqlitePath),
                ConfiguredAt = configuredAt,
                ConfiguredBy = _deps.Environment.ConfiguredBy,
            };
        }

        var sqlLogin = string.Equals(AuthMode, DbAuthModes.SqlLogin, StringComparison.OrdinalIgnoreCase);
        return new ConnectionFile
        {
            SchemaVersion = ConnectionFile.CurrentSchemaVersion,
            Provider = KdsApiProviderNames.SqlServer,
            Server = Server.Trim(),
            Database = Database.Trim(),
            AuthMode = sqlLogin ? DbAuthModes.SqlLogin : DbAuthModes.Windows,
            User = sqlLogin ? User.Trim() : null,
            PasswordProtected = sqlLogin ? DbConnectionProtection.Protect(Password ?? string.Empty) : null,
            Encrypt = Encrypt,
            TrustServerCertificate = TrustServerCertificate,
            ConfiguredAt = configuredAt,
            ConfiguredBy = _deps.Environment.ConfiguredBy,
            SqlitePath = null,
        };
    }

    private void ClearDetection()
    {
        Report = null;
        _checks = [];
        OnPropertyChanged(nameof(Checks));
        WarnAcknowledged = false;
        SelectedInitMode = null;
        ValidationError = null;
        ValidationErrorCode = null;
        FailureMessage = null;
        ServiceWarning = null;
        LogPath = null;
        Recheck = null;
        ProgressText = string.Empty;
        ResetSteps();
        RaiseGuards();
    }

    private void ClearForm()
    {
        Server = string.Empty;
        Database = string.Empty;
        AuthMode = DbAuthModes.Windows;
        User = string.Empty;
        Password = string.Empty;
        RememberPassword = true;
        Encrypt = true;
        TrustServerCertificate = false;
        SqlitePath = string.Empty;
        ValidationError = null;
        ValidationErrorCode = null;
    }

    private bool HasCheckLevel(string code, string level)
    {
        if (Report is null)
        {
            return false;
        }

        foreach (var check in Report.Checks)
        {
            if (string.Equals(check.Code, code, StringComparison.Ordinal)
                && string.Equals(check.Level, level, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private void RaiseGuards()
    {
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(NextBlockedReason));
        OnPropertyChanged(nameof(CanGoBack));
    }

    private void SetFormField<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        if (SetProperty(ref field, value, propertyName))
        {
            RaiseGuards();
        }
    }

    private static string? NormalizeProvider(string? provider)
    {
        var trimmed = provider?.Trim();
        if (string.Equals(trimmed, KdsApiProviderNames.Sqlite, StringComparison.OrdinalIgnoreCase))
        {
            return KdsApiProviderNames.Sqlite;
        }

        if (string.Equals(trimmed, KdsApiProviderNames.SqlServer, StringComparison.OrdinalIgnoreCase))
        {
            return KdsApiProviderNames.SqlServer;
        }

        return null;
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value) =>
        new(value.Ticks - (value.Ticks % TimeSpan.TicksPerSecond), value.Offset);
}
