namespace Kds.Api.Tests;

using System.Text.Json;
using System.Text.Json.Nodes;
using Kds.Api.Outbox;
using Kds.Api.Validation;
using Kds.Infrastructure.Persistence.Entities;
using Xunit;

/// <summary>
/// 出站心跳 / 错误回执两工厂单测（PRD 08 §10.4 / 契约 <c>outbound.schema.json</c> 的
/// <c>Heartbeat</c> / <c>ErrorEvent</c> 变体）。
/// </summary>
/// <remarks>
/// <para>
/// 定时心跳调度器与 <c>PosEventService</c> 的 Error 触发点尚未接线（本卡红线只改 Outbox/，触发点 TODO 见
/// <see cref="PosReceipts.Heartbeat"/> / <see cref="PosReceipts.Error"/>）；用例直接调工厂并对照
/// <c>docs/Prd/schema/outbound.schema.json</c> 校验产物，不 mock 自证。
/// </para>
/// </remarks>
public sealed class HeartbeatErrorReceiptTests
{
    private const string StoreId = "123";
    private static readonly Guid EventId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid OperationUid = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly DateTimeOffset OccurredAt = new(2026, 12, 15, 15, 0, 0, TimeSpan.FromHours(8));
    private static readonly DateTimeOffset CreatedAt = new(2026, 12, 15, 15, 0, 1, TimeSpan.FromHours(8));

    [Fact]
    public void Heartbeat_factory_builds_pending_message_with_all_schema_fields()
    {
        var message = PosReceipts.Heartbeat(
            StoreId,
            OccurredAt,
            pendingOutboxCount: 7,
            oldestPendingSeconds: 42,
            dbHealthy: true,
            OperationUid,
            CreatedAt);

        Assert.NotEqual(Guid.Empty, message.Uid);
        Assert.Equal(StoreId, message.StoreId);
        Assert.Equal("Pos", message.TargetKind);
        Assert.Equal("Heartbeat", message.EventType);
        Assert.Equal(OutboxStatuses.Pending, message.Status);
        Assert.Equal(0, message.RetryCount);
        Assert.Null(message.NextRetryAt);
        Assert.Null(message.LastError);
        Assert.Null(message.SentAt);
        Assert.Equal(CreatedAt, message.CreatedAt);
        Assert.Equal($"{PosReceipts.EventHeartbeat}:{OccurredAt.ToUnixTimeSeconds()}:{OperationUid:N}", message.IdempotencyKey);

        using var payload = JsonDocument.Parse(message.Payload);
        var root = payload.RootElement;
        Assert.Equal(StoreId, root.GetProperty("StoreId").GetString());
        Assert.Equal(OccurredAt, root.GetProperty("SentAt").GetDateTimeOffset());
        Assert.Equal(7, root.GetProperty("PendingOutboxCount").GetInt32());
        Assert.Equal(42, root.GetProperty("OldestPendingSeconds").GetInt32());
        Assert.True(root.GetProperty("DbHealthy").GetBoolean());

        AssertValidOutboundEnvelope(message, "Heartbeat");
    }

    [Fact]
    public void Heartbeat_omits_optional_fields_when_null_and_still_matches_schema()
    {
        var message = PosReceipts.Heartbeat(
            StoreId,
            OccurredAt,
            pendingOutboxCount: null,
            oldestPendingSeconds: null,
            dbHealthy: null,
            OperationUid,
            CreatedAt);

        using var payload = JsonDocument.Parse(message.Payload);
        var root = payload.RootElement;
        Assert.Equal(StoreId, root.GetProperty("StoreId").GetString());
        Assert.Equal(OccurredAt, root.GetProperty("SentAt").GetDateTimeOffset());
        Assert.False(root.TryGetProperty("PendingOutboxCount", out _));
        Assert.False(root.TryGetProperty("OldestPendingSeconds", out _));
        Assert.False(root.TryGetProperty("DbHealthy", out _));

        AssertValidOutboundEnvelope(message, "Heartbeat");
    }

