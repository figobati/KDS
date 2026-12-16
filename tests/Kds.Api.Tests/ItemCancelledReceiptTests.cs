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
/// 出站退菜回执 <c>Item.Cancelled</c> 工厂单测（PRD 08 §10.4 / 契约 <c>outbound.schema.json</c>）。
/// </summary>
/// <remarks>
/// <para>
/// 入站 <c>Item.Remove</c> 尚未实现，本卡只落工厂（触发点 TODO 见 <see cref="PosReceipts.ItemCancelled"/>）；
/// 用例直接调工厂并对照 <c>docs/Prd/schema/outbound.schema.json</c> 校验产物，不 mock 自证。
/// </para>
/// </remarks>
public sealed class ItemCancelledReceiptTests
{
    private const string StoreId = "123";
    private static readonly Guid DetailId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid OperationUid = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTimeOffset CancelledAt = new(2026, 12, 15, 15, 0, 0, TimeSpan.FromHours(8));
    private static readonly DateTimeOffset CreatedAt = new(2026, 12, 15, 15, 0, 1, TimeSpan.FromHours(8));

    [Fact]
    public void Factory_builds_pending_item_cancelled_message_with_all_schema_fields()
    {
        var line = CreateLine(qty: 3m, cancelledQty: 0m, completedQty: 0m, giftQty: 0m, lineNo: 4);

        var message = PosReceipts.ItemCancelled(
            StoreId,
            line,
            "T20261215201",
            cancelledQty: 3m,
            reason: "跨日未完成自动清理",
            source: PosReceipts.CancelSourceCrossDayAutoClose,
            OperationUid,
            CancelledAt,
            CreatedAt);

        // Outbox 行字段（先落 Outbox 再投递）
        Assert.NotEqual(Guid.Empty, message.Uid);
        Assert.Equal(StoreId, message.StoreId);
        Assert.Equal("Pos", message.TargetKind);
        Assert.Equal("Item.Cancelled", message.EventType);
        Assert.Equal(OutboxStatuses.Pending, message.Status);
        Assert.Equal(0, message.RetryCount);
        Assert.Null(message.NextRetryAt);
        Assert.Null(message.LastError);
        Assert.Null(message.SentAt);
        Assert.Equal(CreatedAt, message.CreatedAt);

        // 幂等键口径：Item.Cancelled:{DetailId}:{operationUid}
        Assert.Equal($"Item.Cancelled:{DetailId}:{OperationUid}", message.IdempotencyKey);

        // payload 字段齐全（schema required + 可选透出）
        using var payload = JsonDocument.Parse(message.Payload);
        var root = payload.RootElement;
        Assert.Equal("T20261215201", root.GetProperty("PosOrderNo").GetString());
        Assert.Equal(4, root.GetProperty("LineNo").GetInt32());
        Assert.Equal(DetailId, root.GetProperty("DetailId").GetGuid());
        Assert.Equal(3m, root.GetProperty("CancelledQty").GetDecimal());
        Assert.Equal(3m, root.GetProperty("Qty").GetDecimal());
        Assert.Equal(0m, root.GetProperty("RemainingQty").GetDecimal());
        Assert.True(root.GetProperty("IsFullCancel").GetBoolean());
        Assert.Equal(0m, root.GetProperty("GiftQty").GetDecimal());
        Assert.False(root.GetProperty("IsGift").GetBoolean());
        Assert.Equal("跨日未完成自动清理", root.GetProperty("Reason").GetString());
        Assert.Equal("CrossDayAutoClose", root.GetProperty("Source").GetString());
        Assert.Equal(CancelledAt, root.GetProperty("CancelledAt").GetDateTimeOffset());

        // 整条出站报文（信封 + payload）必须过契约 schema
        AssertValidOutboundEnvelope(message);
    }

