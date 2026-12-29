namespace Kds.Infrastructure.Persistence;

using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// 启动期 <c>StoreId</c> 值迁移（<c>MigrateAsync</c> 之后、<c>SeedAsync</c> 之前）：
/// 把旧种子 Guid 门店标识（36 字符 <c>D</c> 格式）在**单个事务**里统一改写为部署配置 <c>Kds:StoreId</c>，
/// 改写后逐表校验；任何不一致 / 冲突 / 非法配置一律抛异常中止启动（宁可停服也不带混合 StoreId 运行）。
/// <para>见 <c>docs/Design/store-id-string-migration.md</c> §4.4。</para>
/// </summary>
public sealed class StoreIdentityReconciler
{
    /// <summary>含 <c>StoreId</c> 列的 25 张表（SQL 标识符白名单，顺序与设计文档 §3.1 一致）。</summary>
    private static readonly string[] Tables =
    [
        "ArchiveVolume",
        "CallLog",
        "DailyDimStat",
        "DailyStoreStat",
        "DiningTable",
        "DishItem",
        "DishType",
        "EventLog",
        "LoginLog",
        "OperationLog",
        "OrderHeader",
        "OutboxMessage",
        "PrinterConfig",
        "PrintJob",
        "PrintRule",
        "PrintTemplate",
        "ScreenLangPack",
        "SoldOutLog",
        "Station",
        "StoreConfig",
        "TerminalConfig",
        "UserAccount",
        "UserSession",
        "VoiceTemplate",
        "Workflow",
    ];

    private readonly KdsDbContext _db;

    /// <summary>以门店运行库上下文构造。</summary>
    /// <param name="db">门店运行库上下文。</param>
    public StoreIdentityReconciler(KdsDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        _db = db;
    }

