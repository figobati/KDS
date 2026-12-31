namespace Kds.Api.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Api.Health;
using Kds.Core.Voice;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Voice;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 语音叫号 — 模板管理端点 + 缓存 + 审计 + 回滚（设计 <c>docs/Design/voice-call.md</c> §6 + §4.5）。
/// </summary>
/// <remarks>
/// 边界用例：B33 未知变量 400 / B34 场景不匹配 / B35 花括号未配 / B36 长度双阈值 / B37 无变化幂等 /
/// B38 版本冲突 / B39 首次新建 / B40 回滚可逆 / B41 回滚无前版 409 / B42 恢复默认再启用 / B43 Preview 零写入 /
/// B44 试播静音时段出声不写 CallLog / B49 非三语保存 400，外加矩阵形状、审计历史、叫号记录、自检与端点门禁。
/// 走真宿主（真 Kestrel + 真 SQLite 迁移 + 真种子 + Owner 会话）。
/// </remarks>
public sealed class VoiceTemplateAdminTests
{
    private const string MatrixPath = "/api/Admin/VoiceTemplates";
    private const string SeedCallZhCnBody = "{TableNo}桌，菜品已好";
    private const string SeedAllDoneZhCnBody = "{TableNo}桌，菜品已全部上齐";
    private const string SampleDishBody = "{TableNo}桌，{DishNames}已好，请取餐";
    private const string SampleDishRendered = "A05桌，宫保鸡丁、米饭、例汤等 5 道已好，请取餐";

    // ── 矩阵形状（§6.2）──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task GetMatrix_returns_15_rows_with_sources_fallbacks_metrics_and_variables()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var matrix = await host.GetAsync<VoiceTemplateListResponse>(MatrixPath);

        Assert.Equal(new[] { "Call", "AllDone", "Timeout", "Remind", "SoldOut" }, matrix.Kinds);
        Assert.Equal(new[] { "zh-CN", "en-US", "zh-TW" }, matrix.Langs);
        Assert.Equal("zh-CN", matrix.DefaultLang);

        // 变量表 8 项（Token / Scenes / SampleValue）
        Assert.Equal(8, matrix.Variables.Count);
        var tableNoVar = matrix.Variables[0];
        Assert.Equal("{TableNo}", tableNoVar.Token);
        Assert.Equal(new[] { "Call", "AllDone", "Timeout", "Remind", "SoldOut" }, tableNoVar.Scenes);
        Assert.Equal("A05", tableNoVar.SampleValue);
        var dishNamesVar = matrix.Variables.Single(v => v.Token == "{DishNames}");
        Assert.Equal(new[] { "Call", "Timeout", "Remind" }, dishNamesVar.Scenes);
        Assert.Equal("宫保鸡丁、米饭、例汤等 5 道", dishNamesVar.SampleValue);
        Assert.Equal("宫保鸡丁", matrix.Variables.Single(v => v.Token == "{DishName}").SampleValue);
        Assert.Equal("5", matrix.Variables.Single(v => v.Token == "{DishCount}").SampleValue);
        Assert.Equal("4", matrix.Variables.Single(v => v.Token == "{GuestCount}").SampleValue);
        Assert.Equal("思乐餐厅", matrix.Variables.Single(v => v.Token == "{StoreName}").SampleValue);

        // 三语样例
        Assert.Equal(3, matrix.Samples.Count);
        Assert.Equal("A05", matrix.Samples["zh-CN"].TableNo);
        Assert.Equal("A05+A06", matrix.Samples["en-US"].TableNos);
        Assert.Equal("Flower Room", matrix.Samples["en-US"].TableName);
        Assert.Equal(5, matrix.Samples["zh-CN"].DishNames!.Count);
        Assert.Equal(5, matrix.Samples["zh-TW"].DishCount);
        Assert.Equal("思樂餐廳", matrix.Samples["zh-TW"].StoreName);

        // 15 行固定顺序：Kinds 顺序 × Langs 顺序
        Assert.Equal(15, matrix.Items.Count);
        var expectedOrder = (
            from kind in new[] { "Call", "AllDone", "Timeout", "Remind", "SoldOut" }
            from lang in new[] { "zh-CN", "en-US", "zh-TW" }
            select (kind, lang)).ToArray();
        Assert.Equal(expectedOrder, matrix.Items.Select(i => (i.TemplateKind, i.Lang)).ToArray());

        // Call/zh-CN：种子行（启用）→ Custom
        var callZh = matrix.Items.Single(i => i.TemplateKind == "Call" && i.Lang == "zh-CN");
        Assert.Equal("Custom", callZh.Source);
        Assert.Equal(SeedCallZhCnBody, callZh.Body);
        Assert.True(callZh.IsEnabled);
        Assert.Equal(1, callZh.Version);
        Assert.Equal(new[] { "{TableNo}" }, callZh.Variables);
        Assert.Equal(9, callZh.CharCount);
        Assert.Equal(1.8m, callZh.EstimatedSeconds);
        Assert.Empty(callZh.Warnings);
        Assert.Equal(SeedCallZhCnBody, callZh.BuiltInBody);
        Assert.Equal("zh-CN", callZh.BuiltInLang);
        Assert.False(callZh.HasPrevious);
        Assert.Null(callZh.PreviousVersion);
        Assert.Null(callZh.PreviousBody);
        Assert.NotNull(callZh.UpdatedAt);
        Assert.Equal("SeedData", callZh.UpdatedBy);

        // Call/en-US：无行 → Builtin；默认语言 zh-CN 有启用种子行 → 生效正文走 L2（设计 §4.5 字面口径）
        var callEn = matrix.Items.Single(i => i.TemplateKind == "Call" && i.Lang == "en-US");
        Assert.Equal("Builtin", callEn.Source);
        Assert.True(callEn.IsEnabled);
        Assert.Equal(0, callEn.Version);
        Assert.Null(callEn.UpdatedAt);
        Assert.Null(callEn.UpdatedBy);
        Assert.Equal(SeedCallZhCnBody, callEn.Body);
        Assert.Equal("Table {TableNo}, your dishes are ready", callEn.BuiltInBody);
        Assert.Equal("en-US", callEn.BuiltInLang);

