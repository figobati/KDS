namespace Kds.Api.Validation;

using System.Text.Json;

/// <summary>
/// 入站事件 schema 校验器：按 <c>docs/Prd/schema/inbound.schema.json</c> 的 <c>Order.Create</c> / <c>Order.Update</c> /
/// <c>Item.Remove</c> / <c>Item.Rename</c> / <c>Order.Cancel</c> / <c>Order.Remind</c> / <c>Order.Rush</c> /
/// <c>Order.Hold</c> / <c>Order.Release</c> / <c>Item.Notify</c> / <c>Order.Split</c> /
/// <c>Menu.Sync</c> / <c>DiningTable.Sync</c> / <c>Station.Sync</c> / <c>Staff.Sync</c> /
/// <c>Item.Void</c> / <c>Item.SoldOut</c> 变体严格校验。
/// </summary>
/// <remarks>
/// schema 文件唯一真源在 <c>docs/Prd/schema/</c>：构建时复制到输出 <c>schema/</c> 目录，
/// 同时兼容从 <c>bin/Release/net10.0</c> 向上找仓库 <c>docs/Prd/schema</c>（开发 / 测试场景）。
/// 字段清单不在代码里另抄一份——改契约 schema 即生效。
/// </remarks>
public sealed class InboundSchemaValidator
{
    /// <summary>本端点当前承接的入站事件类型。</summary>
    public const string OrderCreate = "Order.Create";

    /// <summary>改单事件类型（加菜 / 改数量 / 改备注 / 改规格）。</summary>
    public const string OrderUpdate = "Order.Update";

    /// <summary>退菜事件类型（按份，只能退未出品份）。</summary>
    public const string ItemRemove = "Item.Remove";

    /// <summary>临时菜改名事件类型（只改进行中明细）。</summary>
    public const string ItemRename = "Item.Rename";

    /// <summary>整单取消事件类型。</summary>
    public const string OrderCancel = "Order.Cancel";

    /// <summary>催菜事件类型。</summary>
    public const string OrderRemind = "Order.Remind";

    /// <summary>加急事件类型。</summary>
    public const string OrderRush = "Order.Rush";

    /// <summary>等叫事件类型（订单级扇出）。</summary>
    public const string OrderHold = "Order.Hold";

    /// <summary>起菜 / 取消等叫事件类型（订单级扇出）。</summary>
    public const string OrderRelease = "Order.Release";

    /// <summary>通知单状态事件类型（单菜级；NotifyState 号段校验在业务层，未知值忽略 + 告警）。</summary>
    public const string ItemNotify = "Item.Notify";

    /// <summary>拆单 / 并台 / 换桌事件类型（桌台归属变更）。</summary>
    public const string OrderSplit = "Order.Split";

    /// <summary>品项基础资料同步事件类型（按 ItemCode upsert）。</summary>
    public const string MenuSync = "Menu.Sync";

    /// <summary>桌台基础资料同步事件类型（按 ExternalTableId / Uid / TableCode upsert）。</summary>
    public const string DiningTableSync = "DiningTable.Sync";

    /// <summary>档口基础资料同步事件类型（按 StationCode upsert）。</summary>
    public const string StationSync = "Station.Sync";

    /// <summary>员工基础资料同步事件类型（按 ExternalId / 工号 upsert）。</summary>
    public const string StaffSync = "Staff.Sync";

    /// <summary>报损事件类型（POS 发起；VoidQty ≤ CompletedQty − 已报损 的业务不变量在服务层校验）。</summary>
    public const string ItemVoid = "Item.Void";

    /// <summary>沽清状态结果事件类型（POS → KDS：Active / Rejected / Ended）。</summary>
    public const string ItemSoldOut = "Item.SoldOut";

    /// <summary>通用单品通知事件类型（显示专用：NoticeName 原样显示，不碰状态机）。</summary>
    public const string ItemNotice = "Item.Notice";

    /// <summary>通用整桌通知事件类型（显示专用：NoticeName 原样显示，不碰状态机）。</summary>
    public const string OrderNotice = "Order.Notice";

    private const string InboundDocument = "inbound.schema.json";