    [Fact]
    public void Heartbeat_rejects_negative_counters()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PosReceipts.Heartbeat(
            StoreId, OccurredAt, pendingOutboxCount: -1, oldestPendingSeconds: 0, dbHealthy: true, OperationUid, CreatedAt));

        Assert.Throws<ArgumentOutOfRangeException>(() => PosReceipts.Heartbeat(
            StoreId, OccurredAt, pendingOutboxCount: 0, oldestPendingSeconds: -1, dbHealthy: true, OperationUid, CreatedAt));
    }

    [Fact]
    public void Heartbeat_idempotency_key_differs_per_operation_and_sent_at()
    {
        var first = PosReceipts.Heartbeat(StoreId, OccurredAt, 0, 0, true, OperationUid, CreatedAt);
        var second = PosReceipts.Heartbeat(StoreId, OccurredAt, 0, 0, true, Guid.NewGuid(), CreatedAt);
        var third = PosReceipts.Heartbeat(StoreId, OccurredAt.AddSeconds(30), 0, 0, true, OperationUid, CreatedAt);

        Assert.NotEqual(first.IdempotencyKey, second.IdempotencyKey);
        Assert.NotEqual(first.IdempotencyKey, third.IdempotencyKey);
        Assert.True(first.IdempotencyKey.Length <= 128, "幂等键须在 nvarchar(128) 内");
    }

    [Fact]
    public void Error_factory_builds_pending_message_with_all_schema_fields()
    {
        var message = PosReceipts.Error(
            StoreId,
            EventId,
            "VALIDATION_FAILED",
            "Payload 缺少 PosOrderNo",
            traceId: "trace-abc",
            OperationUid,
            CreatedAt);

        Assert.NotEqual(Guid.Empty, message.Uid);
        Assert.Equal(StoreId, message.StoreId);
        Assert.Equal("Pos", message.TargetKind);
        Assert.Equal("Error", message.EventType);
        Assert.Equal(OutboxStatuses.Pending, message.Status);
        Assert.Equal(0, message.RetryCount);
        Assert.Null(message.NextRetryAt);
        Assert.Null(message.LastError);
        Assert.Null(message.SentAt);
        Assert.Equal(CreatedAt, message.CreatedAt);
        Assert.Equal($"Error:{EventId:N}:VALIDATION_FAILED:{OperationUid:N}", message.IdempotencyKey);

        using var payload = JsonDocument.Parse(message.Payload);
        var root = payload.RootElement;
        Assert.Equal(EventId, root.GetProperty("EventId").GetGuid());
        Assert.Equal("VALIDATION_FAILED", root.GetProperty("ErrorCode").GetString());
        Assert.Equal("Payload 缺少 PosOrderNo", root.GetProperty("ErrorMessage").GetString());
        Assert.Equal("trace-abc", root.GetProperty("TraceId").GetString());

        AssertValidOutboundEnvelope(message, "ErrorEvent");
    }

    [Fact]
    public void Error_omits_optional_event_id_and_trace_id_when_null()
    {
        var message = PosReceipts.Error(
            StoreId,
            eventId: null,
            "INTERNAL_ERROR",
            "内部错误",
            traceId: null,
            OperationUid,
            CreatedAt);

        Assert.Equal($"Error:-:INTERNAL_ERROR:{OperationUid:N}", message.IdempotencyKey);

        using var payload = JsonDocument.Parse(message.Payload);
        var root = payload.RootElement;
        Assert.Equal("INTERNAL_ERROR", root.GetProperty("ErrorCode").GetString());
        Assert.Equal("内部错误", root.GetProperty("ErrorMessage").GetString());
        Assert.False(root.TryGetProperty("EventId", out _));
        Assert.False(root.TryGetProperty("TraceId", out _));

        AssertValidOutboundEnvelope(message, "ErrorEvent");
    }

    [Fact]
    public void Error_rejects_unknown_error_code()
    {
        Assert.Throws<ArgumentException>(() => PosReceipts.Error(
            StoreId, EventId, "NOT_A_REAL_CODE", "x", null, OperationUid, CreatedAt));

        Assert.Throws<ArgumentException>(() => PosReceipts.Error(
            StoreId, EventId, "ValidationFailed", "x", null, OperationUid, CreatedAt));
    }

    [Fact]
    public void Error_rejects_message_or_trace_id_over_schema_max_length()
    {
        Assert.Throws<ArgumentException>(() => PosReceipts.Error(
            StoreId, EventId, "INTERNAL_ERROR", new string('x', 501), null, OperationUid, CreatedAt));

        Assert.Throws<ArgumentException>(() => PosReceipts.Error(
            StoreId, EventId, "INTERNAL_ERROR", "x", new string('t', 65), OperationUid, CreatedAt));
    }

    [Fact]
    public void Error_accepts_every_error_code_in_schema_closed_set()
    {
        var schemaDirectory = ResolveSchemaDirectory();
        using var commonDocument = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(schemaDirectory, "common.schema.json")));
        var schemaCodes = commonDocument.RootElement
            .GetProperty("$defs").GetProperty("ErrorCode").GetProperty("enum")
            .EnumerateArray().Select(e => e.GetString()!).ToList();

        Assert.NotEmpty(schemaCodes);

        foreach (var code in schemaCodes)
        {
            var message = PosReceipts.Error(StoreId, EventId, code, "失败说明", null, OperationUid, CreatedAt);
            Assert.Equal("Error", message.EventType);

            var violations = ValidateAgainstOutboundSchema(message.EventType, "ErrorEvent", JsonNode.Parse(message.Payload), message.IdempotencyKey);
            Assert.True(
                violations.Count == 0,
                $"错误码 {code} 的报文未通过 outbound.schema.json：{string.Join("；", violations.Select(v => $"{v.Path}: {v.Message}"))}");
        }
    }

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
