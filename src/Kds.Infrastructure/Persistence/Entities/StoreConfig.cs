namespace Kds.Infrastructure.Persistence.Entities;

using Kds.Core.Domain.Enums;

/// <summary>
/// 门店配置（单行表）（§9.1）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class StoreConfig
{
    public Guid Uid { get; set; }
    public string StoreId { get; set; } = null!;
    public string StoreCode { get; set; } = null!;
    public string StoreName { get; set; } = null!;
    public bool EnableWorkflowState { get; set; }
    public FlowMode FlowMode { get; set; }
    public int DefaultTotalTimeoutSeconds { get; set; }
    public decimal WarnRatio { get; set; }
    public bool TreatPlacedAsFired { get; set; }
    public bool HoldPauseCounting { get; set; }
    public bool AllowKitchenCancel { get; set; }
    public string SoldOutMode { get; set; } = null!;
    public bool EnableUndo { get; set; }
    public int UndoWindowSeconds { get; set; }
    public UndoScope UndoScope { get; set; }
    public bool UndoRequireSameOperator { get; set; }
    public bool UndoPrintVoidSlip { get; set; }
    public bool EnableManageUndo { get; set; }
    public string DefaultLang { get; set; } = null!;
    public string MainLang { get; set; } = null!;
    public int BusinessDayStartHour { get; set; }
    public string? MealPeriods { get; set; }
    public DateOnly? FirstBusinessDate { get; set; }
    public int MaintenanceWindowStartMinute { get; set; }
    public string CrossDayHandleMode { get; set; } = null!;
    public int CrossDayAutoCloseDays { get; set; }
    public bool CrossDayPromptOnSwitch { get; set; }
    public int OrderRetentionDays { get; set; }
    public int OrderHeaderRetentionDays { get; set; }
    public bool AutoCleanupEnabled { get; set; }
    public bool ArchiveEnabled { get; set; }
    public int StatAggregateHour { get; set; }
    public string LocalHistoryMode { get; set; } = null!;
    public int LocalBufferDaysAfterUpload { get; set; }
    public int CleanupHour { get; set; }
    public int DbSizeWarnMb { get; set; }
    public int LogRetentionDays { get; set; }
    public int LogMaxTotalMb { get; set; }
    public int LogCompressAfterDays { get; set; }
    public int CrashLogRetentionDays { get; set; }
    public string LogLevel { get; set; } = null!;
    public int SlowQueryThresholdMs { get; set; }
    public int DbLogWarnMb { get; set; }
    public string SqlServerRecoveryMode { get; set; } = null!;
    public int ScreenSessionDays { get; set; }
    public bool ScreenTokenRotation { get; set; }
    public int AdminSessionIdleMinutes { get; set; }
    public int AdminSessionAbsoluteHours { get; set; }
    public bool AllowScreenPinLogin { get; set; }
    public int LoginLockoutCount { get; set; }
    public int LoginLockoutMinutes { get; set; }
    public int PasswordMinLength { get; set; }
    public bool PasswordRequireComplex { get; set; }
    public string StaffSource { get; set; } = null!;
    public string? PosRoleMapJson { get; set; }
    public int PosStaffSyncIntervalMinutes { get; set; }
    public bool HqUploadEnabled { get; set; }
    public string HqUploadScope { get; set; } = null!;
    public string? HqEndpoint { get; set; }
    public string? HqStoreToken { get; set; }
    public int HqApiVersion { get; set; }
    public int HqBatchSize { get; set; }
    public int HqTimeoutSeconds { get; set; }
    public bool HqCompress { get; set; }
    public int HqRetryMaxCount { get; set; }
    public int HqUploadIntervalMinutes { get; set; }
    public bool HqInsecureTransportAllowed { get; set; }
    public int PollingIntervalSeconds { get; set; }
    public int PushSilenceSeconds { get; set; }
    public int DataStaleSeconds { get; set; }
    public int HeartbeatThresholdSeconds { get; set; }
    public int RevisionHistorySize { get; set; }
    public string CompareDivisorMode { get; set; } = null!;
    public string TtsProvider { get; set; } = null!;
    public int CallCooldownSeconds { get; set; }
    public string? CallQuietHours { get; set; }
    public bool CallAutoOnAllExpo { get; set; }
    public int TtsVolume { get; set; }
    public int TtsRate { get; set; }
    public string VoiceOutput { get; set; } = "Screen";
    public Guid? VoiceTerminalId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public bool IsDeleted { get; set; }
}