    private readonly JsonSchemaSet _schemas;
    private readonly JsonElement _orderCreateSchema;
    private readonly JsonElement _orderUpdateSchema;
    private readonly JsonElement _itemRemoveSchema;
    private readonly JsonElement _itemRenameSchema;
    private readonly JsonElement _orderCancelSchema;
    private readonly JsonElement _orderRemindSchema;
    private readonly JsonElement _orderRushSchema;
    private readonly JsonElement _orderHoldSchema;
    private readonly JsonElement _orderReleaseSchema;
    private readonly JsonElement _itemNotifySchema;
    private readonly JsonElement _orderSplitSchema;
    private readonly JsonElement _menuSyncSchema;
    private readonly JsonElement _diningTableSyncSchema;
    private readonly JsonElement _stationSyncSchema;
    private readonly JsonElement _staffSyncSchema;
    private readonly JsonElement _itemVoidSchema;
    private readonly JsonElement _itemSoldOutSchema;
    private readonly JsonElement _itemNoticeSchema;
    private readonly JsonElement _orderNoticeSchema;

    private InboundSchemaValidator(JsonSchemaSet schemas)
    {
        _schemas = schemas;
        _orderCreateSchema = schemas.ResolveRef(InboundDocument, "#/$defs/OrderCreate");
        _orderUpdateSchema = schemas.ResolveRef(InboundDocument, "#/$defs/OrderUpdate");
        _itemRemoveSchema = schemas.ResolveRef(InboundDocument, "#/$defs/ItemRemove");
        _itemRenameSchema = schemas.ResolveRef(InboundDocument, "#/$defs/ItemRename");
        _orderCancelSchema = schemas.ResolveRef(InboundDocument, "#/$defs/OrderCancel");
        _orderRemindSchema = schemas.ResolveRef(InboundDocument, "#/$defs/OrderRemind");
        _orderRushSchema = schemas.ResolveRef(InboundDocument, "#/$defs/OrderRush");
        _orderHoldSchema = schemas.ResolveRef(InboundDocument, "#/$defs/OrderHold");
        _orderReleaseSchema = schemas.ResolveRef(InboundDocument, "#/$defs/OrderRelease");
        _itemNotifySchema = schemas.ResolveRef(InboundDocument, "#/$defs/ItemNotify");
        _orderSplitSchema = schemas.ResolveRef(InboundDocument, "#/$defs/OrderSplit");
        _menuSyncSchema = schemas.ResolveRef(InboundDocument, "#/$defs/MenuSync");
        _diningTableSyncSchema = schemas.ResolveRef(InboundDocument, "#/$defs/DiningTableSync");
        _stationSyncSchema = schemas.ResolveRef(InboundDocument, "#/$defs/StationSync");
        _staffSyncSchema = schemas.ResolveRef(InboundDocument, "#/$defs/StaffSync");
        _itemVoidSchema = schemas.ResolveRef(InboundDocument, "#/$defs/ItemVoid");
        _itemSoldOutSchema = schemas.ResolveRef(InboundDocument, "#/$defs/ItemSoldOut");
        _itemNoticeSchema = schemas.ResolveRef(InboundDocument, "#/$defs/ItemNotice");
        _orderNoticeSchema = schemas.ResolveRef(InboundDocument, "#/$defs/OrderNotice");
    }

    /// <summary>加载 schema（自动探测 schema 目录）。</summary>
    /// <param name="schemaDirectory">显式目录；空 = 自动探测。</param>
    public static InboundSchemaValidator Load(string? schemaDirectory = null)
    {
        var directory = ResolveSchemaDirectory(schemaDirectory);
        return new InboundSchemaValidator(JsonSchemaSet.LoadFromDirectory(directory));
    }

    /// <summary>按 <c>Order.Create</c> 变体校验整份事件（信封 + Payload）。</summary>
    /// <param name="root">事件根 JSON。</param>
    /// <returns>全部违规项（空 = 通过）。</returns>
    public IReadOnlyList<SchemaViolation> ValidateOrderCreate(JsonElement root)
        => _schemas.Validate(root, _orderCreateSchema, InboundDocument);

    /// <summary>按 <c>Order.Update</c> 变体校验整份事件（信封 + const EventType + Payload，严格口径同 Order.Create）。</summary>
    /// <param name="root">事件根 JSON。</param>
    /// <returns>全部违规项（空 = 通过）。</returns>
    public IReadOnlyList<SchemaViolation> ValidateOrderUpdate(JsonElement root)
        => _schemas.Validate(root, _orderUpdateSchema, InboundDocument);

    /// <summary>按 <c>Item.Remove</c> 变体校验整份事件（信封 + const EventType + Payload，严格口径同 Order.Create）。</summary>
    /// <param name="root">事件根 JSON。</param>
    /// <returns>全部违规项（空 = 通过）。</returns>
    public IReadOnlyList<SchemaViolation> ValidateItemRemove(JsonElement root)
        => _schemas.Validate(root, _itemRemoveSchema, InboundDocument);

