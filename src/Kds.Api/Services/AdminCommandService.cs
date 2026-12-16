namespace Kds.Api.Services;

using System.Globalization;
using Kds.Api.Contracts;
using Kds.Api.Realtime;
using Kds.Api.Snapshot;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// 管理端配置写入服务（<c>POST/PUT/DELETE /api/Admin/terminals|stations</c>）：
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
    AdminQueryService query)
{
    private const string OperatorName = "Admin";
    private const int TerminalCodeMaxLength = 64;
    private const int TerminalNameMaxLength = 200;
    private const int StationCodeMaxLength = 64;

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
            ItemView_SortMode = "TableFirst",
            SingleView_SortMode = "WaitDuration",
            SingleView_HideCancelled = false,
            TableView_SortMode = "TableOrder",
            FixDishPosition = false,
            CardSize = "S",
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
        entity.ConfigVersion += 1;
        entity.UpdatedAt = TruncateToSeconds(now);
        entity.UpdatedBy = OperatorName;

        if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
        {
            return Fail(ErrorCode.ValidationFailed, $"ConstraintViolation:TerminalCode={fields.TerminalCode}");
        }

        await ReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);
        return OkTerminal(uid);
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

    private async Task<Guid> ResolveStoreIdAsync(CancellationToken cancellationToken)
    {
        var storeId = snapshot.Store.StoreId;
        if (storeId != Guid.Empty)
        {
            return storeId;
        }

        return await db.StoreConfigs
            .OrderBy(x => x.Uid)
            .Select(x => x.StoreId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>终端校验 + 归一化（失败返回 Reason，全部走 <c>VALIDATION_FAILED</c>）。</summary>
    private async Task<ParseResult<ParsedTerminal>> ParseTerminalAsync(
        AdminTerminalRequest request,
        Guid? excludeUid,
        Guid storeId,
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
            request.IsEnabled));
    }

    /// <summary>档口校验 + 归一化（失败返回 Reason，全部走 <c>VALIDATION_FAILED</c>）。</summary>
    private async Task<ParseResult<ParsedStation>> ParseStationAsync(
        AdminStationRequest request,
        Guid? excludeUid,
        Guid storeId,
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
        bool IsEnabled);

    private sealed record ParsedStation(
        string StationCode,
        string Name,
        int SortOrder,
        bool IsEnabled,
        string? IncludeTypeIds,
        string? ExcludeItemIds,
        string? IncludeItemIds);

    private sealed record ParseResult<T>(T? Fields, string? Error)
        where T : class
    {
        public static ParseResult<T> Ok(T fields) => new(fields, null);

        public static ParseResult<T> Fail(string error) => new(null, error);
    }
}
