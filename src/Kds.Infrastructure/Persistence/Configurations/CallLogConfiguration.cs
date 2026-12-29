namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>CallLog</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.15c）。
/// </summary>
public sealed class CallLogConfiguration : IEntityTypeConfiguration<CallLog>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CallLog> builder)
    {
        builder.ToTable("CallLog");
        builder.HasKey(x => x.Uid);

        builder.Property(x => x.StoreId).IsRequired().HasMaxLength(StoreIdRules.DbMaxLength);
        builder.Property(x => x.OrderId);
        builder.Property(x => x.TableId);
        builder.Property(x => x.TableCodeSnapshot).HasMaxLength(64);
        builder.Property(x => x.TerminalId);
        // 播报落点屏 Uid（Screen 模式 = 目标屏；Master 模式 / 未播 = NULL；设计 voice-screen-playback §4.1）
        builder.Property(x => x.PlayTerminalId);
        builder.Property(x => x.OperatorName).HasMaxLength(64);
        builder.Property(x => x.TriggerSource).IsRequired().HasMaxLength(16).HasDefaultValue("Manual");
        builder.Property(x => x.RenderedText).HasMaxLength(500);
        builder.Property(x => x.TemplateKind).HasMaxLength(32);
        builder.Property(x => x.Lang).HasMaxLength(16);
        builder.Property(x => x.TtsProvider).HasMaxLength(32);
        builder.Property(x => x.SpeakResult).IsRequired().HasMaxLength(16).HasDefaultValue("Skipped");
        // SkipReason 值域（列级）：QuietHours / VoiceDisabled / TemplateEmpty / NoTts / VoiceTargetInvalid；NULL 且 Skipped = 待播
        builder.Property(x => x.SkipReason).HasMaxLength(32);
        // ErrorMessage 值域（列级，截断 200）：TtsVoiceUnavailable:{lang} / Timeout / ProviderReturnedFalse / PlatformNotSupported / 异常首行；
        // 新增屏侧码：ScreenOffline / ScreenPushFailed / ScreenAckTimeout / AudioTooLarge / AudioNotFound / AudioFetchFailed /
        // AutoplayBlocked / PlayError / PlayQueueFull / PlayFailed（设计 voice-screen-playback §4.15）
        builder.Property(x => x.ErrorMessage).HasMaxLength(200);
        builder.Property(x => x.BusinessDate);
        builder.Property(x => x.CreatedAt);

        builder.HasIndex(x => new { x.StoreId, x.TableId, x.CreatedAt }, "IX_CallLog_Cooldown");
        builder.HasIndex(x => new { x.StoreId, x.BusinessDate }, "IX_CallLog_Biz");
    }
}