    /// <summary>
    /// 对齐库内 <c>StoreId</c> 与部署配置：空库 no-op；旧 Guid 全库单事务改写；合法且一致校验无杂值；其余 fail fast。
    /// </summary>
    /// <param name="configuredStoreId">部署配置 <c>Kds:StoreId</c>（先过 <see cref="StoreIdRules.IsValid"/>）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>改写结果（当前门店标识、被改写的旧值、改写行数）。</returns>
    public async Task<StoreIdReconcileResult> ReconcileAsync(string configuredStoreId, CancellationToken cancellationToken = default)
    {
        if (!StoreIdRules.IsValid(configuredStoreId))
        {
            throw new InvalidOperationException(
                $"Kds:StoreId 非法：'{configuredStoreId}'（要求非空且长度不超过 {StoreIdRules.ContractMaxLength}）。");
        }

        var config = await _db.StoreConfigs
            .AsNoTracking()
            .OrderBy(x => x.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        // 首装 / 空库：种子稍后按配置值建 StoreConfig
        if (config is null)
        {
            return new StoreIdReconcileResult(configuredStoreId, null, 0);
        }

        var current = config.StoreId;
        if (string.IsNullOrWhiteSpace(current))
        {
            throw new InvalidOperationException("StoreConfig.StoreId 为空，拒绝启动。");
        }

        if (string.Equals(current, configuredStoreId, StringComparison.Ordinal))
        {
            var mismatched = await FindTablesWithRowsAsync(configuredStoreId, matchEqual: false, cancellationToken)
                .ConfigureAwait(false);
            if (mismatched.Count > 0)
            {
                throw new InvalidOperationException(
                    $"StoreId 数据不一致：表 {string.Join("、", mismatched)} 存在非本店（'{configuredStoreId}'）的行，拒绝启动。");
            }

            return new StoreIdReconcileResult(configuredStoreId, null, 0);
        }

        var isLegacyGuid = Guid.TryParseExact(current, "D", out _);
        if (!isLegacyGuid)
        {
            throw new InvalidOperationException(
                $"StoreConfig.StoreId='{current}' 与 Kds:StoreId='{configuredStoreId}' 不一致；门店编号安装后不可自动变更，请核对配置或手工迁移。");
        }

        // 目标值冲突检查：任何表已存在目标 StoreId 的行 → 拒绝合并两个门店
        var conflicting = await FindTablesWithRowsAsync(configuredStoreId, matchEqual: true, cancellationToken)
            .ConfigureAwait(false);
        if (conflicting.Count > 0)
        {
            throw new InvalidOperationException(
                $"目标 StoreId='{configuredStoreId}' 已存在于表 {string.Join("、", conflicting)}，拒绝合并两个门店。");
        }

        var reboundRows = 0;
        await using (var transaction = await _db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                foreach (var table in Tables)
                {
                    // 表名来自本类私有白名单，值走参数占位符（{0}/{1}）
                    var updateSql = "UPDATE \"" + table + "\" SET \"StoreId\" = {0} WHERE \"StoreId\" = {1}";
                    reboundRows += await _db.Database
                        .ExecuteSqlRawAsync(
                            updateSql,
                            [configuredStoreId, current],
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                // 事务内后置校验：不得残留非目标值或旧值
                foreach (var table in Tables)
                {
                    var notTarget = await CountAsync(
                        $"SELECT CAST(COUNT(*) AS bigint) AS \"Value\" FROM \"{table}\" WHERE \"StoreId\" IS NULL OR \"StoreId\" <> {{0}}",
                        [configuredStoreId],
                        cancellationToken).ConfigureAwait(false);
                    if (notTarget != 0)
                    {
                        throw new InvalidOperationException(
                            $"StoreId 改写后校验失败：表 {table} 仍有 {notTarget} 行不是目标值 '{configuredStoreId}'。");
                    }

                    var legacyLeft = await CountAsync(
                        $"SELECT CAST(COUNT(*) AS bigint) AS \"Value\" FROM \"{table}\" WHERE \"StoreId\" = {{0}}",
                        [current],
                        cancellationToken).ConfigureAwait(false);
                    if (legacyLeft != 0)
                    {
                        throw new InvalidOperationException(
                            $"StoreId 改写后校验失败：表 {table} 仍有 {legacyLeft} 行为旧值 '{current}'。");
                    }
                }

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                throw;
            }
        }

        _db.ChangeTracker.Clear();
        return new StoreIdReconcileResult(configuredStoreId, current, reboundRows);
    }

    /// <summary>找出存在「等于 / 不等于」目标 StoreId 行的表名（只查含 StoreId 的 25 张表）。</summary>
    /// <param name="storeId">目标门店标识。</param>
    /// <param name="matchEqual"><see langword="true"/> 查 <c>StoreId = @storeId</c>；否则查 <c>StoreId IS NULL OR StoreId &lt;&gt; @storeId</c>。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>命中的表名列表。</returns>
    private async Task<List<string>> FindTablesWithRowsAsync(string storeId, bool matchEqual, CancellationToken cancellationToken)
    {
        var hit = new List<string>();
        foreach (var table in Tables)
        {
            var predicate = matchEqual
                ? "\"StoreId\" = {0}"
                : "\"StoreId\" IS NULL OR \"StoreId\" <> {0}";
            var count = await CountAsync(
                $"SELECT CAST(COUNT(*) AS bigint) AS \"Value\" FROM \"{table}\" WHERE {predicate}",
                [storeId],
                cancellationToken).ConfigureAwait(false);
            if (count > 0)
            {
                hit.Add(table);
            }
        }

        return hit;
    }

    private Task<long> CountAsync(string sql, object[] parameters, CancellationToken cancellationToken)
        => _db.Database.SqlQueryRaw<long>(sql, parameters).SingleAsync(cancellationToken);
}

/// <summary>启动期 <c>StoreId</c> 对齐结果（供初始化报告 / 日志展示）。</summary>
/// <param name="StoreId">对齐后的本店门店标识。</param>
/// <param name="ReboundFrom">被改写的旧值（未改写为 <see langword="null"/>）。</param>
/// <param name="ReboundRows">本次改写行数（幂等 no-op 为 0）。</param>
public sealed record StoreIdReconcileResult(string StoreId, string? ReboundFrom, int ReboundRows);
