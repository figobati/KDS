namespace Kds.Infrastructure.Persistence.Entities;

using Kds.Core.Domain.Enums;

/// <summary>
/// 终端屏幕配置（§9.2）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class TerminalConfig
{
    public Guid Uid { get; set; }
    public string StoreId { get; set; } = null!;
    public string TerminalCode { get; set; } = null!;
    public string TerminalName { get; set; } = null!;
    public TerminalType TerminalType { get; set; }
    public Stage? Role { get; set; }
    public string? VisibleStages { get; set; }
    public string? StationIds { get; set; }
    public string? TableIds { get; set; }
    public string? TableAreaIds { get; set; }
    public string BaseGroupMode { get; set; } = null!;
    public string DefaultView { get; set; } = null!;
    public string? LastActiveView { get; set; }
    public string CurrentLang { get; set; } = null!;
    public int PageSize { get; set; }
    public string ItemView_DetailMode { get; set; } = null!;
    public string ItemView_SortMode { get; set; } = null!;
    public string SingleView_SortMode { get; set; } = null!;
    public bool SingleView_HideCancelled { get; set; }
    public string TableView_SortMode { get; set; } = null!;
    public bool FixDishPosition { get; set; }
    public string CardSize { get; set; } = null!;
    public int CardRows { get; set; }
    public string DishSortMode { get; set; } = null!;
    public bool ShowCompleted { get; set; }
    public bool ConfirmWholeTable { get; set; }
    public bool HoldFireCountdown { get; set; }
    public bool SearchBumpWholeTable { get; set; }
    public int CallRepeatCount { get; set; }
    public bool SndNewOrder { get; set; }
    public bool SndFire { get; set; }
    public bool SndRemind { get; set; }
    public bool SndBumpSuccess { get; set; }
    public bool SndCall { get; set; }
    public bool PrintItemSlipOnBump { get; set; }
    public bool Merge_DiffOrder { get; set; }
    public bool Merge_DiffFlavor { get; set; }
    public bool Merge_DineInTakeaway { get; set; }
    public bool Merge_ComboAndNormal { get; set; }
    public bool Merge_Timeout { get; set; }
    public bool Merge_Rush { get; set; }
    public bool Merge_Hold { get; set; }
    public bool Merge_Topping_Prep { get; set; }
    public bool Merge_Topping_Cook { get; set; }
    public bool Merge_Topping_Expo { get; set; }
    public string? MergeRuleByStageJson { get; set; }
    public bool Merge_LinkedTable { get; set; }
    public bool Merge_LinkedTable_CrossArea { get; set; }
    public bool EnableOperate { get; set; }
    public bool IsEnabled { get; set; }
    public bool EnablePrint { get; set; }
    public bool EnableReprint { get; set; }
    public int PrintPriority { get; set; }
    public string? StaffName { get; set; }
    public string PaneLayout { get; set; } = null!;
    public bool EnableVoice { get; set; }
    public bool EnableCall { get; set; }
    public string VoiceConflictPolicy { get; set; } = "Queue";
    public bool EnableScreenWindowControls { get; set; }
    public string? DeviceKey { get; set; }
    public int AppliedConfigVersion { get; set; }
    public int ConfigVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public bool IsDeleted { get; set; }
}
