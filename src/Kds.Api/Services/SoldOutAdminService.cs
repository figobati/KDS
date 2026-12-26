namespace Kds.Api.Services;

using System.Globalization;
using System.Text;
using Dapper;
using Kds.Api.Contracts;
using Kds.Api.Realtime;
using Kds.Api.Snapshot;
using Kds.Core;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// 管理端沽清审批流服务（设计 <c>docs/Design/sold-out-void.md</c> §5.1–§5.4）：
/// 列表读（Dapper 分页）+ 审批通过（<c>Requested→Active</c>）+ 恢复售卖（<c>Requested|Active→Ended</c>）。
/// </summary>
/// <remarks>
/// <para>
/// <b>状态机唯一真值</b>：迁移合法性一律引用 <see cref="SoldOutRules.CanApprove"/> / <see cref="SoldOutRules.CanRelease"/>，
/// 本类不散判；<c>DishItem.IsSoldOut</c> 重算走 <see cref="SoldOutRules.ShouldFlipIsSoldOut"/>（D3：限量未耗尽不翻）。
/// </para>
/// <para>
/// <b>并发与幂等</b>（D13）：状态迁移用**单条条件 <c>ExecuteUpdate</c>**
/// （<c>WHERE Uid=@u AND StoreId=@s AND !IsDeleted AND Status=@expected</c>）；影响 0 行 → 重读判幂等 / 404 / 409。
/// 目标态已达成 → 200 原样返回、不写库 / 不记日志 / 不重载投影。
/// </para>
/// <para>
/// <b>不入队 Outbox</b>（D6 / D7）：契约里没有「审批通过 / 恢复售卖」出站事件，两端点只做本地收口。
/// </para>
/// <para>
/// <b>读路径</b>（D14）：Dapper 原文 SQL + 分页子句按 provider 选 <c>LIMIT/OFFSET</c> 或 <c>OFFSET/FETCH</c>；
/// <c>ORDER BY BusinessDate DESC, Status ASC, Uid ASC</c>（**不按 <c>DateTimeOffset</c> 列排序**——SQLite 下文本序与时间序不一致）；
/// 本页 <c>DishItemId</c> 去重后一次 <c>SELECT Uid, ItemCode</c> 补 <c>ItemCode</c>（禁 N+1）。
/// </para>
/// </remarks>
/// <param name="db">门店运行库上下文（写路径 EF 条件 UPDATE，读路径取其连接做 Dapper 只读查询）。</param>
/// <param name="snapshot">内存投影（<c>StoreId</c> / 主语言；写后重载）。</param>
/// <param name="journal">Revision 环缓冲（<c>ReloadProjectionAsync</c> 后重置基线）。</param>
/// <param name="logger">日志。</param>
public sealed class SoldOutAdminService(
    KdsDbContext db,
    MasterSnapshot snapshot,
    RevisionJournal journal,
    ILogger<SoldOutAdminService> logger)
{
    /// <summary>缺省每页条数（设计 §5.1）。</summary>
    public const int DefaultPageSize = 100;

    /// <summary>服务端每页上限（<c>pageSize &gt; 200</c> 夹到 200）。</summary>
    public const int MaxPageSize = 200;

    /// <summary>关键词最大长度（超 → 400 <c>KeywordTooLong</c>）。</summary>
    public const int KeywordMaxLength = 64;

    /// <summary>操作人缺省（会话账号为空时）。</summary>
    public const string OperatorFallback = "Admin";

    private const string FilterAll = "all";
    private const string ActionItemSoldOutApprove = "ItemSoldOutApprove";
    private const string ActionItemSoldOutRelease = "ItemSoldOutRelease";
    private const string ResultSuccess = "Success";
    private const string UpdatedByApprove = "Admin:SoldOutApprove";
    private const string UpdatedByRelease = "Admin:SoldOutRelease";
    private const string ActionApprove = "Approve";
    private const string ActionRelease = "Release";

    private const string ReasonInvalidBusinessDate = "InvalidBusinessDate";
    private const string ReasonInvalidStatus = "InvalidStatus";
    private const string ReasonInvalidSoldOutType = "InvalidSoldOutType";
    private const string ReasonInvalidDishItemId = "InvalidDishItemId";
    private const string ReasonKeywordTooLong = "KeywordTooLong";
    private const string ReasonInvalidPage = "InvalidPage";
    private const string ReasonInvalidPageSize = "InvalidPageSize";

    private const string WhereClause = "WHERE IsDeleted = 0 AND StoreId = @StoreId";

    private const string SelectColumns =
        "Uid AS Uid, DishItemId AS DishItemId, DishTypeId AS DishTypeId, DishNameSnapshot AS DishNameSnapshot,"
        + " SoldOutType AS SoldOutType, LimitQty AS LimitQty, SoldQty AS SoldQty, ReasonCode AS ReasonCode,"
        + " Remark AS Remark, StartAt AS StartAt, EndAt AS EndAt, EndReason AS EndReason, Status AS Status,"
        + " RequestedBy AS RequestedBy, RequestedFrom AS RequestedFrom, ApprovedBy AS ApprovedBy,"
        + " ApprovedAt AS ApprovedAt, BusinessDate AS BusinessDate, CreatedAt AS CreatedAt, UpdatedAt AS UpdatedAt";

    /// <summary>
    /// <c>GET /api/Admin/SoldOuts</c>：沽清记录列表（Dapper 分页；设计 §5.1）。
    /// </summary>
    /// <param name="businessDate"><c>yyyy-MM-dd</c> 或 <c>all</c>；缺省 = 当前营业日（<c>BusinessDayStartHour</c> 口径）。</param>
    /// <param name="status"><c>Requested</c> / <c>Active</c> / <c>Rejected</c> / <c>Ended</c> / <c>all</c>；缺省 = <c>all</c>。</param>
    /// <param name="soldOutType"><c>UntilManual</c> / <c>UntilTime</c> / <c>LimitedQty</c> / <c>all</c>；缺省 = <c>all</c>。</param>
    /// <param name="dishItemId">品项 <c>Uid</c>（非法 guid → 400 <c>InvalidDishItemId</c>；不存在的 guid → 200 空列表）。</param>
    /// <param name="keyword">关键字（trim，≤64；对 <c>DishNameSnapshot</c> / <c>ItemCode</c> 包含）。</param>
    /// <param name="page">页码（≥1；缺省 1；&lt;1 → 400 <c>InvalidPage</c>）。</param>
    /// <param name="pageSize">每页条数（1..200；缺省 100；&gt;200 夹到 200；&lt;1 → 400 <c>InvalidPageSize</c>）。</param>
    /// <param name="now">Master 时钟当前时刻（缺省营业日基准）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminListResponse<AdminSoldOutLogDto>>> GetSoldOutsAsync(
        string? businessDate,
        string? status,
        string? soldOutType,
        string? dishItemId,
        string? keyword,
        int? page,
        int? pageSize,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var storeConfig = await db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);

        // businessDate: yyyy-MM-dd / all / 缺省 = 当前营业日
        string? dateFilter = null;
        if (string.IsNullOrWhiteSpace(businessDate))
        {
            dateFilter = BusinessDateOf(now, storeConfig?.BusinessDayStartHour ?? 6)
                .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        else if (!string.Equals(businessDate.Trim(), FilterAll, StringComparison.OrdinalIgnoreCase))
        {
            if (!DateOnly.TryParseExact(
                    businessDate.Trim(),
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var parsedDate))
            {
                return FailList(ErrorCode.ValidationFailed, ReasonInvalidBusinessDate);
            }

            dateFilter = parsedDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        var statusFilter = ResolveEnumFilter(
            status,
            [SoldOutRules.StatusRequested, SoldOutRules.StatusActive, SoldOutRules.StatusRejected, SoldOutRules.StatusEnded],
            ReasonInvalidStatus,
            out var statusError);
        if (statusError is not null)
        {
            return ApiOutcome<AdminListResponse<AdminSoldOutLogDto>>.Fail(statusError);
        }

        var typeFilter = ResolveEnumFilter(
            soldOutType,
            [SoldOutRules.TypeUntilManual, SoldOutRules.TypeUntilTime, SoldOutRules.TypeLimitedQty],
            ReasonInvalidSoldOutType,
            out var typeError);
        if (typeError is not null)
        {
            return ApiOutcome<AdminListResponse<AdminSoldOutLogDto>>.Fail(typeError);
        }

        Guid? dishFilter = null;
        if (!string.IsNullOrWhiteSpace(dishItemId))
        {
            if (!Guid.TryParse(dishItemId.Trim(), out var parsedDishId))
            {
                return FailList(ErrorCode.ValidationFailed, ReasonInvalidDishItemId);
            }

            dishFilter = parsedDishId;
        }

        var trimmedKeyword = keyword?.Trim();
        if (!string.IsNullOrEmpty(trimmedKeyword) && trimmedKeyword.Length > KeywordMaxLength)
        {
            return FailList(ErrorCode.ValidationFailed, ReasonKeywordTooLong);
        }

        var pageNumber = 1;
        if (page is { } requestedPage)
        {
            if (requestedPage < 1)
            {
                return FailList(ErrorCode.ValidationFailed, ReasonInvalidPage);
            }

            pageNumber = requestedPage;
        }

        var size = DefaultPageSize;
        if (pageSize is { } requestedSize)
        {
            if (requestedSize < 1)
            {
                return FailList(ErrorCode.ValidationFailed, ReasonInvalidPageSize);
            }

            size = Math.Min(requestedSize, MaxPageSize);
        }

        var parameters = new DynamicParameters();
        parameters.Add("@StoreId", storeId);
        var where = new StringBuilder(WhereClause);
        if (dateFilter is not null)
        {
            where.Append(" AND BusinessDate = @BusinessDate");
            parameters.Add("@BusinessDate", dateFilter);
        }

        if (statusFilter is not null)
        {
            where.Append(" AND Status = @Status");
            parameters.Add("@Status", statusFilter);
        }

        if (typeFilter is not null)
        {
            where.Append(" AND SoldOutType = @SoldOutType");
            parameters.Add("@SoldOutType", typeFilter);
        }

        if (dishFilter is not null)
        {
            where.Append(" AND DishItemId = @DishItemId");
            parameters.Add("@DishItemId", dishFilter.Value);
        }

        if (!string.IsNullOrEmpty(trimmedKeyword))
        {
            // 关键字：DishNameSnapshot 或该品项的 ItemCode（品项表子查询，一次 SQL；不按行 N+1）
            where.Append(
                " AND (DishNameSnapshot LIKE @Keyword ESCAPE '\\'"
                + " OR DishItemId IN (SELECT Uid FROM DishItem WHERE ItemCode LIKE @Keyword ESCAPE '\\'))");
            parameters.Add("@Keyword", "%" + EscapeLike(trimmedKeyword) + "%");
        }

        var whereSql = where.ToString();
        var connection = db.Database.GetDbConnection();
        var total = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                $"SELECT COUNT(*) FROM SoldOutLog {whereSql}",
                parameters,
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        var items = new List<AdminSoldOutLogDto>();
        var skip = (pageNumber - 1) * size;
        if (total > 0 && skip < total)
        {
            // 分页子句按 provider 选（SQLite LIMIT/OFFSET / SQL Server OFFSET…FETCH NEXT）
            var paging = db.Database.IsSqlite()
                ? " LIMIT @PageSize OFFSET @Skip"
                : " OFFSET @Skip ROWS FETCH NEXT @PageSize ROWS ONLY";
            parameters.Add("@PageSize", size);
            parameters.Add("@Skip", skip);

            var rows = (await connection.QueryAsync<SoldOutLogRow>(new CommandDefinition(
                    $"SELECT {SelectColumns} FROM SoldOutLog {whereSql}"
                    + $" ORDER BY BusinessDate DESC, Status ASC, Uid ASC{paging}",
                    parameters,
                    cancellationToken: cancellationToken))
                .ConfigureAwait(false)).ToList();

            if (rows.Count > 0)
            {
                var itemCodes = await LoadItemCodesAsync(connection, rows, cancellationToken).ConfigureAwait(false);
                foreach (var row in rows)
                {
                    items.Add(ToLogDto(row, itemCodes));
                }
            }
        }

        return ApiOutcome<AdminListResponse<AdminSoldOutLogDto>>.Ok(
            new AdminListResponse<AdminSoldOutLogDto>(ErrorCode.Ok.ToWireName(), total, items));
    }

    /// <summary>
    /// <c>POST /api/Admin/SoldOuts/{uid}/Approve</c>：审批通过（<c>Requested→Active</c>；设计 §5.3）。
    /// </summary>
    /// <param name="uid">沽清记录 <c>Uid</c>。</param>
    /// <param name="actor">操作人（管理端会话账号；空 → <c>Admin</c>）。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <remarks>
    /// <list type="bullet">
    /// <item><c>Requested</c> → 条件 UPDATE 迁移为 <c>Active</c>（写 <c>ApprovedBy/ApprovedAt/UpdatedAt</c>）
    /// + 重算 <c>IsSoldOut</c> + <c>OperationLog(ItemSoldOutApprove)</c>；发生 <c>IsSoldOut</c> 变化才重载投影。</item>
    /// <item>已 <c>Active</c> → 200 幂等原样返回，**不写库 / 不记日志 / 不重载**。</item>
    /// <item><c>Rejected</c>/<c>Ended</c> → 409 <c>SOLD_OUT_INVALID_TRANSITION</c>；不存在/删/他店 → 404 <c>SOLD_OUT_NOT_FOUND</c>。</item>
    /// <item>**不入队 Outbox**（D6）。</item>
    /// </list>
    /// </remarks>
    public async Task<ApiOutcome<AdminWriteResponse<AdminSoldOutLogDto>>> ApproveAsync(
        Guid uid,
        string? actor,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var writtenAt = TruncateToSeconds(now);
        var actorName = NormalizeActor(actor);

        var before = await db.SoldOutLogs
            .AsNoTracking()
            .FirstOrDefaultAsync(
                log => log.Uid == uid && log.StoreId == storeId && !log.IsDeleted,
                cancellationToken)
            .ConfigureAwait(false);
        if (before is null)
        {
            return FailWrite(ErrorCode.SoldOutNotFound, "Uid:" + uid);
        }

        // 幂等：目标态已达成 → 200 原样返回（不写库 / 不记日志 / 不重载）
        if (string.Equals(before.Status, SoldOutRules.StatusActive, StringComparison.Ordinal))
        {
            return await OkWriteAsync(before, cancellationToken).ConfigureAwait(false);
        }

        if (!SoldOutRules.CanApprove(before.Status))
        {
            return FailWrite(ErrorCode.SoldOutInvalidTransition, $"From:{before.Status}:Action:{ActionApprove}");
        }

        // 并发用单条条件 UPDATE（D13）：WHERE Uid + StoreId + !IsDeleted + Status=Requested
        var rows = await db.SoldOutLogs
            .Where(log => log.Uid == uid
                && log.StoreId == storeId
                && !log.IsDeleted
                && log.Status == SoldOutRules.StatusRequested)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(log => log.Status, SoldOutRules.StatusActive)
                    .SetProperty(log => log.ApprovedBy, (string?)actorName)
                    .SetProperty(log => log.ApprovedAt, (DateTimeOffset?)writtenAt)
                    .SetProperty(log => log.UpdatedAt, writtenAt),
                cancellationToken)
            .ConfigureAwait(false);

        if (rows == 0)
        {
            // 影响 0 行 → 重读判幂等 / 404 / 409（并发另一方已迁移）
            var current = await db.SoldOutLogs
                .AsNoTracking()
                .FirstOrDefaultAsync(
                    log => log.Uid == uid && log.StoreId == storeId && !log.IsDeleted,
                    cancellationToken)
                .ConfigureAwait(false);
            if (current is null)
            {
                return FailWrite(ErrorCode.SoldOutNotFound, "Uid:" + uid);
            }

            if (string.Equals(current.Status, SoldOutRules.StatusActive, StringComparison.Ordinal))
            {
                return await OkWriteAsync(current, cancellationToken).ConfigureAwait(false);
            }

            return FailWrite(ErrorCode.SoldOutInvalidTransition, $"From:{current.Status}:Action:{ActionApprove}");
        }

        var updated = await db.SoldOutLogs
            .AsNoTracking()
            .FirstAsync(log => log.Uid == uid && log.StoreId == storeId && !log.IsDeleted, cancellationToken)
            .ConfigureAwait(false);

        // ① IsSoldOut 重算（D3：任一 Active 且 IsEffective；限量未耗尽不翻）
        var desired = await ComputeIsSoldOutAsync(storeId, updated.DishItemId, cancellationToken).ConfigureAwait(false);
        var isSoldOutChanged = await ApplyIsSoldOutAsync(
            storeId, updated.DishItemId, desired, writtenAt, UpdatedByApprove, cancellationToken).ConfigureAwait(false);

        // ② 审计日志（快照字段只用内存现成值：DishNameSnapshot / BusinessDate，不反查）
        db.OperationLogs.Add(new OperationLog
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            TerminalId = null,
            OperatorName = actorName,
            Action = ActionItemSoldOutApprove,
            OrderId = null,
            DetailId = null,
            Qty = null,
            IsUndoable = false,
            ClientEventId = null,
            AfterState = TruncateForLog($"SoldOutLog:{uid:N}:{SoldOutRules.StatusRequested}->{SoldOutRules.StatusActive}"),
            Result = ResultSuccess,
            Remark = updated.DishNameSnapshot,
            BusinessDate = updated.BusinessDate,
            OccurredAt = writtenAt,
            CreatedAt = writtenAt,
        });

        if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
        {
            return FailWrite(ErrorCode.InternalError, "WriteConflict");
        }

        // ③ 发生 IsSoldOut 变化才重载投影（否则可省）
        if (isSoldOutChanged)
        {
            await ReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);
        }

        logger.LogInformation(
            "管理端沽清审批通过：uid={Uid} dishItemId={DishItemId} actor={Actor} isSoldOutChanged={Changed}",
            uid,
            updated.DishItemId,
            actorName,
            isSoldOutChanged);

        return await OkWriteAsync(updated, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>POST /api/Admin/SoldOuts/{uid}/Release</c>：恢复售卖（<c>Requested|Active→Ended</c>；兼「撤回申请」；设计 §5.4）。
    /// </summary>
    /// <param name="uid">沽清记录 <c>Uid</c>。</param>
    /// <param name="actor">操作人（管理端会话账号；空 → <c>Admin</c>）。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <remarks>
    /// <list type="bullet">
    /// <item>写 <c>EndAt=now</c>（**覆盖** <c>UntilTime</c> 的计划时刻）、<c>EndReason=Manual</c>、<c>UpdatedAt=now</c>
    /// + 重算 <c>IsSoldOut</c> + 必做 <c>ReloadProjectionAsync</c> + <c>OperationLog(ItemSoldOutRelease)</c>。</item>
    /// <item>已 <c>Ended</c> → 200 幂等原样返回，**不写库 / 不记日志 / 不重载**（不再改 <c>EndAt</c>）。</item>
    /// <item><c>Rejected</c> → 409；不存在/删/他店 → 404。**不入队 Outbox**（D7）。</item>
    /// </list>
    /// </remarks>
    public async Task<ApiOutcome<AdminWriteResponse<AdminSoldOutLogDto>>> ReleaseAsync(
        Guid uid,
        string? actor,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var writtenAt = TruncateToSeconds(now);
        var actorName = NormalizeActor(actor);

        var before = await db.SoldOutLogs
            .AsNoTracking()
            .FirstOrDefaultAsync(
                log => log.Uid == uid && log.StoreId == storeId && !log.IsDeleted,
                cancellationToken)
            .ConfigureAwait(false);
        if (before is null)
        {
            return FailWrite(ErrorCode.SoldOutNotFound, "Uid:" + uid);
        }

        // 幂等：已 Ended → 200 原样返回（不再改 EndAt）
        if (string.Equals(before.Status, SoldOutRules.StatusEnded, StringComparison.Ordinal))
        {
            return await OkWriteAsync(before, cancellationToken).ConfigureAwait(false);
        }

        if (!SoldOutRules.CanRelease(before.Status))
        {
            return FailWrite(ErrorCode.SoldOutInvalidTransition, $"From:{before.Status}:Action:{ActionRelease}");
        }

        // 并发用单条条件 UPDATE（D13）：WHERE Status IN ('Requested','Active')
        var rows = await db.SoldOutLogs
            .Where(log => log.Uid == uid
                && log.StoreId == storeId
                && !log.IsDeleted
                && (log.Status == SoldOutRules.StatusRequested || log.Status == SoldOutRules.StatusActive))
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(log => log.Status, SoldOutRules.StatusEnded)
                    .SetProperty(log => log.EndAt, (DateTimeOffset?)writtenAt)
                    .SetProperty(log => log.EndReason, (string?)SoldOutRules.EndManual)
                    .SetProperty(log => log.UpdatedAt, writtenAt),
                cancellationToken)
            .ConfigureAwait(false);

        if (rows == 0)
        {
            var current = await db.SoldOutLogs
                .AsNoTracking()
                .FirstOrDefaultAsync(
                    log => log.Uid == uid && log.StoreId == storeId && !log.IsDeleted,
                    cancellationToken)
                .ConfigureAwait(false);
            if (current is null)
            {
                return FailWrite(ErrorCode.SoldOutNotFound, "Uid:" + uid);
            }

            if (string.Equals(current.Status, SoldOutRules.StatusEnded, StringComparison.Ordinal))
            {
                return await OkWriteAsync(current, cancellationToken).ConfigureAwait(false);
            }

            return FailWrite(ErrorCode.SoldOutInvalidTransition, $"From:{current.Status}:Action:{ActionRelease}");
        }

        var updated = await db.SoldOutLogs
            .AsNoTracking()
            .FirstAsync(log => log.Uid == uid && log.StoreId == storeId && !log.IsDeleted, cancellationToken)
            .ConfigureAwait(false);

        // ① 重算 IsSoldOut（同品项无其它 IsEffective 的 Active 行 → false；有则保持 true）
        var desired = await ComputeIsSoldOutAsync(storeId, updated.DishItemId, cancellationToken).ConfigureAwait(false);
        await ApplyIsSoldOutAsync(
            storeId, updated.DishItemId, desired, writtenAt, UpdatedByRelease, cancellationToken).ConfigureAwait(false);

        // ② 审计日志
        db.OperationLogs.Add(new OperationLog
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            TerminalId = null,
            OperatorName = actorName,
            Action = ActionItemSoldOutRelease,
            OrderId = null,
            DetailId = null,
            Qty = null,
            IsUndoable = false,
            ClientEventId = null,
            AfterState = TruncateForLog($"SoldOutLog:{uid:N}:{before.Status}->{SoldOutRules.StatusEnded}"),
            Result = ResultSuccess,
            Remark = updated.DishNameSnapshot,
            BusinessDate = updated.BusinessDate,
            OccurredAt = writtenAt,
            CreatedAt = writtenAt,
        });

        if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
        {
            return FailWrite(ErrorCode.InternalError, "WriteConflict");
        }

        // ③ 必做重载投影（清屏标）
        await ReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);

        logger.LogInformation(
            "管理端沽清恢复售卖：uid={Uid} dishItemId={DishItemId} from={From} actor={Actor}",
            uid,
            updated.DishItemId,
            before.Status,
            actorName);

        return await OkWriteAsync(updated, cancellationToken).ConfigureAwait(false);
    }

    // ── 内部工具 ────────────────────────────────────────────────────────────────────────────────

    /// <summary>本页 <c>DishItemId</c> 去重后一次补查 <c>ItemCode</c>（禁 N+1；品项被删/找不到 → 缺省=null，不报错）。</summary>
    private static async Task<IReadOnlyDictionary<Guid, string>> LoadItemCodesAsync(
        System.Data.Common.DbConnection connection,
        IReadOnlyList<SoldOutLogRow> rows,
        CancellationToken cancellationToken)
    {
        var dishIds = rows
            .Select(row => ParseGuid(row.DishItemId))
            .Where(id => id is not null)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();
        if (dishIds.Count == 0)
        {
            return new Dictionary<Guid, string>();
        }

        var codes = await connection.QueryAsync<DishCodeRow>(new CommandDefinition(
            "SELECT Uid AS Uid, ItemCode AS ItemCode FROM DishItem WHERE Uid IN @Ids",
            new { Ids = dishIds },
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        var map = new Dictionary<Guid, string>(dishIds.Count);
        foreach (var row in codes)
        {
            var uid = ParseGuid(row.Uid);
            if (uid is not null && !string.IsNullOrEmpty(row.ItemCode))
            {
                map[uid.Value] = row.ItemCode!;
            }
        }

        return map;
    }

    /// <summary>Dapper 行 → DTO（<c>RemainingQty</c> / <c>IsEffective</c> 按 §5.1 规则派生）。</summary>
    private static AdminSoldOutLogDto ToLogDto(SoldOutLogRow row, IReadOnlyDictionary<Guid, string> itemCodes)
    {
        var uid = Guid.Parse(row.Uid!);
        var dishItemId = Guid.Parse(row.DishItemId!);
        var soldOutType = row.SoldOutType ?? SoldOutRules.TypeUntilManual;
        var limitQty = ParseNullableDecimal(row.LimitQty);
        var soldQty = ParseDecimal(row.SoldQty ?? "0");
        var status = row.Status ?? string.Empty;
        var remainingQty = string.Equals(soldOutType, SoldOutRules.TypeLimitedQty, StringComparison.Ordinal) && limitQty is not null
            ? Math.Max(0m, limitQty.Value - soldQty)
            : (decimal?)null;

        return new AdminSoldOutLogDto(
            uid,
            dishItemId,
            ParseGuid(row.DishTypeId),
            row.DishNameSnapshot,
            itemCodes.TryGetValue(dishItemId, out var itemCode) ? itemCode : null,
            soldOutType,
            limitQty,
            soldQty,
            remainingQty,
            int.Parse(row.ReasonCode ?? "0", NumberStyles.Integer, CultureInfo.InvariantCulture),
            row.Remark,
            ParseTimestamp(row.StartAt!),
            ParseNullableTimestamp(row.EndAt),
            row.EndReason,
            status,
            row.RequestedBy,
            row.RequestedFrom ?? string.Empty,
            row.ApprovedBy,
            ParseNullableTimestamp(row.ApprovedAt),
            NormalizeBusinessDate(row.BusinessDate),
            ParseTimestamp(row.CreatedAt!),
            ParseTimestamp(row.UpdatedAt!),
            SoldOutRules.IsEffective(status, soldOutType, limitQty, soldQty));
    }

    /// <summary>幂等分支：读当前行 → 构成 200 <c>AdminWriteResponse</c>（不写库 / 不记日志 / 不重载）。</summary>
    private async Task<ApiOutcome<AdminWriteResponse<AdminSoldOutLogDto>>> OkWriteAsync(
        SoldOutLog log,
        CancellationToken cancellationToken)
    {
        var itemCode = await db.DishItems
            .AsNoTracking()
            .Where(dish => dish.Uid == log.DishItemId)
            .Select(dish => dish.ItemCode)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        return ApiOutcome<AdminWriteResponse<AdminSoldOutLogDto>>.Ok(
            new AdminWriteResponse<AdminSoldOutLogDto>(ErrorCode.Ok.ToWireName(), ToLogDto(log, itemCode)));
    }

    /// <summary>EF 实体 → DTO（§5.1 规则；<c>ItemCode</c> 由调用方补）。</summary>
    private static AdminSoldOutLogDto ToLogDto(SoldOutLog log, string? itemCode)
    {
        var remainingQty = string.Equals(log.SoldOutType, SoldOutRules.TypeLimitedQty, StringComparison.Ordinal)
            && log.LimitQty is not null
            ? Math.Max(0m, log.LimitQty.Value - log.SoldQty)
            : (decimal?)null;

        return new AdminSoldOutLogDto(
            log.Uid,
            log.DishItemId,
            log.DishTypeId,
            log.DishNameSnapshot,
            string.IsNullOrEmpty(itemCode) ? null : itemCode,
            log.SoldOutType,
            log.LimitQty,
            log.SoldQty,
            remainingQty,
            log.ReasonCode,
            log.Remark,
            log.StartAt,
            log.EndAt,
            log.EndReason,
            log.Status,
            log.RequestedBy,
            log.RequestedFrom,
            log.ApprovedBy,
            log.ApprovedAt,
            log.BusinessDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            log.CreatedAt,
            log.UpdatedAt,
            SoldOutRules.IsEffective(log.Status, log.SoldOutType, log.LimitQty, log.SoldQty));
    }

    /// <summary>该品项是否应视为已沽清（D3：任一 Active 且 IsEffective）。</summary>
    private async Task<bool> ComputeIsSoldOutAsync(string storeId, Guid dishItemId, CancellationToken cancellationToken)
    {
        var logs = await db.SoldOutLogs
            .AsNoTracking()
            .Where(log => !log.IsDeleted && log.StoreId == storeId && log.DishItemId == dishItemId)
            .Select(log => new { log.Status, log.SoldOutType, log.LimitQty, log.SoldQty })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return SoldOutRules.ShouldFlipIsSoldOut(
            logs.Select(log => (log.Status, log.SoldOutType, log.LimitQty, log.SoldQty)));
    }

    /// <summary>把 <c>DishItem.IsSoldOut</c> 收敛到期望值；返回是否发生变化（决定是否重载投影）。</summary>
    private async Task<bool> ApplyIsSoldOutAsync(
        string storeId,
        Guid dishItemId,
        bool desired,
        DateTimeOffset writtenAt,
        string updatedBy,
        CancellationToken cancellationToken)
    {
        var dish = await db.DishItems
            .FirstOrDefaultAsync(
                item => item.Uid == dishItemId && !item.IsDeleted && item.StoreId == storeId,
                cancellationToken)
            .ConfigureAwait(false);
        if (dish is null || dish.IsSoldOut == desired)
        {
            return false;
        }

        dish.IsSoldOut = desired;
        dish.UpdatedAt = writtenAt;
        dish.UpdatedBy = updatedBy;
        return true;
    }

    /// <summary>参数名 → 合法枚举值（缺省 / <c>all</c> → null；非法 → <paramref name="error"/>）。</summary>
    private static string? ResolveEnumFilter(
        string? raw,
        IReadOnlyList<string> allowed,
        string invalidReason,
        out ApiError? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(raw)
            || string.Equals(raw.Trim(), FilterAll, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var token = raw.Trim();
        foreach (var candidate in allowed)
        {
            if (string.Equals(candidate, token, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        error = ApiError.From(ErrorCode.ValidationFailed, invalidReason);
        return null;
    }

    private async Task<string> ResolveStoreIdAsync(CancellationToken cancellationToken)
    {
        var storeId = snapshot.Store.StoreId;
        if (!string.IsNullOrEmpty(storeId))
        {
            return storeId;
        }

        return await db.StoreConfigs
            .OrderBy(config => config.Uid)
            .Select(config => config.StoreId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false) ?? string.Empty;
    }

    private async Task ReloadProjectionAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var data = await SnapshotLoader.LoadAsync(db, now, cancellationToken).ConfigureAwait(false);
        snapshot.Load(data);
        journal.Reset(snapshot.Revision);
    }

    private async Task<bool> TrySaveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateException exception)
        {
            logger.LogError(exception, "管理端沽清审批写库失败（已回滚跟踪器）");
            db.ChangeTracker.Clear();
            return false;
        }
    }

    private static string NormalizeActor(string? actor)
    {
        if (string.IsNullOrWhiteSpace(actor))
        {
            return OperatorFallback;
        }

        var trimmed = actor.Trim();
        return trimmed.Length <= 64 ? trimmed : trimmed[..64];
    }

    private static ApiOutcome<AdminListResponse<AdminSoldOutLogDto>> FailList(ErrorCode code, string? reason = null)
        => ApiOutcome<AdminListResponse<AdminSoldOutLogDto>>.Fail(ApiError.From(code, reason));

    private static ApiOutcome<AdminWriteResponse<AdminSoldOutLogDto>> FailWrite(ErrorCode code, string? reason = null)
        => ApiOutcome<AdminWriteResponse<AdminSoldOutLogDto>>.Fail(ApiError.From(code, reason));

    /// <summary>LIKE 通配符转义（配合 <c>ESCAPE '\'</c>）。</summary>
    private static string EscapeLike(string value) => value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal);

    private static decimal ParseDecimal(string raw) => decimal.Parse(raw, NumberStyles.Number, CultureInfo.InvariantCulture);

    private static decimal? ParseNullableDecimal(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? null : ParseDecimal(raw);

    private static Guid? ParseGuid(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? null : Guid.Parse(raw);

    private static DateTimeOffset ParseTimestamp(string raw) =>
        DateTimeOffset.Parse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static DateTimeOffset? ParseNullableTimestamp(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? null : ParseTimestamp(raw);

    private static string NormalizeBusinessDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        return DateOnly.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : raw;
    }

    private static DateOnly BusinessDateOf(DateTimeOffset at, int businessDayStartHour)
    {
        var local = at.LocalDateTime;
        var date = DateOnly.FromDateTime(local);
        return local.Hour < businessDayStartHour ? date.AddDays(-1) : date;
    }

    private static string TruncateForLog(string value) => value.Length <= 200 ? value : value[..200];

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var offset = value.Offset;
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(offset);
    }

    /// <summary>Dapper 行（全按字符串读：SQLite 把 decimal / Guid / DateTimeOffset 都存 TEXT，SQL Server 下由 Dapper 转字符串）。</summary>
    private sealed class SoldOutLogRow
    {
        public string? Uid { get; set; }

        public string? DishItemId { get; set; }

        public string? DishTypeId { get; set; }

        public string? DishNameSnapshot { get; set; }

        public string? SoldOutType { get; set; }

        public string? LimitQty { get; set; }

        public string? SoldQty { get; set; }

        public string? ReasonCode { get; set; }

        public string? Remark { get; set; }

        public string? StartAt { get; set; }

        public string? EndAt { get; set; }

        public string? EndReason { get; set; }

        public string? Status { get; set; }

        public string? RequestedBy { get; set; }

        public string? RequestedFrom { get; set; }

        public string? ApprovedBy { get; set; }

        public string? ApprovedAt { get; set; }

        public string? BusinessDate { get; set; }

        public string? CreatedAt { get; set; }

        public string? UpdatedAt { get; set; }
    }

    /// <summary>Dapper 行（<c>DishItem</c> 编码补查）。</summary>
    private sealed class DishCodeRow
    {
        public string? Uid { get; set; }

        public string? ItemCode { get; set; }
    }
}
