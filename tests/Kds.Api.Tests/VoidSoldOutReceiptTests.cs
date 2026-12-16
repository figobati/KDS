namespace Kds.Api.Tests;

using System.Text.Json;
using System.Text.Json.Nodes;
using Kds.Api.Outbox;
using Kds.Api.Validation;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence.Entities;
using Xunit;

/// <summary>
/// 出站报损 / 做不了 / 沽清申请三工厂单测（PRD 08 §10.4 / 契约 <c>outbound.schema.json</c> 的
/// <c>ItemVoid</c> / <c>ItemUnableToCook</c> / <c>ItemSoldOutRequest</c> 变体）。
/// </summary>
/// <remarks>
/// <para>
/// 管理端报损端点与沽清端点（<c>POST /api/Admin/SoldOuts</c>）尚未实现，本卡只落工厂（触发点 TODO 见
/// <see cref="PosReceipts.ItemVoid"/> / <see cref="PosReceipts.ItemUnableToCook"/> /
/// <see cref="PosReceipts.ItemSoldOutRequest"/>）；用例直接调工厂并对照
/// <c>docs/Prd/schema/outbound.schema.json</c> 校验产物，不 mock 自证。
/// </para>
/// </remarks>
public sealed class VoidSoldOutReceiptTests
{
    private const string StoreId = "123";
    private static readonly Guid DetailId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid DishItemId = Guid.Parse("66666666-6666-6666-6666-666666666666");
    private static readonly Guid DishTypeId = Guid.Parse("77777777-7777-7777-7777-777777777777");
    private static readonly Guid OperationUid = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTimeOffset OccurredAt = new(2026, 12, 15, 15, 0, 0, TimeSpan.FromHours(8));
    private static readonly DateTimeOffset CreatedAt = new(2026, 12, 15, 15, 0, 1, TimeSpan.FromHours(8));

    [Fact]
    public void ItemVoid_factory_builds_pending_message_with_all_schema_fields()
    {
        var line = CreateLine(lineNo: 4);

        var message = PosReceipts.ItemVoid(
            StoreId,
            line,
            "T20261215201",
            voidQty: 1m,
            voidReasonCode: VoidReasonCode.Dropped,
            voidRemark: "打翻掉落",
            voidedBy: "张师傅",
            OperationUid,
            OccurredAt,
            CreatedAt);

        // Outbox 行字段（先落 Outbox 再投递）
        Assert.NotEqual(Guid.Empty, message.Uid);
        Assert.Equal(StoreId, message.StoreId);
        Assert.Equal("Pos", message.TargetKind);
        Assert.Equal("Item.Void", message.EventType);
        Assert.Equal(OutboxStatuses.Pending, message.Status);
        Assert.Equal(0, message.RetryCount);
        Assert.Null(message.NextRetryAt);
        Assert.Null(message.LastError);
        Assert.Null(message.SentAt);
        Assert.Equal(CreatedAt, message.CreatedAt);

        // 幂等键口径：Item.Void:{DetailId}:{operationUid}
        Assert.Equal($"Item.Void:{DetailId}:{OperationUid}", message.IdempotencyKey);

        // payload 字段齐全（schema required + 可选透出；原因序号按整数写入）
        using var payload = JsonDocument.Parse(message.Payload);
        var root = payload.RootElement;
        Assert.Equal("T20261215201", root.GetProperty("PosOrderNo").GetString());
        Assert.Equal(4, root.GetProperty("LineNo").GetInt32());
        Assert.Equal(DetailId, root.GetProperty("DetailId").GetGuid());
        Assert.Equal(1m, root.GetProperty("VoidQty").GetDecimal());
        Assert.Equal(40, root.GetProperty("VoidReasonCode").GetInt32());
        Assert.Equal("打翻掉落", root.GetProperty("VoidRemark").GetString());
        Assert.Equal("张师傅", root.GetProperty("VoidedBy").GetString());
        Assert.Equal(OccurredAt, root.GetProperty("VoidedAt").GetDateTimeOffset());

        AssertValidOutboundEnvelope(message, "ItemVoid");
    }

