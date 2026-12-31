namespace Kds.Api.Snapshot;

using System.Globalization;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Core.Engine;
using Kds.Core.Reference;
using Kds.Core.Voice;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Workflow.Display;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// 启动时一次性把「判定所需的一切」投影进内存（红线 1 / 铁律 E2：之后屏幕查询与划单判定 0 查库）。
/// </summary>
/// <remarks>
/// <para>
/// 加载纪律（红线 7「禁止 N+1」）：**先一次取全量 → 内存字典 → 循环内纯内存组装**，
/// 循环体内不发任何 SQL（本类的 9 条全量查询都在循环之前）。
/// </para>
/// <para>
/// 投影时就把字符串配置解析完（工序集合 / Id 集合 / 合并规则），热路径不再解析字符串
/// （PRD 07 §9.2：配置变更时投影，不在请求里解析）。
/// </para>
/// </remarks>
public static class SnapshotLoader
{
    /// <summary>加载全量投影。</summary>
    /// <param name="db">门店运行库上下文。</param>
    /// <param name="now">Master 时钟当前时刻（超时实时判定用）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>投影数据。</returns>
    public static async Task<MasterSnapshotData> LoadAsync(
        KdsDbContext db,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);

        var store = await LoadStoreAsync(db, cancellationToken).ConfigureAwait(false);

        // ① 参考数据（9 条全量查询，全部在循环之前）
        var terminals = await db.TerminalConfigs
            .Where(x => !x.IsDeleted)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var dishItems = await db.DishItems
            .Where(x => !x.IsDeleted)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        // 品类（管理端品项列表下发 DishTypeName：与品项同批全量读，热路径 0 查库）
        var dishTypes = await db.DishTypes
            .Where(x => !x.IsDeleted)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var stations = await db.Stations
            .Where(x => !x.IsDeleted)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var tables = await db.DiningTables
            .Where(x => !x.IsDeleted)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var orders = await db.OrderHeaders
            .Where(x => !x.IsDeleted)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var relations = await db.OrderTableRels
            .Where(x => !x.IsDeleted)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var details = await db.OrderDetails
            .Where(x => !x.IsDeleted
                && (x.WorkflowStage == WorkflowStage.Prep
                    || x.WorkflowStage == WorkflowStage.Cook
                    || x.WorkflowStage == WorkflowStage.Expo))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        // 沽清快照（设计 sold-out-void §9.4）：未结束 SoldOutLog（Requested/Active），量小走 IX_SoldOutLog_Item_Active
        var storeId = store.StoreId;
        var openSoldOuts = await db.SoldOutLogs
            .Where(x => !x.IsDeleted
                && x.StoreId == storeId
                && (x.Status == SoldOutRules.StatusRequested || x.Status == SoldOutRules.StatusActive))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        // ② 内存字典（循环体只读字典，不发 SQL）
        var dishById = new Dictionary<Guid, DishState>(dishItems.Count);
        foreach (var item in dishItems)
        {
            dishById[item.Uid] = new DishState(
                item.Uid,
                item.ItemCode,
                ResolveName(item.ItemName, store.MainLang),
                item.DishTypeId,
                item.SaleMode,
                item.QtyStep,
                item.Unit,
                item.TotalTimeoutSeconds,
                item.IsEnabled,
                item.IsSoldOut);
        }

        var dishTypeNames = new Dictionary<Guid, string>(dishTypes.Count);
        foreach (var dishType in dishTypes)
        {
            // 与 ItemName / TableName 同口径：LocalizedText 按主语言解析，解析不出回落原串
            dishTypeNames[dishType.Uid] = ResolveName(dishType.TypeName, store.MainLang);
        }

        var stationStates = new List<StationState>(stations.Count);
        var stationRules = new List<StationRule>(stations.Count);
        foreach (var station in stations.OrderBy(x => x.SortOrder).ThenBy(x => x.Uid))
        {
            var rule = StationRule.Create(
                station.Uid,
                station.SortOrder,
                ParseGuidSet(station.IncludeTypeIds),
                ParseGuidSet(station.ExcludeItemIds),
                ParseGuidSet(station.IncludeItemIds),
                station.IsEnabled);

            stationRules.Add(rule);
            stationStates.Add(new StationState(rule, station.StationCode, ResolveName(station.Name, store.MainLang)));
        }

