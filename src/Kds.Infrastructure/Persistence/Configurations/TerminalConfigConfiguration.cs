namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>TerminalConfig</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.2）。
/// </summary>
public sealed class TerminalConfigConfiguration : IEntityTypeConfiguration<TerminalConfig>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<TerminalConfig> builder)
    {
        builder.ToTable("TerminalConfig");
        builder.HasKey(x => x.Uid);

        builder.Property(x => x.StoreId).IsRequired().HasMaxLength(StoreIdRules.DbMaxLength);
        builder.Property(x => x.TerminalCode).IsRequired().HasMaxLength(64);
        builder.Property(x => x.TerminalName).IsRequired().HasMaxLength(200);
        builder.Property(x => x.TerminalType).HasConversion<string>().IsRequired().HasMaxLength(32).HasDefaultValue(TerminalType.Station);
        builder.Property(x => x.Role).HasConversion<string>().HasMaxLength(16);
        builder.Property(x => x.VisibleStages).HasMaxLength(50);
        builder.Property(x => x.StationIds);
        builder.Property(x => x.TableIds);
        builder.Property(x => x.TableAreaIds);
        builder.Property(x => x.BaseGroupMode).IsRequired().HasMaxLength(32).HasDefaultValue("TableMode");
        builder.Property(x => x.DefaultView).IsRequired().HasMaxLength(32).HasDefaultValue("BaseGroupView");
        builder.Property(x => x.LastActiveView).HasMaxLength(32);
        builder.Property(x => x.CurrentLang).IsRequired().HasMaxLength(16).HasDefaultValue("zh-CN");
        builder.Property(x => x.PageSize).HasDefaultValue(20);
        builder.Property(x => x.ItemView_DetailMode).IsRequired().HasMaxLength(32).HasDefaultValue("SinglePortion");
        builder.Property(x => x.ItemView_SortMode).IsRequired().HasMaxLength(32).HasDefaultValue("TableFirst");
        builder.Property(x => x.SingleView_SortMode).IsRequired().HasMaxLength(32).HasDefaultValue("WaitDuration");
        builder.Property(x => x.SingleView_HideCancelled).HasDefaultValue(false);
        builder.Property(x => x.TableView_SortMode).IsRequired().HasMaxLength(32).HasDefaultValue("TableOrder");
        builder.Property(x => x.FixDishPosition).HasDefaultValue(false);
        builder.Property(x => x.CardSize).IsRequired().HasMaxLength(4).HasDefaultValue("S");
        builder.Property(x => x.CardRows).HasDefaultValue(0);
        builder.Property(x => x.DishSortMode).IsRequired().HasMaxLength(16).HasDefaultValue("OrderSeq");
        builder.Property(x => x.ShowCompleted).HasDefaultValue(true);
        builder.Property(x => x.ConfirmWholeTable).HasDefaultValue(true);
        builder.Property(x => x.HoldFireCountdown).HasDefaultValue(false);
        builder.Property(x => x.SearchBumpWholeTable).HasDefaultValue(false);
        builder.Property(x => x.CallRepeatCount).HasDefaultValue(1);
        builder.Property(x => x.SndNewOrder).HasDefaultValue(true);
        builder.Property(x => x.SndFire).HasDefaultValue(true);
        builder.Property(x => x.SndRemind).HasDefaultValue(true);
        builder.Property(x => x.SndBumpSuccess).HasDefaultValue(true);
        builder.Property(x => x.SndCall).HasDefaultValue(true);
        builder.Property(x => x.PrintItemSlipOnBump).HasDefaultValue(false);
        builder.Property(x => x.Merge_DiffOrder).HasDefaultValue(true);
        builder.Property(x => x.Merge_DiffFlavor).HasDefaultValue(true);
        builder.Property(x => x.Merge_DineInTakeaway).HasDefaultValue(true);
        builder.Property(x => x.Merge_ComboAndNormal).HasDefaultValue(true);
        builder.Property(x => x.Merge_Timeout).HasDefaultValue(true);
        builder.Property(x => x.Merge_Rush).HasDefaultValue(true);
        builder.Property(x => x.Merge_Hold).HasDefaultValue(true);
        builder.Property(x => x.Merge_Topping_Prep).HasDefaultValue(false);
        builder.Property(x => x.Merge_Topping_Cook).HasDefaultValue(false);
        builder.Property(x => x.Merge_Topping_Expo).HasDefaultValue(true);
        builder.Property(x => x.MergeRuleByStageJson);
        builder.Property(x => x.Merge_LinkedTable).HasDefaultValue(false);
        builder.Property(x => x.Merge_LinkedTable_CrossArea).HasDefaultValue(false);
        builder.Property(x => x.EnableOperate).HasDefaultValue(true);
        builder.Property(x => x.IsEnabled).HasDefaultValue(true);
        builder.Property(x => x.EnablePrint).HasDefaultValue(false);
        builder.Property(x => x.EnableReprint).HasDefaultValue(false);
        builder.Property(x => x.PrintPriority).HasDefaultValue(0);
        builder.Property(x => x.StaffName).HasMaxLength(64);
        builder.Property(x => x.PaneLayout).IsRequired().HasMaxLength(16).HasDefaultValue("Single");
        builder.Property(x => x.EnableVoice).HasDefaultValue(true);
        builder.Property(x => x.EnableCall).HasDefaultValue(true);
        builder.Property(x => x.VoiceConflictPolicy).IsRequired().HasMaxLength(16).HasDefaultValue("Queue");
        builder.Property(x => x.EnableScreenWindowControls).HasDefaultValue(false);
        builder.Property(x => x.DeviceKey).HasMaxLength(200);
        builder.Property(x => x.AppliedConfigVersion).HasDefaultValue(0);
        builder.Property(x => x.ConfigVersion).HasDefaultValue(1);
        builder.Property(x => x.CreatedAt);
        builder.Property(x => x.CreatedBy).HasMaxLength(64);
        builder.Property(x => x.UpdatedAt);
        builder.Property(x => x.UpdatedBy).HasMaxLength(64);
        builder.Property(x => x.IsDeleted).HasDefaultValue(false);

        builder.HasIndex(x => new { x.StoreId, x.TerminalCode }, "UX_TerminalConfig_Code").IsUnique();
    }
}