    /// <summary>按 <c>Item.Rename</c> 变体校验整份事件（信封 + const EventType + Payload，严格口径同 Order.Create）。</summary>
    /// <param name="root">事件根 JSON。</param>
    /// <returns>全部违规项（空 = 通过）。</returns>
    public IReadOnlyList<SchemaViolation> ValidateItemRename(JsonElement root)
        => _schemas.Validate(root, _itemRenameSchema, InboundDocument);

    /// <summary>按 <c>Order.Cancel</c> 变体校验整份事件（信封 + const EventType + Payload，严格口径同 Order.Create）。</summary>
    /// <param name="root">事件根 JSON。</param>
    /// <returns>全部违规项（空 = 通过）。</returns>
    public IReadOnlyList<SchemaViolation> ValidateOrderCancel(JsonElement root)
        => _schemas.Validate(root, _orderCancelSchema, InboundDocument);

    /// <summary>按 <c>Order.Remind</c> 变体校验整份事件（信封 + const EventType + Payload，严格口径同 Order.Create）。</summary>
    /// <param name="root">事件根 JSON。</param>
    /// <returns>全部违规项（空 = 通过）。</returns>
    public IReadOnlyList<SchemaViolation> ValidateOrderRemind(JsonElement root)
        => _schemas.Validate(root, _orderRemindSchema, InboundDocument);

    /// <summary>按 <c>Order.Rush</c> 变体校验整份事件（信封 + const EventType + Payload，严格口径同 Order.Create）。</summary>
    /// <param name="root">事件根 JSON。</param>
    /// <returns>全部违规项（空 = 通过）。</returns>
    public IReadOnlyList<SchemaViolation> ValidateOrderRush(JsonElement root)
        => _schemas.Validate(root, _orderRushSchema, InboundDocument);

    /// <summary>按 <c>Order.Hold</c> 变体校验整份事件（信封 + const EventType + Payload，严格口径同 Order.Create）。</summary>
    /// <param name="root">事件根 JSON。</param>
    /// <returns>全部违规项（空 = 通过）。</returns>
    public IReadOnlyList<SchemaViolation> ValidateOrderHold(JsonElement root)
        => _schemas.Validate(root, _orderHoldSchema, InboundDocument);

    /// <summary>按 <c>Order.Release</c> 变体校验整份事件（信封 + const EventType + Payload，严格口径同 Order.Create）。</summary>
    /// <param name="root">事件根 JSON。</param>
    /// <returns>全部违规项（空 = 通过）。</returns>
    public IReadOnlyList<SchemaViolation> ValidateOrderRelease(JsonElement root)
        => _schemas.Validate(root, _orderReleaseSchema, InboundDocument);

    /// <summary>按 <c>Item.Notify</c> 变体校验整份事件（信封 + const EventType + Payload，严格口径同 Order.Create）。</summary>
    /// <param name="root">事件根 JSON。</param>
    /// <returns>全部违规项（空 = 通过）。</returns>
    public IReadOnlyList<SchemaViolation> ValidateItemNotify(JsonElement root)
        => _schemas.Validate(root, _itemNotifySchema, InboundDocument);

    /// <summary>按 <c>Order.Split</c> 变体校验整份事件（信封 + const EventType + Payload，严格口径同 Order.Create）。</summary>
    /// <param name="root">事件根 JSON。</param>
    /// <returns>全部违规项（空 = 通过）。</returns>
    public IReadOnlyList<SchemaViolation> ValidateOrderSplit(JsonElement root)
        => _schemas.Validate(root, _orderSplitSchema, InboundDocument);

    /// <summary>按 <c>Menu.Sync</c> 变体校验整份事件（信封 + const EventType + Payload，严格口径同 Order.Create）。</summary>
    /// <param name="root">事件根 JSON。</param>
    /// <returns>全部违规项（空 = 通过）。</returns>
    public IReadOnlyList<SchemaViolation> ValidateMenuSync(JsonElement root)
        => _schemas.Validate(root, _menuSyncSchema, InboundDocument);

    /// <summary>按 <c>DiningTable.Sync</c> 变体校验整份事件（信封 + const EventType + Payload，严格口径同 Order.Create）。</summary>
    /// <param name="root">事件根 JSON。</param>
    /// <returns>全部违规项（空 = 通过）。</returns>
    public IReadOnlyList<SchemaViolation> ValidateDiningTableSync(JsonElement root)
        => _schemas.Validate(root, _diningTableSyncSchema, InboundDocument);