        var tableById = new Dictionary<Guid, TableState>(tables.Count);
        foreach (var table in tables)
        {
            tableById[table.Uid] = new TableState(
                table.Uid,
                table.TableCode,
                ResolveName(table.TableName ?? table.TableCode, store.MainLang),
                table.AreaName,
                table.SortOrder,
                table.IsEnabled,
                table.IsAutoCreated);
        }

        var terminalById = new Dictionary<Guid, TerminalState>(terminals.Count);
        foreach (var terminal in terminals)
        {
            terminalById[terminal.Uid] = ProjectTerminal(terminal, store.MainLang);
        }

        var orderById = new Dictionary<Guid, OrderHeader>(orders.Count);
        foreach (var order in orders)
        {
            orderById[order.OrderId] = order;
        }

        // 一条关联 = 一卡（D10）：桌台号 / 区域名以关联快照优先，缺失回落桌台主数据
        var relationByKey = new Dictionary<(Guid OrderId, Guid TableId), OrderTableRel>(relations.Count);
        foreach (var relation in relations)
        {
            relationByKey[(relation.OrderId, relation.TableId)] = relation;
        }

        // ③ 行投影
        var lines = new Dictionary<Guid, LineState>(details.Count);
        foreach (var detail in details)
        {
            if (!WorkflowStageRules.TryGetStage(detail.WorkflowStage, out _))
            {
                // 终态行不进作业视图（查询已过滤，这里只兜底）
                continue;
            }

            dishById.TryGetValue(detail.DishItemId ?? Guid.Empty, out var dish);
            orderById.TryGetValue(detail.OrderId, out var order);
            relationByKey.TryGetValue((detail.OrderId, detail.TableId), out var relation);
            tableById.TryGetValue(detail.TableId, out var table);

            var matched = dish is null
                ? Array.Empty<Guid>().ToHashSet()
                : StationMatcher.Match(stationRules, dish.Identity).Select(rule => rule.StationId).ToHashSet();

            var orderCreateTime = order?.OrderCreateTime ?? detail.CreatedAt;
            var timeoutInput = new LineTimeoutInput(
                detail.DetailId,
                detail.LastFireAt,
                orderCreateTime,
                detail.ProducedAt,
                detail.ProducedSeconds,
                detail.IsHold,
                detail.WorkflowStage,
                (NotifyState)detail.NotifyState,
                store.TreatPlacedAsFired);

            var isTimeoutNow = TimeoutPolicy
                .Evaluate(timeoutInput, detail.TotalTimeoutSeconds, store.WarnRatio, now)
                .IsTimeout;

            var snapshot = new LineSnapshot(
                DetailId: detail.DetailId,
                OrderId: detail.OrderId,
                TableId: detail.TableId,
                LineNo: detail.LineNo,
                Qty: detail.Qty,
                CompletedQty: detail.CompletedQty,
                CancelledQty: detail.CancelledQty,
                QtyStepSnapshot: detail.QtyStepSnapshot,
                WorkflowStage: detail.WorkflowStage,
                StageStatus: detail.StageStatus,
                StagePathSnapshot: detail.StagePathSnapshot,
                Version: detail.Version,
                GiftQty: detail.GiftQty,
                IsRush: detail.IsRush,
                IsRemind: detail.IsRemind,
                IsHold: detail.IsHold,
                NotifyState: (NotifyState)detail.NotifyState,
                LastFireAt: detail.LastFireAt,
                ProducedAt: detail.ProducedAt,
                TotalTimeoutSeconds: detail.TotalTimeoutSeconds,
                CurrentStationId: detail.CurrentStationId,
                // 跨日展示字段（设计 archive-businessday-logs §9.7）：直接取已读实体列，0 额外查询
                IsCrossDay: detail.IsCrossDay,
                CrossDayDays: detail.CrossDayDays,
                ProducedSeconds: detail.ProducedSeconds);

            var merge = new MergeKeyInput(
                DetailId: detail.DetailId,
                MergeBaseName: detail.DishName,
                Spec: detail.Spec,
                Taste: detail.Taste,
                Method: detail.Method,
                OrderId: detail.OrderId,
                OrderType: order?.OrderType ?? OrderType.DineIn,
                IsComboItem: detail.IsComboItem,
                IsTimeoutNow: isTimeoutNow,
                IsRushOrRemind: detail.IsRush || detail.IsRemind,
                IsHold: detail.IsHold,
                SaleMode: dish?.SaleMode ?? SaleMode.ByPiece,
                SinglePortion: false);

            lines[detail.DetailId] = new LineState(
                snapshot,
                merge,
                matched,
                AreaName: relation?.AreaNameSnapshot ?? table?.AreaName,
                TableNo: detail.TableNo ?? relation?.TableCodeSnapshot ?? table?.TableCode,
                // 桌台名解析展示名（设计 sort-modes §5.1）：DiningTable.TableName 存的是本地化 JSON 原文，
                // 必须与 TableState 投影 / PosEventService 实时推送同口径解析（主语言名），不得把 JSON 原文下发给屏端
                TableName: table is null ? null : ResolveName(table.TableName ?? table.TableCode, store.MainLang),
                OrderType: order?.OrderType ?? OrderType.DineIn,
                OrderCreateTime: orderCreateTime,
                SaleMode: dish?.SaleMode ?? SaleMode.ByPiece,
                DishItemId: detail.DishItemId,
                IsTimeoutNow: isTimeoutNow,
                StageBeginTime: detail.StageBeginTime,
                StageCompleteTime: detail.StageCompleteTime,
                ItemNoticeName: detail.NoticeName,
                OrderNoticeName: order is not null
                    && order.OrderStatus != OrderStatus.Archived
                    && order.OrderStatus != OrderStatus.AllCancelled
                    ? order.NoticeName
                    : null,
                // 桌台排序号快照（PRD 04 §3.1.1 / 07 §9.4）：堂食取 DiningTable.SortOrder
                // （桌台主数据缺失时回落 OrderDetail.TableSortOrder 快照），外卖单（TableId=Guid.Empty）恒 null 排最后。
                TableSortOrder: detail.TableId == Guid.Empty ? null : (table?.SortOrder ?? detail.TableSortOrder),
                // 套餐字段（PRD D17 / 03 §2.12.2 / 08 §10.5.1，v7.3）：ComboName 按主语言解析（打印侧同口径），
                // 空 → null（屏端「ComboName 空不标注」）；ComboSeq 只参与组内排序，不上屏。
                ComboNo: string.IsNullOrWhiteSpace(detail.ComboNo) ? null : detail.ComboNo.Trim(),
                ComboName: ResolveNameOrNull(detail.ComboName, store.MainLang),
                ComboSeq: detail.ComboSeq);
        }

