namespace Kds.Api.Services;

using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Unicode;
using Dapper;
using Kds.Api.Contracts;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports.Voice;
using Kds.Core.Voice;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Voice;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// 语音模板管理端服务（设计 <c>docs/Design/voice-call.md</c> §6）：矩阵查询 / 保存 / 恢复内置默认 / 试播 /
/// 回滚 / 审计历史 / 叫号记录查询。
/// </summary>
/// <remarks>
/// <para>
/// <b>回滚源 = <c>VoiceTemplate.PreviousBody</c> / <c>PreviousIsEnabled</c></b>（不读审计）；<c>OperationLog</c>
/// 只是审计流水（<c>Action="ConfigChange"</c>、<c>Remark</c> 完整前后 JSON、<c>BeforeState/AfterState</c> ≤200 字摘要）。
/// </para>
/// <para>
/// 保存即生效：写入成功后同请求内 <see cref="VoiceTemplateCache.Invalidate"/>（<b>不递增 <c>ConfigVersion</c>、不推
/// <c>ConfigChanged</c></b>）。内容无变化的 PUT 幂等（<c>Version</c> 不 +1、不写审计、不动 <c>Previous*</c>）。
/// </para>
/// <para>
/// 读路径口径：模板矩阵读 <c>VoiceTemplate</c> 行（管理端低频）+ 经 <see cref="VoiceTemplateCache.ResolveAsync"/>
/// 取生效正文（五级回退链唯一真值）；历史与叫号记录走 Dapper（SQLite 不支持 <c>DateTimeOffset</c> 的 ORDER BY，
/// 分页子句按 provider 二选一，与 <see cref="AuthService"/> / <see cref="CompletedQueryService"/> 同口径）。
/// </para>
/// </remarks>
public sealed class VoiceTemplateAdminService(
    KdsDbContext db,
    VoiceTemplateCache templates,
    TtsProviderRegistry registry,
    VoiceOptions voiceOptions,
    ILogger<VoiceTemplateAdminService> logger)
{
    /// <summary>模板来源：<c>Custom</c>（有启用行，L1 命中）。</summary>
    public const string SourceCustom = "Custom";

    /// <summary>模板来源：<c>Disabled</c>（有行但 <c>IsEnabled=false</c>，走回退）。</summary>
    public const string SourceDisabled = "Disabled";

    /// <summary>模板来源：<c>Builtin</c>（无行，L3/L4 命中）。</summary>
    public const string SourceBuiltin = "Builtin";

    /// <summary>审计 <c>Action</c> 值（复用既有闭集 <c>ConfigChange</c>，不新增 Action 值）。</summary>
    public const string ActionConfigChange = "ConfigChange";

    /// <summary>审计 <c>ChangeType</c>：保存（PUT）。</summary>
    public const string ChangeTypeSave = "Save";

    /// <summary>审计 <c>ChangeType</c>：恢复内置默认（DELETE）。</summary>
    public const string ChangeTypeReset = "Reset";

    /// <summary>审计 <c>ChangeType</c>：回滚（Rollback）。</summary>
    public const string ChangeTypeRollback = "Rollback";

    /// <summary>审计 <c>Result</c> 值（成功）。</summary>
    public const string ResultSuccess = "Success";

    /// <summary><c>Reason</c>：场景不在 5 值闭集。</summary>
    public const string ReasonInvalidTemplateKind = "InvalidTemplateKind";

    /// <summary><c>Reason</c>：语言不在三语闭集或不合 BCP-47。</summary>
    public const string ReasonInvalidLang = "InvalidLang";

    /// <summary><c>Reason</c>：请求缺 <c>Body</c>（null）。</summary>
    public const string ReasonMissingBody = "MissingBody";

    /// <summary><c>Reason</c>：乐观锁冲突（<c>VERSION_CONFLICT</c>）。</summary>
    public const string ReasonVersionConflict = "VoiceTemplateVersion";

    /// <summary><c>Reason</c>：无可回滚的上一版（<c>VOICE_TEMPLATE_NO_PREVIOUS</c>）。</summary>
    public const string ReasonNoPreviousBody = "NoPreviousBody";

    /// <summary><c>Reason</c>：<c>businessDate</c> 参数不是 <c>yyyy-MM-dd</c>。</summary>
    public const string ReasonInvalidBusinessDate = "InvalidBusinessDate";

    /// <summary><c>Reason</c>：<c>tableId</c> 参数不是 GUID。</summary>
    public const string ReasonInvalidTableId = "InvalidTableId";

    /// <summary>审计历史默认条数（设计 §6.7 <c>limit=20</c>）。</summary>
    public const int HistoryDefaultLimit = 20;

    /// <summary>审计历史最大条数（<c>limit</c> 夹紧 1~50）。</summary>
    public const int HistoryMaxLimit = 50;

    /// <summary>审计历史时间窗（天）。</summary>
    public const int HistoryWindowDays = 180;

    /// <summary>叫号记录默认页大小。</summary>
    public const int CallLogDefaultPageSize = 50;

    /// <summary>叫号记录最大页大小（夹紧 1~200）。</summary>
    public const int CallLogMaxPageSize = 200;

    /// <summary>试播同步播报超时上限（秒，设计 §6.5：<c>min(SpeakTimeoutSeconds, 5s)</c>）。</summary>
    public const int PreviewSpeakTimeoutCapSeconds = 5;

    /// <summary><c>BeforeState</c> / <c>AfterState</c> 列宽上限（字符）。</summary>
    public const int StateSummaryMaxLength = 200;

    /// <summary>门店无 <c>StoreConfig</c> 行时的营业日切分小时（与既有写路径默认同口径）。</summary>
    public const int DefaultBusinessDayStartHour = 6;

    private const string SpeakErrorTemplateInvalid = "TemplateInvalid";

    private static readonly Regex LangBcp47 = new(@"^[a-z]{2}-[A-Z]{2}\z", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary>
    /// 审计 <c>Remark</c> JSON 口径：PascalCase 属性名（记录位置属性名原样）+ 中文原样 UTF-8（不转 <c>\uXXXX</c>），
    /// 与人读审计/排查对齐（<c>Remark</c> 在两引擎都是 <c>TEXT</c> / <c>nvarchar(max)</c>，不截断）。
    /// </summary>
    private static readonly JsonSerializerOptions AuditJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };

    // ── 矩阵（§6.2）──────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>GET /api/Admin/VoiceTemplates</c>：5 场景 × 3 语言矩阵 + 内置默认 + 变量表 + 样例（设计 §6.2）。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<VoiceTemplateListResponse>> GetMatrixAsync(CancellationToken cancellationToken = default)
    {
        var store = await LoadStoreAsync(cancellationToken).ConfigureAwait(false);
        var storeId = store?.StoreId ?? string.Empty;
        var defaultLang = string.IsNullOrWhiteSpace(store?.DefaultLang) ? VoiceVariables.LangZhCn : store!.DefaultLang;

        var rows = await db.VoiceTemplates
            .AsNoTracking()
            .Where(x => x.StoreId == storeId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var items = new List<VoiceTemplateItemDto>(VoiceVariables.Scenes.Count * VoiceVariables.Langs.Count);
        foreach (var kind in VoiceVariables.Scenes)
        {
            foreach (var lang in VoiceVariables.Langs)
            {
                var row = FindRow(rows, kind, lang);
                var resolved = await templates.ResolveAsync(kind, lang, cancellationToken).ConfigureAwait(false);
                var effectiveBody = resolved?.Body ?? string.Empty;
                var builtin = VoiceTemplateDefaults.ResolveBuiltin(kind, lang);
                var validation = VoiceTemplateValidator.Validate(kind, lang, effectiveBody);
                var rendered = VoiceTemplateRenderer.Render(effectiveBody, VoiceTemplateSample.ForLang(lang)).Text;
                var metrics = VoiceTemplateMetrics.Measure(rendered);
                var hasPrevious = row is not null && row.PreviousBody is not null;

                items.Add(new VoiceTemplateItemDto(
                    kind,
                    lang,
                    row is null ? SourceBuiltin : row.IsEnabled ? SourceCustom : SourceDisabled,
                    effectiveBody,
                    IsEnabled: row is null || row.IsEnabled,
                    Version: row?.Version ?? 0,
                    Variables: VoiceTemplateParser.DistinctTokens(effectiveBody),
                    UpdatedAt: row?.UpdatedAt,
                    UpdatedBy: row?.UpdatedBy,
                    CharCount: metrics.CharCount,
                    EstimatedSeconds: metrics.EstimatedSeconds,
                    Warnings: ToIssueDtos(validation.Warnings),
                    BuiltInBody: builtin?.Body,
                    BuiltInLang: builtin?.Lang,
                    HasPrevious: hasPrevious,
                    PreviousVersion: hasPrevious ? row!.Version - 1 : null,
                    PreviousBody: row?.PreviousBody));
            }
        }

        var zhSample = VoiceTemplateSample.ZhCn;
        var variables = VoiceVariables.All
            .Select(name => new VoiceTemplateVariableDto(
                VoiceVariables.Token(name),
                VoiceVariables.AllowedScenes(name),
                SampleVariableValue(name, zhSample)))
            .ToArray();

        var samples = new Dictionary<string, VoiceSampleDto>(StringComparer.Ordinal)
        {
            [VoiceVariables.LangZhCn] = ToSampleDto(VoiceTemplateSample.ZhCn),
            [VoiceVariables.LangEnUs] = ToSampleDto(VoiceTemplateSample.EnUs),
            [VoiceVariables.LangZhTw] = ToSampleDto(VoiceTemplateSample.ZhTw),
        };

        return ApiOutcome<VoiceTemplateListResponse>.Ok(new VoiceTemplateListResponse(
            VoiceVariables.Scenes,
            VoiceVariables.Langs,
            defaultLang,
            variables,
            samples,
            items));
    }

    // ── 保存（§6.3）──────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>PUT /api/Admin/VoiceTemplates/{kind}/{lang}</c>：校验 → 乐观锁 → 幂等判定 → 落库 + 审计（同事务）→
    /// 缓存失效（保存即生效）。
    /// </summary>
    /// <param name="kind">场景（5 值之一）。</param>
    /// <param name="lang">语言（V1 三语之一）。</param>
    /// <param name="request">正文 / 是否启用 / 期望版本。</param>
    /// <param name="operatorName">操作人（登录账号 <c>UserAccount.UserName</c>，会话取）。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<VoiceTemplateResponse>> SaveAsync(
        string kind,
        string lang,
        VoiceTemplateSaveRequest request,
        string operatorName,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (ValidateRoute(kind, lang) is { } routeError)
        {
            return ApiOutcome<VoiceTemplateResponse>.Fail(routeError);
        }

        if (request.Body is null)
        {
            return ApiOutcome<VoiceTemplateResponse>.Fail(ApiError.From(ErrorCode.ValidationFailed, ReasonMissingBody));
        }

        var body = request.Body;
        var isEnabled = request.IsEnabled ?? true;
        var validation = VoiceTemplateValidator.Validate(kind, lang, body);
        if (!validation.IsValid)
        {
            return ApiOutcome<VoiceTemplateResponse>.Fail(ValidationError(validation));
        }

        var store = await LoadStoreAsync(cancellationToken).ConfigureAwait(false);
        var storeId = store?.StoreId ?? string.Empty;
        var nowSec = TruncateToSeconds(now);
        var row = await FindRowAsync(storeId, kind, lang, cancellationToken).ConfigureAwait(false);

        if (row is null)
        {
            // 首次新建：无行 → Version=1、Previous*=null（ExpectedVersion 只容忍 0/缺省/1，与设计 §6.3 表一致；其它值按乐观锁冲突）
            if (request.ExpectedVersion is int expectedOnCreate && expectedOnCreate > 1)
            {
                return ApiOutcome<VoiceTemplateResponse>.Fail(ApiError.From(ErrorCode.VersionConflict, ReasonVersionConflict));
            }

            row = new VoiceTemplate
            {
                Uid = Guid.NewGuid(),
                StoreId = storeId,
                TemplateKind = kind,
                Lang = lang,
                Body = body,
                Variables = VoiceTemplateParser.JoinDistinctTokens(body),
                Version = 1,
                IsEnabled = isEnabled,
                CreatedAt = nowSec,
                UpdatedAt = nowSec,
                UpdatedBy = operatorName,
                PreviousBody = null,
                PreviousIsEnabled = null,
            };
            db.VoiceTemplates.Add(row);
            db.OperationLogs.Add(BuildAudit(
                storeId,
                operatorName,
                kind,
                lang,
                ChangeTypeSave,
                before: null,
                after: new AuditState(body, isEnabled, row.Version),
                store,
                nowSec));
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            templates.Invalidate();
            return ApiOutcome<VoiceTemplateResponse>.Ok(BuildResponse(kind, lang, row, body));
        }

        if (request.ExpectedVersion is int expected && expected != row.Version)
        {
            return ApiOutcome<VoiceTemplateResponse>.Fail(ApiError.From(ErrorCode.VersionConflict, ReasonVersionConflict));
        }

        if (string.Equals(row.Body, body, StringComparison.Ordinal) && row.IsEnabled == isEnabled)
        {
            // 内容无变化：200 原样返回，Version 不 +1、不写审计、不动 Previous*（幂等，避免审计噪音）
            return ApiOutcome<VoiceTemplateResponse>.Ok(BuildResponse(kind, lang, row, row.Body));
        }

        var before = new AuditState(row.Body, row.IsEnabled, row.Version);
        row.PreviousBody = row.Body;
        row.PreviousIsEnabled = row.IsEnabled;
        row.Body = body;
        row.IsEnabled = isEnabled;
        row.Version += 1;
        row.UpdatedAt = nowSec;
        row.UpdatedBy = operatorName;
        row.Variables = VoiceTemplateParser.JoinDistinctTokens(body);
        db.OperationLogs.Add(BuildAudit(
            storeId,
            operatorName,
            kind,
            lang,
            ChangeTypeSave,
            before,
            new AuditState(body, isEnabled, row.Version),
            store,
            nowSec));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        templates.Invalidate();
        return ApiOutcome<VoiceTemplateResponse>.Ok(BuildResponse(kind, lang, row, body));
    }

    // ── 恢复内置默认（§6.4）────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>DELETE /api/Admin/VoiceTemplates/{kind}/{lang}</c>：恢复内置默认 = 置 <c>IsEnabled=false</c>（不删行）。
    /// 无行 → 204；已是 <c>IsEnabled=false</c> → 200 不变（不写审计）。
    /// </summary>
    /// <param name="kind">场景。</param>
    /// <param name="lang">语言。</param>
    /// <param name="operatorName">操作人（登录账号，会话取）。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<VoiceTemplateDeleteResult>> DeleteAsync(
        string kind,
        string lang,
        string operatorName,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (ValidateRoute(kind, lang) is { } routeError)
        {
            return ApiOutcome<VoiceTemplateDeleteResult>.Fail(routeError);
        }

        var store = await LoadStoreAsync(cancellationToken).ConfigureAwait(false);
        var storeId = store?.StoreId ?? string.Empty;
        var nowSec = TruncateToSeconds(now);
        var row = await FindRowAsync(storeId, kind, lang, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            // 无行 → 204 No Content（幂等；调用方以 GET 为准）
            return ApiOutcome<VoiceTemplateDeleteResult>.Ok(new VoiceTemplateDeleteResult(NoContent: true, Template: null));
        }

        if (!row.IsEnabled)
        {
            // 已是 IsEnabled=false → 200 OK 不变（不写审计、不递增 Version）
            var unchangedBody = (await templates.ResolveAsync(kind, lang, cancellationToken).ConfigureAwait(false))?.Body ?? string.Empty;
            return ApiOutcome<VoiceTemplateDeleteResult>.Ok(new VoiceTemplateDeleteResult(
                NoContent: false,
                BuildResponse(kind, lang, row, unchangedBody)));
        }

        var before = new AuditState(row.Body, row.IsEnabled, row.Version);
        row.PreviousBody = row.Body;
        row.PreviousIsEnabled = row.IsEnabled;
        row.IsEnabled = false;
        row.Version += 1;
        row.UpdatedAt = nowSec;
        row.UpdatedBy = operatorName;
        db.OperationLogs.Add(BuildAudit(
            storeId,
            operatorName,
            kind,
            lang,
            ChangeTypeReset,
            before,
            new AuditState(row.Body, row.IsEnabled, row.Version),
            store,
            nowSec));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        templates.Invalidate();

        // 响应体与 PUT 同形状：Source="Disabled"、Body = 生效正文（回退链解析结果 = 内置默认）
        var effectiveBody = (await templates.ResolveAsync(kind, lang, cancellationToken).ConfigureAwait(false))?.Body ?? string.Empty;
        return ApiOutcome<VoiceTemplateDeleteResult>.Ok(new VoiceTemplateDeleteResult(
            NoContent: false,
            BuildResponse(kind, lang, row, effectiveBody)));
    }

    // ── 试播（§6.5）──────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>POST /api/Admin/VoiceTemplates/Preview</c>：渲染 + 校验 + 可选试播；<b>不写任何表</b>（<c>CallLog</c> /
    /// <c>VoiceTemplate</c> / <c>OperationLog</c> 零写入，不占冷却）。无论正文是否合法都 200（错误在 <c>Errors[]</c>）。
    /// </summary>
    /// <param name="request">场景 / 语言 / 正文 / 可选样例覆盖 / 是否试播。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<VoiceTemplatePreviewResponse>> PreviewAsync(
        VoiceTemplatePreviewRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var kind = request.TemplateKind;
        var lang = request.Lang;
        if (ValidateRoute(kind, lang) is { } routeError)
        {
            return ApiOutcome<VoiceTemplatePreviewResponse>.Fail(routeError);
        }

        if (request.Body is null)
        {
            return ApiOutcome<VoiceTemplatePreviewResponse>.Fail(ApiError.From(ErrorCode.ValidationFailed, ReasonMissingBody));
        }

        var body = request.Body;
        var speak = request.Speak ?? false;
        var validation = VoiceTemplateValidator.Validate(kind, lang, body);
        var errors = ToIssueDtos(validation.Errors);
        var warnings = validation.Warnings.Select(ToIssueDto).ToList();

        if (!validation.IsValid)
        {
            // 校验不通过就不渲染（防「渲染出一段能念的错文案」）、不试播
            return ApiOutcome<VoiceTemplatePreviewResponse>.Ok(new VoiceTemplatePreviewResponse(
                RenderedText: null,
                CharCount: 0,
                EstimatedSeconds: 0m,
                Errors: errors,
                Warnings: warnings,
                Spoken: null,
                SpeakError: speak ? SpeakErrorTemplateInvalid : null));
        }

        var context = BuildPreviewContext(lang!, request.Sample);
        var render = VoiceTemplateRenderer.Render(body, context);
        warnings.AddRange(render.Warnings.Select(ToIssueDto));
        var metrics = VoiceTemplateMetrics.Measure(render.Text);

        bool? spoken = null;
        string? speakError = null;
        if (speak)
        {
            (spoken, speakError) = await SpeakAsync(render.Text, lang!, cancellationToken).ConfigureAwait(false);
        }

        return ApiOutcome<VoiceTemplatePreviewResponse>.Ok(new VoiceTemplatePreviewResponse(
            render.Text,
            metrics.CharCount,
            metrics.EstimatedSeconds,
            errors,
            warnings,
            spoken,
            speakError));
    }

    // ── 回滚（§6.6）──────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>POST /api/Admin/VoiceTemplates/{kind}/{lang}/Rollback</c>：回滚到上一版（1 步、可逆、<c>Version</c> 只增）。
    /// 回滚源 = <c>VoiceTemplate.PreviousBody/PreviousIsEnabled</c>（<b>不读审计</b>）。
    /// </summary>
    /// <param name="kind">场景。</param>
    /// <param name="lang">语言。</param>
    /// <param name="request">期望版本（可选）。</param>
    /// <param name="operatorName">操作人（登录账号，会话取）。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<VoiceTemplateResponse>> RollbackAsync(
        string kind,
        string lang,
        VoiceTemplateRollbackRequest? request,
        string operatorName,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (ValidateRoute(kind, lang) is { } routeError)
        {
            return ApiOutcome<VoiceTemplateResponse>.Fail(routeError);
        }

        var store = await LoadStoreAsync(cancellationToken).ConfigureAwait(false);
        var storeId = store?.StoreId ?? string.Empty;
        var nowSec = TruncateToSeconds(now);
        var row = await FindRowAsync(storeId, kind, lang, cancellationToken).ConfigureAwait(false);
        if (row is null || row.PreviousBody is null)
        {
            return ApiOutcome<VoiceTemplateResponse>.Fail(ApiError.From(ErrorCode.VoiceTemplateNoPrevious, ReasonNoPreviousBody));
        }

        if (request?.ExpectedVersion is int expected && expected != row.Version)
        {
            return ApiOutcome<VoiceTemplateResponse>.Fail(ApiError.From(ErrorCode.VersionConflict, ReasonVersionConflict));
        }

        var before = new AuditState(row.Body, row.IsEnabled, row.Version);
        var restoredBody = row.PreviousBody;
        var restoredEnabled = row.PreviousIsEnabled ?? row.IsEnabled;

        // 回滚本身也把当前值写入 Previous* → 「回滚的回滚」可逆；Version 只增（不重置）
        row.PreviousBody = row.Body;
        row.PreviousIsEnabled = row.IsEnabled;
        row.Body = restoredBody;
        row.IsEnabled = restoredEnabled;
        row.Version += 1;
        row.UpdatedAt = nowSec;
        row.UpdatedBy = operatorName;
        row.Variables = VoiceTemplateParser.JoinDistinctTokens(restoredBody);

        db.OperationLogs.Add(BuildAudit(
            storeId,
            operatorName,
            kind,
            lang,
            ChangeTypeRollback,
            before,
            new AuditState(row.Body, row.IsEnabled, row.Version),
            store,
            nowSec));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        templates.Invalidate();
        return ApiOutcome<VoiceTemplateResponse>.Ok(BuildResponse(kind, lang, row, row.Body));
    }

    // ── 审计历史（§6.7）────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>GET /api/Admin/VoiceTemplates/{kind}/{lang}/History?limit=20</c>：读 <c>OperationLog</c>
    /// （<c>Action="ConfigChange"</c> ∧ <c>Remark</c> 以 <c>VoiceTemplate:{kind}/{lang}</c> 开头 ∧
    /// <c>CreatedAt &gt;= now-180d</c>，按 <c>CreatedAt DESC</c> 取 <c>limit</c> 条，夹紧 1~50）。
    /// </summary>
    /// <param name="kind">场景。</param>
    /// <param name="lang">语言。</param>
    /// <param name="limit">条数（缺省 20；夹紧 1~50）。</param>
    /// <param name="now">Master 时钟当前时刻（180 天窗口基准）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<VoiceTemplateHistoryResponse>> GetHistoryAsync(
        string kind,
        string lang,
        int? limit,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (ValidateRoute(kind, lang) is { } routeError)
        {
            return ApiOutcome<VoiceTemplateHistoryResponse>.Fail(routeError);
        }

        var store = await LoadStoreAsync(cancellationToken).ConfigureAwait(false);
        var storeId = store?.StoreId ?? string.Empty;
        var take = Math.Clamp(limit ?? HistoryDefaultLimit, 1, HistoryMaxLimit);
        var cutoff = TruncateToSeconds(now).AddDays(-HistoryWindowDays);
        var prefix = $"VoiceTemplate:{kind}/{lang}";

        // OperationLog(Action/Remark) 无索引 → 有界扫描（CreatedAt 窗 + 低频管理端；设计 §6.7 已知取舍）
        var limitClause = db.Database.IsSqlite()
            ? " LIMIT @Limit"
            : " OFFSET 0 ROWS FETCH NEXT @Limit ROWS ONLY";
        var sql = "SELECT Uid AS Uid, CreatedAt AS CreatedAt, OperatorName AS OperatorName, Remark AS Remark"
            + " FROM OperationLog"
            + " WHERE StoreId = @StoreId AND Action = @Action AND Remark LIKE @RemarkPrefix ESCAPE '\\' AND CreatedAt >= @Cutoff"
            + " ORDER BY CreatedAt DESC, Uid ASC"
            + limitClause;

        var parameters = new DynamicParameters();
        parameters.Add("@StoreId", storeId);
        parameters.Add("@Action", ActionConfigChange);
        parameters.Add("@RemarkPrefix", EscapeLike(prefix + "\n") + "%");
        parameters.Add("@Cutoff", cutoff);
        parameters.Add("@Limit", take);

        var connection = db.Database.GetDbConnection();
        var rows = await connection.QueryAsync<HistoryRow>(new CommandDefinition(
                sql,
                parameters,
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        var items = new List<VoiceTemplateHistoryItemDto>();
        foreach (var row in rows)
        {
            if (TryParseHistory(row, prefix, out var item))
            {
                items.Add(item);
            }
        }

        return ApiOutcome<VoiceTemplateHistoryResponse>.Ok(new VoiceTemplateHistoryResponse(items));
    }

    // ── 叫号记录（§6.11 补契约）────────────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>GET /api/Admin/CallLogs?businessDate=&amp;tableId=&amp;page=&amp;pageSize=</c>：
    /// <c>businessDate</c> 缺省 = 当前营业日；<c>tableId</c> 可缺省；<c>pageSize</c> 夹紧 1~200。
    /// 主查询走 <c>IX_CallLog_Biz (StoreId, BusinessDate)</c>（Dapper 读路径 + provider 分页子句）。
    /// </summary>
    /// <param name="businessDate"><c>yyyy-MM-dd</c>；缺省 = 当前营业日。</param>
    /// <param name="tableId">桌台 <c>Uid</c>（可选）。</param>
    /// <param name="page">页码（1 起；缺省 / 非正数 = 1）。</param>
    /// <param name="pageSize">每页条数（缺省 50；夹紧 1~200）。</param>
    /// <param name="now">Master 时钟当前时刻（缺省营业日基准）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<CallLogListResponse>> GetCallLogsAsync(
        string? businessDate,
        string? tableId,
        int? page,
        int? pageSize,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var store = await LoadStoreAsync(cancellationToken).ConfigureAwait(false);
        var storeId = store?.StoreId ?? string.Empty;

        DateOnly date;
        if (string.IsNullOrWhiteSpace(businessDate))
        {
            date = BusinessDateOf(now, store?.BusinessDayStartHour ?? DefaultBusinessDayStartHour);
        }
        else if (!DateOnly.TryParseExact(
                     businessDate.Trim(),
                     "yyyy-MM-dd",
                     CultureInfo.InvariantCulture,
                     DateTimeStyles.None,
                     out date))
        {
            return ApiOutcome<CallLogListResponse>.Fail(ApiError.From(ErrorCode.ValidationFailed, ReasonInvalidBusinessDate));
        }

        Guid? tableFilter = null;
        if (!string.IsNullOrWhiteSpace(tableId))
        {
            if (!Guid.TryParse(tableId.Trim(), out var parsedTable))
            {
                return ApiOutcome<CallLogListResponse>.Fail(ApiError.From(ErrorCode.ValidationFailed, ReasonInvalidTableId));
            }

            tableFilter = parsedTable;
        }

        var pageNumber = page is > 0 ? page.Value : 1;
        var size = Math.Clamp(pageSize ?? CallLogDefaultPageSize, 1, CallLogMaxPageSize);

        var parameters = new DynamicParameters();
        parameters.Add("@StoreId", storeId);
        parameters.Add("@BusinessDate", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        var where = new StringBuilder("WHERE StoreId = @StoreId AND BusinessDate = @BusinessDate");
        if (tableFilter is not null)
        {
            where.Append(" AND TableId = @TableId");
            parameters.Add("@TableId", tableFilter.Value);
        }

        var whereSql = where.ToString();
        var connection = db.Database.GetDbConnection();
        var total = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                $"SELECT COUNT(*) FROM CallLog {whereSql}",
                parameters,
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        var items = new List<CallLogItemDto>();
        var skip = (pageNumber - 1) * size;
        if (total > 0 && skip < total)
        {
            var paging = db.Database.IsSqlite()
                ? " LIMIT @PageSize OFFSET @Skip"
                : " OFFSET @Skip ROWS FETCH NEXT @PageSize ROWS ONLY";
            parameters.Add("@PageSize", size);
            parameters.Add("@Skip", skip);

            var rows = await connection.QueryAsync<CallLogRow>(new CommandDefinition(
                    "SELECT Uid AS Uid, CreatedAt AS CreatedAt, BusinessDate AS BusinessDate, OrderId AS OrderId,"
                    + " TableId AS TableId, TableCodeSnapshot AS TableCodeSnapshot, TerminalId AS TerminalId,"
                    + " OperatorName AS OperatorName, TriggerSource AS TriggerSource, TemplateKind AS TemplateKind,"
                    + " Lang AS Lang, RenderedText AS RenderedText, TtsProvider AS TtsProvider,"
                    + " SpeakResult AS SpeakResult, SkipReason AS SkipReason, ErrorMessage AS ErrorMessage"
                    + $" FROM CallLog {whereSql} ORDER BY CreatedAt DESC, Uid ASC{paging}",
                    parameters,
                    cancellationToken: cancellationToken))
                .ConfigureAwait(false);

            foreach (var row in rows)
            {
                items.Add(ToCallLogDto(row));
            }
        }

        return ApiOutcome<CallLogListResponse>.Ok(new CallLogListResponse(total, pageNumber, size, items));
    }

    // ── 内部工具 ─────────────────────────────────────────────────────────────────────────────────────

    private Task<StoreConfig?> LoadStoreAsync(CancellationToken cancellationToken)
        => db.StoreConfigs
            .AsNoTracking()
            .OrderBy(x => x.Uid)
            .FirstOrDefaultAsync(cancellationToken);

    private Task<VoiceTemplate?> FindRowAsync(string storeId, string kind, string lang, CancellationToken cancellationToken)
        => db.VoiceTemplates
            .FirstOrDefaultAsync(x => x.StoreId == storeId && x.TemplateKind == kind && x.Lang == lang, cancellationToken);

    private static VoiceTemplate? FindRow(IReadOnlyList<VoiceTemplate> rows, string kind, string lang)
    {
        foreach (var row in rows)
        {
            if (string.Equals(row.TemplateKind, kind, StringComparison.OrdinalIgnoreCase)
                && string.Equals(row.Lang, lang, StringComparison.OrdinalIgnoreCase))
            {
                return row;
            }
        }

        return null;
    }

    private static ApiError? ValidateRoute(string? kind, string? lang)
    {
        if (string.IsNullOrWhiteSpace(kind) || !VoiceVariables.IsKnownScene(kind))
        {
            return ApiError.From(ErrorCode.ValidationFailed, ReasonInvalidTemplateKind);
        }

        if (string.IsNullOrWhiteSpace(lang) || !LangBcp47.IsMatch(lang) || !VoiceVariables.Langs.Contains(lang, StringComparer.Ordinal))
        {
            return ApiError.From(ErrorCode.ValidationFailed, ReasonInvalidLang);
        }

        return null;
    }

    private static ApiError ValidationError(VoiceTemplateValidationResult validation)
    {
        var first = validation.Errors[0];
        var message = string.Equals(first.Code, VoiceTemplateIssueCodes.UnknownVariable, StringComparison.Ordinal)
            ? first.Message
            : first.Message + "；可用变量：" + VoiceTemplateValidator.AvailableVariableList();
        return new ApiError(ErrorCode.ValidationFailed.ToWireName(), message, validation.FirstReason);
    }

    private static VoiceTemplateIssueDto[] ToIssueDtos(IReadOnlyList<VoiceTemplateIssue> issues)
    {
        var result = new VoiceTemplateIssueDto[issues.Count];
        for (var i = 0; i < issues.Count; i++)
        {
            result[i] = ToIssueDto(issues[i]);
        }

        return result;
    }

    private static VoiceTemplateIssueDto ToIssueDto(VoiceTemplateIssue issue)
        => new(issue.Code, issue.Message, issue.Index, issue.Length);

    private static string SampleVariableValue(string name, VoiceRenderContext sample) => name switch
    {
        VoiceVariables.TableNo => sample.TableNo ?? string.Empty,
        VoiceVariables.TableNos => sample.TableNos ?? string.Empty,
        VoiceVariables.TableName => sample.TableName ?? string.Empty,
        VoiceVariables.DishNames => VoiceVariables.FormatDishNames(sample.DishNames, sample.Lang),
        VoiceVariables.DishName => sample.DishName ?? string.Empty,
        VoiceVariables.DishCount => VoiceVariables.DedupeDishNames(sample.DishNames).Count.ToString(CultureInfo.InvariantCulture),
        VoiceVariables.GuestCount => sample.GuestCount is > 0
            ? sample.GuestCount.Value.ToString(CultureInfo.InvariantCulture)
            : string.Empty,
        VoiceVariables.StoreName => sample.StoreName ?? string.Empty,
        _ => string.Empty,
    };

    private static VoiceSampleDto ToSampleDto(VoiceRenderContext sample) => new()
    {
        TableNo = sample.TableNo,
        TableNos = sample.TableNos,
        TableName = sample.TableName,
        DishNames = sample.DishNames?.ToArray(),
        DishName = sample.DishName,
        DishCount = VoiceVariables.DedupeDishNames(sample.DishNames).Count,
        GuestCount = sample.GuestCount,
        StoreName = sample.StoreName,
    };

    private static VoiceRenderContext BuildPreviewContext(string lang, VoiceSampleDto? sample)
    {
        var baseContext = VoiceTemplateSample.ForLang(lang);
        if (sample is null)
        {
            return baseContext with { Lang = lang };
        }

        return new VoiceRenderContext
        {
            Lang = lang,
            TableNo = sample.TableNo ?? baseContext.TableNo,
            TableNos = sample.TableNos ?? baseContext.TableNos,
            TableName = sample.TableName ?? baseContext.TableName,
            DishNames = sample.DishNames ?? baseContext.DishNames,
            DishName = sample.DishName ?? baseContext.DishName,
            GuestCount = sample.GuestCount ?? baseContext.GuestCount,
            StoreName = sample.StoreName ?? baseContext.StoreName,
        };
    }

    private VoiceTemplateResponse BuildResponse(string kind, string lang, VoiceTemplate row, string body)
    {
        var rendered = VoiceTemplateRenderer.Render(body, VoiceTemplateSample.ForLang(lang)).Text;
        var metrics = VoiceTemplateMetrics.Measure(rendered);
        var validation = VoiceTemplateValidator.Validate(kind, lang, body);
        var builtin = VoiceTemplateDefaults.ResolveBuiltin(kind, lang);
        var hasPrevious = row.PreviousBody is not null;

        return new VoiceTemplateResponse(
            ErrorCode.Ok.ToWireName(),
            kind,
            lang,
            row.IsEnabled ? SourceCustom : SourceDisabled,
            body,
            row.IsEnabled,
            row.Version,
            VoiceTemplateParser.DistinctTokens(body),
            metrics.CharCount,
            metrics.EstimatedSeconds,
            ToIssueDtos(validation.Warnings),
            row.UpdatedAt,
            row.UpdatedBy,
            hasPrevious ? row.Version - 1 : null,
            row.PreviousBody,
            builtin?.Body,
            builtin?.Lang,
            hasPrevious);
    }

    /// <summary>试播：同步走当前生效 <see cref="ITtsProvider"/>（<c>Console</c> 返回 true 不出声；未注册 → <c>TtsProviderNotImplemented:{name}</c>）。</summary>
    private async Task<(bool? Spoken, string? SpeakError)> SpeakAsync(string text, string lang, CancellationToken cancellationToken)
    {
        var store = await LoadStoreAsync(cancellationToken).ConfigureAwait(false);
        var providerName = string.IsNullOrWhiteSpace(store?.TtsProvider)
            ? ConsoleTtsProvider.ProviderName
            : store!.TtsProvider;
        var provider = registry.Find(providerName);
        if (provider is null)
        {
            return (false, VoiceErrorMessages.ProviderNotImplementedPrefix + providerName);
        }

        // 超时 = min(SpeakTimeoutSeconds, 5s)（设计 §6.5）；不写 CallLog、不占冷却、不受静音约束
        var configured = voiceOptions.SpeakTimeoutSeconds > 0
            ? voiceOptions.SpeakTimeoutSeconds
            : VoiceOptions.DefaultSpeakTimeoutSeconds;
        var timeoutSeconds = Math.Min(configured, PreviewSpeakTimeoutCapSeconds);
        var volume = store?.TtsVolume ?? 100;
        var rate = store?.TtsRate ?? 0;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            var ttsRequest = new TtsRequest(text, lang, volume, rate, voiceOptions.OutputDevice, CallLogUid: null);
            var ok = await provider.SpeakAsync(ttsRequest, timeoutCts.Token).ConfigureAwait(false);
            return ok ? (true, null) : (false, VoiceErrorMessages.ProviderReturnedFalse);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (false, VoiceErrorMessages.Timeout);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[VoiceTemplateAdmin] 试播失败：provider={Provider} lang={Lang}", providerName, lang);
            return (false, Truncate(FirstLine(ex.Message), VoiceErrorMessages.MaxLength));
        }
    }

    /// <summary>写 1 行 <c>OperationLog</c> 审计（§6.8 行格式逐列照抄；<c>IsUndoable=0</c>、<c>TerminalId=null</c>）。</summary>
    private static OperationLog BuildAudit(
        string storeId,
        string operatorName,
        string kind,
        string lang,
        string changeType,
        AuditState? before,
        AuditState after,
        StoreConfig? store,
        DateTimeOffset nowSec)
    {
        var payload = new AuditPayload(changeType, kind, lang, before, after);
        var remark = $"VoiceTemplate:{kind}/{lang}\n" + JsonSerializer.Serialize(payload, AuditJsonOptions);
        return new OperationLog
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            TerminalId = null,
            OperatorName = operatorName,
            Action = ActionConfigChange,
            OrderId = null,
            DetailId = null,
            Stage = null,
            FromStage = null,
            ToStage = null,
            FromStatus = null,
            ToStatus = null,
            Qty = null,
            VersionAt = null,
            IsUndoable = false,
            RevertedAt = null,
            RevertedBy = null,
            BatchUid = null,
            RedoOfOperationUid = null,
            RedoAt = null,
            ClientEventId = null,
            BeforeState = before is null ? null : SummaryState(kind, lang, before),
            AfterState = SummaryState(kind, lang, after),
            Result = ResultSuccess,
            Remark = remark,
            BusinessDate = BusinessDateOf(nowSec, store?.BusinessDayStartHour ?? DefaultBusinessDayStartHour),
            OccurredAt = nowSec,
            CreatedAt = nowSec,
        };
    }

    /// <summary>≤200 字摘要 JSON：<c>{"Kind","Lang","Version","BodyHash","Len","IsEnabled"}</c>（设计 §6.8）。</summary>
    private static string SummaryState(string kind, string lang, AuditState state)
    {
        var summary = new AuditSummary(
            kind,
            lang,
            state.Version,
            VoiceTemplateMetrics.SummaryHash(state.Body),
            state.Body.Length,
            state.IsEnabled);
        var json = JsonSerializer.Serialize(summary, AuditJsonOptions);
        return json.Length <= StateSummaryMaxLength ? json : json[..StateSummaryMaxLength];
    }

    private static bool TryParseHistory(HistoryRow row, string prefix, out VoiceTemplateHistoryItemDto item)
    {
        item = null!;
        if (string.IsNullOrWhiteSpace(row.Remark) || string.IsNullOrWhiteSpace(row.CreatedAt))
        {
            return false;
        }

        var newline = row.Remark.IndexOf('\n');
        if (newline < 0 || !string.Equals(row.Remark[..newline], prefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (!DateTimeOffset.TryParse(
                row.CreatedAt,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var occurredAt))
        {
            return false;
        }

        string? changeType = null;
        VoiceTemplateStateDto? before = null;
        VoiceTemplateStateDto? after = null;
        try
        {
            using var document = JsonDocument.Parse(row.Remark[(newline + 1)..]);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (root.TryGetProperty("ChangeType", out var changeTypeElement) && changeTypeElement.ValueKind == JsonValueKind.String)
            {
                changeType = changeTypeElement.GetString();
            }

            before = ReadState(root, "Before");
            after = ReadState(root, "After");
        }
        catch (JsonException)
        {
            return false;
        }

        item = new VoiceTemplateHistoryItemDto(
            after?.Version ?? 0,
            occurredAt,
            row.OperatorName,
            changeType,
            before,
            after);
        return true;
    }

    private static VoiceTemplateStateDto? ReadState(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var element) || element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? body = null;
        bool? isEnabled = null;
        int? version = null;
        if (element.TryGetProperty("Body", out var bodyElement))
        {
            body = bodyElement.ValueKind switch
            {
                JsonValueKind.String => bodyElement.GetString(),
                JsonValueKind.Null => null,
                _ => bodyElement.GetRawText(),
            };
        }

        if (element.TryGetProperty("IsEnabled", out var enabledElement)
            && (enabledElement.ValueKind == JsonValueKind.True || enabledElement.ValueKind == JsonValueKind.False))
        {
            isEnabled = enabledElement.GetBoolean();
        }

        if (element.TryGetProperty("Version", out var versionElement) && versionElement.TryGetInt32(out var parsedVersion))
        {
            version = parsedVersion;
        }

        return new VoiceTemplateStateDto(body, isEnabled, version);
    }

    private static CallLogItemDto ToCallLogDto(CallLogRow row)
    {
        var createdAt = string.IsNullOrWhiteSpace(row.CreatedAt)
            ? default
            : DateTimeOffset.Parse(row.CreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var businessDate = string.IsNullOrWhiteSpace(row.BusinessDate)
            ? default
            : DateOnly.Parse(row.BusinessDate, CultureInfo.InvariantCulture);

        return new CallLogItemDto(
            ParseGuid(row.Uid) ?? Guid.Empty,
            createdAt,
            businessDate,
            ParseGuid(row.OrderId),
            ParseGuid(row.TableId),
            row.TableCodeSnapshot,
            ParseGuid(row.TerminalId),
            row.OperatorName,
            row.TriggerSource ?? string.Empty,
            row.TemplateKind,
            row.Lang,
            row.RenderedText,
            row.TtsProvider,
            row.SpeakResult ?? string.Empty,
            row.SkipReason,
            row.ErrorMessage);
    }

    private static Guid? ParseGuid(string? text)
        => !string.IsNullOrWhiteSpace(text) && Guid.TryParse(text, out var value) ? value : null;

    private static string FirstLine(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "UnknownError";
        }

        var trimmed = message.Trim();
        var index = trimmed.IndexOfAny(['\r', '\n']);
        return index < 0 ? trimmed : trimmed[..index].Trim();
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];

    /// <summary>LIKE 字面量转义（<c>%</c> / <c>_</c> / <c>\</c>；配合 <c>ESCAPE '\'</c>）。</summary>
    private static string EscapeLike(string value)
        => value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    /// <summary>营业日：以 <c>BusinessDayStartHour</c> 为界（PRD 03 §2.13；与 <c>AdminOutboxService</c>/<c>AdminOverviewService</c> 同口径）。</summary>
    private static DateOnly BusinessDateOf(DateTimeOffset at, int businessDayStartHour)
    {
        var startHour = businessDayStartHour is >= 0 and <= 23 ? businessDayStartHour : DefaultBusinessDayStartHour;
        var local = at.LocalDateTime;
        var date = DateOnly.FromDateTime(local);
        return local.Hour < startHour ? date.AddDays(-1) : date;
    }

    /// <summary>写库时间统一秒级精度（AGENTS.md 双引擎约定）。</summary>
    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var offset = value.Offset;
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(offset);
    }

    /// <summary>审计状态（正文 + 是否启用 + 版本）。</summary>
    private sealed record AuditState(string Body, bool IsEnabled, int Version);

    /// <summary>审计 <c>Remark</c> JSON 载荷（§6.8）。</summary>
    private sealed record AuditPayload(string ChangeType, string Kind, string Lang, AuditState? Before, AuditState? After);

    /// <summary>审计 <c>BeforeState</c>/<c>AfterState</c> 摘要 JSON（§6.8）。</summary>
    private sealed record AuditSummary(string Kind, string Lang, int Version, string BodyHash, int Len, bool IsEnabled);

    /// <summary>审计历史 Dapper 行（全按字符串读：SQLite TEXT / SQL Server 由 Dapper 转字符串）。</summary>
    private sealed class HistoryRow
    {
        public string? Uid { get; set; }

        public string? CreatedAt { get; set; }

        public string? OperatorName { get; set; }

        public string? Remark { get; set; }
    }

    /// <summary>叫号记录 Dapper 行（全按字符串读，再按列口径解析 Guid / 时间）。</summary>
    private sealed class CallLogRow
    {
        public string? Uid { get; set; }

        public string? CreatedAt { get; set; }

        public string? BusinessDate { get; set; }

        public string? OrderId { get; set; }

        public string? TableId { get; set; }

        public string? TableCodeSnapshot { get; set; }

        public string? TerminalId { get; set; }

        public string? OperatorName { get; set; }

        public string? TriggerSource { get; set; }

        public string? TemplateKind { get; set; }

        public string? Lang { get; set; }

        public string? RenderedText { get; set; }

        public string? TtsProvider { get; set; }

        public string? SpeakResult { get; set; }

        public string? SkipReason { get; set; }

        public string? ErrorMessage { get; set; }
    }
}

/// <summary>
/// <c>DELETE /api/Admin/VoiceTemplates/{kind}/{lang}</c> 服务结果：<see cref="NoContent"/>=true → 端点回 204（无行幂等）；
/// 否则 <see cref="Template"/> 为与 PUT 同形状的 200 响应体。
/// </summary>
/// <param name="NoContent">是否 204 No Content（无行）。</param>
/// <param name="Template">200 响应体（<paramref name="NoContent"/>=true 时为 <see langword="null"/>）。</param>
public sealed record VoiceTemplateDeleteResult(bool NoContent, VoiceTemplateResponse? Template);
