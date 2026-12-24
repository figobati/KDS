namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>OrderDetail</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.4）。
/// </summary>
public sealed class OrderDetailConfiguration : IEntityTypeConfiguration<OrderDetail>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<OrderDetail> builder)
    {
        builder.ToTable("OrderDetail");
        builder.HasKey(x => x.DetailId);

        builder.Property(x => x.OrderId);
        builder.Property(x => x.TableId);
        builder.Property(x => x.LineNo);
        builder.Property(x => x.DishItemId);
        builder.Property(x => x.DishName).IsRequired().HasMaxLength(200);
        builder.Property(x => x.Spec).HasMaxLength(100);
        builder.Property(x => x.Taste).HasMaxLength(200);
        builder.Property(x => x.Method).HasMaxLength(200);
        builder.Property(x => x.Qty).HasPrecision(18, 3).HasDefaultValue(1m);
        builder.Property(x => x.CompletedQty).HasPrecision(18, 3).HasDefaultValue(0m);
        builder.Property(x => x.CancelledQty).HasPrecision(18, 3).HasDefaultValue(0m);
        builder.Property(x => x.QtyStepSnapshot).HasPrecision(18, 3).HasDefaultValue(1m);
        builder.Property(x => x.Unit).IsRequired().HasMaxLength(16).HasDefaultValue("份");
        builder.Property(x => x.TableNo).HasMaxLength(64);
        builder.Property(x => x.TableSortOrder);
        builder.Property(x => x.IsGift).HasDefaultValue(false);
        builder.Property(x => x.GiftQty).HasPrecision(18, 3).HasDefaultValue(0m);
        builder.Property(x => x.IsCancel).HasDefaultValue(false);
        builder.Property(x => x.IsRush).HasDefaultValue(false);
        builder.Property(x => x.IsRemind).HasDefaultValue(false);
        builder.Property(x => x.IsAdded).HasDefaultValue(false);
        builder.Property(x => x.IsHold).HasDefaultValue(false);
        builder.Property(x => x.IsFire).HasDefaultValue(false);
        builder.Property(x => x.SpecialFlags);
        builder.Property(x => x.NoticeName).HasMaxLength(200);
        builder.Property(x => x.NoticeAt);
        builder.Property(x => x.IsComboItem).HasDefaultValue(false);
        builder.Property(x => x.ComboNo).HasMaxLength(64);
        builder.Property(x => x.ComboName).HasMaxLength(200);
        builder.Property(x => x.ComboSeq);
        builder.Property(x => x.ComboItemTotal);
        builder.Property(x => x.WaiterName).HasMaxLength(64);
        builder.Property(x => x.UnitPrice).HasPrecision(18, 4);
        builder.Property(x => x.Amount).HasPrecision(18, 4);
        builder.Property(x => x.RemindCount).HasDefaultValue(0);
        builder.Property(x => x.RemindAt);
        builder.Property(x => x.RemindBy).HasMaxLength(64);
        builder.Property(x => x.CancelAt);
        builder.Property(x => x.CancelBy).HasMaxLength(64);
        builder.Property(x => x.CancelReason).HasMaxLength(200);
        builder.Property(x => x.VoidQty).HasPrecision(18, 3).HasDefaultValue(0m);
        builder.Property(x => x.VoidReasonCode);
        builder.Property(x => x.VoidRemark).HasMaxLength(200);
        builder.Property(x => x.VoidAt);
        builder.Property(x => x.VoidBy).HasMaxLength(64);
        builder.Property(x => x.WorkflowStage).HasConversion<string>().IsRequired().HasMaxLength(16).HasDefaultValue(WorkflowStage.Pending);
        builder.Property(x => x.StageStatus).HasConversion<string>().IsRequired().HasMaxLength(16).HasDefaultValue(StageStatus.Waiting);
        builder.Property(x => x.StagePathSnapshot).IsRequired().HasMaxLength(50).HasDefaultValue("Prep,Cook,Expo");
        builder.Property(x => x.StageStandardSeconds);
        builder.Property(x => x.StageBeginTime);
        builder.Property(x => x.StageCompleteTime);
        builder.Property(x => x.StageElapsedSeconds);
        builder.Property(x => x.StatusUpdatedAt);
        builder.Property(x => x.LastBumpStage).HasConversion<string>().HasMaxLength(16);
        builder.Property(x => x.LastBumpTerminalId);
        builder.Property(x => x.LastBumpOperator).HasMaxLength(64);
        builder.Property(x => x.LastBumpAt);
        builder.Property(x => x.CurrentStationId);
        builder.Property(x => x.SkippedStages).HasMaxLength(50);
        builder.Property(x => x.NotifyState).HasDefaultValue(0);
        builder.Property(x => x.NotifyFlags).HasDefaultValue(0);
        builder.Property(x => x.FirstFireAt);
        builder.Property(x => x.LastFireAt);
        builder.Property(x => x.HoldCount).HasDefaultValue(0);
        builder.Property(x => x.HoldAccumSeconds).HasDefaultValue(0);
        builder.Property(x => x.TotalWaitBeginTime);
        builder.Property(x => x.TotalTimeoutSeconds);
        builder.Property(x => x.TotalTimeoutSource).HasConversion<string>().IsRequired().HasMaxLength(16).HasDefaultValue(TimeoutSource.Store);
        builder.Property(x => x.ProducedAt);
        builder.Property(x => x.ProducedSeconds);
        builder.Property(x => x.IsTimeout).HasDefaultValue(false);
        builder.Property(x => x.TimeoutSeconds);
        builder.Property(x => x.BusinessDate);
        builder.Property(x => x.MealPeriod).HasConversion<string>().HasMaxLength(16);
        builder.Property(x => x.IsCrossDay).HasDefaultValue(false);
        builder.Property(x => x.CrossDayDays).HasDefaultValue(0);
        builder.Property(x => x.ClosedAt);
        builder.Property(x => x.ClosedReason).HasMaxLength(200);
        builder.Property(x => x.Version).IsConcurrencyToken().HasDefaultValue(0);
        builder.Property(x => x.CreatedAt);
        builder.Property(x => x.CreatedBy).HasMaxLength(64);
        builder.Property(x => x.UpdatedAt);
        builder.Property(x => x.UpdatedBy).HasMaxLength(64);
        builder.Property(x => x.IsDeleted).HasDefaultValue(false);

        builder.HasIndex(x => new { x.OrderId, x.LineNo }, "UX_OrderDetail_LineNo").IsUnique();
        builder.HasIndex(x => new { x.WorkflowStage, x.StageStatus }, "IX_OrderDetail_Stage");
        builder.HasIndex(x => new { x.CurrentStationId, x.WorkflowStage }, "IX_OrderDetail_Station");
        builder.HasIndex(x => x.TableId, "IX_OrderDetail_Table");
        builder.HasIndex(x => new { x.OrderId, x.ComboNo }, "IX_OrderDetail_Combo");
        builder.HasIndex(x => x.BusinessDate, "IX_OrderDetail_Biz");
        builder.HasIndex(x => new { x.BusinessDate, x.CancelAt }, "IX_OrderDetail_Biz_Cancel");
        builder.HasIndex(x => new { x.BusinessDate, x.RemindAt }, "IX_OrderDetail_Biz_Remind");
        builder.HasIndex(x => new { x.BusinessDate, x.TimeoutSeconds }, "IX_OrderDetail_Biz_Timeout");
        builder.HasIndex(x => new { x.BusinessDate, x.VoidAt }, "IX_OrderDetail_Biz_Void");
        builder.HasIndex(x => new { x.BusinessDate, x.DishItemId }, "IX_OrderDetail_Biz_Item");
        builder.HasIndex(x => new { x.BusinessDate, x.WaiterName }, "IX_OrderDetail_Biz_Waiter");
        builder.HasIndex(x => new { x.IsCrossDay, x.BusinessDate }, "IX_OrderDetail_CrossDay");

        builder.HasOne<OrderHeader>().WithMany().HasForeignKey(x => x.OrderId).HasConstraintName("FK_OrderDetail_Order").OnDelete(DeleteBehavior.Restrict);
    }
}
