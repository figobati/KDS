namespace Kds.Api.Validation;

using System.Text.Json;

/// <summary>
/// 入站事件 schema 校验器：按 <c>docs/Prd/schema/inbound.schema.json</c> 的 <c>Order.Create</c> / <c>Order.Update</c> /
/// <c>Item.Remove</c> / <c>Item.Rename</c> / <c>Order.Cancel</c> 变体严格校验。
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

    private const string InboundDocument = "inbound.schema.json";

    private readonly JsonSchemaSet _schemas;
    private readonly JsonElement _orderCreateSchema;
    private readonly JsonElement _orderUpdateSchema;
    private readonly JsonElement _itemRemoveSchema;
    private readonly JsonElement _itemRenameSchema;
    private readonly JsonElement _orderCancelSchema;

    private InboundSchemaValidator(JsonSchemaSet schemas)
    {
        _schemas = schemas;
        _orderCreateSchema = schemas.ResolveRef(InboundDocument, "#/$defs/OrderCreate");
        _orderUpdateSchema = schemas.ResolveRef(InboundDocument, "#/$defs/OrderUpdate");
        _itemRemoveSchema = schemas.ResolveRef(InboundDocument, "#/$defs/ItemRemove");
        _itemRenameSchema = schemas.ResolveRef(InboundDocument, "#/$defs/ItemRename");
        _orderCancelSchema = schemas.ResolveRef(InboundDocument, "#/$defs/OrderCancel");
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