        return new MasterSnapshotData(
            store,
            terminalById,
            dishById,
            stationStates,
            tableById,
            lines,
            BuildServedStages(terminalById.Values),
            BuildSoldOutByDish(openSoldOuts),
            dishTypeNames);
    }

    /// <summary>
    /// 未结束 <c>SoldOutLog</c> → 品项沽清快照（设计 §9.4）：
    /// <c>Pending</c> = 存在 Requested；<c>ActiveEffective</c> = 存在 <see cref="SoldOutRules.IsEffective"/> 的 Active；
    /// <c>LimitedRemaining</c> = Active 限量记录 <c>max(0, LimitQty−SoldQty)</c>，多条取最小（<c>LimitQty</c> 为空的脏数据忽略）。
    /// </summary>
    private static Dictionary<Guid, SoldOutState> BuildSoldOutByDish(IReadOnlyList<SoldOutLog> openLogs)
    {
        var pending = new HashSet<Guid>();
        var effective = new HashSet<Guid>();
        var remaining = new Dictionary<Guid, decimal>();
        foreach (var log in openLogs)
        {
            if (string.Equals(log.Status, SoldOutRules.StatusRequested, StringComparison.Ordinal))
            {
                pending.Add(log.DishItemId);
                continue;
            }

            if (!string.Equals(log.Status, SoldOutRules.StatusActive, StringComparison.Ordinal))
            {
                continue;
            }

            if (SoldOutRules.IsEffective(log.Status, log.SoldOutType, log.LimitQty, log.SoldQty))
            {
                effective.Add(log.DishItemId);
            }

            if (string.Equals(log.SoldOutType, SoldOutRules.TypeLimitedQty, StringComparison.Ordinal)
                && log.LimitQty.HasValue)
            {
                var left = Math.Max(0m, log.LimitQty.Value - log.SoldQty);
                if (!remaining.TryGetValue(log.DishItemId, out var current) || left < current)
                {
                    remaining[log.DishItemId] = left;
                }
            }
        }

        var dishIds = new HashSet<Guid>(pending);
        dishIds.UnionWith(effective);
        dishIds.UnionWith(remaining.Keys);

        var map = new Dictionary<Guid, SoldOutState>(dishIds.Count);
        foreach (var dishItemId in dishIds)
        {
            map[dishItemId] = new SoldOutState(
                pending.Contains(dishItemId),
                effective.Contains(dishItemId),
                remaining.TryGetValue(dishItemId, out var left) ? left : null);
        }

        return map;
    }

    /// <summary>门店配置（单行表；缺行时用保守默认，不抛异常）。</summary>
    private static async Task<StoreState> LoadStoreAsync(KdsDbContext db, CancellationToken cancellationToken)
    {
        var config = await db.StoreConfigs
            .OrderBy(x => x.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (config is null)
        {
            return StoreState.Empty;
        }

        return new StoreState(
            config.StoreId,
            ResolveName(config.StoreName, config.MainLang),
            config.MainLang,
            config.EnableWorkflowState,
            config.FlowMode,
            config.DefaultTotalTimeoutSeconds,
            config.WarnRatio,
            config.TreatPlacedAsFired,
            config.EnableUndo,
            config.UndoWindowSeconds,
            config.UndoScope,
            config.UndoRequireSameOperator,
            config.UndoPrintVoidSlip,
            // 语音叫号（设计 voice-call §3.4 / §7.4）：从已读 StoreConfig 行直接填，0 额外查询
            string.IsNullOrWhiteSpace(config.DefaultLang) ? "zh-CN" : config.DefaultLang,
            string.IsNullOrWhiteSpace(config.TtsProvider) ? "Console" : config.TtsProvider,
            config.TtsVolume,
            config.TtsRate,
            config.CallCooldownSeconds,
            config.CallQuietHours,
            config.CallAutoOnAllExpo,
            // 沽清分流模式（设计 sold-out-void §9.3）：从已读 StoreConfig 行直接填，0 额外查询
            string.IsNullOrWhiteSpace(config.SoldOutMode) ? "PosConfirm" : config.SoldOutMode,
            // 语音播报落点（设计 voice-screen-playback §4.1）：归一化只认 Screen/Master（大小写不敏感），脏值按 Screen；
            // 原值保留在库内供自检（VOICE_OUTPUT_INVALID）判定，0 额外查询
            VoiceOutputModes.Normalize(config.VoiceOutput),
            config.VoiceTerminalId);
    }

    /// <summary>屏配置投影：字符串配置在此一次性解析完。</summary>
    private static TerminalState ProjectTerminal(TerminalConfig terminal, string mainLang)
    {
        var visible = EffectiveStages.Resolve(terminal.TerminalType, terminal.Role, terminal.VisibleStages);

        var mergeRule = new MergeRule(
            terminal.Merge_DiffOrder,
            terminal.Merge_DiffFlavor,
            terminal.Merge_DineInTakeaway,
            terminal.Merge_ComboAndNormal,
            terminal.Merge_Timeout,
            terminal.Merge_Rush,
            terminal.Merge_Hold);

        return new TerminalState(
            terminal.Uid,
            terminal.TerminalCode,
            ResolveName(terminal.TerminalName, mainLang),
            terminal.TerminalType,
            terminal.Role,
            visible,
            ParseGuidSet(terminal.StationIds),
            ParseGuidSet(terminal.TableIds),
            ParseAreaSet(terminal.TableAreaIds),
            mergeRule,
            MergeRuleByStage.Parse(terminal.MergeRuleByStageJson),
            terminal.EnableOperate,
            terminal.IsEnabled,
            terminal.ConfigVersion,
            ParseViewMode(terminal.DefaultView),
            terminal.EnableScreenWindowControls,
            terminal.CardRows,
            terminal.DeviceKey,
            // 语音叫号（设计 voice-call §3.4 / §7.4）：从已读 TerminalConfig 行直接填，0 额外查询
            string.IsNullOrWhiteSpace(terminal.CurrentLang) ? "zh-CN" : terminal.CurrentLang,
            terminal.EnableCall,
            terminal.EnableVoice,
            terminal.CallRepeatCount,
            string.IsNullOrWhiteSpace(terminal.PaneLayout) ? "Single" : terminal.PaneLayout,
            // 本地打印三列（设计 terminal-direct-printing §5.3）：管理端 DTO 回显用，窄写端点维护
            terminal.EnablePrint,
            terminal.EnableReprint,
            terminal.PrintPriority,
            // 语音冲突策略（设计 voice-playback-conflict-policy §4.3）：归一化填充，0 额外查询
            VoiceConflictPolicies.Normalize(terminal.VoiceConflictPolicy),
            // 桌台模式排序（PRD 04 §3.1.1 / 设计 sort-modes §4.2 读端归一）：只认 5 值，其余回落 TableOrder
            SortModes.NormalizeTableView(terminal.TableView_SortMode),
            // 菜品模式（合并形态）排序（设计 sort-modes §4.2 读端归一）：6 值 + 旧别名 TableFirst → TableOrder，其余回落 TableOrder
            SortModes.NormalizeItemView(terminal.ItemView_SortMode));
    }

    /// <summary>档口 × 工序拓扑：某档口在某工序上是否有任何启用的屏承接（PRD 03 §2.5）。</summary>
    private static HashSet<(Guid StationId, Stage Stage)> BuildServedStages(IEnumerable<TerminalState> terminals)
    {
        var served = new HashSet<(Guid, Stage)>();
        foreach (var terminal in terminals)
        {
            if (!terminal.IsEnabled)
            {
                continue;
            }

            foreach (var stage in terminal.VisibleStages.Stages)
            {
                foreach (var stationId in terminal.StationIds)
                {
                    served.Add((stationId, stage));
                }
            }
        }

        return served;
    }

    /// <summary>LocalizedText JSON → 展示名（主语言优先；解析不出时回落原串，不抛异常）。</summary>
    private static string ResolveName(string? localizedJson, string? mainLang)
    {
        if (string.IsNullOrWhiteSpace(localizedJson))
        {
            return string.Empty;
        }

        if (localizedJson.TrimStart().StartsWith('{'))
        {
            var name = MergeBaseNameResolver.Resolve(localizedJson, mainLang);
            return string.IsNullOrEmpty(name) ? localizedJson : name;
        }

        return localizedJson;
    }

    /// <summary>
    /// LocalizedText JSON → 主语言展示名（可选字段用）：空 / 解析不出返回 <see langword="null"/>，不回落 JSON 原文。
    /// 与 <see cref="ResolveName"/> 同口径（<c>MergeBaseNameResolver</c>），仅把「空」统一成 <see langword="null"/>
    /// （套在屏端 = 不显示标注，PRD 03 §2.12.2）。
    /// </summary>
    private static string? ResolveNameOrNull(string? localizedJson, string? mainLang)
    {
        if (string.IsNullOrWhiteSpace(localizedJson))
        {
            return null;
        }

        var trimmed = localizedJson.Trim();
        if (trimmed.StartsWith('{'))
        {
            var name = MergeBaseNameResolver.Resolve(trimmed, mainLang);
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }

        return trimmed;
    }

    /// <summary>解析 Id 列表（DDL 规范格式 <c>,g1,g2,</c>；也容忍无逗号的首尾）。</summary>
    private static IReadOnlySet<Guid> ParseGuidSet(string? csv)
    {
        var ids = new HashSet<Guid>();
        if (string.IsNullOrWhiteSpace(csv))
        {
            return ids;
        }

        foreach (var token in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Guid.TryParse(token, CultureInfo.InvariantCulture, out var id) && id != Guid.Empty)
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    /// <summary>解析区域名集合（逗号分隔；大小写不敏感，与 <c>RowVisibility</c> 口径一致）。</summary>
    private static IReadOnlySet<string> ParseAreaSet(string? csv)
    {
        var areas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(csv))
        {
            return areas;
        }

        foreach (var token in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            areas.Add(token);
        }

        return areas;
    }

    /// <summary>屏缺省视图：<c>BaseGroupView</c> = 桌台模式，<c>ItemView</c>/<c>SingleView</c> = 菜品模式。</summary>
    private static DisplayViewMode ParseViewMode(string? defaultView)
        => defaultView is not null
            && (defaultView.Contains("Item", StringComparison.OrdinalIgnoreCase)
                || defaultView.Contains("Single", StringComparison.OrdinalIgnoreCase))
                ? DisplayViewMode.DishMode
                : DisplayViewMode.TableMode;
}