    [Fact]
    public void Partial_cancel_sets_is_full_cancel_false_and_remaining_accumulates_cancelled_qty()
    {
        // 第一次部分退：Qty=3，此前未退未完成，本次退 1 → 剩 2，未整行退完
        var first = PosReceipts.ItemCancelled(
            StoreId,
            CreateLine(qty: 3m, cancelledQty: 0m, completedQty: 0m),
            "T20261215202",
            cancelledQty: 1m,
            reason: null,
            source: null,
            OperationUid,
            CancelledAt,
            CreatedAt);

        using (var payload = JsonDocument.Parse(first.Payload))
        {
            var root = payload.RootElement;
            Assert.Equal(1m, root.GetProperty("CancelledQty").GetDecimal());
            Assert.Equal(3m, root.GetProperty("Qty").GetDecimal());
            Assert.Equal(2m, root.GetProperty("RemainingQty").GetDecimal());
            Assert.False(root.GetProperty("IsFullCancel").GetBoolean());
        }

        // 第二次部分退：快照已退 1，本次再退 1 → 剩 1，仍未整行退完
        var second = PosReceipts.ItemCancelled(
            StoreId,
            CreateLine(qty: 3m, cancelledQty: 1m, completedQty: 0m),
            "T20261215202",
            cancelledQty: 1m,
            reason: null,
            source: null,
            Guid.NewGuid(),
            CancelledAt,
            CreatedAt);

        using (var payload = JsonDocument.Parse(second.Payload))
        {
            var root = payload.RootElement;
            Assert.Equal(1m, root.GetProperty("CancelledQty").GetDecimal());
            Assert.Equal(1m, root.GetProperty("RemainingQty").GetDecimal());
            Assert.False(root.GetProperty("IsFullCancel").GetBoolean());
        }

        // 第三次退完剩余：快照已退 2，本次退 1 → 剩 0，整行退完
        var third = PosReceipts.ItemCancelled(
            StoreId,
            CreateLine(qty: 3m, cancelledQty: 2m, completedQty: 0m),
            "T20261215202",
            cancelledQty: 1m,
            reason: null,
            source: null,
            Guid.NewGuid(),
            CancelledAt,
            CreatedAt);

        using (var payload = JsonDocument.Parse(third.Payload))
        {
            var root = payload.RootElement;
            Assert.Equal(1m, root.GetProperty("CancelledQty").GetDecimal());
            Assert.Equal(0m, root.GetProperty("RemainingQty").GetDecimal());
            Assert.True(root.GetProperty("IsFullCancel").GetBoolean());
        }
    }

    [Fact]
    public void Is_full_cancel_is_derived_from_remaining_qty_including_completed_progress()
    {
        // Qty=3，已退 1、已完成 1，本次再退 1 → RemainingQty = 3 - 2 - 1 = 0 → 整行退完
        var line = CreateLine(qty: 3m, cancelledQty: 1m, completedQty: 1m);

        var message = PosReceipts.ItemCancelled(
            StoreId,
            line,
            "T20261215203",
            cancelledQty: 1m,
            reason: "KDS 主动取消",
            source: PosReceipts.CancelSourceKitchen,
            OperationUid,
            CancelledAt,
            CreatedAt);

        using var payload = JsonDocument.Parse(message.Payload);
        var root = payload.RootElement;
        Assert.Equal(1m, root.GetProperty("CancelledQty").GetDecimal());
        Assert.Equal(0m, root.GetProperty("RemainingQty").GetDecimal());
        Assert.True(root.GetProperty("IsFullCancel").GetBoolean());
        Assert.Equal("Kitchen", root.GetProperty("Source").GetString());
    }

    [Fact]
    public void Gift_snapshot_is_exposed_and_is_gift_derives_from_gift_qty()
    {
        var gifted = PosReceipts.ItemCancelled(
            StoreId,
            CreateLine(qty: 2m, cancelledQty: 0m, completedQty: 0m, giftQty: 2m),
            "T20261215204",
            cancelledQty: 2m,
            reason: null,
            source: null,
            OperationUid,
            CancelledAt,
            CreatedAt);

        using (var payload = JsonDocument.Parse(gifted.Payload))
        {
            var root = payload.RootElement;
            Assert.Equal(2m, root.GetProperty("GiftQty").GetDecimal());
            Assert.True(root.GetProperty("IsGift").GetBoolean());
        }

        AssertValidOutboundEnvelope(gifted);

        // 快照无赠菜份数（null）时不写 GiftQty（避免 null 违反 schema 的 number 类型），IsGift 仍为 false
        var noGift = PosReceipts.ItemCancelled(
            StoreId,
            CreateLine(qty: 1m, giftQty: null),
            "T20261215205",
            cancelledQty: 1m,
            reason: null,
            source: null,
            OperationUid,
            CancelledAt,
            CreatedAt);

        using (var payload = JsonDocument.Parse(noGift.Payload))
        {
            var root = payload.RootElement;
            Assert.False(root.TryGetProperty("GiftQty", out _));
            Assert.False(root.GetProperty("IsGift").GetBoolean());
        }

        AssertValidOutboundEnvelope(noGift);
    }