        // AllDone/en-US：L2 命中 zh-CN 种子行
        var allDoneEn = matrix.Items.Single(i => i.TemplateKind == "AllDone" && i.Lang == "en-US");
        Assert.Equal("Builtin", allDoneEn.Source);
        Assert.Equal(SeedAllDoneZhCnBody, allDoneEn.Body);
        Assert.Equal("Table {TableNo}, all dishes are served", allDoneEn.BuiltInBody);
    }

    [Fact]
    public async Task GetMatrix_reflects_saved_template_source_version_previous_and_warnings()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var (status, body) = await PutJsonAsync(
            host,
            $"{MatrixPath}/Call/zh-CN",
            new VoiceTemplateSaveRequest { Body = SampleDishBody, IsEnabled = true, ExpectedVersion = 1 });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("OK", KdsApiTestHost.Parse<VoiceTemplateResponse>(body).ErrorCode);

        var matrix = await host.GetAsync<VoiceTemplateListResponse>(MatrixPath);
        var row = matrix.Items.Single(i => i.TemplateKind == "Call" && i.Lang == "zh-CN");
        Assert.Equal("Custom", row.Source);
        Assert.Equal(SampleDishBody, row.Body);
        Assert.Equal(2, row.Version);
        Assert.Equal(new[] { "{TableNo}", "{DishNames}" }, row.Variables);
        Assert.Equal(26, row.CharCount);
        Assert.Equal(5.2m, row.EstimatedSeconds);
        Assert.True(row.HasPrevious);
        Assert.Equal(1, row.PreviousVersion);
        Assert.Equal(SeedCallZhCnBody, row.PreviousBody);
        Assert.Equal("admin", row.UpdatedBy);
    }

    // ── B33 / B34 / B35 / B36 保存校验 ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task B33_save_unknown_variable_returns_400_with_reason_and_available_variables_and_keeps_db()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var (status, body) = await PutJsonAsync(
            host,
            $"{MatrixPath}/Call/zh-CN",
            new VoiceTemplateSaveRequest { Body = "{TableNumber}桌已好" });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Equal("TemplateUnknownVariable@0", error.Reason);
        Assert.Contains("可用变量", error.ErrorMessage);
        Assert.Contains("{TableNo}", error.ErrorMessage);

        await using var db = host.CreateDbContext();
        var row = await db.VoiceTemplates.AsNoTracking().SingleAsync(x => x.TemplateKind == "Call" && x.Lang == "zh-CN");
        Assert.Equal(SeedCallZhCnBody, row.Body);
        Assert.Equal(1, row.Version);
        Assert.Null(row.PreviousBody);
        // 启动语言包自检固定落 1 行（Action=I18nSelfCheck；routing-selfcheck §7.3）；此处只数业务审计行
        Assert.Equal(0, await db.OperationLogs.CountAsync(x => x.Action != "I18nSelfCheck" && x.Action != "RoutingSelfCheck"));
    }

    [Fact]
    public async Task B34_variable_not_allowed_in_scene_returns_400()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        // Call 场景不允许 {DishName}（仅 Timeout / SoldOut 允许）
        var (status, body) = await PutJsonAsync(
            host,
            $"{MatrixPath}/Call/zh-CN",
            new VoiceTemplateSaveRequest { Body = "{DishName}已好" });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Equal("TemplateVariableNotAllowedInScene@0", error.Reason);

        await using var db = host.CreateDbContext();
        // 启动语言包自检固定落 1 行（Action=I18nSelfCheck；routing-selfcheck §7.3）；此处只数业务审计行
        Assert.Equal(0, await db.OperationLogs.CountAsync(x => x.Action != "I18nSelfCheck" && x.Action != "RoutingSelfCheck"));
    }

    [Fact]
    public async Task B35_unbalanced_braces_return_400()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        foreach (var badBody in new[] { "{TableNo桌已好", "TableNo}桌", "{{TableNo}}", "{}" })
        {
            var (status, body) = await PutJsonAsync(
                host,
                $"{MatrixPath}/Call/zh-CN",
                new VoiceTemplateSaveRequest { Body = badBody });

            Assert.Equal(HttpStatusCode.BadRequest, status);
            var error = KdsApiTestHost.Parse<ApiError>(body);
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.StartsWith("TemplateBraceUnbalanced@", error.Reason);
        }

        await using var db = host.CreateDbContext();
        // 启动语言包自检固定落 1 行（Action=I18nSelfCheck；routing-selfcheck §7.3）；此处只数业务审计行
        Assert.Equal(0, await db.OperationLogs.CountAsync(x => x.Action != "I18nSelfCheck" && x.Action != "RoutingSelfCheck"));
    }

    [Fact]
    public async Task B36_length_double_threshold_long_saves_with_warning_501_rejected()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        // 61 字（样例渲染 61 字 > 60）：200 + TemplateLong 警告，照存
        var longBody = new string('好', 61);
        var (longStatus, longRaw) = await PutJsonAsync(
            host,
            $"{MatrixPath}/Call/zh-CN",
            new VoiceTemplateSaveRequest { Body = longBody, ExpectedVersion = 1 });
        Assert.Equal(HttpStatusCode.OK, longStatus);
        var saved = KdsApiTestHost.Parse<VoiceTemplateResponse>(longRaw);
        Assert.Equal("OK", saved.ErrorCode);
        Assert.Equal(2, saved.Version);
        Assert.Equal(longBody, saved.Body);
        Assert.Equal(61, saved.CharCount);
        Assert.Equal(12.2m, saved.EstimatedSeconds);
        var warning = Assert.Single(saved.Warnings);
        Assert.Equal("TemplateLong", warning.Code);
        Assert.Contains("60", warning.Message);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.VoiceTemplates.AsNoTracking().SingleAsync(x => x.TemplateKind == "Call" && x.Lang == "zh-CN");
            Assert.Equal(longBody, row.Body);
            Assert.Equal(2, row.Version);
            Assert.Equal(1, await db.OperationLogs.CountAsync(x => x.Remark != null && x.Remark.StartsWith("VoiceTemplate:Call/zh-CN")));
        }

        // 501 字：400 TemplateBodyTooLong，不落库
        var tooLongBody = new string('好', 501);
        var (tooLongStatus, tooLongRaw) = await PutJsonAsync(
            host,
            $"{MatrixPath}/Call/zh-CN",
            new VoiceTemplateSaveRequest { Body = tooLongBody });
        Assert.Equal(HttpStatusCode.BadRequest, tooLongStatus);
        var error = KdsApiTestHost.Parse<ApiError>(tooLongRaw);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Equal("TemplateBodyTooLong@0", error.Reason);

        await using var verify = host.CreateDbContext();
        var unchanged = await verify.VoiceTemplates.AsNoTracking().SingleAsync(x => x.TemplateKind == "Call" && x.Lang == "zh-CN");
        Assert.Equal(longBody, unchanged.Body);
        Assert.Equal(2, unchanged.Version);
    }

    [Fact]
    public async Task Save_missing_body_returns_400_and_invalid_kind_or_lang_returns_reason()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        // Body=null → 400 MissingBody
        var (nullStatus, nullRaw) = await PutJsonAsync(
            host,
            $"{MatrixPath}/Call/zh-CN",
            new VoiceTemplateSaveRequest { Body = null });
        Assert.Equal(HttpStatusCode.BadRequest, nullStatus);
        Assert.Equal("MissingBody", KdsApiTestHost.Parse<ApiError>(nullRaw).Reason);

        // B49：非三语 / 不合 BCP-47 → InvalidLang；场景不在 5 值 → InvalidTemplateKind
        foreach (var badLang in new[] { "ja-JP", "zh-cn", "zh_CN", "zh" })
        {
            var (status, raw) = await PutJsonAsync(
                host,
                $"{MatrixPath}/Call/{badLang}",
                new VoiceTemplateSaveRequest { Body = "x" });
            Assert.Equal(HttpStatusCode.BadRequest, status);
            var error = KdsApiTestHost.Parse<ApiError>(raw);
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Equal("InvalidLang", error.Reason);
        }

        var (kindStatus, kindRaw) = await PutJsonAsync(
            host,
            $"{MatrixPath}/Bogus/zh-CN",
            new VoiceTemplateSaveRequest { Body = "x" });
        Assert.Equal(HttpStatusCode.BadRequest, kindStatus);
        var kindError = KdsApiTestHost.Parse<ApiError>(kindRaw);
        Assert.Equal("InvalidTemplateKind", kindError.Reason);

        var (badKindMatrix, _) = await DeleteAsync(host, $"{MatrixPath}/Bogus/zh-CN");
        Assert.Equal(HttpStatusCode.BadRequest, badKindMatrix);

        await using var db = host.CreateDbContext();
        // 启动语言包自检固定落 1 行（Action=I18nSelfCheck；routing-selfcheck §7.3）；此处只数业务审计行
        Assert.Equal(0, await db.OperationLogs.CountAsync(x => x.Action != "I18nSelfCheck" && x.Action != "RoutingSelfCheck"));
    }

    // ── B37 / B38 / B39 幂等 / 乐观锁 / 首次新建 ─────────────────────────────────────────────────────

    [Fact]
    public async Task B37_save_without_changes_is_idempotent_no_version_bump_no_audit_no_previous_change()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        // 与种子完全一致（同 Body 同 IsEnabled）→ 200 原样，Version 不变、无审计、Previous* 不动
        var (status, raw) = await PutJsonAsync(
            host,
            $"{MatrixPath}/Call/zh-CN",
            new VoiceTemplateSaveRequest { Body = SeedCallZhCnBody, IsEnabled = true });
        Assert.Equal(HttpStatusCode.OK, status);
        var same = KdsApiTestHost.Parse<VoiceTemplateResponse>(raw);
        Assert.Equal(1, same.Version);
        Assert.Equal("SeedData", same.UpdatedBy);
        Assert.Null(same.PreviousBody);
        Assert.False(same.HasPrevious);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.VoiceTemplates.AsNoTracking().SingleAsync(x => x.TemplateKind == "Call" && x.Lang == "zh-CN");
            Assert.Equal(1, row.Version);
            Assert.Null(row.PreviousBody);
            Assert.Null(row.PreviousIsEnabled);
            Assert.Equal("SeedData", row.UpdatedBy);
            // 启动语言包自检固定落 1 行（Action=I18nSelfCheck；routing-selfcheck §7.3）；此处只数业务审计行
            Assert.Equal(0, await db.OperationLogs.CountAsync(x => x.Action != "I18nSelfCheck" && x.Action != "RoutingSelfCheck"));
        }

        // 先做一次真实变更（Version 1 → 2），再重复提交同一内容 → Version 仍 2、审计仍 1 行、Previous* 不被二次覆盖
        var (changeStatus, _) = await PutJsonAsync(
            host,
            $"{MatrixPath}/Call/zh-CN",
            new VoiceTemplateSaveRequest { Body = "第一版", IsEnabled = true, ExpectedVersion = 1 });
        Assert.Equal(HttpStatusCode.OK, changeStatus);

        var (repeatStatus, repeatRaw) = await PutJsonAsync(
            host,
            $"{MatrixPath}/Call/zh-CN",
            new VoiceTemplateSaveRequest { Body = "第一版", IsEnabled = true, ExpectedVersion = 2 });
        Assert.Equal(HttpStatusCode.OK, repeatStatus);
        var repeat = KdsApiTestHost.Parse<VoiceTemplateResponse>(repeatRaw);
        Assert.Equal(2, repeat.Version);
        Assert.Equal(SeedCallZhCnBody, repeat.PreviousBody);
        Assert.Equal(1, repeat.PreviousVersion);

        await using var verify = host.CreateDbContext();
        var afterRepeat = await verify.VoiceTemplates.AsNoTracking().SingleAsync(x => x.TemplateKind == "Call" && x.Lang == "zh-CN");
        Assert.Equal(2, afterRepeat.Version);
        Assert.Equal(SeedCallZhCnBody, afterRepeat.PreviousBody);
        Assert.Equal(1, await verify.OperationLogs.CountAsync(x => x.Action != "I18nSelfCheck" && x.Action != "RoutingSelfCheck"));
    }

    [Fact]
    public async Task B38_expected_version_mismatch_returns_409_and_keeps_db()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        // 先改到 Version=2
        var (firstStatus, _) = await PutJsonAsync(
            host,
            $"{MatrixPath}/Call/zh-CN",
            new VoiceTemplateSaveRequest { Body = "第一版", ExpectedVersion = 1 });
        Assert.Equal(HttpStatusCode.OK, firstStatus);

        // 当前 Version=2，ExpectedVersion=1 → 409 VERSION_CONFLICT Reason=VoiceTemplateVersion
        var (conflictStatus, conflictRaw) = await PutJsonAsync(
            host,
            $"{MatrixPath}/Call/zh-CN",
            new VoiceTemplateSaveRequest { Body = "另一版", ExpectedVersion = 1 });
        Assert.Equal(HttpStatusCode.Conflict, conflictStatus);
        var error = KdsApiTestHost.Parse<ApiError>(conflictRaw);
        Assert.Equal("VERSION_CONFLICT", error.ErrorCode);
        Assert.Equal("VoiceTemplateVersion", error.Reason);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.VoiceTemplates.AsNoTracking().SingleAsync(x => x.TemplateKind == "Call" && x.Lang == "zh-CN");
            Assert.Equal("第一版", row.Body);
            Assert.Equal(2, row.Version);
            Assert.Equal(1, await db.OperationLogs.CountAsync(x => x.Action != "I18nSelfCheck" && x.Action != "RoutingSelfCheck"));
        }

        // 无行 + ExpectedVersion=5（非 0/缺省/1）→ 同样按乐观锁冲突
        var (createConflictStatus, createConflictRaw) = await PutJsonAsync(
            host,
            $"{MatrixPath}/Call/en-US",
            new VoiceTemplateSaveRequest { Body = "Table {TableNo}, ready", ExpectedVersion = 5 });
        Assert.Equal(HttpStatusCode.Conflict, createConflictStatus);
        var createError = KdsApiTestHost.Parse<ApiError>(createConflictRaw);
        Assert.Equal("VERSION_CONFLICT", createError.ErrorCode);
        Assert.Equal("VoiceTemplateVersion", createError.Reason);

        await using var verify = host.CreateDbContext();
        Assert.Equal(0, await verify.VoiceTemplates.CountAsync(x => x.TemplateKind == "Call" && x.Lang == "en-US"));
    }

    [Fact]
    public async Task B39_first_create_inserts_version_1_with_audit_row_and_no_previous()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        const string newBody = "Table {TableNo}, your dishes are ready now";

        var (status, raw) = await PutJsonAsync(
            host,
            $"{MatrixPath}/Call/en-US",
            new VoiceTemplateSaveRequest { Body = newBody, ExpectedVersion = 0 });
        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<VoiceTemplateResponse>(raw);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Call", response.TemplateKind);
        Assert.Equal("en-US", response.Lang);
        Assert.Equal("Custom", response.Source);
        Assert.Equal(newBody, response.Body);
        Assert.True(response.IsEnabled);
        Assert.Equal(1, response.Version);
        Assert.Equal(new[] { "{TableNo}" }, response.Variables);
        Assert.Null(response.PreviousBody);
        Assert.Null(response.PreviousVersion);
        Assert.False(response.HasPrevious);
        Assert.Equal("admin", response.UpdatedBy);
        Assert.Equal("Table {TableNo}, your dishes are ready", response.BuiltInBody);
        Assert.Equal("en-US", response.BuiltInLang);

        // 生效：缓存立即重建，L1 命中新行
        var cache = host.Services.GetRequiredService<VoiceTemplateCache>();
        cache.Invalidate();
        var resolved = await cache.ResolveAsync("Call", "en-US");
        Assert.Equal(VoiceTemplateLevels.StoreExact, resolved!.Level);
        Assert.Equal(newBody, resolved.Body);

        await using var db = host.CreateDbContext();
        var row = await db.VoiceTemplates.AsNoTracking().SingleAsync(x => x.TemplateKind == "Call" && x.Lang == "en-US");
        Assert.Equal(1, row.Version);
        Assert.True(row.IsEnabled);
        Assert.Null(row.PreviousBody);
        Assert.Null(row.PreviousIsEnabled);
        Assert.Equal("{TableNo}", row.Variables);
        Assert.Equal("admin", row.UpdatedBy);
        Assert.Equal(row.CreatedAt, row.UpdatedAt);

        // 审计：1 行 OperationLog（§6.8 列格式）
        var audit = await db.OperationLogs.AsNoTracking().SingleAsync(x => x.Action != "I18nSelfCheck" && x.Action != "RoutingSelfCheck");
        Assert.Equal("ConfigChange", audit.Action);
        Assert.Equal("admin", audit.OperatorName);
        Assert.Null(audit.TerminalId);
        Assert.Null(audit.OrderId);
        Assert.Null(audit.DetailId);
        Assert.False(audit.IsUndoable);
        Assert.Null(audit.RevertedAt);
        Assert.Null(audit.BatchUid);
        Assert.Equal("Success", audit.Result);
        Assert.Null(audit.BeforeState);
        Assert.NotNull(audit.AfterState);
        Assert.True(audit.AfterState!.Length <= 200);
        Assert.Contains("\"Kind\":\"Call\"", audit.AfterState);
        Assert.Contains("\"Lang\":\"en-US\"", audit.AfterState);
        Assert.Contains("\"Version\":1", audit.AfterState);
        Assert.Contains("\"IsEnabled\":true", audit.AfterState);
        Assert.Contains($"\"BodyHash\":\"{VoiceTemplateMetrics.SummaryHash(newBody)}\"", audit.AfterState);
        Assert.Contains($"\"Len\":{newBody.Length}", audit.AfterState);
        Assert.Equal(audit.CreatedAt, audit.OccurredAt);

        var store = await db.StoreConfigs.AsNoTracking().FirstAsync();
        Assert.Equal(BusinessDateOf(audit.OccurredAt, store.BusinessDayStartHour), audit.BusinessDate);

        Assert.NotNull(audit.Remark);
        var newline = audit.Remark!.IndexOf('\n');
        Assert.True(newline > 0);
        Assert.Equal("VoiceTemplate:Call/en-US", audit.Remark[..newline]);
        using var remarkJson = JsonDocument.Parse(audit.Remark[(newline + 1)..]);
        Assert.Equal("Save", remarkJson.RootElement.GetProperty("ChangeType").GetString());
        Assert.Equal("Call", remarkJson.RootElement.GetProperty("Kind").GetString());
        Assert.Equal("en-US", remarkJson.RootElement.GetProperty("Lang").GetString());
        Assert.Equal(JsonValueKind.Null, remarkJson.RootElement.GetProperty("Before").ValueKind);
        var after = remarkJson.RootElement.GetProperty("After");
        Assert.Equal(newBody, after.GetProperty("Body").GetString());
        Assert.True(after.GetProperty("IsEnabled").GetBoolean());
        Assert.Equal(1, after.GetProperty("Version").GetInt32());

        // 首次新建也允许 ExpectedVersion=1（无行口径：0/缺省/1）
        var (secondStatus, secondRaw) = await PutJsonAsync(
            host,
            $"{MatrixPath}/AllDone/en-US",
            new VoiceTemplateSaveRequest { Body = "Table {TableNo}, all done", ExpectedVersion = 1 });
        Assert.Equal(HttpStatusCode.OK, secondStatus);
        Assert.Equal(1, KdsApiTestHost.Parse<VoiceTemplateResponse>(secondRaw).Version);
    }

    // ── B40 / B41 回滚 ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task B40_rollback_restores_previous_body_is_reversible_and_versions_only_increase()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var (s1, _) = await PutJsonAsync(
            host,
            $"{MatrixPath}/Call/zh-CN",
            new VoiceTemplateSaveRequest { Body = "第一版", ExpectedVersion = 1 });
        Assert.Equal(HttpStatusCode.OK, s1);
        var (s2, _) = await PutJsonAsync(
            host,
            $"{MatrixPath}/Call/zh-CN",
            new VoiceTemplateSaveRequest { Body = "第二版", ExpectedVersion = 2 });
        Assert.Equal(HttpStatusCode.OK, s2);

        // 回滚 1：Version 3 → 4，Body = 第一版，PreviousBody = 第二版（回滚本身也写 Previous*）
        var (r1Status, r1Raw) = await PostJsonAsync(
            host,
            $"{MatrixPath}/Call/zh-CN/Rollback",
            new VoiceTemplateRollbackRequest { ExpectedVersion = 3 });
        Assert.Equal(HttpStatusCode.OK, r1Status);
        var r1 = KdsApiTestHost.Parse<VoiceTemplateResponse>(r1Raw);
        Assert.Equal("OK", r1.ErrorCode);
        Assert.Equal("第一版", r1.Body);
        Assert.Equal(4, r1.Version);
        Assert.Equal("第二版", r1.PreviousBody);
        Assert.Equal(3, r1.PreviousVersion);
        Assert.True(r1.HasPrevious);
        Assert.Equal("Custom", r1.Source);
        Assert.True(r1.IsEnabled);
        Assert.Equal("admin", r1.UpdatedBy);

        // 回滚的回合：Version 5，Body 回到 第二版
        var (r2Status, r2Raw) = await PostJsonAsync(
            host,
            $"{MatrixPath}/Call/zh-CN/Rollback",
            new VoiceTemplateRollbackRequest { ExpectedVersion = 4 });
        Assert.Equal(HttpStatusCode.OK, r2Status);
        var r2 = KdsApiTestHost.Parse<VoiceTemplateResponse>(r2Raw);
        Assert.Equal("第二版", r2.Body);
        Assert.Equal(5, r2.Version);
        Assert.Equal("第一版", r2.PreviousBody);
        Assert.Equal(4, r2.PreviousVersion);

        // 缓存已失效：下一次 Resolve 立即用新正文
        var cache = host.Services.GetRequiredService<VoiceTemplateCache>();
        var resolved = await cache.ResolveAsync("Call", "zh-CN");
        Assert.Equal(VoiceTemplateLevels.StoreExact, resolved!.Level);
        Assert.Equal("第二版", resolved.Body);

        await using var db = host.CreateDbContext();
        var row = await db.VoiceTemplates.AsNoTracking().SingleAsync(x => x.TemplateKind == "Call" && x.Lang == "zh-CN");
        Assert.Equal("第二版", row.Body);
        Assert.Equal(5, row.Version);
        Assert.Equal("第一版", row.PreviousBody);
        Assert.True(row.PreviousIsEnabled);

        // 审计：2 Save + 2 Rollback（回滚源不读审计；OperationLog 仅审计流水）
        var audits = await LoadAuditsAsync(host, "Call", "zh-CN");
        Assert.Equal(4, audits.Count);
        Assert.Equal(2, audits.Count(a => a.Remark!.Contains("\"ChangeType\":\"Save\"", StringComparison.Ordinal)));
        Assert.Equal(2, audits.Count(a => a.Remark!.Contains("\"ChangeType\":\"Rollback\"", StringComparison.Ordinal)));
        Assert.All(audits, a => Assert.Equal("ConfigChange", a.Action));

        // 历史：ChangeType 从 Remark JSON 读出，Before/After 完整
        var history = await host.GetAsync<VoiceTemplateHistoryResponse>($"{MatrixPath}/Call/zh-CN/History?limit=20");
        Assert.Equal(4, history.Items.Count);
        var versions = history.Items.Select(i => i.Version).OrderBy(v => v).ToArray();
        Assert.Equal(new[] { 2, 3, 4, 5 }, versions);
        var rollbackEntry = history.Items.Single(i => i.Version == 4);
        Assert.Equal("Rollback", rollbackEntry.ChangeType);
        Assert.Equal("admin", rollbackEntry.OperatorName);
        Assert.Equal("第二版", rollbackEntry.Before!.Body);
        Assert.Equal(3, rollbackEntry.Before.Version);
        Assert.Equal("第一版", rollbackEntry.After!.Body);
        Assert.Equal(4, rollbackEntry.After.Version);

        // 回滚带 ExpectedVersion 不一致 → 409 VERSION_CONFLICT
        var (conflictStatus, conflictRaw) = await PostJsonAsync(
            host,
            $"{MatrixPath}/Call/zh-CN/Rollback",
            new VoiceTemplateRollbackRequest { ExpectedVersion = 4 });
        Assert.Equal(HttpStatusCode.Conflict, conflictStatus);
        var conflict = KdsApiTestHost.Parse<ApiError>(conflictRaw);
        Assert.Equal("VERSION_CONFLICT", conflict.ErrorCode);
        Assert.Equal("VoiceTemplateVersion", conflict.Reason);
    }

    [Fact]
    public async Task B41_rollback_without_previous_returns_409_voice_template_no_previous()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        // 无行 → 409 VOICE_TEMPLATE_NO_PREVIOUS
        var (noRowStatus, noRowRaw) = await PostJsonAsync(
            host,
            $"{MatrixPath}/Call/en-US/Rollback",
            new VoiceTemplateRollbackRequest());
        Assert.Equal(HttpStatusCode.Conflict, noRowStatus);
        var noRowError = KdsApiTestHost.Parse<ApiError>(noRowRaw);
        Assert.Equal("VOICE_TEMPLATE_NO_PREVIOUS", noRowError.ErrorCode);
        Assert.Equal("NoPreviousBody", noRowError.Reason);

        // 首次新建（PreviousBody=null）→ 409 同码
        var (createStatus, _) = await PutJsonAsync(
            host,
            $"{MatrixPath}/Call/en-US",
            new VoiceTemplateSaveRequest { Body = "Table {TableNo}, ready" });
        Assert.Equal(HttpStatusCode.OK, createStatus);

        var (status, raw) = await PostJsonAsync(
            host,
            $"{MatrixPath}/Call/en-US/Rollback",
            new VoiceTemplateRollbackRequest { ExpectedVersion = 1 });
        Assert.Equal(HttpStatusCode.Conflict, status);
        var error = KdsApiTestHost.Parse<ApiError>(raw);
        Assert.Equal("VOICE_TEMPLATE_NO_PREVIOUS", error.ErrorCode);
        Assert.Equal("NoPreviousBody", error.Reason);

        await using var db = host.CreateDbContext();
        var row = await db.VoiceTemplates.AsNoTracking().SingleAsync(x => x.TemplateKind == "Call" && x.Lang == "en-US");
        Assert.Equal(1, row.Version);
        Assert.Equal("Table {TableNo}, ready", row.Body);
    }

    // ── B42 恢复默认再启用 ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task B42_delete_sets_disabled_keeps_row_then_put_reenables_with_continuous_versions()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        // v1（种子）→ v2 自定义
        var (saveStatus, _) = await PutJsonAsync(
            host,
            $"{MatrixPath}/Call/zh-CN",
            new VoiceTemplateSaveRequest { Body = "自定义文案", ExpectedVersion = 1 });
        Assert.Equal(HttpStatusCode.OK, saveStatus);

        // DELETE = 恢复内置默认：置 IsEnabled=false，保留 Body 与 Version+1，不删行
        var (deleteStatus, deleteRaw) = await DeleteAsync(host, $"{MatrixPath}/Call/zh-CN");
        Assert.Equal(HttpStatusCode.OK, deleteStatus);
        var reset = KdsApiTestHost.Parse<VoiceTemplateResponse>(deleteRaw);
        Assert.Equal("OK", reset.ErrorCode);
        Assert.Equal("Disabled", reset.Source);
        Assert.False(reset.IsEnabled);
        Assert.Equal(3, reset.Version);
        Assert.Equal(SeedCallZhCnBody, reset.Body); // 生效正文 = 回退链解析结果 = 内置默认
        Assert.Equal(SeedCallZhCnBody, reset.BuiltInBody);
        Assert.Equal("zh-CN", reset.BuiltInLang);
        Assert.Equal("自定义文案", reset.PreviousBody);
        Assert.Equal(2, reset.PreviousVersion);
        Assert.True(reset.HasPrevious);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.VoiceTemplates.AsNoTracking().SingleAsync(x => x.TemplateKind == "Call" && x.Lang == "zh-CN");
            Assert.False(row.IsEnabled);
            Assert.Equal("自定义文案", row.Body); // 行未删，正文保留可再启用/可回滚
            Assert.Equal(3, row.Version);
            Assert.Equal("自定义文案", row.PreviousBody);
            Assert.True(row.PreviousIsEnabled);
            Assert.Equal(2, await db.OperationLogs.CountAsync(x => x.Action != "I18nSelfCheck" && x.Action != "RoutingSelfCheck"));
            var audits = await db.OperationLogs.AsNoTracking().ToListAsync();
            var resetAudit = audits.Single(x => x.Remark!.Contains("\"ChangeType\":\"Reset\"", StringComparison.Ordinal));
            Assert.Contains("\"IsEnabled\":false", resetAudit.AfterState!);
            Assert.Contains("\"IsEnabled\":true", resetAudit.BeforeState!);
            Assert.Contains("\"Version\":2", resetAudit.BeforeState!);
            Assert.Contains("\"Version\":3", resetAudit.AfterState!);
        }

        // 缓存：L3 内置 zh-CN
        var cache = host.Services.GetRequiredService<VoiceTemplateCache>();
        var resolved = await cache.ResolveAsync("Call", "zh-CN");
        Assert.Equal(VoiceTemplateLevels.BuiltinExact, resolved!.Level);
        Assert.Equal(SeedCallZhCnBody, resolved.Body);

        // 已是 IsEnabled=false 再 DELETE → 200 不变（不写审计、不递增 Version）
        var (repeatStatus, repeatRaw) = await DeleteAsync(host, $"{MatrixPath}/Call/zh-CN");
        Assert.Equal(HttpStatusCode.OK, repeatStatus);
        var repeat = KdsApiTestHost.Parse<VoiceTemplateResponse>(repeatRaw);
        Assert.Equal(3, repeat.Version);
        Assert.Equal("Disabled", repeat.Source);
        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(2, await db.OperationLogs.CountAsync(x => x.Action != "I18nSelfCheck" && x.Action != "RoutingSelfCheck"));
        }

        // 再启用：PUT IsEnabled=true → v4，Previous* 记录上一状态（Body=自定义文案, IsEnabled=false）
        var (enableStatus, enableRaw) = await PutJsonAsync(
            host,
            $"{MatrixPath}/Call/zh-CN",
            new VoiceTemplateSaveRequest { Body = "重新启用", IsEnabled = true, ExpectedVersion = 3 });
        Assert.Equal(HttpStatusCode.OK, enableStatus);
        var reenabled = KdsApiTestHost.Parse<VoiceTemplateResponse>(enableRaw);
        Assert.Equal("Custom", reenabled.Source);
        Assert.True(reenabled.IsEnabled);
        Assert.Equal(4, reenabled.Version);
        Assert.Equal("重新启用", reenabled.Body);
        Assert.Equal("自定义文案", reenabled.PreviousBody);
        Assert.Equal(3, reenabled.PreviousVersion);
        Assert.True(reenabled.HasPrevious);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.VoiceTemplates.AsNoTracking().SingleAsync(x => x.TemplateKind == "Call" && x.Lang == "zh-CN");
            Assert.True(row.IsEnabled);
            Assert.Equal("自定义文案", row.PreviousBody);
            Assert.False(row.PreviousIsEnabled);
            Assert.Equal(4, row.Version);
            Assert.Equal(3, await db.OperationLogs.CountAsync(x => x.Action != "I18nSelfCheck" && x.Action != "RoutingSelfCheck"));
        }

        // L1 重新生效
        var resolvedAgain = await cache.ResolveAsync("Call", "zh-CN");
        Assert.Equal(VoiceTemplateLevels.StoreExact, resolvedAgain!.Level);
        Assert.Equal("重新启用", resolvedAgain.Body);

        // 无行 DELETE → 204 No Content（幂等；不建行、不写审计）
        var (noRowStatus, noRowRaw) = await DeleteAsync(host, $"{MatrixPath}/SoldOut/en-US");
        Assert.Equal(HttpStatusCode.NoContent, noRowStatus);
        Assert.Equal(string.Empty, noRowRaw);
        await using var verify = host.CreateDbContext();
        Assert.Equal(0, await verify.VoiceTemplates.CountAsync(x => x.TemplateKind == "SoldOut" && x.Lang == "en-US"));
        Assert.Equal(3, await verify.OperationLogs.CountAsync(x => x.Action != "I18nSelfCheck" && x.Action != "RoutingSelfCheck"));
    }

    // ── B43 / B44 Preview ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task B43_preview_renders_validates_and_writes_nothing()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var before = await CountTablesAsync(host);

        for (var i = 0; i < 3; i++)
        {
            var (status, raw) = await PostJsonAsync(
                host,
                $"{MatrixPath}/Preview",
                new VoiceTemplatePreviewRequest
                {
                    TemplateKind = "Call",
                    Lang = "zh-CN",
                    Body = SampleDishBody,
                    Speak = false,
                });
            Assert.Equal(HttpStatusCode.OK, status);
            var preview = KdsApiTestHost.Parse<VoiceTemplatePreviewResponse>(raw);
            Assert.Equal(SampleDishRendered, preview.RenderedText);
            Assert.Equal(26, preview.CharCount);
            Assert.Equal(5.2m, preview.EstimatedSeconds);
            Assert.Empty(preview.Errors);
            Assert.Empty(preview.Warnings);
            Assert.Null(preview.Spoken);
            Assert.Null(preview.SpeakError);
        }

        // 样例覆盖：只换桌号与菜名
        var (sampleStatus, sampleRaw) = await PostJsonAsync(
            host,
            $"{MatrixPath}/Preview",
            new VoiceTemplatePreviewRequest
            {
                TemplateKind = "Call",
                Lang = "zh-CN",
                Body = "{TableNo}桌，{DishNames}已好",
                Sample = new VoiceSampleDto { TableNo = "B09", DishNames = ["鱼香肉丝", "米饭"] },
            });
        Assert.Equal(HttpStatusCode.OK, sampleStatus);
        var sampled = KdsApiTestHost.Parse<VoiceTemplatePreviewResponse>(sampleRaw);
        Assert.Equal("B09桌，鱼香肉丝、米饭已好", sampled.RenderedText);
        Assert.Equal(14, sampled.CharCount);

        // 校验失败：200（错误在 Errors[]），RenderedText=null，不渲染
        var (invalidStatus, invalidRaw) = await PostJsonAsync(
            host,
            $"{MatrixPath}/Preview",
            new VoiceTemplatePreviewRequest
            {
                TemplateKind = "Call",
                Lang = "zh-CN",
                Body = "{TableNumber}桌",
                Speak = false,
            });
        Assert.Equal(HttpStatusCode.OK, invalidStatus);
        var invalid = KdsApiTestHost.Parse<VoiceTemplatePreviewResponse>(invalidRaw);
        Assert.Null(invalid.RenderedText);
        Assert.Equal(0, invalid.CharCount);
        Assert.Equal(0m, invalid.EstimatedSeconds);
        var issue = Assert.Single(invalid.Errors);
        Assert.Equal("TemplateUnknownVariable", issue.Code);
        Assert.Equal(0, issue.Index);
        Assert.Equal("{TableNumber}".Length, issue.Length);
        Assert.Null(invalid.Spoken);
        Assert.Null(invalid.SpeakError);

        // Errors 非空 + Speak=true → 不试播：Spoken=null，SpeakError=TemplateInvalid
        var (invalidSpeakStatus, invalidSpeakRaw) = await PostJsonAsync(
            host,
            $"{MatrixPath}/Preview",
            new VoiceTemplatePreviewRequest
            {
                TemplateKind = "Call",
                Lang = "zh-CN",
                Body = "{TableNumber}桌",
                Speak = true,
            });
        Assert.Equal(HttpStatusCode.OK, invalidSpeakStatus);
        var invalidSpeak = KdsApiTestHost.Parse<VoiceTemplatePreviewResponse>(invalidSpeakRaw);
        Assert.Null(invalidSpeak.Spoken);
        Assert.Equal("TemplateInvalid", invalidSpeak.SpeakError);

        // 长文警告随 Preview 带回
        var (longStatus, longRaw) = await PostJsonAsync(
            host,
            $"{MatrixPath}/Preview",
            new VoiceTemplatePreviewRequest
            {
                TemplateKind = "Call",
                Lang = "zh-CN",
                Body = new string('好', 61),
            });
        Assert.Equal(HttpStatusCode.OK, longStatus);
        var longPreview = KdsApiTestHost.Parse<VoiceTemplatePreviewResponse>(longRaw);
        Assert.NotNull(longPreview.RenderedText);
        Assert.Equal(61, longPreview.CharCount);
        var longWarning = Assert.Single(longPreview.Warnings);
        Assert.Equal("TemplateLong", longWarning.Code);

        // 场景 / 语言非法 → 400（路由级错误，不走 Errors[]）
        var (badKindStatus, badKindRaw) = await PostJsonAsync(
            host,
            $"{MatrixPath}/Preview",
            new VoiceTemplatePreviewRequest { TemplateKind = "Bogus", Lang = "zh-CN", Body = "x" });
        Assert.Equal(HttpStatusCode.BadRequest, badKindStatus);
        Assert.Equal("InvalidTemplateKind", KdsApiTestHost.Parse<ApiError>(badKindRaw).Reason);

        var after = await CountTablesAsync(host);
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task B44_preview_speak_in_quiet_hours_still_speaks_and_never_writes_call_log()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        // 把静音时段设成覆盖当前时刻（-10min ~ +10min；跨夜由 QuietHours 支持），TtsProvider=Console（默认）
        var now = DateTimeOffset.Now;
        var quietStart = now.AddMinutes(-10).ToString("HH:mm");
        var quietEnd = now.AddMinutes(10).ToString("HH:mm");
        await UpdateStoreAsync(host, store =>
        {
            store.CallQuietHours = quietStart + "-" + quietEnd;
            store.TtsProvider = "Console";
        });
        Assert.True(QuietHours.IsQuietAt(quietStart + "-" + quietEnd, now));

        var beforeCallLogs = await CountTableAsync<CallLog>(host);
        var beforeAudit = await CountTableAsync<OperationLog>(host);

        var (status, raw) = await PostJsonAsync(
            host,
            $"{MatrixPath}/Preview",
            new VoiceTemplatePreviewRequest
            {
                TemplateKind = "Call",
                Lang = "zh-CN",
                Body = "试播测试文案",
                Speak = true,
            });
        Assert.Equal(HttpStatusCode.OK, status);
        var preview = KdsApiTestHost.Parse<VoiceTemplatePreviewResponse>(raw);
        Assert.Equal("试播测试文案", preview.RenderedText);
        Assert.True(preview.Spoken); // 静音时段也照常试播出声（Console 返回 true）
        Assert.Null(preview.SpeakError);

        Assert.Equal(beforeCallLogs, await CountTableAsync<CallLog>(host)); // 不写 CallLog
        Assert.Equal(beforeAudit, await CountTableAsync<OperationLog>(host)); // 不写 OperationLog

        // 未注册的提供者 → Spoken=false，SpeakError=TtsProviderNotImplemented:{name}
        await UpdateStoreAsync(host, store => store.TtsProvider = "Http");
        var (httpStatus, httpRaw) = await PostJsonAsync(
            host,
            $"{MatrixPath}/Preview",
            new VoiceTemplatePreviewRequest
            {
                TemplateKind = "Call",
                Lang = "zh-CN",
                Body = "试播测试文案",
                Speak = true,
            });
        Assert.Equal(HttpStatusCode.OK, httpStatus);
        var unavailable = KdsApiTestHost.Parse<VoiceTemplatePreviewResponse>(httpRaw);
        Assert.False(unavailable.Spoken);
        Assert.Equal("TtsProviderNotImplemented:Http", unavailable.SpeakError);
        Assert.Equal(beforeCallLogs, await CountTableAsync<CallLog>(host));
    }

    // ── 审计历史（§6.7）──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task History_reads_operation_log_newest_first_respects_limit_prefix_and_180_day_window()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var now = TruncateToSeconds(DateTimeOffset.Now);

        string storeId;
        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.AsNoTracking().FirstAsync();
            storeId = store.StoreId;

            // 三行本模板流水（时间递增）+ 一行别的模板 + 一行 181 天前（窗外）
            db.OperationLogs.AddRange(
                AuditRow(storeId, "VoiceTemplate:Call/zh-CN\n" + Payload("Save", "Call", "zh-CN", ("旧正文", true, 1), ("新正文", true, 2)), "owner1", now.AddSeconds(-30)),
                AuditRow(storeId, "VoiceTemplate:Call/zh-CN\n" + Payload("Reset", "Call", "zh-CN", ("新正文", true, 2), ("新正文", false, 3)), "owner2", now.AddSeconds(-20)),
                AuditRow(storeId, "VoiceTemplate:Call/zh-CN\n" + Payload("Rollback", "Call", "zh-CN", ("新正文", false, 3), ("旧正文", true, 4)), "owner3", now.AddSeconds(-10)),
                AuditRow(storeId, "VoiceTemplate:AllDone/zh-CN\n" + Payload("Save", "AllDone", "zh-CN", ("a", true, 1), ("b", true, 2)), "other", now.AddSeconds(-5)),
                AuditRow(storeId, "VoiceTemplate:Call/zh-CN\n" + Payload("Save", "Call", "zh-CN", ("很旧", true, 1), ("更旧", true, 2)), "ancient", now.AddDays(-181)));
            await db.SaveChangesAsync();
        }

        var history = await host.GetAsync<VoiceTemplateHistoryResponse>($"{MatrixPath}/Call/zh-CN/History?limit=20");
        Assert.Equal(3, history.Items.Count);
        Assert.Equal(new[] { 4, 3, 2 }, history.Items.Select(i => i.Version).ToArray());
        Assert.Equal(new[] { "Rollback", "Reset", "Save" }, history.Items.Select(i => i.ChangeType).ToArray());
        Assert.Equal(new[] { "owner3", "owner2", "owner1" }, history.Items.Select(i => i.OperatorName).ToArray());

        var newest = history.Items[0];
        Assert.Equal("新正文", newest.Before!.Body);
        Assert.False(newest.Before.IsEnabled);
        Assert.Equal(3, newest.Before.Version);
        Assert.Equal("旧正文", newest.After!.Body);
        Assert.True(newest.After.IsEnabled);
        Assert.Equal(4, newest.After.Version);
        Assert.Equal(now.AddSeconds(-10), newest.OccurredAt);

        // limit 夹紧：1 → 只回最新 1 条；负数/0 → 夹到 1；超大 → 夹到 50（此处只有 3 条）
        var limited = await host.GetAsync<VoiceTemplateHistoryResponse>($"{MatrixPath}/Call/zh-CN/History?limit=1");
        Assert.Single(limited.Items);
        Assert.Equal(4, limited.Items[0].Version);

        var clampedLow = await host.GetAsync<VoiceTemplateHistoryResponse>($"{MatrixPath}/Call/zh-CN/History?limit=0");
        Assert.Single(clampedLow.Items);

        var clampedHigh = await host.GetAsync<VoiceTemplateHistoryResponse>($"{MatrixPath}/Call/zh-CN/History?limit=999");
        Assert.Equal(3, clampedHigh.Items.Count);

        // 非法 kind / lang → 400
        var (badStatus, badRaw) = await GetRawAsync(host, $"{MatrixPath}/Bogus/zh-CN/History");
        Assert.Equal(HttpStatusCode.BadRequest, badStatus);
        Assert.Equal("InvalidTemplateKind", KdsApiTestHost.Parse<ApiError>(badRaw).Reason);
    }

    // ── 叫号记录（§6.11）──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task CallLogs_lists_business_date_rows_with_table_filter_paging_and_validation()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var now = DateTimeOffset.Now;

        string storeId;
        int startHour;
        DateOnly businessDate;
        Guid terminalId = Guid.NewGuid();
        Guid orderId = Guid.NewGuid();
        Guid table1 = Guid.NewGuid();
        Guid table2 = Guid.NewGuid();
        var rowA = Guid.NewGuid();
        var rowB = Guid.NewGuid();
        var rowC = Guid.NewGuid();
        var yesterdayRow = Guid.NewGuid();

        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.AsNoTracking().FirstAsync();
            storeId = store.StoreId;
            startHour = store.BusinessDayStartHour;
            businessDate = BusinessDateOf(now, startHour);

            db.CallLogs.AddRange(
                new CallLog
                {
                    Uid = rowA,
                    StoreId = storeId,
                    OrderId = orderId,
                    TableId = table1,
                    TableCodeSnapshot = "A05",
                    TerminalId = terminalId,
                    OperatorName = "张三",
                    TriggerSource = "Manual",
                    RenderedText = "A05桌，宫保鸡丁、米饭已好，请取餐",
                    TemplateKind = "Call",
                    Lang = "zh-CN",
                    TtsProvider = "LocalSapi",
                    SpeakResult = "Success",
                    SkipReason = null,
                    ErrorMessage = null,
                    BusinessDate = businessDate,
                    CreatedAt = TruncateToSeconds(now.AddSeconds(-120)),
                },
                new CallLog
                {
                    Uid = rowB,
                    StoreId = storeId,
                    OrderId = orderId,
                    TableId = table2,
                    TableCodeSnapshot = "A06",
                    TerminalId = terminalId,
                    OperatorName = "李四",
                    TriggerSource = "AutoAllExpo",
                    RenderedText = "A06桌，菜品已全部上齐",
                    TemplateKind = "AllDone",
                    Lang = "zh-CN",
                    TtsProvider = "Console",
                    SpeakResult = "Skipped",
                    SkipReason = "NoTts",
                    ErrorMessage = null,
                    BusinessDate = businessDate,
                    CreatedAt = TruncateToSeconds(now.AddSeconds(-60)),
                },
                new CallLog
                {
                    Uid = rowC,
                    StoreId = storeId,
                    OrderId = orderId,
                    TableId = table1,
                    TableCodeSnapshot = "A05",
                    TerminalId = terminalId,
                    OperatorName = "张三",
                    TriggerSource = "Manual",
                    RenderedText = "A05桌，菜品已好",
                    TemplateKind = "Call",
                    Lang = "zh-CN",
                    TtsProvider = null,
                    SpeakResult = "Skipped",
                    SkipReason = "QuietHours",
                    ErrorMessage = null,
                    BusinessDate = businessDate,
                    CreatedAt = TruncateToSeconds(now.AddSeconds(-5)),
                },
                new CallLog
                {
                    Uid = yesterdayRow,
                    StoreId = storeId,
                    OrderId = orderId,
                    TableId = table1,
                    TableCodeSnapshot = "A05",
                    TerminalId = terminalId,
                    OperatorName = "张三",
                    TriggerSource = "Manual",
                    RenderedText = "昨日叫号",
                    TemplateKind = "Call",
                    Lang = "zh-CN",
                    TtsProvider = "LocalSapi",
                    SpeakResult = "Failed",
                    SkipReason = null,
                    ErrorMessage = "TtsVoiceUnavailable:zh-CN",
                    BusinessDate = businessDate.AddDays(-1),
                    CreatedAt = TruncateToSeconds(now.AddDays(-1)),
                });
            await db.SaveChangesAsync();
        }

        // 缺省 businessDate = 当前营业日；按 CreatedAt DESC
        var page = await host.GetAsync<CallLogListResponse>("/api/Admin/CallLogs");
        Assert.Equal(3, page.Total);
        Assert.Equal(1, page.Page);
        Assert.Equal(50, page.PageSize);
        Assert.Equal(new[] { rowC, rowB, rowA }, page.Items.Select(i => i.Uid).ToArray());

        var newest = page.Items[0];
        Assert.Equal("QuietHours", newest.SkipReason);
        Assert.Equal("Skipped", newest.SpeakResult);
        Assert.Equal(businessDate, newest.BusinessDate);
        Assert.Equal(table1, newest.TableId);
        Assert.Equal(orderId, newest.OrderId);
        Assert.Equal(terminalId, newest.TerminalId);
        Assert.Equal("A05", newest.TableCodeSnapshot);
        Assert.Equal("张三", newest.OperatorName);
        Assert.Equal("Manual", newest.TriggerSource);
        Assert.Equal("Call", newest.TemplateKind);
        Assert.Equal("zh-CN", newest.Lang);
        Assert.Equal("A05桌，菜品已好", newest.RenderedText);
        Assert.Null(newest.TtsProvider);
        Assert.Null(newest.ErrorMessage);

        var second = page.Items[1];
        Assert.Equal("AutoAllExpo", second.TriggerSource);
        Assert.Equal("AllDone", second.TemplateKind);
        Assert.Equal("Console", second.TtsProvider);
        Assert.Equal("NoTts", second.SkipReason);
        Assert.Equal("A06", second.TableCodeSnapshot);
        Assert.Equal("李四", second.OperatorName);

        // tableId 过滤
        var byTable = await host.GetAsync<CallLogListResponse>($"/api/Admin/CallLogs?tableId={table1}");
        Assert.Equal(2, byTable.Total);
        Assert.All(byTable.Items, item => Assert.Equal(table1, item.TableId));
        Assert.Equal(new[] { rowC, rowA }, byTable.Items.Select(i => i.Uid).ToArray());

        // 分页
        var paged = await host.GetAsync<CallLogListResponse>("/api/Admin/CallLogs?page=2&pageSize=1");
        Assert.Equal(3, paged.Total);
        Assert.Equal(2, paged.Page);
        Assert.Equal(1, paged.PageSize);
        var pagedItem = Assert.Single(paged.Items);
        Assert.Equal(rowB, pagedItem.Uid);

        // 显式 businessDate（带过滤）与其它营业日
        var explicitDate = await host.GetAsync<CallLogListResponse>(
            $"/api/Admin/CallLogs?businessDate={businessDate:yyyy-MM-dd}&tableId={table2}");
        Assert.Equal(1, explicitDate.Total);
        Assert.Equal(rowB, explicitDate.Items[0].Uid);

        var otherDate = await host.GetAsync<CallLogListResponse>("/api/Admin/CallLogs?businessDate=2000-01-01");
        Assert.Equal(0, otherDate.Total);
        Assert.Empty(otherDate.Items);

        // pageSize 夹紧 1~200
        var clampedHigh = await host.GetAsync<CallLogListResponse>("/api/Admin/CallLogs?pageSize=9999");
        Assert.Equal(200, clampedHigh.PageSize);
        var clampedLow = await host.GetAsync<CallLogListResponse>("/api/Admin/CallLogs?pageSize=-5");
        Assert.Equal(1, clampedLow.PageSize);

        // 非法参数 → 400（闭集 VALIDATION_FAILED + Reason）
        var (badDateStatus, badDateRaw) = await GetRawAsync(host, "/api/Admin/CallLogs?businessDate=2026-12-99");
        Assert.Equal(HttpStatusCode.BadRequest, badDateStatus);
        var badDate = KdsApiTestHost.Parse<ApiError>(badDateRaw);
        Assert.Equal("VALIDATION_FAILED", badDate.ErrorCode);
        Assert.Equal("InvalidBusinessDate", badDate.Reason);

        var (badTableStatus, badTableRaw) = await GetRawAsync(host, "/api/Admin/CallLogs?tableId=not-a-guid");
        Assert.Equal(HttpStatusCode.BadRequest, badTableStatus);
        Assert.Equal("InvalidTableId", KdsApiTestHost.Parse<ApiError>(badTableRaw).Reason);
    }

    // ── 自检（§3.3 并入统一健康检查）─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SelfCheck_endpoints_return_voice_result_and_unified_health_category()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var voice = await host.GetAsync<VoiceSelfCheckResult>("/api/Admin/Voice/SelfCheck");
        Assert.Equal("Console", voice.ActiveProvider);
        Assert.Equal("None", voice.EffectiveProvider);
        Assert.Equal(3, voice.LangCoverage.Count);
        Assert.Equal(new[] { "zh-CN", "en-US", "zh-TW" }, voice.LangCoverage.Select(c => c.Lang).ToArray());
        Assert.True(voice.QuietHoursValid);
        Assert.Equal(30, voice.CooldownSeconds);
        Assert.DoesNotContain(voice.Items, item => item.Severity == "Error");

        var unified = await host.GetAsync<HealthSelfCheckResponse>("/api/Admin/Health/SelfCheck");

        // 路由自检-卡4+卡7（设计 §8.3 / §8.1）：类别清单 = HealthSelfCheckAggregator.CategoryOrder 全等（固定 8 类顺序）
        Assert.Equal(HealthSelfCheckAggregator.CategoryOrder, unified.Categories.Select(item => item.Category).ToArray());
        Assert.Contains(unified.Categories, item => item.Category == "Archive");
        Assert.Contains(unified.Categories, item => item.Category == "Logs");
        Assert.Contains(unified.Categories, item => item.Category == "Database");
        Assert.Contains(unified.Categories, item => item.Category == "CrossDay");
        var category = unified.Categories.Single(item => item.Category == "Voice");
        Assert.Equal("Voice", category.Category);
        Assert.Equal(0, category.Errors);
        Assert.Equal(voice.Items.Count(item => item.Severity == "Warn"), category.Warnings);
        Assert.Equal(voice.Items.Count, category.Items.Count);
        Assert.All(category.Items, item => Assert.Equal("Voice", item.Category));
        Assert.True(unified.CheckedAt > DateTimeOffset.MinValue);

        // 已装语音覆盖与条目一致（机器差异容忍：缺哪个语言才要求对应 Warn 条目）
        foreach (var coverage in voice.LangCoverage.Where(c => !c.Available))
        {
            Assert.Contains(
                category.Items,
                item => item.Code == "TtsVoiceUnavailable:" + coverage.Lang && item.Level == "Warn" && !string.IsNullOrWhiteSpace(item.Detail));
        }

        // CallCooldownSeconds=0 → Warn: CallCooldownZero（跨机器确定）
        await UpdateStoreAsync(host, store => store.CallCooldownSeconds = 0);
        var withWarn = await host.GetAsync<HealthSelfCheckResponse>("/api/Admin/Health/SelfCheck");
        var warnCategory = withWarn.Categories.Single(item => item.Category == "Voice");
        Assert.Contains(
            warnCategory.Items,
            item => item.Code == "CallCooldownZero" && item.Level == "Warn" && !string.IsNullOrWhiteSpace(item.Detail));
        Assert.Equal(warnCategory.Items.Count(item => item.Level == "Warn"), warnCategory.Warnings);
        Assert.Equal(warnCategory.Items.Count(item => item.Level == "Error"), warnCategory.Errors);

        // 配置非法静音时段 → 自检 Error 计入统一出口
        await UpdateStoreAsync(host, store => store.CallQuietHours = "25:00-26:00");
        var healthWithError = await host.GetAsync<HealthSelfCheckResponse>("/api/Admin/Health/SelfCheck");
        var categoryWithError = healthWithError.Categories.Single(item => item.Category == "Voice");
        Assert.Equal(1, categoryWithError.Errors);
        Assert.Contains(categoryWithError.Items, item => item.Code == "VoiceQuietHoursInvalid" && item.Level == "Error");
    }

    // ── 端点门禁（§6.1）──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Voice_admin_endpoints_require_session_and_config_edit_permission()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await host.SeedAccountAsync("viewer-tts", "Passw0rd!2026", accountType: "Admin", role: "Viewer");

        // 无会话：读端点 401 AUTH_REQUIRED
        using var anonymous = host.CreateAnonymousClient();
        using (var matrix = await anonymous.GetAsync(MatrixPath))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, matrix.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await matrix.Content.ReadAsStringAsync());
            Assert.Equal("AUTH_REQUIRED", error.ErrorCode);
        }

        using (var history = await anonymous.GetAsync($"{MatrixPath}/Call/zh-CN/History"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, history.StatusCode);
        }

        using (var callLogs = await anonymous.GetAsync("/api/Admin/CallLogs"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, callLogs.StatusCode);
        }

        using (var selfCheck = await anonymous.GetAsync("/api/Admin/Voice/SelfCheck"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, selfCheck.StatusCode);
        }

        using (var health = await anonymous.GetAsync("/api/Admin/Health/SelfCheck"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, health.StatusCode);
        }

        // Viewer：GET 可用（RequireAdminSession），写端点 403 MissingPermission:CONFIG_EDIT
        using var viewer = host.CreateAnonymousClient();
        viewer.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        using (var login = await viewer.PostAsync(
                   "/api/Auth/Login",
                   JsonContent.Create(new AuthLoginRequest("viewer-tts", "Passw0rd!2026"))))
        {
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        }

        using (var matrix = await viewer.GetAsync(MatrixPath))
        {
            Assert.Equal(HttpStatusCode.OK, matrix.StatusCode);
        }

        using (var put = await viewer.PutAsync(
                   $"{MatrixPath}/Call/zh-CN",
                   JsonContent.Create(new VoiceTemplateSaveRequest { Body = "只读" })))
        {
            Assert.Equal(HttpStatusCode.Forbidden, put.StatusCode);
            Assert.Equal("MissingPermission:CONFIG_EDIT", KdsApiTestHost.Parse<ApiError>(await put.Content.ReadAsStringAsync()).Reason);
        }

        using (var delete = await viewer.DeleteAsync($"{MatrixPath}/Call/zh-CN"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, delete.StatusCode);
        }

        using (var preview = await viewer.PostAsync(
                   $"{MatrixPath}/Preview",
                   JsonContent.Create(new VoiceTemplatePreviewRequest { TemplateKind = "Call", Lang = "zh-CN", Body = "x" })))
        {
            Assert.Equal(HttpStatusCode.Forbidden, preview.StatusCode);
        }

        using (var rollback = await viewer.PostAsync(
                   $"{MatrixPath}/Call/zh-CN/Rollback",
                   JsonContent.Create(new VoiceTemplateRollbackRequest())))
        {
            Assert.Equal(HttpStatusCode.Forbidden, rollback.StatusCode);
        }

        // Owner 会话但缺 CSRF 头 → 403 FORBIDDEN MissingCsrfHeader
        await host.SeedAccountAsync("owner-nocsrf-tts", "Passw0rd!2026", accountType: "Admin", role: "Owner");
        using var ownerNoCsrf = host.CreateAnonymousClient();
        using (var loginRequest = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/Login")
               {
                   Content = JsonContent.Create(new AuthLoginRequest("owner-nocsrf-tts", "Passw0rd!2026")),
               })
        {
            loginRequest.Headers.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
            using var loginResponse = await ownerNoCsrf.SendAsync(loginRequest);
            Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);
        }

        using (var put = await ownerNoCsrf.PutAsync(
                   $"{MatrixPath}/Call/zh-CN",
                   JsonContent.Create(new VoiceTemplateSaveRequest { Body = "无 CSRF" })))
        {
            Assert.Equal(HttpStatusCode.Forbidden, put.StatusCode);
            Assert.Equal("MissingCsrfHeader", KdsApiTestHost.Parse<ApiError>(await put.Content.ReadAsStringAsync()).Reason);
        }

        await using var verify = host.CreateDbContext();
        Assert.Equal(0, await verify.OperationLogs.CountAsync(x => x.Action != "I18nSelfCheck" && x.Action != "RoutingSelfCheck"));
    }

    // ── 工具 ─────────────────────────────────────────────────────────────────────────────────────────

    private static async Task<(HttpStatusCode Status, string Body)> PutJsonAsync<TBody>(KdsApiTestHost host, string path, TBody body)
    {
        using var content = JsonContent.Create(body, options: ApiJson.Options);
        using var response = await host.Client.PutAsync(path, content).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    private static async Task<(HttpStatusCode Status, string Body)> PostJsonAsync<TBody>(KdsApiTestHost host, string path, TBody body)
    {
        using var content = JsonContent.Create(body, options: ApiJson.Options);
        using var response = await host.Client.PostAsync(path, content).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    private static async Task<(HttpStatusCode Status, string Body)> DeleteAsync(KdsApiTestHost host, string path)
    {
        using var response = await host.Client.DeleteAsync(path).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    private static async Task<(HttpStatusCode Status, string Body)> GetRawAsync(KdsApiTestHost host, string path)
    {
        using var response = await host.Client.GetAsync(path).ConfigureAwait(false);
        return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    private static async Task UpdateStoreAsync(KdsApiTestHost host, Action<StoreConfig> mutate)
    {
        await using var db = host.CreateDbContext();
        var store = await db.StoreConfigs.FirstAsync().ConfigureAwait(false);
        mutate(store);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private static async Task<List<OperationLog>> LoadAuditsAsync(KdsApiTestHost host, string kind, string lang)
    {
        var prefix = $"VoiceTemplate:{kind}/{lang}";
        await using var db = host.CreateDbContext();
        var rows = await db.OperationLogs
            .AsNoTracking()
            .Where(x => x.Action == "ConfigChange" && x.Remark != null && x.Remark.StartsWith(prefix))
            .ToListAsync()
            .ConfigureAwait(false);
        return rows.OrderBy(x => x.CreatedAt).ThenBy(x => x.Uid).ToList();
    }

    private static async Task<int> CountTableAsync<TEntity>(KdsApiTestHost host)
        where TEntity : class
    {
        await using var db = host.CreateDbContext();
        return await db.Set<TEntity>().CountAsync().ConfigureAwait(false);
    }

    private static async Task<(int CallLogs, int Templates, int Audits)> CountTablesAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        return (
            await db.CallLogs.CountAsync().ConfigureAwait(false),
            await db.VoiceTemplates.CountAsync().ConfigureAwait(false),
            await db.OperationLogs.CountAsync().ConfigureAwait(false));
    }

    private static OperationLog AuditRow(string storeId, string remark, string operatorName, DateTimeOffset at) => new()
    {
        Uid = Guid.NewGuid(),
        StoreId = storeId,
        TerminalId = null,
        OperatorName = operatorName,
        Action = "ConfigChange",
        IsUndoable = false,
        BeforeState = null,
        AfterState = "{\"Kind\":\"Call\"}",
        Result = "Success",
        Remark = remark,
        BusinessDate = DateOnly.FromDateTime(at.LocalDateTime),
        OccurredAt = at,
        CreatedAt = at,
    };

    private static string Payload(string changeType, string kind, string lang, (string Body, bool IsEnabled, int Version) before, (string Body, bool IsEnabled, int Version) after)
        => JsonSerializer.Serialize(new
        {
            ChangeType = changeType,
            Kind = kind,
            Lang = lang,
            Before = new { Body = before.Body, IsEnabled = before.IsEnabled, Version = before.Version },
            After = new { Body = after.Body, IsEnabled = after.IsEnabled, Version = after.Version },
        });

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var offset = value.Offset;
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(offset);
    }

    private static DateOnly BusinessDateOf(DateTimeOffset at, int startHour)
    {
        var local = at.LocalDateTime;
        var date = DateOnly.FromDateTime(local);
        return local.Hour < startHour ? date.AddDays(-1) : date;
    }
}