    /// <summary>按 <c>Station.Sync</c> 变体校验整份事件（信封 + const EventType + Payload，严格口径同 Order.Create）。</summary>
    /// <param name="root">事件根 JSON。</param>
    /// <returns>全部违规项（空 = 通过）。</returns>
    public IReadOnlyList<SchemaViolation> ValidateStationSync(JsonElement root)
        => _schemas.Validate(root, _stationSyncSchema, InboundDocument);

    /// <summary>按 <c>Staff.Sync</c> 变体校验整份事件（信封 + const EventType + Payload，严格口径同 Order.Create）。</summary>
    /// <param name="root">事件根 JSON。</param>
    /// <returns>全部违规项（空 = 通过）。</returns>
    public IReadOnlyList<SchemaViolation> ValidateStaffSync(JsonElement root)
        => _schemas.Validate(root, _staffSyncSchema, InboundDocument);

    /// <summary>按 <c>Item.Void</c> 变体校验整份事件（信封 + const EventType + Payload，严格口径同 Order.Create）。</summary>
    /// <param name="root">事件根 JSON。</param>
    /// <returns>全部违规项（空 = 通过）。</returns>
    public IReadOnlyList<SchemaViolation> ValidateItemVoid(JsonElement root)
        => _schemas.Validate(root, _itemVoidSchema, InboundDocument);

    /// <summary>按 <c>Item.SoldOut</c> 变体校验整份事件（信封 + const EventType + Payload，严格口径同 Order.Create）。</summary>
    /// <param name="root">事件根 JSON。</param>
    /// <returns>全部违规项（空 = 通过）。</returns>
    public IReadOnlyList<SchemaViolation> ValidateItemSoldOut(JsonElement root)
        => _schemas.Validate(root, _itemSoldOutSchema, InboundDocument);

    /// <summary>按 <c>Item.Notice</c> 变体校验整份事件（信封 + const EventType + Payload，严格口径同 Order.Create）。</summary>
    /// <param name="root">事件根 JSON。</param>
    /// <returns>全部违规项（空 = 通过）。</returns>
    public IReadOnlyList<SchemaViolation> ValidateItemNotice(JsonElement root)
        => _schemas.Validate(root, _itemNoticeSchema, InboundDocument);

    /// <summary>按 <c>Order.Notice</c> 变体校验整份事件（信封 + const EventType + Payload，严格口径同 Order.Create）。</summary>
    /// <param name="root">事件根 JSON。</param>
    /// <returns>全部违规项（空 = 通过）。</returns>
    public IReadOnlyList<SchemaViolation> ValidateOrderNotice(JsonElement root)
        => _schemas.Validate(root, _orderNoticeSchema, InboundDocument);

    /// <summary>把违规项压成写给 POS 看的简短原因（首条 + 计数）。</summary>
    /// <param name="violations">违规项。</param>
    public static string FormatReason(IReadOnlyList<SchemaViolation> violations)
    {
        ArgumentNullException.ThrowIfNull(violations);

        if (violations.Count == 0)
        {
            return string.Empty;
        }

        var first = violations[0];
        var reason = $"{first.Path}: {first.Message}";
        if (violations.Count > 1)
        {
            reason += $" (+{violations.Count - 1})";
        }

        return reason.Length <= 400 ? reason : reason[..400];
    }

    /// <summary>探测 schema 目录（显式 → 输出目录 schema/ → 向上找 docs/Prd/schema → 当前目录向上）。</summary>
    private static string ResolveSchemaDirectory(string? configured)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured))
        {
            candidates.Add(configured);
        }

        candidates.Add(Path.Combine(AppContext.BaseDirectory, "schema"));

        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var directory = new DirectoryInfo(start);
            for (var depth = 0; depth < 8 && directory is not null; depth++, directory = directory.Parent)
            {
                candidates.Add(Path.Combine(directory.FullName, "docs", "Prd", "schema"));
            }
        }

        foreach (var candidate in candidates)
        {
            if (File.Exists(Path.Combine(candidate, "inbound.schema.json"))
                && File.Exists(Path.Combine(candidate, "common.schema.json")))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException(
            "未找到入站契约 schema（inbound.schema.json + common.schema.json），已探测：" + string.Join("；", candidates));
    }
}
