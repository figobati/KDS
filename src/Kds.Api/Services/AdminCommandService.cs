namespace Kds.Api.Services;

using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Kds.Api.Contracts;
using Kds.Api.Realtime;
using Kds.Api.Snapshot;
using Kds.Core.Domain.Enums;
using Kds.Core.Reference;
using Kds.Core.Voice;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// 管理端配置写入服务（<c>POST/PUT/DELETE /api/Admin/terminals|stations|tables|dishes</c>）：
/// 校验 → 落库 → 整体重载 <see cref="MasterSnapshot"/> 并重置 Revision 环缓冲基线。
/// </summary>
/// <remarks>
/// <para>
/// 复用既有投影机制（<see cref="SnapshotLoader.LoadAsync"/>）：管理端查询读内存投影，
/// 所以写库后必须整体重载，否则 GET 仍是旧配置、作业屏也读不到路由配置变化。
/// </para>
/// <para>
/// 失败一律返回闭集 <see cref="ErrorCode"/>（不新增码）：编码重复 / 引用不存在 / 必填缺失
/// 统一 <c>VALIDATION_FAILED</c>（400），机器可读原因放 <c>Reason</c>
/// （<c>DuplicateTerminalCode:{code}</c> / <c>StationNotFound:{uid}</c> / <c>TableNotFound:{uid}</c> /
/// <c>TableAreaNotFound:{area}</c> / <c>TerminalNotFound:{uid}</c> / <c>StationNotFound:{uid}</c> …）。
/// DELETE 是停用（<c>IsEnabled=false</c> 软删），不做物理删除。
/// </para>
/// </remarks>
public sealed class AdminCommandService(
    KdsDbContext db,
    MasterSnapshot snapshot,
    RevisionJournal journal,
    AdminQueryService query,
    IHubContext<KdsHub> hub,
    ILogger<AdminCommandService> logger)
{
    private const string OperatorName = "Admin";
    private const int TerminalCodeMaxLength = 64;
    private const int TerminalNameMaxLength = 200;
    private const int StationCodeMaxLength = 64;
    private const int TableCodeMaxLength = 64;
    private const int TableNameMaxLength = 200;
    private const int AreaNameMaxLength = 200;
    private const int DishItemCodeMaxLength = 64;
    private const int DishNameMaxLength = 200;
    private const int DishUnitMaxLength = 16;

    /// <summary>LocalizedText 落库序列化口径：中文原样 UTF-8（与 SeedData / PosEventService 同口径）。</summary>
    private static readonly JsonSerializerOptions LocalizedTextWriteOptions = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };

    /// <summary>新建屏（<c>POST /api/Admin/terminals</c>）。</summary>
    /// <param name="request">整块终端配置。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<AdminTerminalDto>>> CreateTerminalAsync(
        AdminTerminalRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var parsed = await ParseTerminalAsync(request, excludeUid: null, storeId, cancellationToken).ConfigureAwait(false);
        if (parsed.Error is not null)
        {
            return Fail(ErrorCode.ValidationFailed, parsed.Error);
        }

        var fields = parsed.Fields!;
        var timestamp = TruncateToSeconds(now);
        var uid = Guid.NewGuid();
        db.TerminalConfigs.Add(new TerminalConfig
        {
            Uid = uid,
            StoreId = storeId,
            TerminalCode = fields.TerminalCode,
            TerminalName = fields.TerminalName,
            TerminalType = fields.TerminalType,
            Role = fields.Role,
            VisibleStages = fields.VisibleStages,
            StationIds = fields.StationIds,
            TableIds = fields.TableIds,
            TableAreaIds = fields.TableAreaIds,
            BaseGroupMode = "TableMode",
            DefaultView = "BaseGroupView",
            CurrentLang = "zh-CN",
            PageSize = 20,
            ItemView_DetailMode = "SinglePortion",
            ItemView_SortMode = "TableOrder",
            SingleView_SortMode = "WaitDuration",
            SingleView_HideCancelled = false,
            TableView_SortMode = "TableOrder",
            FixDishPosition = false,
            CardSize = "S",
            CardRows = fields.CardRows ?? 0,
            DishSortMode = "OrderSeq",
            ShowCompleted = true,
            ConfirmWholeTable = true,
            HoldFireCountdown = false,
            SearchBumpWholeTable = false,
            CallRepeatCount = 1,
            SndNewOrder = true,
            SndFire = true,
            SndRemind = true,
            SndBumpSuccess = true,
            SndCall = true,
            PrintItemSlipOnBump = false,
            Merge_DiffOrder = true,
            Merge_DiffFlavor = true,
            Merge_DineInTakeaway = true,
            Merge_ComboAndNormal = true,
            Merge_Timeout = true,
            Merge_Rush = true,
            Merge_Hold = true,
            Merge_Topping_Prep = false,
            Merge_Topping_Cook = false,
            Merge_Topping_Expo = true,
            Merge_LinkedTable = false,
            Merge_LinkedTable_CrossArea = false,
            EnableOperate = fields.EnableOperate,
            IsEnabled = fields.IsEnabled,
            EnablePrint = false,
            EnableReprint = false,
            PrintPriority = 0,
            PaneLayout = "Single",
            EnableVoice = true,
            EnableCall = true,
            VoiceConflictPolicy = VoiceConflictPolicies.Queue,
            EnableScreenWindowControls = false,
            AppliedConfigVersion = 0,
            ConfigVersion = 1,
            CreatedAt = timestamp,
            CreatedBy = OperatorName,
            UpdatedAt = timestamp,
            UpdatedBy = OperatorName,
            IsDeleted = false,
        });

        if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
        {
            return Fail(ErrorCode.ValidationFailed, $"ConstraintViolation:TerminalCode={fields.TerminalCode}");
        }

        await ReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);
        return OkTerminal(uid);
    }

    /// <summary>更新屏（<c>PUT /api/Admin/terminals/{uid}</c>）：整块覆盖并 <c>ConfigVersion + 1</c>。</summary>
    /// <param name="uid">终端 <c>Uid</c>。</param>
    /// <param name="request">整块终端配置。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<AdminTerminalDto>>> UpdateTerminalAsync(
        Guid uid,
        AdminTerminalRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var entity = await db.TerminalConfigs
            .FirstOrDefaultAsync(x => x.Uid == uid && !x.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (entity is null)
        {
            return Fail(ErrorCode.ValidationFailed, $"TerminalNotFound:{FormatGuid(uid)}");
        }

        var parsed = await ParseTerminalAsync(request, excludeUid: uid, entity.StoreId, cancellationToken).ConfigureAwait(false);
        if (parsed.Error is not null)
        {
            return Fail(ErrorCode.ValidationFailed, parsed.Error);
        }

        var fields = parsed.Fields!;
        entity.TerminalCode = fields.TerminalCode;
        entity.TerminalName = fields.TerminalName;
        entity.TerminalType = fields.TerminalType;
        entity.Role = fields.Role;
        entity.VisibleStages = fields.VisibleStages;
        entity.StationIds = fields.StationIds;
        entity.TableIds = fields.TableIds;
        entity.TableAreaIds = fields.TableAreaIds;
        entity.EnableOperate = fields.EnableOperate;
        entity.IsEnabled = fields.IsEnabled;
        if (fields.CardRows is { } cardRows)
        {
            // 整块 PUT 省略 CardRows 时保持原值（不重置仅由窄写端点维护的屏级配置）
            entity.CardRows = cardRows;
        }

        entity.ConfigVersion += 1;
        entity.UpdatedAt = TruncateToSeconds(now);
        entity.UpdatedBy = OperatorName;

        if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
        {
            return Fail(ErrorCode.ValidationFailed, $"ConstraintViolation:TerminalCode={fields.TerminalCode}");
        }

        await ReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);
        await PushConfigChangedAsync(uid, cancellationToken).ConfigureAwait(false);
        return OkTerminal(uid);
    }

    /// <summary>
    /// 窄写窗口按钮开关（<c>PUT /api/Admin/terminals/{uid}/WindowControls</c>）：只碰
    /// <c>EnableScreenWindowControls</c> 一列，值变化时 <c>ConfigVersion + 1</c> → 重载投影 → 推 <c>ConfigChanged</c>（只推本终端组）。
    /// </summary>
    /// <remarks>同值重复 PUT 幂等：不写库、不递增、不重载、不推送，直接返回当前 <see cref="AdminTerminalDto"/>。</remarks>
    /// <param name="uid">终端 <c>Uid</c>。</param>
    /// <param name="request">窗口按钮开关（字段必填）。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<AdminTerminalDto>>> UpdateTerminalWindowControlsAsync(
        Guid uid,
        AdminTerminalWindowControlsRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.EnableScreenWindowControls is not { } windowControls)
        {
            return Fail(ErrorCode.ValidationFailed, "EnableScreenWindowControlsRequired");
        }

        var entity = await db.TerminalConfigs
            .FirstOrDefaultAsync(x => x.Uid == uid && !x.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (entity is null)
        {
            return Fail(ErrorCode.ValidationFailed, $"TerminalNotFound:{FormatGuid(uid)}");
        }

        if (entity.EnableScreenWindowControls == windowControls)
        {
            // 幂等：值未变化时不写库、不递增、不重载投影、不推送
            return OkTerminal(uid);
        }

        entity.EnableScreenWindowControls = windowControls;
        entity.ConfigVersion += 1;
        entity.UpdatedAt = TruncateToSeconds(now);
        entity.UpdatedBy = OperatorName;
        if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
        {
            return Fail(ErrorCode.ValidationFailed, $"ConstraintViolation:TerminalUid={FormatGuid(uid)}");
        }

        await ReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);
        await PushConfigChangedAsync(uid, cancellationToken).ConfigureAwait(false);
        return OkTerminal(uid);
    }

    /// <summary>
    /// 窄写每卡行数（<c>PUT /api/Admin/terminals/{uid}/CardRows</c>）：只碰
    /// <c>CardRows</c> 一列，值变化时 <c>ConfigVersion + 1</c> → 重载投影 → 推 <c>ConfigChanged</c>（只推本终端组）。
    /// </summary>
    /// <remarks>
    /// 口径：<c>0</c> = 自动按卡片高度算（默认）；<c>1~4</c> = 固定行数；其它值 <c>VALIDATION_FAILED</c>（<c>CardRowsOutOfRange</c>）。
    /// 同值重复 PUT 幂等：不写库、不递增、不重载、不推送，直接返回当前 <see cref="AdminTerminalDto"/>。
    /// </remarks>
    /// <param name="uid">终端 <c>Uid</c>。</param>
    /// <param name="request">每卡行数（字段必填）。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<AdminTerminalDto>>> UpdateTerminalCardRowsAsync(
        Guid uid,
        AdminTerminalCardRowsRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.CardRows is not { } cardRows)
        {
            return Fail(ErrorCode.ValidationFailed, "CardRowsRequired");
        }

        if (!IsValidCardRows(cardRows))
        {
            return Fail(ErrorCode.ValidationFailed, "CardRowsOutOfRange");
        }

        var outcome = await ApplyTerminalCardRowsAsync(uid, cardRows, OperatorName, now, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            CardRowsApplyOutcome.NotFound => Fail(ErrorCode.ValidationFailed, $"TerminalNotFound:{FormatGuid(uid)}"),
            CardRowsApplyOutcome.ConstraintViolation => Fail(ErrorCode.ValidationFailed, $"ConstraintViolation:TerminalUid={FormatGuid(uid)}"),
            _ => OkTerminal(uid),
        };
    }

    /// <summary>
    /// 窄写本屏语音（<c>PUT /api/Admin/terminals/{uid}/Voice</c>，设计 voice-screen-playback §4.11 +
    /// voice-playback-conflict-policy §4.5）：
    /// 只碰 <c>EnableVoice</c> / <c>CallRepeatCount</c> / <c>VoiceConflictPolicy</c>，三值任一变化才写库 + <c>ConfigVersion + 1</c> → 重载投影 →
    /// 只推本终端 <c>ConfigChanged</c>；同值幂等（不写库 / 不递增 / 不重载 / 不推送）。
    /// </summary>
    /// <remarks>
    /// 校验顺序写死：① <c>EnableVoice</c> 缺失 / <see langword="null"/> → <c>EnableVoiceRequired</c>；
    /// ② <c>CallRepeatCount</c> 给值越界（<c>1..5</c>）→ <c>CallRepeatCountOutOfRange</c>；
    /// ③ <c>VoiceConflictPolicy</c> 给值且 <see cref="VoiceConflictPolicies.IsValid"/> 为假 → <c>InvalidVoiceConflictPolicy</c>；
    /// ④ 未知 / 软删终端 → <c>TerminalNotFound:{uid}</c>。不写 <c>OperationLog</c>。
    /// </remarks>
    /// <param name="uid">终端 <c>Uid</c>。</param>
    /// <param name="request">本屏语音开关 + 可选重复次数。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<AdminTerminalDto>>> UpdateTerminalVoiceAsync(
        Guid uid,
        AdminTerminalVoiceRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.EnableVoice is not { } enableVoice)
        {
            return Fail(ErrorCode.ValidationFailed, "EnableVoiceRequired");
        }

        if (request.CallRepeatCount is { } requestedRepeat && !IsValidCallRepeatCount(requestedRepeat))
        {
            return Fail(ErrorCode.ValidationFailed, "CallRepeatCountOutOfRange");
        }

        if (request.VoiceConflictPolicy is { } requestedPolicy && !VoiceConflictPolicies.IsValid(requestedPolicy))
        {
            return Fail(ErrorCode.ValidationFailed, "InvalidVoiceConflictPolicy");
        }

        var entity = await db.TerminalConfigs
            .FirstOrDefaultAsync(x => x.Uid == uid && !x.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (entity is null)
        {
            return Fail(ErrorCode.ValidationFailed, $"TerminalNotFound:{FormatGuid(uid)}");
        }

        var repeatCount = request.CallRepeatCount ?? entity.CallRepeatCount;
        var conflictPolicy = request.VoiceConflictPolicy is null
            ? entity.VoiceConflictPolicy
            : VoiceConflictPolicies.Normalize(request.VoiceConflictPolicy);
        if (entity.EnableVoice == enableVoice && entity.CallRepeatCount == repeatCount && entity.VoiceConflictPolicy == conflictPolicy)
        {
            // 幂等：三值未变化时不写库、不递增、不重载投影、不推送
            return OkTerminal(uid);
        }

        entity.EnableVoice = enableVoice;
        entity.CallRepeatCount = repeatCount;
        entity.VoiceConflictPolicy = conflictPolicy;
        entity.ConfigVersion += 1;
        entity.UpdatedAt = TruncateToSeconds(now);
        entity.UpdatedBy = OperatorName;
        if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
        {
            return Fail(ErrorCode.ValidationFailed, $"ConstraintViolation:TerminalUid={FormatGuid(uid)}");
        }

        await ReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);
        await PushConfigChangedAsync(uid, cancellationToken).ConfigureAwait(false);
        return OkTerminal(uid);
    }

    /// <summary>
    /// 窄写本地打印三列（<c>PUT /api/Admin/terminals/{uid}/Print</c>，设计 <c>docs/Design/terminal-direct-printing.md</c> §5.2）：
    /// 只碰 <c>EnablePrint</c> / <c>EnableReprint</c> / <c>PrintPriority</c>，三值有变化才写库 + <c>ConfigVersion + 1</c> →
    /// 重载投影 → 只推本终端 <c>ConfigChanged</c>；同值幂等（不写库 / 不递增 / 不重载 / 不推送）。
    /// </summary>
    /// <remarks>
    /// 校验顺序写死：① <c>EnablePrint</c> 为空 → <c>EnablePrintRequired</c>；② <c>PrintPriority</c> 越界（<c>0..100</c>）→
    /// <c>PrintPriorityOutOfRange</c>；③ 终端不存在 / 软删 → <c>TerminalNotFound:{uid}</c>（400，不是 404）。
    /// <c>EnableReprint</c> / <c>PrintPriority</c> 省略 = 保持原值；无交叉校验（<c>EnableReprint=true</c> 而 <c>EnablePrint=false</c> 合法）。
    /// 不写 <c>OperationLog</c>（与 <c>WindowControls</c> / <c>CardRows</c> / <c>Voice</c> 一致，窄写不审计）。
    /// </remarks>
    /// <param name="uid">终端 <c>Uid</c>。</param>
    /// <param name="request">允许本地打印（必填）+ 可选允许补打 / 打印优先级。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<AdminTerminalDto>>> UpdateTerminalPrintAsync(
        Guid uid,
        AdminTerminalPrintRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.EnablePrint is not { } enablePrint)
        {
            return Fail(ErrorCode.ValidationFailed, "EnablePrintRequired");
        }

        if (request.PrintPriority is { } requestedPriority && !IsValidPrintPriority(requestedPriority))
        {
            return Fail(ErrorCode.ValidationFailed, "PrintPriorityOutOfRange");
        }

        var entity = await db.TerminalConfigs
            .FirstOrDefaultAsync(x => x.Uid == uid && !x.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (entity is null)
        {
            return Fail(ErrorCode.ValidationFailed, $"TerminalNotFound:{FormatGuid(uid)}");
        }

        var reprint = request.EnableReprint ?? entity.EnableReprint;
        var priority = request.PrintPriority ?? entity.PrintPriority;
        if (entity.EnablePrint == enablePrint && entity.EnableReprint == reprint && entity.PrintPriority == priority)
        {
            // 幂等：三值都未变化时不写库、不递增、不重载投影、不推送
            return OkTerminal(uid);
        }

        entity.EnablePrint = enablePrint;
        entity.EnableReprint = reprint;
        entity.PrintPriority = priority;
        entity.ConfigVersion += 1;
        entity.UpdatedAt = TruncateToSeconds(now);
        entity.UpdatedBy = OperatorName;
        if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
        {
            return Fail(ErrorCode.ValidationFailed, $"ConstraintViolation:TerminalUid={FormatGuid(uid)}");
        }

        await ReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);
        await PushConfigChangedAsync(uid, cancellationToken).ConfigureAwait(false);
        return OkTerminal(uid);
    }

    /// <summary>
    /// 窄写门店播报落点（<c>PUT /api/Admin/StoreConfig/Voice</c>，设计 voice-screen-playback §4.11）：
    /// 只改 <c>VoiceOutput</c> / <c>VoiceTerminalId</c> 两列 + <c>UpdatedAt/UpdatedBy</c>；值变化才写库 →
    /// <see cref="ReloadProjectionAsync"/>；<b>不推 <c>ConfigChanged</c>、不递增任何终端 <c>ConfigVersion</c></b>；
    /// 同值幂等（不写库、不重载）；不写 <c>OperationLog</c>。
    /// </summary>
    /// <remarks>
    /// 校验：<c>VoiceOutput</c> 必填 <c>Screen</c>|<c>Master</c>（大小写不敏感，否则 <c>InvalidVoiceOutput</c>）；
    /// <c>VoiceTerminalId</c> 非空须存在且未软删（否则 <c>VoiceTerminalNotFound</c>；允许指向停用 / 静音屏）；
    /// 无 <c>StoreConfig</c> 行 → <c>StoreConfigNotFound</c>。
    /// </remarks>
    /// <param name="request">门店播报落点两列。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<AdminStoreVoiceDto>>> UpdateStoreVoiceAsync(
        AdminStoreVoiceRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!VoiceOutputModes.IsValid(request.VoiceOutput))
        {
            return FailStoreVoice(ErrorCode.ValidationFailed, "InvalidVoiceOutput");
        }

        var normalizedOutput = VoiceOutputModes.Normalize(request.VoiceOutput);

        if (request.VoiceTerminalId is { } targetId)
        {
            var exists = await db.TerminalConfigs
                .AnyAsync(x => x.Uid == targetId && !x.IsDeleted, cancellationToken)
                .ConfigureAwait(false);
            if (!exists)
            {
                return FailStoreVoice(ErrorCode.ValidationFailed, "VoiceTerminalNotFound");
            }
        }

        var entity = await db.StoreConfigs
            .OrderBy(x => x.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (entity is null)
        {
            return FailStoreVoice(ErrorCode.ValidationFailed, "StoreConfigNotFound");
        }

        if (VoiceOutputModes.Normalize(entity.VoiceOutput) == normalizedOutput
            && entity.VoiceTerminalId == request.VoiceTerminalId)
        {
            // 同值幂等：不写库、不重载快照、不推送，200 返回当前归一化值
            return OkStoreVoice(normalizedOutput, entity.VoiceTerminalId);
        }

        entity.VoiceOutput = normalizedOutput;
        entity.VoiceTerminalId = request.VoiceTerminalId;
        entity.UpdatedAt = TruncateToSeconds(now);
        entity.UpdatedBy = OperatorName;
        if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
        {
            return FailStoreVoice(ErrorCode.ValidationFailed, $"ConstraintViolation:StoreConfigUid={FormatGuid(entity.Uid)}");
        }

        await ReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);

        // 设计 §4.10：VoiceOutput / VoiceTerminalId 变更不推 ConfigChanged、不递增终端 ConfigVersion
        return OkStoreVoice(normalizedOutput, entity.VoiceTerminalId);
    }

    /// <summary>
    /// 窄写每卡行数（屏端入口 <c>PUT /api/Terminal/{terminalId}/CardRows</c>）：作业屏无管理端会话，
    /// 凭终端 <c>deviceKey</c> 写本屏这一列（校验口径与 <c>KdsHubAccess</c> 一致）。
    /// </summary>
    /// <remarks>
    /// 校验顺序：快照存在性（401 <c>UNAUTHORIZED</c> <c>TerminalNotFound</c>）→ 启用（403 <c>TERMINAL_DISABLED</c>）→
    /// <c>deviceKey</c>（终端 <c>DeviceKey</c> 未配置放行；否则请求头 <c>X-Kds-DeviceKey</c> 必须 <see cref="StringComparison.Ordinal"/> 相等，
    /// 缺失/空白/不等 → 401 <c>UNAUTHORIZED</c> <c>DeviceKeyMismatch</c>）→ body 必填/范围（400 <c>VALIDATION_FAILED</c>）→
    /// 共享写路径 <see cref="ApplyTerminalCardRowsAsync"/>（<c>UpdatedBy="Terminal"</c>）。成功返回刷新后快照的
    /// <see cref="TerminalConfigResponse"/>（与 <c>GET .../Config</c> 同形）。头值不落日志。
    /// </remarks>
    /// <param name="terminalId">终端 <c>Uid</c>（即本屏）。</param>
    /// <param name="request">每卡行数（字段必填）。</param>
    /// <param name="deviceKeyHeader">请求头 <c>X-Kds-DeviceKey</c> 原值（缺失 = <see langword="null"/>）。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<TerminalConfigResponse>> UpdateTerminalCardRowsFromScreenAsync(
        Guid terminalId,
        TerminalCardRowsRequest request,
        string? deviceKeyHeader,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!snapshot.TryGetTerminal(terminalId, out var terminal))
        {
            logger.LogWarning("屏端写 CardRows 拒绝：terminalId={TerminalId} 不存在", terminalId);
            return FailConfig(ErrorCode.Unauthorized, "TerminalNotFound");
        }

        if (!terminal.IsEnabled)
        {
            logger.LogWarning("屏端写 CardRows 拒绝：terminalId={TerminalId} 已停用", terminalId);
            return FailConfig(ErrorCode.TerminalDisabled);
        }

        if (!string.IsNullOrWhiteSpace(terminal.DeviceKey)
            && (string.IsNullOrWhiteSpace(deviceKeyHeader)
                || !string.Equals(terminal.DeviceKey, deviceKeyHeader, StringComparison.Ordinal)))
        {
            logger.LogWarning("屏端写 CardRows 拒绝：terminalId={TerminalId} 的 deviceKey 不匹配", terminalId);
            return FailConfig(ErrorCode.Unauthorized, "DeviceKeyMismatch");
        }

        if (request.CardRows is not { } cardRows)
        {
            return FailConfig(ErrorCode.ValidationFailed, "CardRowsRequired");
        }

        if (!IsValidCardRows(cardRows))
        {
            return FailConfig(ErrorCode.ValidationFailed, "CardRowsOutOfRange");
        }

        var outcome = await ApplyTerminalCardRowsAsync(terminalId, cardRows, "Terminal", now, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            CardRowsApplyOutcome.NotFound => FailConfig(ErrorCode.Unauthorized, "TerminalNotFound"),
            CardRowsApplyOutcome.ConstraintViolation => FailConfig(ErrorCode.ValidationFailed, $"ConstraintViolation:TerminalUid={FormatGuid(terminalId)}"),
            _ => OkConfig(terminalId),
        };
    }

    /// <summary>
    /// 窄写排序方式（屏端入口 <c>PUT /api/Terminal/{terminalId}/SortMode</c>）：作业屏无管理端会话，
    /// 凭终端 <c>deviceKey</c> 写本屏 <c>TerminalConfig.TableView_SortMode</c> / <c>ItemView_SortMode</c>
    /// 两列（各自可选、至少带一个；鉴权链与 <c>CardRows</c> 同口径，设计 sort-modes §4.3）。
    /// </summary>
    /// <remarks>
    /// 判定顺序（严格照此，不得调换）：快照存在性（401 <c>UNAUTHORIZED</c> <c>TerminalNotFound</c>）→
    /// 启用（403 <c>TERMINAL_DISABLED</c>）→ <c>deviceKey</c>（未配置放行；否则请求头 <c>X-Kds-DeviceKey</c> 必须
    /// <see cref="StringComparison.Ordinal"/> 相等，缺失/空白/不等 → 401 <c>UNAUTHORIZED</c> <c>DeviceKeyMismatch</c>）→
    /// 两字段都缺失 / <see langword="null"/> / 空白（400 <c>VALIDATION_FAILED</c> <c>SortModeRequired</c>）→
    /// TableView 取值非法（5 值内；空白 = 未提供）→ 400 <c>SortModeInvalid</c> →
    /// ItemView 取值非法（6 值 + 旧别名 <c>TableFirst</c>；空白 = 未提供）→ 400 <c>SortModeInvalid</c>
    /// （序 5/6 在写库前完成：任一非法则两列都不写、不递增、不重载、不推送）→
    /// 共享写路径（<c>UpdatedBy="Terminal"</c>，幂等按归一侧比）。成功返回刷新后快照的 <see cref="TerminalConfigResponse"/>。
    /// </remarks>
    /// <param name="terminalId">终端 <c>Uid</c>（即本屏）。</param>
    /// <param name="request">排序方式（两字段各自可选、至少带一个非空值）。</param>
    /// <param name="deviceKeyHeader">请求头 <c>X-Kds-DeviceKey</c> 原值（缺失 = <see langword="null"/>）。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<TerminalConfigResponse>> UpdateTerminalSortModeFromScreenAsync(
        Guid terminalId,
        TerminalSortModeRequest request,
        string? deviceKeyHeader,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!snapshot.TryGetTerminal(terminalId, out var terminal))
        {
            logger.LogWarning("屏端写 SortMode 拒绝：terminalId={TerminalId} 不存在", terminalId);
            return FailConfig(ErrorCode.Unauthorized, "TerminalNotFound");
        }

        if (!terminal.IsEnabled)
        {
            logger.LogWarning("屏端写 SortMode 拒绝：terminalId={TerminalId} 已停用", terminalId);
            return FailConfig(ErrorCode.TerminalDisabled);
        }

        if (!string.IsNullOrWhiteSpace(terminal.DeviceKey)
            && (string.IsNullOrWhiteSpace(deviceKeyHeader)
                || !string.Equals(terminal.DeviceKey, deviceKeyHeader, StringComparison.Ordinal)))
        {
            logger.LogWarning("屏端写 SortMode 拒绝：terminalId={TerminalId} 的 deviceKey 不匹配", terminalId);
            return FailConfig(ErrorCode.Unauthorized, "DeviceKeyMismatch");
        }

        // 空白串视为未提供（不改该列）；两字段都未提供 → SortModeRequired
        var hasTable = !string.IsNullOrWhiteSpace(request.TableView_SortMode);
        var hasItem = !string.IsNullOrWhiteSpace(request.ItemView_SortMode);
        if (!hasTable && !hasItem)
        {
            return FailConfig(ErrorCode.ValidationFailed, "SortModeRequired");
        }

        string? tableMode = null;
        if (hasTable)
        {
            if (!SortModes.TryNormalizeTableView(request.TableView_SortMode, out var normalizedTable))
            {
                return FailConfig(ErrorCode.ValidationFailed, "SortModeInvalid");
            }

            tableMode = normalizedTable;
        }

        string? itemMode = null;
        if (hasItem)
        {
            if (!SortModes.TryNormalizeItemView(request.ItemView_SortMode, out var normalizedItem))
            {
                return FailConfig(ErrorCode.ValidationFailed, "SortModeInvalid");
            }

            itemMode = normalizedItem;
        }

        var outcome = await ApplyTerminalSortModeAsync(terminalId, tableMode, itemMode, "Terminal", now, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            CardRowsApplyOutcome.NotFound => FailConfig(ErrorCode.Unauthorized, "TerminalNotFound"),
            CardRowsApplyOutcome.ConstraintViolation => FailConfig(ErrorCode.ValidationFailed, $"ConstraintViolation:TerminalUid={FormatGuid(terminalId)}"),
            _ => OkConfig(terminalId),
        };
    }

    /// <summary>
    /// 排序方式共享写路径（管理端 / 屏端唯一一份实现）：<paramref name="tableMode"/> / <paramref name="itemMode"/>
    /// 为 <see langword="null"/> 表示该列不改。逐列与「归一侧的库值」比（库内旧串 <c>TableFirst</c> + 请求 <c>TableOrder</c> = 不变）：
    /// 两列都不变 → 幂等（不写库 / 不递增 / 不重载 / 不推送）；任一列变化 → 只写变化列 + <c>ConfigVersion + 1</c> 一次 →
    /// <see cref="ReloadProjectionAsync"/> → <see cref="PushConfigChangedAsync"/>（只推本终端组）；不写 <c>OperationLog</c>。
    /// </summary>
    private async Task<CardRowsApplyOutcome> ApplyTerminalSortModeAsync(
        Guid uid,
        string? tableMode,
        string? itemMode,
        string updatedBy,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var entity = await db.TerminalConfigs
            .FirstOrDefaultAsync(x => x.Uid == uid && !x.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (entity is null)
        {
            return CardRowsApplyOutcome.NotFound;
        }

        // 幂等按「归一侧」比：库内旧串（TableFirst / 空白脏值 / 大小写差异）不因同义请求而被回写
        var tableChanged = tableMode is not null
            && !string.Equals(SortModes.NormalizeTableView(entity.TableView_SortMode), tableMode, StringComparison.Ordinal);
        var itemChanged = itemMode is not null
            && !string.Equals(SortModes.NormalizeItemView(entity.ItemView_SortMode), itemMode, StringComparison.Ordinal);
        if (!tableChanged && !itemChanged)
        {
            return CardRowsApplyOutcome.Unchanged;
        }

        if (tableChanged)
        {
            entity.TableView_SortMode = tableMode!;
        }

        if (itemChanged)
        {
            entity.ItemView_SortMode = itemMode!;
        }

        entity.ConfigVersion += 1;
        entity.UpdatedAt = TruncateToSeconds(now);
        entity.UpdatedBy = updatedBy;
        if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
        {
            return CardRowsApplyOutcome.ConstraintViolation;
        }

        await ReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);
        await PushConfigChangedAsync(uid, cancellationToken).ConfigureAwait(false);
        return CardRowsApplyOutcome.Applied;
    }

    /// <summary>
    /// 每卡行数共享写路径（管理端 / 屏端唯一一份实现）：值变化才写库 + <c>ConfigVersion + 1</c> →
    /// <see cref="ReloadProjectionAsync"/> → <see cref="PushConfigChangedAsync"/>（只推 <c>terminal:{uid:N}</c> 组）；
    /// 同值幂等（不写库 / 不递增 / 不重载 / 不推送）。调用方随后从刷新后快照读响应。
    /// </summary>
    private async Task<CardRowsApplyOutcome> ApplyTerminalCardRowsAsync(
        Guid uid,
        int cardRows,
        string updatedBy,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var entity = await db.TerminalConfigs
            .FirstOrDefaultAsync(x => x.Uid == uid && !x.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (entity is null)
        {
            return CardRowsApplyOutcome.NotFound;
        }

        if (entity.CardRows == cardRows)
        {
            // 幂等：值未变化时不写库、不递增、不重载投影、不推送
            return CardRowsApplyOutcome.Unchanged;
        }

        entity.CardRows = cardRows;
        entity.ConfigVersion += 1;
        entity.UpdatedAt = TruncateToSeconds(now);
        entity.UpdatedBy = updatedBy;
        if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
        {
            return CardRowsApplyOutcome.ConstraintViolation;
        }

        await ReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);
        await PushConfigChangedAsync(uid, cancellationToken).ConfigureAwait(false);
        return CardRowsApplyOutcome.Applied;
    }

    /// <summary>停用屏（<c>DELETE /api/Admin/terminals/{uid}</c>）：软删（<c>IsEnabled=false</c>）。</summary>
    /// <param name="uid">终端 <c>Uid</c>。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<AdminTerminalDto>>> DisableTerminalAsync(
        Guid uid,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var entity = await db.TerminalConfigs
            .FirstOrDefaultAsync(x => x.Uid == uid && !x.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (entity is null)
        {
            return Fail(ErrorCode.ValidationFailed, $"TerminalNotFound:{FormatGuid(uid)}");
        }

        if (entity.IsEnabled)
        {
            entity.IsEnabled = false;
            entity.ConfigVersion += 1;
            entity.UpdatedAt = TruncateToSeconds(now);
            entity.UpdatedBy = OperatorName;
            if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
            {
                return Fail(ErrorCode.ValidationFailed, $"ConstraintViolation:TerminalUid={FormatGuid(uid)}");
            }
        }

        await ReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);
        return OkTerminal(uid);
    }

    /// <summary>新建档口（<c>POST /api/Admin/stations</c>）。</summary>
    /// <param name="request">整块档口配置（含 D1 反选规则三列）。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<AdminStationDto>>> CreateStationAsync(
        AdminStationRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var parsed = await ParseStationAsync(request, excludeUid: null, storeId, cancellationToken).ConfigureAwait(false);
        if (parsed.Error is not null)
        {
            return FailStation(ErrorCode.ValidationFailed, parsed.Error);
        }

        var fields = parsed.Fields!;
        var timestamp = TruncateToSeconds(now);
        var uid = Guid.NewGuid();
        db.Stations.Add(new Station
        {
            Uid = uid,
            StoreId = storeId,
            StationCode = fields.StationCode,
            Name = fields.Name,
            SortOrder = fields.SortOrder,
            IncludeTypeIds = fields.IncludeTypeIds,
            ExcludeItemIds = fields.ExcludeItemIds,
            IncludeItemIds = fields.IncludeItemIds,
            IsEnabled = fields.IsEnabled,
            EnableVoice = true,
            CreatedAt = timestamp,
            CreatedBy = OperatorName,
            UpdatedAt = timestamp,
            UpdatedBy = OperatorName,
            IsDeleted = false,
        });

        if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
        {
            return FailStation(ErrorCode.ValidationFailed, $"ConstraintViolation:StationCode={fields.StationCode}");
        }

        await ReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);
        return OkStation(uid);
    }

    /// <summary>更新档口（<c>PUT /api/Admin/stations/{uid}</c>）：整块覆盖（编码/名称/反选规则/排序/启用）。</summary>
    /// <param name="uid">档口 <c>Uid</c>。</param>
    /// <param name="request">整块档口配置。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<AdminStationDto>>> UpdateStationAsync(
        Guid uid,
        AdminStationRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var entity = await db.Stations
            .FirstOrDefaultAsync(x => x.Uid == uid && !x.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (entity is null)
        {
            return FailStation(ErrorCode.ValidationFailed, $"StationNotFound:{FormatGuid(uid)}");
        }

        var parsed = await ParseStationAsync(request, excludeUid: uid, entity.StoreId, cancellationToken).ConfigureAwait(false);
        if (parsed.Error is not null)
        {
            return FailStation(ErrorCode.ValidationFailed, parsed.Error);
        }

        var fields = parsed.Fields!;
        entity.StationCode = fields.StationCode;
        entity.Name = fields.Name;
        entity.SortOrder = fields.SortOrder;
        entity.IncludeTypeIds = fields.IncludeTypeIds;
        entity.ExcludeItemIds = fields.ExcludeItemIds;
        entity.IncludeItemIds = fields.IncludeItemIds;
        entity.IsEnabled = fields.IsEnabled;
        entity.UpdatedAt = TruncateToSeconds(now);
        entity.UpdatedBy = OperatorName;

        if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
        {
            return FailStation(ErrorCode.ValidationFailed, $"ConstraintViolation:StationCode={fields.StationCode}");
        }

        await ReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);
        return OkStation(uid);
    }

    /// <summary>停用档口（<c>DELETE /api/Admin/stations/{uid}</c>）：软删（<c>IsEnabled=false</c>）。</summary>
    /// <param name="uid">档口 <c>Uid</c>。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<AdminStationDto>>> DisableStationAsync(
        Guid uid,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var entity = await db.Stations
            .FirstOrDefaultAsync(x => x.Uid == uid && !x.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (entity is null)
        {
            return FailStation(ErrorCode.ValidationFailed, $"StationNotFound:{FormatGuid(uid)}");
        }

        if (entity.IsEnabled)
        {
            entity.IsEnabled = false;
            entity.UpdatedAt = TruncateToSeconds(now);
            entity.UpdatedBy = OperatorName;
            if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
            {
                return FailStation(ErrorCode.ValidationFailed, $"ConstraintViolation:StationUid={FormatGuid(uid)}");
            }
        }

        await ReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);
        return OkStation(uid);
    }

    /// <summary>新建桌台（<c>POST /api/Admin/tables</c>）。</summary>
    /// <param name="request">整块桌台配置。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<AdminTableDto>>> CreateTableAsync(
        AdminTableRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var parsed = await ParseTableAsync(request, excludeUid: null, storeId, cancellationToken).ConfigureAwait(false);
        if (parsed.Error is not null)
        {
            return FailTable(parsed.ErrorCode, parsed.Error);
        }

        var fields = parsed.Fields!;
        var timestamp = TruncateToSeconds(now);
        var uid = Guid.NewGuid();
        db.DiningTables.Add(new DiningTable
        {
            Uid = uid,
            StoreId = storeId,
            ExternalTableId = null,
            TableCode = fields.TableCode,
            TableName = BuildLocalizedName(fields.TableName, snapshot.Store.MainLang),
            AreaName = fields.AreaName,
            SeatCount = fields.SeatCount,
            SortOrder = fields.SortOrder,
            IsEnabled = fields.IsEnabled,
            IsAutoCreated = false,
            CreatedAt = timestamp,
            CreatedBy = OperatorName,
            UpdatedAt = timestamp,
            UpdatedBy = OperatorName,
            IsDeleted = false,
        });

        if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
        {
            return FailTable(ErrorCode.DuplicateTableCode, $"ConstraintViolation:TableCode={fields.TableCode}");
        }

        await ReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);
        return OkTable(uid);
    }

    /// <summary>更新桌台（<c>PUT /api/Admin/tables/{uid}</c>）：整块覆盖。</summary>
    /// <param name="uid">桌台 <c>Uid</c>。</param>
    /// <param name="request">整块桌台配置。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<AdminTableDto>>> UpdateTableAsync(
        Guid uid,
        AdminTableRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var entity = await db.DiningTables
            .FirstOrDefaultAsync(x => x.Uid == uid && !x.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (entity is null)
        {
            return FailTable(ErrorCode.ValidationFailed, $"TableNotFound:{FormatGuid(uid)}");
        }

        var parsed = await ParseTableAsync(request, excludeUid: uid, entity.StoreId, cancellationToken).ConfigureAwait(false);
        if (parsed.Error is not null)
        {
            return FailTable(parsed.ErrorCode, parsed.Error);
        }

        var fields = parsed.Fields!;
        entity.TableCode = fields.TableCode;
        entity.TableName = BuildLocalizedName(fields.TableName, snapshot.Store.MainLang);
        entity.AreaName = fields.AreaName;
        entity.SeatCount = fields.SeatCount;
        entity.SortOrder = fields.SortOrder;
        entity.IsEnabled = fields.IsEnabled;
        entity.IsAutoCreated = false;
        entity.UpdatedAt = TruncateToSeconds(now);
        entity.UpdatedBy = OperatorName;

        if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
        {
            return FailTable(ErrorCode.DuplicateTableCode, $"ConstraintViolation:TableCode={fields.TableCode}");
        }

        await ReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);
        return OkTable(uid);
    }

    /// <summary>停用桌台（<c>DELETE /api/Admin/tables/{uid}</c>）：软删（<c>IsEnabled=false</c>）。</summary>
    /// <param name="uid">桌台 <c>Uid</c>。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<AdminTableDto>>> DisableTableAsync(
        Guid uid,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var entity = await db.DiningTables
            .FirstOrDefaultAsync(x => x.Uid == uid && !x.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (entity is null)
        {
            return FailTable(ErrorCode.ValidationFailed, $"TableNotFound:{FormatGuid(uid)}");
        }

        if (entity.IsEnabled)
        {
            entity.IsEnabled = false;
            entity.UpdatedAt = TruncateToSeconds(now);
            entity.UpdatedBy = OperatorName;
            if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
            {
                return FailTable(ErrorCode.ValidationFailed, $"ConstraintViolation:TableUid={FormatGuid(uid)}");
            }
        }

        await ReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);
        return OkTable(uid);
    }

    /// <summary>新建品项（<c>POST /api/Admin/dishes</c>）。</summary>
    /// <param name="request">整块品项配置（含多语言名与菜品档口）。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<AdminDishDto>>> CreateDishAsync(
        AdminDishRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var parsed = await ParseDishAsync(request, excludeUid: null, storeId, cancellationToken).ConfigureAwait(false);
        if (parsed.Error is not null)
        {
            return FailDish(parsed.ErrorCode, parsed.Error);
        }

        var fields = parsed.Fields!;
        var timestamp = TruncateToSeconds(now);
        var uid = Guid.NewGuid();
        db.DishItems.Add(new DishItem
        {
            Uid = uid,
            StoreId = storeId,
            ItemCode = fields.ItemCode,
            ItemName = fields.LocalizedName,
            DishTypeId = fields.DishTypeId,
            SaleMode = fields.SaleMode,
            QtyStep = fields.QtyStep,
            Unit = fields.Unit,
            TotalTimeoutSeconds = fields.TotalTimeoutSeconds,
            IsEnabled = fields.IsEnabled,
            SortOrder = fields.SortOrder,
            IsSoldOut = false,
            CreatedAt = timestamp,
            CreatedBy = OperatorName,
            UpdatedAt = timestamp,
            UpdatedBy = OperatorName,
            IsDeleted = false,
        });

        await ApplyDishStationBindingsAsync(storeId, uid, fields.StationIds, timestamp, cancellationToken)
            .ConfigureAwait(false);

        if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
        {
            return FailDish(ErrorCode.ValidationFailed, $"ConstraintViolation:ItemCode={fields.ItemCode}");
        }

        await ReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);
        return OkDish(uid);
    }

    /// <summary>更新品项（<c>PUT /api/Admin/dishes/{uid}</c>）：整块覆盖（沽清状态保留现值）。</summary>
    /// <param name="uid">品项 <c>Uid</c>。</param>
    /// <param name="request">整块品项配置。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<AdminDishDto>>> UpdateDishAsync(
        Guid uid,
        AdminDishRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var entity = await db.DishItems
            .FirstOrDefaultAsync(x => x.Uid == uid && !x.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (entity is null)
        {
            return FailDish(ErrorCode.ValidationFailed, $"DishNotFound:{FormatGuid(uid)}");
        }

        var parsed = await ParseDishAsync(request, excludeUid: uid, entity.StoreId, cancellationToken).ConfigureAwait(false);
        if (parsed.Error is not null)
        {
            return FailDish(parsed.ErrorCode, parsed.Error);
        }

        var fields = parsed.Fields!;
        var timestamp = TruncateToSeconds(now);
        entity.ItemCode = fields.ItemCode;
        entity.ItemName = fields.LocalizedName;
        entity.DishTypeId = fields.DishTypeId;
        entity.SaleMode = fields.SaleMode;
        entity.QtyStep = fields.QtyStep;
        entity.Unit = fields.Unit;
        entity.TotalTimeoutSeconds = fields.TotalTimeoutSeconds;
        entity.SortOrder = fields.SortOrder;
        entity.IsEnabled = fields.IsEnabled;
        entity.UpdatedAt = timestamp;
        entity.UpdatedBy = OperatorName;

        await ApplyDishStationBindingsAsync(entity.StoreId, uid, fields.StationIds, timestamp, cancellationToken)
            .ConfigureAwait(false);

        if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
        {
            return FailDish(ErrorCode.ValidationFailed, $"ConstraintViolation:ItemCode={fields.ItemCode}");
        }

        await ReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);
        return OkDish(uid);
    }

    /// <summary>停用品项（<c>DELETE /api/Admin/dishes/{uid}</c>）：软删（<c>IsEnabled=false</c>）。</summary>
    /// <param name="uid">品项 <c>Uid</c>。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<AdminDishDto>>> DisableDishAsync(
        Guid uid,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var entity = await db.DishItems
            .FirstOrDefaultAsync(x => x.Uid == uid && !x.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (entity is null)
        {
            return FailDish(ErrorCode.ValidationFailed, $"DishNotFound:{FormatGuid(uid)}");
        }

        if (entity.IsEnabled)
        {
            entity.IsEnabled = false;
            entity.UpdatedAt = TruncateToSeconds(now);
            entity.UpdatedBy = OperatorName;
            if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
            {
                return FailDish(ErrorCode.ValidationFailed, $"ConstraintViolation:ItemUid={FormatGuid(uid)}");
            }
        }

        await ReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);
        return OkDish(uid);
    }

    /// <summary>
    /// 菜品档口绑定：DishItem 无档口列（PRD 07 §9.5），按 D1 口径写各档口 <c>IncludeItemIds</c> 白名单：
    /// 目标档口加入本菜品 Uid，其余档口移除；<c>ExcludeItemIds</c> 黑名单不动（D1 黑名单优先）。
    /// </summary>
    private async Task ApplyDishStationBindingsAsync(
        string storeId,
        Guid dishUid,
        IReadOnlyList<Guid> targetStationIds,
        DateTimeOffset timestamp,
        CancellationToken cancellationToken)
    {
        var stations = await db.Stations
            .Where(x => x.StoreId == storeId && !x.IsDeleted)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var targets = new HashSet<Guid>(targetStationIds);
        foreach (var station in stations)
        {
            var ids = ParseGuidCsv(station.IncludeItemIds);
            bool changed;
            if (targets.Contains(station.Uid))
            {
                if (ids.Contains(dishUid))
                {
                    continue;
                }

                ids.Add(dishUid);
                changed = true;
            }
            else
            {
                changed = ids.Remove(dishUid);
            }

            if (!changed)
            {
                continue;
            }

            station.IncludeItemIds = FormatGuidCsv(ids);
            station.UpdatedAt = timestamp;
            station.UpdatedBy = OperatorName;
        }
    }

    private async Task<ParseResult<ParsedTable>> ParseTableAsync(
        AdminTableRequest request,
        Guid? excludeUid,
        string storeId,
        CancellationToken cancellationToken)
    {
        var code = request.TableCode?.Trim();
        if (string.IsNullOrEmpty(code))
        {
            return ParseResult<ParsedTable>.Fail("TableCodeRequired");
        }

        if (code.Length > TableCodeMaxLength)
        {
            return ParseResult<ParsedTable>.Fail($"TableCodeTooLong:{TableCodeMaxLength}");
        }

        var name = request.TableName?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return ParseResult<ParsedTable>.Fail("TableNameRequired");
        }

        if (name.Length > TableNameMaxLength)
        {
            return ParseResult<ParsedTable>.Fail($"TableNameTooLong:{TableNameMaxLength}");
        }

        var area = request.AreaName?.Trim();
        if (string.IsNullOrEmpty(area))
        {
            area = null;
        }
        else
        {
            if (area.Contains(',', StringComparison.Ordinal))
            {
                return ParseResult<ParsedTable>.Fail("AreaNameContainsComma");
            }

            if (area.Length > AreaNameMaxLength)
            {
                return ParseResult<ParsedTable>.Fail($"AreaNameTooLong:{AreaNameMaxLength}");
            }
        }

        if (request.SeatCount is { } seats && seats <= 0)
        {
            return ParseResult<ParsedTable>.Fail($"InvalidSeatCount:{seats}");
        }

        var duplicate = excludeUid is { } uid
            ? await db.DiningTables
                .AnyAsync(x => x.StoreId == storeId && x.TableCode == code && x.Uid != uid, cancellationToken)
                .ConfigureAwait(false)
            : await db.DiningTables
                .AnyAsync(x => x.StoreId == storeId && x.TableCode == code, cancellationToken)
                .ConfigureAwait(false);
        if (duplicate)
        {
            return ParseResult<ParsedTable>.Fail(ErrorCode.DuplicateTableCode, $"DuplicateTableCode:{code}");
        }

        return ParseResult<ParsedTable>.Ok(new ParsedTable(
            code, name, area, request.SeatCount, request.SortOrder, request.IsEnabled));
    }

    private async Task<ParseResult<ParsedDish>> ParseDishAsync(
        AdminDishRequest request,
        Guid? excludeUid,
        string storeId,
        CancellationToken cancellationToken)
    {
        var code = (request.ItemCode ?? request.DishItemCode)?.Trim();
        if (string.IsNullOrEmpty(code))
        {
            return ParseResult<ParsedDish>.Fail("DishItemCodeRequired");
        }

        if (code.Length > DishItemCodeMaxLength)
        {
            return ParseResult<ParsedDish>.Fail($"DishItemCodeTooLong:{DishItemCodeMaxLength}");
        }

        var mainLang = string.IsNullOrWhiteSpace(snapshot.Store.MainLang) ? "zh-CN" : snapshot.Store.MainLang;
        if (!TryBuildLocalizedNames(request.Name ?? request.ItemName, request.Names, mainLang, out var localizedName, out var nameError))
        {
            return ParseResult<ParsedDish>.Fail(nameError!);
        }

        var saleMode = request.SaleMode ?? SaleMode.ByPiece;
        if (!Enum.IsDefined(saleMode))
        {
            return ParseResult<ParsedDish>.Fail($"InvalidSaleMode:{saleMode}");
        }

        if (request.QtyStep <= 0m)
        {
            return ParseResult<ParsedDish>.Fail($"InvalidQtyStep:{request.QtyStep.ToString(CultureInfo.InvariantCulture)}");
        }

        var unit = request.Unit?.Trim();
        if (string.IsNullOrEmpty(unit))
        {
            unit = null;
        }
        else if (unit.Length > DishUnitMaxLength)
        {
            return ParseResult<ParsedDish>.Fail($"UnitTooLong:{DishUnitMaxLength}");
        }

        if (request.TotalTimeoutSeconds is { } timeout && timeout <= 0)
        {
            return ParseResult<ParsedDish>.Fail($"InvalidTotalTimeoutSeconds:{timeout}");
        }

        if (request.DishTypeId is { } typeId)
        {
            var typeExists = await db.DishTypes
                .AnyAsync(x => x.Uid == typeId && x.StoreId == storeId && !x.IsDeleted, cancellationToken)
                .ConfigureAwait(false);
            if (!typeExists)
            {
                return ParseResult<ParsedDish>.Fail($"DishTypeNotFound:{FormatGuid(typeId)}");
            }
        }

        var stationIds = NormalizeIds(request.StationIds);
        if (stationIds.Count > 0)
        {
            var foundStations = await db.Stations
                .Where(x => !x.IsDeleted && x.StoreId == storeId && stationIds.Contains(x.Uid))
                .Select(x => x.Uid)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            var missing = stationIds.Where(id => !foundStations.Contains(id)).ToList();
            if (missing.Count > 0)
            {
                return ParseResult<ParsedDish>.Fail($"StationNotFound:{FormatGuid(missing[0])}");
            }
        }

        var duplicate = excludeUid is { } uid
            ? await db.DishItems
                .AnyAsync(x => x.StoreId == storeId && x.ItemCode == code && x.Uid != uid, cancellationToken)
                .ConfigureAwait(false)
            : await db.DishItems
                .AnyAsync(x => x.StoreId == storeId && x.ItemCode == code, cancellationToken)
                .ConfigureAwait(false);
        if (duplicate)
        {
            return ParseResult<ParsedDish>.Fail($"DuplicateDishItemCode:{code}");
        }

        return ParseResult<ParsedDish>.Ok(new ParsedDish(
            code,
            localizedName,
            request.DishTypeId,
            saleMode,
            request.QtyStep,
            unit,
            request.TotalTimeoutSeconds,
            request.SortOrder,
            request.IsEnabled,
            stationIds));
    }

    private static bool TryBuildLocalizedNames(
        string? primaryName,
        IReadOnlyDictionary<string, string>? names,
        string mainLang,
        out string localizedJson,
        out string? error)
    {
        localizedJson = string.Empty;
        error = null;
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (names is not null)
        {
            foreach (var pair in names)
            {
                var lang = pair.Key?.Trim();
                var text = pair.Value?.Trim();
                if (string.IsNullOrEmpty(lang) || string.IsNullOrEmpty(text))
                {
                    continue;
                }

                map[lang] = text;
            }
        }

        var primary = primaryName?.Trim();
        if (!string.IsNullOrEmpty(primary))
        {
            map[mainLang] = primary;
        }

        if (map.Count == 0)
        {
            error = "DishItemNameRequired";
            return false;
        }

        if (map.Values.Any(value => value.Length > DishNameMaxLength))
        {
            error = $"DishItemNameTooLong:{DishNameMaxLength}";
            return false;
        }

        localizedJson = JsonSerializer.Serialize(map, LocalizedTextWriteOptions);
        return true;
    }

    private static string BuildLocalizedName(string name, string? mainLang)
    {
        var lang = string.IsNullOrWhiteSpace(mainLang) ? "zh-CN" : mainLang;
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal) { [lang] = name };
        return JsonSerializer.Serialize(map, LocalizedTextWriteOptions);
    }

    private static List<Guid> ParseGuidCsv(string? csv)
    {
        var result = new List<Guid>();
        if (string.IsNullOrWhiteSpace(csv))
        {
            return result;
        }

        var seen = new HashSet<Guid>();
        foreach (var token in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Guid.TryParse(token, CultureInfo.InvariantCulture, out var id) && id != Guid.Empty && seen.Add(id))
            {
                result.Add(id);
            }
        }

        return result;
    }

    private static string? FormatGuidCsv(IReadOnlyList<Guid> ids)
        => ids.Count == 0 ? null : "," + string.Join(",", ids.Select(FormatGuid)) + ",";

    /// <summary>
    /// 推送 <c>ConfigChanged</c>（PRD 08 §10.5）：**只推本终端组** <c>terminal:{uid:N}</c>，不广播其它屏。
    /// 推送异常只记警告、不使写入失败（屏端下一次全量 <c>refresh()</c> / 重连会重拉 <c>/Config</c> 兜底）。
    /// </summary>
    private async Task PushConfigChangedAsync(Guid terminalId, CancellationToken cancellationToken)
    {
        if (!snapshot.TryGetTerminal(terminalId, out var terminal) || !terminal.IsEnabled)
        {
            return;
        }

        try
        {
            await hub.Clients.Group(KdsHub.GroupFor(terminal.Uid))
                .SendAsync(
                    "ConfigChanged",
                    new ConfigChangedDto(
                        terminal.Uid,
                        terminal.ConfigVersion,
                        terminal.EnableScreenWindowControls,
                        terminal.CardRows,
                        terminal.EnableVoice,
                        terminal.EnableCall,
                        terminal.CallRepeatCount,
                        terminal.VoiceConflictPolicy,
                        terminal.TableViewSortMode,
                        terminal.ItemViewSortMode),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "推送 ConfigChanged 失败：terminalId={TerminalId}", terminalId);
        }
    }

    /// <summary>整块重载投影并重置 Revision 环缓冲基线（与 <c>PosEventService</c> 资料同步同一机制）。</summary>
    private async Task ReloadProjectionAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var data = await SnapshotLoader.LoadAsync(db, now, cancellationToken).ConfigureAwait(false);
        snapshot.Load(data);
        journal.Reset(snapshot.Revision);
    }

    /// <summary>写库：唯一索引兜底命中时清跟踪器并返回失败（不抛异常，E3）。</summary>
    private async Task<bool> TrySaveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return false;
        }
    }

    private ApiOutcome<AdminWriteResponse<AdminTerminalDto>> OkTerminal(Guid uid)
    {
        var item = query.GetTerminals().Items.FirstOrDefault(x => x.Uid == uid);
        return item is null
            ? Fail(ErrorCode.InternalError, $"TerminalNotInSnapshot:{FormatGuid(uid)}")
            : ApiOutcome<AdminWriteResponse<AdminTerminalDto>>.Ok(
                new AdminWriteResponse<AdminTerminalDto>(ErrorCode.Ok.ToWireName(), item));
    }

    /// <summary>屏端写响应：读刷新后的内存快照（<c>GET .../Config</c> 同形，0 查库）。</summary>
    private ApiOutcome<TerminalConfigResponse> OkConfig(Guid uid)
    {
        if (!snapshot.TryGetTerminal(uid, out var terminal))
        {
            return FailConfig(ErrorCode.Unauthorized, "TerminalNotFound");
        }

        var store = snapshot.Store;
        return ApiOutcome<TerminalConfigResponse>.Ok(new TerminalConfigResponse(
            ErrorCode.Ok.ToWireName(),
            terminal.Uid,
            terminal.ConfigVersion,
            terminal.IsEnabled,
            terminal.EnableScreenWindowControls,
            terminal.CardRows,
            terminal.EnableOperate,
            string.IsNullOrWhiteSpace(store.SoldOutMode) ? "PosConfirm" : store.SoldOutMode,
            true,
            true,
            terminal.EnableCall,
            terminal.EnableVoice,
            terminal.CurrentLang,
            terminal.CallRepeatCount,
            VoiceOutputModes.Normalize(store.VoiceOutput),
            store.VoiceTerminalId,
            terminal.VoiceConflictPolicy,
            terminal.TableViewSortMode,
            terminal.ItemViewSortMode));
    }

    private static ApiOutcome<TerminalConfigResponse> FailConfig(ErrorCode code, string? reason = null)
        => ApiOutcome<TerminalConfigResponse>.Fail(code, reason);

    private static ApiOutcome<AdminWriteResponse<AdminStoreVoiceDto>> OkStoreVoice(string voiceOutput, Guid? voiceTerminalId)
        => ApiOutcome<AdminWriteResponse<AdminStoreVoiceDto>>.Ok(
            new AdminWriteResponse<AdminStoreVoiceDto>(
                ErrorCode.Ok.ToWireName(),
                new AdminStoreVoiceDto(voiceOutput, voiceTerminalId)));

    private static ApiOutcome<AdminWriteResponse<AdminStoreVoiceDto>> FailStoreVoice(ErrorCode code, string reason)
        => ApiOutcome<AdminWriteResponse<AdminStoreVoiceDto>>.Fail(code, reason);

    /// <summary>每卡行数共享写路径的结果（管理端 / 屏端按各自契约翻译成错误码）。</summary>
    private enum CardRowsApplyOutcome
    {
        /// <summary>值变化已落库、重载投影并推送。</summary>
        Applied,

        /// <summary>同值幂等：不写库 / 不递增 / 不重载 / 不推送。</summary>
        Unchanged,

        /// <summary>库行不存在或已软删（极端竞态）。</summary>
        NotFound,

        /// <summary>唯一约束兜底命中（<c>TrySaveAsync</c> false）。</summary>
        ConstraintViolation,
    }

    private ApiOutcome<AdminWriteResponse<AdminStationDto>> OkStation(Guid uid)
    {
        var item = query.GetStations().Items.FirstOrDefault(x => x.Uid == uid);
        return item is null
            ? FailStation(ErrorCode.InternalError, $"StationNotInSnapshot:{FormatGuid(uid)}")
            : ApiOutcome<AdminWriteResponse<AdminStationDto>>.Ok(
                new AdminWriteResponse<AdminStationDto>(ErrorCode.Ok.ToWireName(), item));
    }

    private static ApiOutcome<AdminWriteResponse<AdminTerminalDto>> Fail(ErrorCode code, string reason)
        => ApiOutcome<AdminWriteResponse<AdminTerminalDto>>.Fail(code, reason);

    private static ApiOutcome<AdminWriteResponse<AdminStationDto>> FailStation(ErrorCode code, string reason)
        => ApiOutcome<AdminWriteResponse<AdminStationDto>>.Fail(code, reason);

    private ApiOutcome<AdminWriteResponse<AdminTableDto>> OkTable(Guid uid)
    {
        var item = query.GetTables().Items.FirstOrDefault(x => x.Uid == uid);
        return item is null
            ? FailTable(ErrorCode.InternalError, $"TableNotInSnapshot:{FormatGuid(uid)}")
            : ApiOutcome<AdminWriteResponse<AdminTableDto>>.Ok(
                new AdminWriteResponse<AdminTableDto>(ErrorCode.Ok.ToWireName(), item));
    }

    private ApiOutcome<AdminWriteResponse<AdminDishDto>> OkDish(Guid uid)
    {
        var item = query.GetDishes().Items.FirstOrDefault(x => x.Uid == uid);
        return item is null
            ? FailDish(ErrorCode.InternalError, $"DishNotInSnapshot:{FormatGuid(uid)}")
            : ApiOutcome<AdminWriteResponse<AdminDishDto>>.Ok(
                new AdminWriteResponse<AdminDishDto>(ErrorCode.Ok.ToWireName(), item));
    }

    private static ApiOutcome<AdminWriteResponse<AdminTableDto>> FailTable(ErrorCode code, string reason)
        => ApiOutcome<AdminWriteResponse<AdminTableDto>>.Fail(code, reason);

    private static ApiOutcome<AdminWriteResponse<AdminDishDto>> FailDish(ErrorCode code, string reason)
        => ApiOutcome<AdminWriteResponse<AdminDishDto>>.Fail(code, reason);

    private async Task<string> ResolveStoreIdAsync(CancellationToken cancellationToken)
    {
        var storeId = snapshot.Store.StoreId;
        if (!string.IsNullOrEmpty(storeId))
        {
            return storeId;
        }

        return await db.StoreConfigs
            .OrderBy(x => x.Uid)
            .Select(x => x.StoreId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false) ?? string.Empty;
    }

    /// <summary>终端校验 + 归一化（失败返回 Reason，全部走 <c>VALIDATION_FAILED</c>）。</summary>
    private async Task<ParseResult<ParsedTerminal>> ParseTerminalAsync(
        AdminTerminalRequest request,
        Guid? excludeUid,
        string storeId,
        CancellationToken cancellationToken)
    {
        var code = request.TerminalCode?.Trim();
        if (string.IsNullOrEmpty(code))
        {
            return ParseResult<ParsedTerminal>.Fail("TerminalCodeRequired");
        }

        if (code.Length > TerminalCodeMaxLength)
        {
            return ParseResult<ParsedTerminal>.Fail($"TerminalCodeTooLong:{TerminalCodeMaxLength}");
        }

        var name = request.TerminalName?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return ParseResult<ParsedTerminal>.Fail("TerminalNameRequired");
        }

        if (name.Length > TerminalNameMaxLength)
        {
            return ParseResult<ParsedTerminal>.Fail($"TerminalNameTooLong:{TerminalNameMaxLength}");
        }

        if (request.TerminalType is not { } type || !Enum.IsDefined(type))
        {
            return ParseResult<ParsedTerminal>.Fail("TerminalTypeRequired");
        }

        if (request.CardRows is { } requestedCardRows && !IsValidCardRows(requestedCardRows))
        {
            return ParseResult<ParsedTerminal>.Fail("CardRowsOutOfRange");
        }

        Stage? role = null;
        if (request.Role is { } requestedRole)
        {
            if (!Enum.IsDefined(requestedRole))
            {
                return ParseResult<ParsedTerminal>.Fail($"InvalidRole:{requestedRole}");
            }

            role = requestedRole;
        }

        if (!TryNormalizeStages(request.VisibleStages, out var stagesCsv, out var stageError))
        {
            return ParseResult<ParsedTerminal>.Fail(stageError!);
        }

        // 引用存在性：档口 / 桌台 / 桌台区域（单条查询，循环外）
        var stationIds = NormalizeIds(request.StationIds);
        if (stationIds.Count > 0)
        {
            var foundStations = await db.Stations
                .Where(x => !x.IsDeleted && stationIds.Contains(x.Uid))
                .Select(x => x.Uid)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            var missing = stationIds.Where(id => !foundStations.Contains(id)).ToList();
            if (missing.Count > 0)
            {
                return ParseResult<ParsedTerminal>.Fail($"StationNotFound:{FormatGuid(missing[0])}");
            }
        }

        var tableIds = NormalizeIds(request.TableIds);
        if (tableIds.Count > 0)
        {
            var foundTables = await db.DiningTables
                .Where(x => !x.IsDeleted && tableIds.Contains(x.Uid))
                .Select(x => x.Uid)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            var missing = tableIds.Where(id => !foundTables.Contains(id)).ToList();
            if (missing.Count > 0)
            {
                return ParseResult<ParsedTerminal>.Fail($"TableNotFound:{FormatGuid(missing[0])}");
            }
        }

        var areaNames = NormalizeAreas(request.TableAreaIds);
        if (areaNames.Count > 0)
        {
            var knownAreaList = await db.DiningTables
                .Where(x => !x.IsDeleted && x.AreaName != null)
                .Select(x => x.AreaName!)
                .Distinct()
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            var knownAreas = new HashSet<string>(knownAreaList, StringComparer.OrdinalIgnoreCase);
            var missingArea = areaNames.FirstOrDefault(area => !knownAreas.Contains(area));
            if (missingArea is not null)
            {
                return ParseResult<ParsedTerminal>.Fail($"TableAreaNotFound:{missingArea}");
            }
        }

        // 编码唯一（含已停用的行：DB 唯一索引不按 IsEnabled 过滤）
        var duplicate = excludeUid is { } uid
            ? await db.TerminalConfigs
                .AnyAsync(x => x.StoreId == storeId && x.TerminalCode == code && x.Uid != uid, cancellationToken)
                .ConfigureAwait(false)
            : await db.TerminalConfigs
                .AnyAsync(x => x.StoreId == storeId && x.TerminalCode == code, cancellationToken)
                .ConfigureAwait(false);
        if (duplicate)
        {
            return ParseResult<ParsedTerminal>.Fail($"DuplicateTerminalCode:{code}");
        }

        return ParseResult<ParsedTerminal>.Ok(new ParsedTerminal(
            code,
            name,
            type,
            role,
            stagesCsv,
            FormatGuidList(stationIds),
            FormatGuidList(tableIds),
            areaNames.Count == 0 ? null : string.Join(",", areaNames),
            request.EnableOperate,
            request.IsEnabled,
            request.CardRows));
    }

    /// <summary>档口校验 + 归一化（失败返回 Reason，全部走 <c>VALIDATION_FAILED</c>）。</summary>
    private async Task<ParseResult<ParsedStation>> ParseStationAsync(
        AdminStationRequest request,
        Guid? excludeUid,
        string storeId,
        CancellationToken cancellationToken)
    {
        var code = request.StationCode?.Trim();
        if (string.IsNullOrEmpty(code))
        {
            return ParseResult<ParsedStation>.Fail("StationCodeRequired");
        }

        if (code.Length > StationCodeMaxLength)
        {
            return ParseResult<ParsedStation>.Fail($"StationCodeTooLong:{StationCodeMaxLength}");
        }

        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return ParseResult<ParsedStation>.Fail("StationNameRequired");
        }

        var duplicate = excludeUid is { } uid
            ? await db.Stations
                .AnyAsync(x => x.StoreId == storeId && x.StationCode == code && x.Uid != uid, cancellationToken)
                .ConfigureAwait(false)
            : await db.Stations
                .AnyAsync(x => x.StoreId == storeId && x.StationCode == code, cancellationToken)
                .ConfigureAwait(false);
        if (duplicate)
        {
            return ParseResult<ParsedStation>.Fail($"DuplicateStationCode:{code}");
        }

        return ParseResult<ParsedStation>.Ok(new ParsedStation(
            code,
            name,
            request.SortOrder,
            request.IsEnabled,
            FormatGuidList(NormalizeIds(request.IncludeTypeIds)),
            FormatGuidList(NormalizeIds(request.ExcludeItemIds)),
            FormatGuidList(NormalizeIds(request.IncludeItemIds))));
    }

    /// <summary>可见工序：文本列表 → 规范 CSV（枚举数值升序）；非法 token 拒绝，空 = 留空回落角色/类型。</summary>
    private static bool TryNormalizeStages(IReadOnlyList<string>? stages, out string? csv, out string? errorReason)
    {
        csv = null;
        errorReason = null;
        if (stages is null || stages.Count == 0)
        {
            return true;
        }

        var parsed = new SortedSet<Stage>();
        foreach (var token in stages)
        {
            var trimmed = token?.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                continue;
            }

            if (!Enum.TryParse<Stage>(trimmed, ignoreCase: true, out var stage) || !Enum.IsDefined(stage))
            {
                errorReason = $"InvalidStage:{trimmed}";
                return false;
            }

            parsed.Add(stage);
        }

        if (parsed.Count > 0)
        {
            csv = string.Join(",", parsed.Select(stage => stage.ToString()));
        }

        return true;
    }

    private static List<Guid> NormalizeIds(IReadOnlyList<Guid>? ids)
        => ids is null ? [] : [.. ids.Distinct()];

    private static List<string> NormalizeAreas(IReadOnlyList<string>? areas)
    {
        if (areas is null)
        {
            return [];
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var area in areas)
        {
            var trimmed = area?.Trim();
            if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
            {
                result.Add(trimmed);
            }
        }

        return result;
    }

    /// <summary>Id 列表 → DDL 规范格式 <c>,g1,g2,</c>（空 → <see langword="null"/> = 该维不限）。</summary>
    private static string? FormatGuidList(IReadOnlyList<Guid> ids)
    {
        if (ids.Count == 0)
        {
            return null;
        }

        return "," + string.Join(",", ids.Select(FormatGuid)) + ",";
    }

    private static string FormatGuid(Guid id) => id.ToString("D", CultureInfo.InvariantCulture);

    /// <summary>每卡行数合法取值：<c>0</c> = 自动按卡片高度算；<c>1~4</c> = 固定行数。</summary>
    private static bool IsValidCardRows(int cardRows) => cardRows is >= 0 and <= 4;

    /// <summary>本屏重复播报次数合法取值：<c>1~5</c>（设计 voice-screen-playback §4.11）。</summary>
    private static bool IsValidCallRepeatCount(int repeatCount) => repeatCount is >= 1 and <= 5;

    /// <summary>本屏本地打印优先级合法取值：<c>0~100</c>（设计 terminal-direct-printing §5.2）。</summary>
    private static bool IsValidPrintPriority(int printPriority) => printPriority is >= 0 and <= 100;

    /// <summary>写库时间统一秒级精度（双引擎约定）。</summary>
    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var offset = value.Offset;
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(offset);
    }

    private sealed record ParsedTerminal(
        string TerminalCode,
        string TerminalName,
        TerminalType TerminalType,
        Stage? Role,
        string? VisibleStages,
        string? StationIds,
        string? TableIds,
        string? TableAreaIds,
        bool EnableOperate,
        bool IsEnabled,
        int? CardRows);

    private sealed record ParsedStation(
        string StationCode,
        string Name,
        int SortOrder,
        bool IsEnabled,
        string? IncludeTypeIds,
        string? ExcludeItemIds,
        string? IncludeItemIds);

    private sealed record ParsedTable(
        string TableCode,
        string TableName,
        string? AreaName,
        int? SeatCount,
        int SortOrder,
        bool IsEnabled);

    private sealed record ParsedDish(
        string ItemCode,
        string LocalizedName,
        Guid? DishTypeId,
        SaleMode SaleMode,
        decimal QtyStep,
        string? Unit,
        int? TotalTimeoutSeconds,
        int SortOrder,
        bool IsEnabled,
        IReadOnlyList<Guid> StationIds);

    private sealed record ParseResult<T>(T? Fields, string? Error, ErrorCode ErrorCode = ErrorCode.ValidationFailed)
        where T : class
    {
        public static ParseResult<T> Ok(T fields) => new(fields, null);

        public static ParseResult<T> Fail(string error) => new(null, error);

        public static ParseResult<T> Fail(ErrorCode code, string error) => new(null, error, code);
    }
}