    [Fact]
    public void Optional_reason_and_source_are_omitted_when_null_and_payload_stays_schema_valid()
    {
        var message = PosReceipts.ItemCancelled(
            StoreId,
            CreateLine(qty: 2m, cancelledQty: 0m, completedQty: 0m),
            "T20261215206",
            cancelledQty: 2m,
            reason: null,
            source: null,
            OperationUid,
            CancelledAt,
            CreatedAt);

        using var payload = JsonDocument.Parse(message.Payload);
        var root = payload.RootElement;
        Assert.False(root.TryGetProperty("Reason", out _));
        Assert.False(root.TryGetProperty("Source", out _));
        Assert.True(root.GetProperty("IsFullCancel").GetBoolean());

        AssertValidOutboundEnvelope(message);
    }

    [Fact]
    public void Missing_is_full_cancel_is_rejected_by_outbound_schema()
    {
        var message = PosReceipts.ItemCancelled(
            StoreId,
            CreateLine(qty: 1m, cancelledQty: 0m, completedQty: 0m),
            "T20261215207",
            cancelledQty: 1m,
            reason: null,
            source: null,
            OperationUid,
            CancelledAt,
            CreatedAt);

        var payload = JsonNode.Parse(message.Payload)!.AsObject();
        Assert.True(payload.Remove("IsFullCancel"), "payload 本应含 IsFullCancel");

        var violations = ValidateAgainstOutboundSchema(message.EventType, payload, message.IdempotencyKey);
        Assert.Contains(violations, violation => violation.Message.Contains("IsFullCancel", StringComparison.Ordinal));
    }

    [Fact]
    public void Idempotency_key_is_scoped_to_detail_id_and_operation_uid()
    {
        var line = CreateLine();

        var first = PosReceipts.ItemCancelled(
            StoreId, line, "T20261215208", 1m, null, null, OperationUid, CancelledAt, CreatedAt);
        var retry = PosReceipts.ItemCancelled(
            StoreId, line, "T20261215208", 1m, null, null, OperationUid, CancelledAt, CreatedAt);
        var otherOperation = PosReceipts.ItemCancelled(
            StoreId, line, "T20261215208", 1m, null, null, Guid.NewGuid(), CancelledAt, CreatedAt);

        var expected = $"Item.Cancelled:{DetailId}:{OperationUid}";
        Assert.Equal(expected, first.IdempotencyKey);
        Assert.Equal(expected, retry.IdempotencyKey);
        Assert.NotEqual(first.IdempotencyKey, otherOperation.IdempotencyKey);
        Assert.Equal(PosReceipts.ItemCancelledIdempotencyKey(DetailId, OperationUid), first.IdempotencyKey);
        Assert.StartsWith("Item.Cancelled:", first.IdempotencyKey, StringComparison.Ordinal);
    }

    private static LineSnapshot CreateLine(
        decimal qty = 3m,
        decimal cancelledQty = 0m,
        decimal completedQty = 0m,
        decimal? giftQty = 0m,
        int lineNo = 1) => new(
            DetailId: DetailId,
            OrderId: Guid.Parse("44444444-4444-4444-4444-444444444444"),
            TableId: Guid.Parse("55555555-5555-5555-5555-555555555555"),
            LineNo: lineNo,
            Qty: qty,
            CompletedQty: completedQty,
            CancelledQty: cancelledQty,
            QtyStepSnapshot: 1m,
            WorkflowStage: WorkflowStage.Cook,
            StageStatus: StageStatus.Waiting,
            StagePathSnapshot: "Prep,Cook,Expo",
            Version: 1,
            GiftQty: giftQty,
            IsRush: false,
            IsRemind: false,
            IsHold: false,
            NotifyState: NotifyState.Placed,
            LastFireAt: null,
            ProducedAt: null,
            TotalTimeoutSeconds: 1200,
            CurrentStationId: null);

    /// <summary>按 <c>outbound.schema.json</c> 校验工厂产出的 <c>Item.Cancelled</c> 报文（信封 + payload）。</summary>
    private static void AssertValidOutboundEnvelope(OutboxMessage message)
    {
        var violations = ValidateAgainstOutboundSchema(message.EventType, JsonNode.Parse(message.Payload), message.IdempotencyKey);
        Assert.True(
            violations.Count == 0,
            "出站报文未通过 outbound.schema.json：" + string.Join("；", violations.Select(v => $"{v.Path}: {v.Message}")));
    }

    private static IReadOnlyList<SchemaViolation> ValidateAgainstOutboundSchema(
        string eventType,
        JsonNode? payloadNode,
        string idempotencyKey)
    {
        const string document = "outbound.schema.json";
        var directory = ResolveSchemaDirectory();
        var schemas = JsonSchemaSet.LoadFromDirectory(directory);

        // 直接取 Item.Cancelled 变体（按需加载 outbound.schema.json），避免 oneOf 报错只回第一分支的噪声
        var variantSchema = schemas.ResolveRef(document, "#/$defs/ItemCancelled").Clone();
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