    [Fact]
    public void ItemVoid_omits_optional_remark_and_operator_and_keeps_reason_code()
    {
        var message = PosReceipts.ItemVoid(
            StoreId,
            CreateLine(),
            "T20261215202",
            voidQty: 2m,
            voidReasonCode: VoidReasonCode.Unspecified,
            voidRemark: null,
            voidedBy: null,
            OperationUid,
            OccurredAt,
            CreatedAt);

        using var payload = JsonDocument.Parse(message.Payload);
        var root = payload.RootElement;
        Assert.False(root.TryGetProperty("VoidRemark", out _));
        Assert.False(root.TryGetProperty("VoidedBy", out _));
        Assert.Equal(0, root.GetProperty("VoidReasonCode").GetInt32());
        Assert.Equal(2m, root.GetProperty("VoidQty").GetDecimal());

        AssertValidOutboundEnvelope(message, "ItemVoid");
    }

    [Fact]
    public void ItemVoid_rejects_non_positive_void_qty()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PosReceipts.ItemVoid(
            StoreId,
            CreateLine(),
            "T20261215203",
            voidQty: 0m,
            VoidReasonCode.Other,
            null,
            null,
            OperationUid,
            OccurredAt,
            CreatedAt));

        Assert.Throws<ArgumentOutOfRangeException>(() => PosReceipts.ItemVoid(
            StoreId,
            CreateLine(),
            "T20261215203",
            voidQty: -1m,
            VoidReasonCode.Other,
            null,
            null,
            OperationUid,
            OccurredAt,
            CreatedAt));
    }

    [Fact]
    public void ItemVoid_missing_voided_at_is_rejected_by_outbound_schema()
    {
        var message = PosReceipts.ItemVoid(
            StoreId,
            CreateLine(),
            "T20261215204",
            voidQty: 1m,
            VoidReasonCode.WrongDish,
            null,
            null,
            OperationUid,
            OccurredAt,
            CreatedAt);

        var payload = JsonNode.Parse(message.Payload)!.AsObject();
        Assert.True(payload.Remove("VoidedAt"), "payload 本应含 VoidedAt");

        var violations = ValidateAgainstOutboundSchema("Item.Void", "ItemVoid", payload, message.IdempotencyKey);
        Assert.Contains(violations, violation => violation.Message.Contains("VoidedAt", StringComparison.Ordinal));
    }

    [Fact]
    public void ItemVoid_idempotency_key_is_scoped_to_detail_id_and_operation_uid()
    {
        var line = CreateLine();

        var first = PosReceipts.ItemVoid(StoreId, line, "T20261215205", 1m, VoidReasonCode.Other, null, null, OperationUid, OccurredAt, CreatedAt);
        var retry = PosReceipts.ItemVoid(StoreId, line, "T20261215205", 1m, VoidReasonCode.Other, null, null, OperationUid, OccurredAt, CreatedAt);
        var otherOperation = PosReceipts.ItemVoid(StoreId, line, "T20261215205", 1m, VoidReasonCode.Other, null, null, Guid.NewGuid(), OccurredAt, CreatedAt);

        var expected = $"Item.Void:{DetailId}:{OperationUid}";
        Assert.Equal(expected, first.IdempotencyKey);
        Assert.Equal(expected, retry.IdempotencyKey);
        Assert.NotEqual(first.IdempotencyKey, otherOperation.IdempotencyKey);
        Assert.Equal(PosReceipts.ItemVoidIdempotencyKey(DetailId, OperationUid), first.IdempotencyKey);
        Assert.True(first.IdempotencyKey.Length <= 128, "幂等键必须落在 OutboxMessage.IdempotencyKey nvarchar(128) 内");
    }

    [Fact]
    public void ItemUnableToCook_factory_builds_pending_message_with_all_schema_fields()
    {
        var line = CreateLine(lineNo: 2);

        var message = PosReceipts.ItemUnableToCook(
            StoreId,
            line,
            "T20261215211",
            reason: "鲈鱼已售完",
            requestedBy: "COOK-01",
            OperationUid,
            OccurredAt,
            CreatedAt);

        Assert.NotEqual(Guid.Empty, message.Uid);
        Assert.Equal(StoreId, message.StoreId);
        Assert.Equal("Pos", message.TargetKind);
        Assert.Equal("Item.UnableToCook", message.EventType);
        Assert.Equal(OutboxStatuses.Pending, message.Status);
        Assert.Equal(0, message.RetryCount);
        Assert.Null(message.NextRetryAt);
        Assert.Null(message.LastError);
        Assert.Null(message.SentAt);
        Assert.Equal(CreatedAt, message.CreatedAt);

        // 幂等键口径：Item.UnableToCook:{DetailId}:{operationUid}
        Assert.Equal($"Item.UnableToCook:{DetailId}:{OperationUid}", message.IdempotencyKey);

        // payload 字段齐全（schema required + 可选透出）
        using var payload = JsonDocument.Parse(message.Payload);
        var root = payload.RootElement;
        Assert.Equal("T20261215211", root.GetProperty("PosOrderNo").GetString());
        Assert.Equal(2, root.GetProperty("LineNo").GetInt32());
        Assert.Equal(DetailId, root.GetProperty("DetailId").GetGuid());
        Assert.Equal("鲈鱼已售完", root.GetProperty("Reason").GetString());
        Assert.Equal("COOK-01", root.GetProperty("RequestedBy").GetString());
        Assert.Equal(OccurredAt, root.GetProperty("RequestedAt").GetDateTimeOffset());

        AssertValidOutboundEnvelope(message, "ItemUnableToCook");
    }

    [Fact]
    public void ItemUnableToCook_omits_requested_by_when_null_and_schema_requires_reason()
    {
        var message = PosReceipts.ItemUnableToCook(
            StoreId,
            CreateLine(),
            "T20261215212",
            reason: "设备故障",
            requestedBy: null,
            OperationUid,
            OccurredAt,
            CreatedAt);

        using (var payload = JsonDocument.Parse(message.Payload))
        {
            var root = payload.RootElement;
            Assert.False(root.TryGetProperty("RequestedBy", out _));
            Assert.Equal("设备故障", root.GetProperty("Reason").GetString());
        }

        AssertValidOutboundEnvelope(message, "ItemUnableToCook");

        // 缺 Reason 必被 schema 拒（Reason 是 required）
        var stripped = JsonNode.Parse(message.Payload)!.AsObject();
        Assert.True(stripped.Remove("Reason"), "payload 本应含 Reason");
        var violations = ValidateAgainstOutboundSchema(message.EventType, "ItemUnableToCook", stripped, message.IdempotencyKey);
        Assert.Contains(violations, violation => violation.Message.Contains("Reason", StringComparison.Ordinal));

        Assert.Throws<ArgumentNullException>(() => PosReceipts.ItemUnableToCook(
            StoreId, CreateLine(), "T20261215213", null!, null, OperationUid, OccurredAt, CreatedAt));
    }

    [Fact]
    public void ItemUnableToCook_idempotency_key_is_scoped_to_detail_id_and_operation_uid()
    {
        var line = CreateLine();

        var first = PosReceipts.ItemUnableToCook(StoreId, line, "T20261215214", "做不了", null, OperationUid, OccurredAt, CreatedAt);
        var retry = PosReceipts.ItemUnableToCook(StoreId, line, "T20261215214", "做不了", null, OperationUid, OccurredAt, CreatedAt);
        var otherOperation = PosReceipts.ItemUnableToCook(StoreId, line, "T20261215214", "做不了", null, Guid.NewGuid(), OccurredAt, CreatedAt);

        var expected = $"Item.UnableToCook:{DetailId}:{OperationUid}";
        Assert.Equal(expected, first.IdempotencyKey);
        Assert.Equal(expected, retry.IdempotencyKey);
        Assert.NotEqual(first.IdempotencyKey, otherOperation.IdempotencyKey);
        Assert.Equal(PosReceipts.ItemUnableToCookIdempotencyKey(DetailId, OperationUid), first.IdempotencyKey);
        Assert.True(first.IdempotencyKey.Length <= 128, "幂等键必须落在 OutboxMessage.IdempotencyKey nvarchar(128) 内");
    }

    [Fact]
    public void ItemSoldOutRequest_request_mode_carries_target_type_reason_and_operator()
    {
        var recoveryAt = OccurredAt.AddHours(4);

        var message = PosReceipts.ItemSoldOutRequest(
            StoreId,
            PosReceipts.SoldOutModeRequest,
            new[]
            {
                new SoldOutRequestItem(
                    DishItemId: DishItemId,
                    ItemCode: "D-P01",
                    SoldOutType: PosReceipts.SoldOutTypeUntilTime,
                    EndAt: recoveryAt),
            },
            posOrderNo: "T20261215221",
            reasonCode: 10,
            remark: "鲈鱼午市后补货",
            requestedBy: "COOK-01",
            requestedAt: OccurredAt,
            OperationUid,
            CreatedAt);

        Assert.NotEqual(Guid.Empty, message.Uid);
        Assert.Equal(StoreId, message.StoreId);
        Assert.Equal("Pos", message.TargetKind);
        Assert.Equal("Item.SoldOutRequest", message.EventType);
        Assert.Equal(OutboxStatuses.Pending, message.Status);
        Assert.Equal(0, message.RetryCount);
        Assert.Null(message.NextRetryAt);
        Assert.Null(message.LastError);
        Assert.Null(message.SentAt);
        Assert.Equal(CreatedAt, message.CreatedAt);

        // 幂等键口径：Item.SoldOutRequest:{ItemCode}:{operationUid}
        Assert.Equal($"Item.SoldOutRequest:D-P01:{OperationUid}", message.IdempotencyKey);

        using var payload = JsonDocument.Parse(message.Payload);
        var root = payload.RootElement;
        Assert.Equal("Request", root.GetProperty("Mode").GetString());
        Assert.Equal(10, root.GetProperty("ReasonCode").GetInt32());
        Assert.Equal("鲈鱼午市后补货", root.GetProperty("Remark").GetString());
        Assert.Equal("COOK-01", root.GetProperty("RequestedBy").GetString());
        Assert.Equal(OccurredAt, root.GetProperty("RequestedAt").GetDateTimeOffset());
        Assert.Equal("T20261215221", root.GetProperty("PosOrderNo").GetString());

        var items = root.GetProperty("Items");
        Assert.Equal(1, items.GetArrayLength());
        var item = items[0];
        Assert.Equal("UntilTime", item.GetProperty("SoldOutType").GetString());
        Assert.Equal(recoveryAt, item.GetProperty("EndAt").GetDateTimeOffset());
        var target = item.GetProperty("Target");
        Assert.Equal(DishItemId, target.GetProperty("DishItemId").GetGuid());
        Assert.Equal("D-P01", target.GetProperty("ItemCode").GetString());

        AssertValidOutboundEnvelope(message, "ItemSoldOutRequest");
    }

    [Fact]
    public void ItemSoldOutRequest_notify_batch_supports_multiple_targets_and_omits_optionals()
    {
        var message = PosReceipts.ItemSoldOutRequest(
            StoreId,
            PosReceipts.SoldOutModeNotify,
            new[]
            {
                new SoldOutRequestItem(ItemCode: "D-P01", SoldOutType: PosReceipts.SoldOutTypeLimitedQty, LimitQty: 5m),
                new SoldOutRequestItem(DishItemId: DishItemId, SoldOutType: PosReceipts.SoldOutTypeUntilManual),
                new SoldOutRequestItem(DishTypeId: DishTypeId, TypeCode: "T-SEA"),
            },
            posOrderNo: null,
            reasonCode: null,
            remark: null,
            requestedBy: null,
            requestedAt: OccurredAt,
            OperationUid,
            CreatedAt);

        Assert.Equal("Item.SoldOutRequest", message.EventType);

        using var payload = JsonDocument.Parse(message.Payload);
        var root = payload.RootElement;
        Assert.Equal("Notify", root.GetProperty("Mode").GetString());
        Assert.Equal(OccurredAt, root.GetProperty("RequestedAt").GetDateTimeOffset());

        // 可选顶层字段为 null 时不写属性（写 null 会违反 schema 的 string/integer 类型）
        Assert.False(root.TryGetProperty("PosOrderNo", out _));
        Assert.False(root.TryGetProperty("ReasonCode", out _));
        Assert.False(root.TryGetProperty("Remark", out _));
        Assert.False(root.TryGetProperty("RequestedBy", out _));

        var items = root.GetProperty("Items");
        Assert.Equal(3, items.GetArrayLength());

        Assert.Equal("D-P01", items[0].GetProperty("Target").GetProperty("ItemCode").GetString());
        Assert.Equal("LimitedQty", items[0].GetProperty("SoldOutType").GetString());
        Assert.Equal(5m, items[0].GetProperty("LimitQty").GetDecimal());
        Assert.False(items[0].TryGetProperty("EndAt", out _));

        Assert.Equal(DishItemId, items[1].GetProperty("Target").GetProperty("DishItemId").GetGuid());
        Assert.Equal("UntilManual", items[1].GetProperty("SoldOutType").GetString());
        Assert.False(items[1].TryGetProperty("LimitQty", out _));

        Assert.Equal(DishTypeId, items[2].GetProperty("Target").GetProperty("DishTypeId").GetGuid());
        Assert.Equal("T-SEA", items[2].GetProperty("Target").GetProperty("TypeCode").GetString());
        Assert.False(items[2].TryGetProperty("SoldOutType", out _));

        AssertValidOutboundEnvelope(message, "ItemSoldOutRequest");
    }

    [Fact]
    public void ItemSoldOutRequest_batch_idempotency_key_is_bounded_deterministic_and_scoped_to_targets()
    {
        // 两个最长（64 字符）ItemCode：批量键不能把编码直拼进 128 字符上限
        var codeA = new string('A', 64);
        var codeB = new string('B', 64);
        var itemsAb = new[]
        {
            new SoldOutRequestItem(ItemCode: codeA),
            new SoldOutRequestItem(ItemCode: codeB),
        };
        var itemsBa = new[]
        {
            new SoldOutRequestItem(ItemCode: codeB),
            new SoldOutRequestItem(ItemCode: codeA),
        };

        var keyAb = PosReceipts.ItemSoldOutRequestIdempotencyKey(itemsAb, OperationUid);
        var keyBa = PosReceipts.ItemSoldOutRequestIdempotencyKey(itemsBa, OperationUid);
        var otherOperation = PosReceipts.ItemSoldOutRequestIdempotencyKey(itemsAb, Guid.NewGuid());
        var otherTargets = PosReceipts.ItemSoldOutRequestIdempotencyKey(
            new[] { new SoldOutRequestItem(ItemCode: codeA), new SoldOutRequestItem(ItemCode: "C") },
            OperationUid);

        Assert.StartsWith("Item.SoldOutRequest:Batch2:", keyAb, StringComparison.Ordinal);
        Assert.EndsWith($":{OperationUid}", keyAb, StringComparison.Ordinal);
        Assert.True(keyAb.Length <= 128, $"批量幂等键超长：{keyAb.Length}");
        Assert.Equal(keyAb, keyBa); // 与入参顺序无关
        Assert.NotEqual(keyAb, otherOperation);
        Assert.NotEqual(keyAb, otherTargets);

        // 单条带 64 字符 ItemCode 也在 128 内（ItemCode + operationUid 口径）
        var single = PosReceipts.ItemSoldOutRequestIdempotencyKey(
            new[] { new SoldOutRequestItem(ItemCode: codeA) },
            OperationUid);
        Assert.Equal($"Item.SoldOutRequest:{codeA}:{OperationUid}", single);
        Assert.True(single.Length <= 128, $"单条幂等键超长：{single.Length}");

        // 无 ItemCode 时回落目标 Uid
        var dishItemKey = PosReceipts.ItemSoldOutRequestIdempotencyKey(
            new[] { new SoldOutRequestItem(DishItemId: DishItemId) },
            OperationUid);
        Assert.Equal($"Item.SoldOutRequest:{DishItemId}:{OperationUid}", dishItemKey);

        // 工厂产物的键与辅助口径一致
        var viaFactory = PosReceipts.ItemSoldOutRequest(
            StoreId, PosReceipts.SoldOutModeRequest, itemsAb, null, null, null, null, OccurredAt, OperationUid, CreatedAt);
        Assert.Equal(keyAb, viaFactory.IdempotencyKey);
    }

    [Fact]
    public void ItemSoldOutRequest_rejects_invalid_mode_items_target_and_type()
    {
        var validItems = new[] { new SoldOutRequestItem(ItemCode: "D-P01") };

        // 模式只能是 Request / Notify（schema enum）
        Assert.Throws<ArgumentException>(() => PosReceipts.ItemSoldOutRequest(
            StoreId, "PosConfirm", validItems, null, null, null, null, OccurredAt, OperationUid, CreatedAt));

        // Items 至少 1 项（schema minItems: 1）
        Assert.Throws<ArgumentException>(() => PosReceipts.ItemSoldOutRequest(
            StoreId, PosReceipts.SoldOutModeRequest, Array.Empty<SoldOutRequestItem>(), null, null, null, null, OccurredAt, OperationUid, CreatedAt));

        // Target 不能为空（schema minProperties: 1）
        Assert.Throws<ArgumentException>(() => PosReceipts.ItemSoldOutRequest(
            StoreId, PosReceipts.SoldOutModeRequest, new[] { new SoldOutRequestItem() }, null, null, null, null, OccurredAt, OperationUid, CreatedAt));

        // 未知时效类型（schema enum：UntilManual / UntilTime / LimitedQty）
        Assert.Throws<ArgumentException>(() => PosReceipts.ItemSoldOutRequest(
            StoreId,
            PosReceipts.SoldOutModeRequest,
            new[] { new SoldOutRequestItem(ItemCode: "D-P01", SoldOutType: "Forever") },
            null, null, null, null, OccurredAt, OperationUid, CreatedAt));

        // 限量份数必须为正数
        Assert.Throws<ArgumentOutOfRangeException>(() => PosReceipts.ItemSoldOutRequest(
            StoreId,
            PosReceipts.SoldOutModeRequest,
            new[] { new SoldOutRequestItem(ItemCode: "D-P01", SoldOutType: PosReceipts.SoldOutTypeLimitedQty, LimitQty: 0m) },
            null, null, null, null, OccurredAt, OperationUid, CreatedAt));

        // 原因序号不能为负（schema minimum: 0）
        Assert.Throws<ArgumentOutOfRangeException>(() => PosReceipts.ItemSoldOutRequest(
            StoreId, PosReceipts.SoldOutModeRequest, validItems, null, -1, null, null, OccurredAt, OperationUid, CreatedAt));
    }

    [Fact]
    public void ItemSoldOutRequest_missing_items_or_target_is_rejected_by_outbound_schema()
    {
        var message = PosReceipts.ItemSoldOutRequest(
            StoreId,
            PosReceipts.SoldOutModeNotify,
            new[] { new SoldOutRequestItem(ItemCode: "D-P01") },
            null,
            null,
            null,
            null,
            OccurredAt,
            OperationUid,
            CreatedAt);

        // 缺 Items 被 schema 拒（required）
        var withoutItems = JsonNode.Parse(message.Payload)!.AsObject();
        Assert.True(withoutItems.Remove("Items"), "payload 本应含 Items");
        Assert.Contains(
            ValidateAgainstOutboundSchema(message.EventType, "ItemSoldOutRequest", withoutItems, message.IdempotencyKey),
            violation => violation.Message.Contains("Items", StringComparison.Ordinal));

        // Items[0] 缺 Target 被 schema 拒（items.required）
        var withoutTarget = JsonNode.Parse(message.Payload)!.AsObject();
        var first = withoutTarget["Items"]!.AsArray()[0]!.AsObject();
        Assert.True(first.Remove("Target"), "Items[0] 本应含 Target");
        Assert.Contains(
            ValidateAgainstOutboundSchema(message.EventType, "ItemSoldOutRequest", withoutTarget, message.IdempotencyKey),
            violation => violation.Message.Contains("Target", StringComparison.Ordinal));
    }

    private static LineSnapshot CreateLine(int lineNo = 1) => new(
        DetailId: DetailId,
        OrderId: Guid.Parse("44444444-4444-4444-4444-444444444444"),
        TableId: Guid.Parse("55555555-5555-5555-5555-555555555555"),
        LineNo: lineNo,
        Qty: 3m,
        CompletedQty: 1m,
        CancelledQty: 0m,
        QtyStepSnapshot: 1m,
        WorkflowStage: WorkflowStage.Cook,
        StageStatus: StageStatus.Waiting,
        StagePathSnapshot: "Prep,Cook,Expo",
        Version: 1,
        GiftQty: 0m,
        IsRush: false,
        IsRemind: false,
        IsHold: false,
        NotifyState: NotifyState.Placed,
        LastFireAt: null,
        ProducedAt: null,
        TotalTimeoutSeconds: 1200,
        CurrentStationId: null);

    /// <summary>按 <c>outbound.schema.json</c> 校验工厂产出的报文（信封 + payload）。</summary>
    private static void AssertValidOutboundEnvelope(OutboxMessage message, string variantDef)
    {
        var violations = ValidateAgainstOutboundSchema(message.EventType, variantDef, JsonNode.Parse(message.Payload), message.IdempotencyKey);
        Assert.True(
            violations.Count == 0,
            "出站报文未通过 outbound.schema.json："
            + string.Join("；", violations.Select(v => $"{v.Path}: {v.Message}")));
    }

    private static IReadOnlyList<SchemaViolation> ValidateAgainstOutboundSchema(
        string eventType,
        string variantDef,
        JsonNode? payloadNode,
        string idempotencyKey)
    {
        const string document = "outbound.schema.json";
        var directory = ResolveSchemaDirectory();
        var schemas = JsonSchemaSet.LoadFromDirectory(directory);

        // 直接取目标变体（按需加载 outbound.schema.json），避免 oneOf 报错只回第一分支的噪声
        var variantSchema = schemas.ResolveRef(document, $"#/$defs/{variantDef}").Clone();
        using var envelopeDocument = JsonDocument.Parse(
            new JsonObject
            {
                ["EventId"] = Guid.NewGuid().ToString("D"),
                ["EventType"] = eventType,
                ["IdempotencyKey"] = idempotencyKey,
                ["PosSource"] = "KdsMaster",
                ["StoreId"] = StoreId,
                ["Timestamp"] = CreatedAt.ToString("O"),
                ["ProtocolVersion"] = "1.0",
                ["Payload"] = payloadNode,
            }.ToJsonString());

        return schemas.Validate(envelopeDocument.RootElement, variantSchema, document);
    }

    private static string ResolveSchemaDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 10 && directory is not null; depth++, directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "docs", "Prd", "schema");
            if (File.Exists(Path.Combine(candidate, "outbound.schema.json"))
                && File.Exists(Path.Combine(candidate, "common.schema.json")))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException("未找到 docs/Prd/schema/outbound.schema.json");
    }
}
