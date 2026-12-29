namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>StoreConfig</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.1）。
/// </summary>
public sealed class StoreConfigConfiguration : IEntityTypeConfiguration<StoreConfig>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<StoreConfig> builder)
    {
        builder.ToTable("StoreConfig");
        builder.HasKey(x => x.Uid);

        builder.Property(x => x.StoreId).IsRequired().HasMaxLength(StoreIdRules.DbMaxLength);
        builder.Property(x => x.StoreCode).IsRequired().HasMaxLength(64);
        builder.Property(x => x.StoreName).IsRequired().HasMaxLength(200);
        builder.Property(x => x.EnableWorkflowState).HasDefaultValue(true);
        builder.Property(x => x.FlowMode).HasConversion<string>().IsRequired().HasMaxLength(16).HasDefaultValue(FlowMode.Auto);
        builder.Property(x => x.DefaultTotalTimeoutSeconds).HasDefaultValue(1200);
        builder.Property(x => x.WarnRatio).HasPrecision(5, 2).HasDefaultValue(0.8m);
        builder.Property(x => x.TreatPlacedAsFired).HasDefaultValue(true);
        builder.Property(x => x.HoldPauseCounting).HasDefaultValue(true);
        builder.Property(x => x.AllowKitchenCancel).HasDefaultValue(false);
        builder.Property(x => x.SoldOutMode).IsRequired().HasMaxLength(32).HasDefaultValue("PosConfirm");
        builder.Property(x => x.EnableUndo).HasDefaultValue(true);
        builder.Property(x => x.UndoWindowSeconds).HasDefaultValue(120);
        builder.Property(x => x.UndoScope).HasConversion<string>().IsRequired().HasMaxLength(32).HasDefaultValue(UndoScope.PerDetail);
        builder.Property(x => x.UndoRequireSameOperator).HasDefaultValue(true);
        builder.Property(x => x.UndoPrintVoidSlip).HasDefaultValue(false);
        builder.Property(x => x.EnableManageUndo).HasDefaultValue(false);
        builder.Property(x => x.DefaultLang).IsRequired().HasMaxLength(16).HasDefaultValue("zh-CN");
        builder.Property(x => x.MainLang).IsRequired().HasMaxLength(16).HasDefaultValue("zh-CN");
        builder.Property(x => x.BusinessDayStartHour).HasDefaultValue(6);
        builder.Property(x => x.MealPeriods);
        builder.Property(x => x.FirstBusinessDate);
        builder.Property(x => x.MaintenanceWindowStartMinute).HasDefaultValue(30);
        builder.Property(x => x.CrossDayHandleMode).IsRequired().HasMaxLength(32).HasDefaultValue("MarkOnly");
        builder.Property(x => x.CrossDayAutoCloseDays).HasDefaultValue(1);
        builder.Property(x => x.CrossDayPromptOnSwitch).HasDefaultValue(true);
        builder.Property(x => x.OrderRetentionDays).HasDefaultValue(90);
        builder.Property(x => x.OrderHeaderRetentionDays).HasDefaultValue(365);
        builder.Property(x => x.AutoCleanupEnabled).HasDefaultValue(true);
        builder.Property(x => x.ArchiveEnabled).HasDefaultValue(true);
        builder.Property(x => x.StatAggregateHour).HasDefaultValue(3);
        builder.Property(x => x.LocalHistoryMode).IsRequired().HasMaxLength(32).HasDefaultValue("MoveToArchive");
        builder.Property(x => x.LocalBufferDaysAfterUpload).HasDefaultValue(30);
        builder.Property(x => x.CleanupHour).HasDefaultValue(4);
        builder.Property(x => x.DbSizeWarnMb).HasDefaultValue(2048);
        builder.Property(x => x.LogRetentionDays).HasDefaultValue(30);
        builder.Property(x => x.LogMaxTotalMb).HasDefaultValue(2048);
        builder.Property(x => x.LogCompressAfterDays).HasDefaultValue(7);
        builder.Property(x => x.CrashLogRetentionDays).HasDefaultValue(90);
        builder.Property(x => x.LogLevel).IsRequired().HasMaxLength(16).HasDefaultValue("Information");
        builder.Property(x => x.SlowQueryThresholdMs).HasDefaultValue(200);
        builder.Property(x => x.DbLogWarnMb).HasDefaultValue(2048);
        builder.Property(x => x.SqlServerRecoveryMode).IsRequired().HasMaxLength(8).HasDefaultValue("SIMPLE");
        builder.Property(x => x.ScreenSessionDays).HasDefaultValue(30);
        builder.Property(x => x.ScreenTokenRotation).HasDefaultValue(true);
        builder.Property(x => x.AdminSessionIdleMinutes).HasDefaultValue(30);
        builder.Property(x => x.AdminSessionAbsoluteHours).HasDefaultValue(12);
        builder.Property(x => x.AllowScreenPinLogin).HasDefaultValue(true);
        builder.Property(x => x.LoginLockoutCount).HasDefaultValue(5);
        builder.Property(x => x.LoginLockoutMinutes).HasDefaultValue(15);
        builder.Property(x => x.PasswordMinLength).HasDefaultValue(8);
        builder.Property(x => x.PasswordRequireComplex).HasDefaultValue(true);
        builder.Property(x => x.StaffSource).IsRequired().HasMaxLength(24).HasDefaultValue("Local");
        builder.Property(x => x.PosRoleMapJson);
        builder.Property(x => x.PosStaffSyncIntervalMinutes).HasDefaultValue(60);
        builder.Property(x => x.HqUploadEnabled).HasDefaultValue(false);
        builder.Property(x => x.HqUploadScope).IsRequired().HasMaxLength(32).HasDefaultValue("StatOnly");
        builder.Property(x => x.HqEndpoint).HasMaxLength(500);
        builder.Property(x => x.HqStoreToken).HasMaxLength(500);
        builder.Property(x => x.HqApiVersion).HasDefaultValue(1);
        builder.Property(x => x.HqBatchSize).HasDefaultValue(500);
        builder.Property(x => x.HqTimeoutSeconds).HasDefaultValue(30);
        builder.Property(x => x.HqCompress).HasDefaultValue(true);
        builder.Property(x => x.HqRetryMaxCount).HasDefaultValue(10);
        builder.Property(x => x.HqUploadIntervalMinutes).HasDefaultValue(5);
        builder.Property(x => x.HqInsecureTransportAllowed).HasDefaultValue(false);
        builder.Property(x => x.PollingIntervalSeconds).HasDefaultValue(15);
        builder.Property(x => x.PushSilenceSeconds).HasDefaultValue(30);
        builder.Property(x => x.DataStaleSeconds).HasDefaultValue(90);
        builder.Property(x => x.HeartbeatThresholdSeconds).HasDefaultValue(60);
        builder.Property(x => x.RevisionHistorySize).HasDefaultValue(300);
        builder.Property(x => x.CompareDivisorMode).IsRequired().HasMaxLength(32).HasDefaultValue("EffectiveDays");
        builder.Property(x => x.TtsProvider).IsRequired().HasMaxLength(32).HasDefaultValue("Console");
        builder.Property(x => x.CallCooldownSeconds).HasDefaultValue(30);
        builder.Property(x => x.CallQuietHours).HasMaxLength(50);
        builder.Property(x => x.CallAutoOnAllExpo).HasDefaultValue(false);
        builder.Property(x => x.TtsVolume).HasDefaultValue(100);
        builder.Property(x => x.TtsRate).HasDefaultValue(0);
        builder.Property(x => x.VoiceOutput).IsRequired().HasMaxLength(16).HasDefaultValue("Screen");
        builder.Property(x => x.VoiceTerminalId);
        builder.Property(x => x.CreatedAt);
        builder.Property(x => x.CreatedBy).HasMaxLength(64);
        builder.Property(x => x.UpdatedAt);
        builder.Property(x => x.UpdatedBy).HasMaxLength(64);
        builder.Property(x => x.IsDeleted).HasDefaultValue(false);

        builder.HasIndex(x => x.StoreId, "UX_StoreConfig_Store").IsUnique();
    }
}
