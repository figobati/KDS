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
/// 出站撤销回执 <c>Item.Undo</c> 工厂单测（PRD 08 §10.4 / 契约 <c>outbound.schema.json</c>）。
/// </summary>
/// <remarks>
/// <para>
/// 回归锁：<c>Item.Undo.Payload.UndoStage</c> 引用 <c>common.schema.json#/$defs/Stage</c>，
/// 枚举只有 <c>Prep | Cook | Expo</c> —— <b>Done 不是可发阶段</b>。
/// 撤销「已划满(Done)」的行必须发被撤操作实际到达的最后业务阶段 <c>Expo</c>。
/// </para>
/// <para>
/// 用例直接调工厂并对照 <c>docs/Prd/schema/outbound.schema.json</c> 校验产物，不 mock 自证。
/// </para>
/// </remarks>
public sealed class ItemUndoReceiptTests
{
    private const string StoreId = "123";
    private static readonly Guid DetailId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid OperationUid = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTimeOffset OccurredAt = new(2026, 12, 25, 12, 0, 0, TimeSpan.FromHours(8));
    private static readonly DateTimeOffset CreatedAt = new(2026, 12, 25, 12, 0, 1, TimeSpan.FromHours(8));

    [Fact]
    public void Factory_builds_item_undo_for_done_line_with_last_business_stage_expo()
    {
        var line = CreateLine(qty: 2m, completedQty: 2m, lineNo: 6);

        // 被撤操作到达 Done（Expo 划满）→ 回执阶段 = 最后业务阶段 Expo
        var undoStage = WorkflowStageRules.ToUndoReceiptStage(WorkflowStage.Done).ToString();
        Assert.Equal("Expo", undoStage);

        var message = PosReceipts.ItemUndo(
            StoreId,
            line,
            "T20261225006",
            undoStage,
            WorkflowStage.Expo.ToString(),
            qty: 2m,
            OperationUid,
            OccurredAt,
            CreatedAt);

        Assert.NotEqual(Guid.Empty, message.Uid);
        Assert.Equal(StoreId, message.StoreId);
        Assert.Equal("Pos", message.TargetKind);
        Assert.Equal("Item.Undo", message.EventType);
        Assert.Equal(OutboxStatuses.Pending, message.Status);
        Assert.Null(message.NextRetryAt);
        Assert.Null(message.SentAt);
        Assert.Equal(CreatedAt, message.CreatedAt);

        using var payload = JsonDocument.Parse(message.Payload);
        var root = payload.RootElement;
        Assert.Equal("T20261225006", root.GetProperty("PosOrderNo").GetString());
        Assert.Equal(6, root.GetProperty("LineNo").GetInt32());
        Assert.Equal(DetailId, root.GetProperty("DetailId").GetGuid());
        Assert.Equal("Expo", root.GetProperty("UndoStage").GetString());
        Assert.Equal("Expo", root.GetProperty("RestoredStage").GetString());
        Assert.Equal(2m, root.GetProperty("Qty").GetDecimal());
        Assert.True(root.TryGetProperty("OccurredAt", out _));

        AssertValidOutboundEnvelope(message);
    }

    [Theory]
    [InlineData(WorkflowStage.Prep, "Prep")]
    [InlineData(WorkflowStage.Cook, "Cook")]
    [InlineData(WorkflowStage.Expo, "Expo")]
    public void Legal_stage_undo_is_not_affected_by_the_done_mapping(WorkflowStage reached, string expected)
    {
        // 部分划单 / 合法阶段上的撤销：UndoStage 原样（Prep→Cook 等不受影响）
        var line = CreateLine();
        var message = PosReceipts.ItemUndo(
            StoreId,
            line,
            "T20261225007",
            WorkflowStageRules.ToUndoReceiptStage(reached).ToString(),
            WorkflowStage.Prep.ToString(),
            qty: 1m,
            OperationUid,
            OccurredAt,
            CreatedAt);

        using var payload = JsonDocument.Parse(message.Payload);
        Assert.Equal(expected, payload.RootElement.GetProperty("UndoStage").GetString());
        AssertValidOutboundEnvelope(message);
    }

    [Fact]
    public void Outbound_schema_rejects_done_as_undo_stage()
    {
        // 反向用例：把 UndoStage 写回越界的 "Done" → 冻结的 outbound.schema.json 必须拒收
        var message = PosReceipts.ItemUndo(
            StoreId,
            CreateLine(),
            "T20261225008",
            "Done",
            WorkflowStage.Expo.ToString(),
            qty: 2m,
            OperationUid,
            OccurredAt,
            CreatedAt);

        var violations = ValidateAgainstOutboundSchema(
            message.EventType,
            JsonNode.Parse(message.Payload),
            message.IdempotencyKey);

        Assert.NotEmpty(violations);
        Assert.Contains(violations, violation => violation.Path.Contains("UndoStage", StringComparison.Ordinal));
        Assert.DoesNotContain(violations, violation => violation.Path.Contains("RestoredStage", StringComparison.Ordinal));
    }

    [Fact]
    public void Idempotency_key_keeps_structure_and_embeds_undo_stage_token()
    {
        var line = CreateLine();

        var expo = PosReceipts.ItemUndo(
            StoreId, line, "T20261225009", "Expo", "Expo", 2m, OperationUid, OccurredAt, CreatedAt);
        var expoRetry = PosReceipts.ItemUndo(
            StoreId, line, "T20261225009", "Expo", "Expo", 2m, OperationUid, OccurredAt, CreatedAt);
        var otherOperation = PosReceipts.ItemUndo(
            StoreId, line, "T20261225009", "Expo", "Expo", 2m, Guid.NewGuid(), OccurredAt, CreatedAt);

        // 键结构不变：Item.Undo:{DetailId}:{UndoStage}:{operationUid}
        var expected = $"Item.Undo:{DetailId:N}:Expo:{OperationUid:N}";
        Assert.Equal(expected, expo.IdempotencyKey);
        Assert.Equal(expected, expoRetry.IdempotencyKey);
        Assert.NotEqual(expo.IdempotencyKey, otherOperation.IdempotencyKey);
    }

    private static LineSnapshot CreateLine(
        decimal qty = 3m,
        decimal completedQty = 0m,
        int lineNo = 1) => new(
            DetailId: DetailId,
            OrderId: Guid.Parse("44444444-4444-4444-4444-444444444444"),
            TableId: Guid.Parse("55555555-5555-5555-5555-555555555555"),
            LineNo: lineNo,
            Qty: qty,
            CompletedQty: completedQty,
            CancelledQty: 0m,
            QtyStepSnapshot: 1m,
            WorkflowStage: WorkflowStage.Done,
            StageStatus: StageStatus.Completed,
            StagePathSnapshot: "Prep,Cook,Expo",
            Version: 2,
            GiftQty: 0m,
            IsRush: false,
            IsRemind: false,
            IsHold: false,
            NotifyState: NotifyState.Produced,
            LastFireAt: null,
            ProducedAt: null,
            TotalTimeoutSeconds: 1200,
            CurrentStationId: null);

    /// <summary>按 <c>outbound.schema.json</c> 校验工厂产出的 <c>Item.Undo</c> 报文（信封 + payload）。</summary>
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

        // 直接取 ItemUndo 变体（按需加载 outbound.schema.json），避免 oneOf 报错只回第一分支的噪声
        var variantSchema = schemas.ResolveRef(document, "#/$defs/ItemUndo").Clone();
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
