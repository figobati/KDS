using Kds.Core.Domain.Enums;
using Kds.Core.Engine;
using Kds.Core.Reference;

namespace Kds.Workflow.Display;

/// <summary>
/// 屏幕组装 pipeline（设计 §6.2 <c>DisplayProjection</c> / §6.5「组装顺序」）：<b>过滤 → 分组 → MergeKey</b>。
/// </summary>
/// <remarks>
/// <para>
/// <b>顺序固定、不可交换</b>，每一段只吃内存快照，全程 0 次 DB 查询（红线 1 / 铁律 E2）：
/// </para>
/// <list type="number">
/// <item>
/// <b>过滤</b>：<see cref="RowVisibility"/> 三维（工序 × 档口 × 桌台/区域）判定
/// ——工序维度只认 <see cref="DisplayRow.Stage"/>，不认主状态；桌台范围在行级过滤、分组之前，
/// 因此三种视图（桌台 / 菜品合并 / 拆成单份）范围一致，不会出现"桌台模式筛了、菜品模式没筛"（PRD 04 §3.0.3）。
/// </item>
/// <item>
/// <b>分组</b>：桌台模式按 <see cref="TableCardKey"/>（= 一条 <c>OrderTableRel</c>，D10 禁字符串分组）；
/// 菜品模式按**品项名**分桶（D9/D13），桶名归一化与 <see cref="MergeKeyBuilder"/> 的 <c>n</c> 段完全一致，
/// 保证"键相同 ⟹ 同在桶内"，不会出现两个桶里各有一张同键卡。
/// </item>
/// <item>
/// <b>MergeKey</b>：只对分组后的存活行调用 <see cref="MergeKeyBuilder.BuildForStages"/>
/// （每可见工序一份键；桌台模式也预计算，切模式零请求）；菜品模式再按键成卡。
/// </item>
/// </list>
/// <para>
/// **不重算任何 Core 已有的判定**（<see cref="RowVisibility"/> / <see cref="MergeKeyBuilder"/> / <see cref="MergeRuleByStage"/>），
/// 本类只负责顺序与装配；策略一律返回结果、不抛异常（E3）。
/// </para>
/// </remarks>
public static class DisplayAssembler
{
    /// <summary>
    /// 组装一块屏的一屏数据。
    /// </summary>
    /// <param name="request">组装请求（屏范围 + 模式 + 候选行 + 合并条件）。</param>
    /// <returns>
    /// 组装结果：存活行（输入顺序）+ 卡片（首现顺序）+ 警告。
    /// 输入缺失（<paramref name="request"/> 为 <see langword="null"/>、行集合为空）返回空结果，不抛异常。
    /// </returns>
    public static DisplayAssemblyResult Assemble(DisplayAssemblyRequest request)
    {
        if (request is null)
        {
            return new DisplayAssemblyResult(
                DisplayRowsetKind.Pending,
                Array.Empty<AssembledRow>(),
                Array.Empty<DisplayCard>(),
                SourceRowCount: 0,
                Array.Empty<EngineWarning>());
        }

        var screen = request.Screen;
        var warnings = BuildScreenWarnings(screen);

        // ① 过滤：三维范围（工序 × 档口 × 桌台/区域），落在明细行、在分组之前
        var visible = new List<DisplayRow>(request.Rows?.Count ?? 0);
        if (request.Rows is { } candidates)
        {
            foreach (var row in candidates)
            {
                if (RowVisibility.IsVisible(screen, row.VisibilityInput))
                {
                    visible.Add(row);
                }
            }
        }

        if (request.View == DisplayViewMode.DishMode
            && visible.Any(static row => string.IsNullOrWhiteSpace(row.Merge.MergeBaseName)))
        {
            // 主名解析为空：菜品模式只能落成一张无名卡，必须告警（不抛异常）
            warnings.Add(new EngineWarning(EngineWarningCodes.MergeNameEmpty));
        }

        // ② 分组：桌台模式按 OrderTableRel；菜品模式按品项名（桶内再按键成卡，见 ③）
        var groups = GroupRows(request.View, visible);

        // ③ MergeKey：只对分组后的存活行计算（每可见工序一份键）
        var assembled = new AssembledRow[visible.Count];
        foreach (var group in groups)
        {
            foreach (var index in group.Indexes)
            {
                assembled[index] = BuildRow(visible[index], request, screen);
            }
        }

        var cards = BuildCards(groups, assembled);

        // 存活行按输入顺序回传：切模式时渲染层直接复用这份行，不需重新请求
        var rows = new List<AssembledRow>(visible.Count);
        foreach (var row in assembled)
        {
            rows.Add(row);
        }

        return new DisplayAssemblyResult(
            request.Kind,
            rows,
            cards,
            SourceRowCount: request.Rows?.Count ?? 0,
            warnings);
    }

    private static List<EngineWarning> BuildScreenWarnings(in ScreenScope screen)
    {
        var warnings = new List<EngineWarning>(capacity: 2);

        if (screen.VisibleStages.IsEmpty)
        {
            // 配置错误：该屏任何工序都不可见，整屏无数据（PRD 04 §4.3 V8 的反面）
            warnings.Add(new EngineWarning(DisplayWarningCodes.ScreenNoVisibleStage));
        }

        if (screen.Type != TerminalType.Composite && !screen.HasStationScope)
        {
            // 档口屏未绑档口 = 永远无数据；综合屏同样配置则是"不约束"，故只在非综合屏告警（V6/V7）
            warnings.Add(new EngineWarning(DisplayWarningCodes.ScreenNoStation));
        }

        return warnings;
    }

    private static List<RowGroup> GroupRows(DisplayViewMode view, List<DisplayRow> visible)
    {
        return view == DisplayViewMode.DishMode
            ? GroupByDishName(visible)
            : GroupByOrderTableRel(visible);
    }

    /// <summary>桌台模式：业务键 <c>(OrderId, TableId)</c>，一条关联 = 一卡，卡内不合并（D10 / PRD 04 §3.1）。</summary>
    private static List<RowGroup> GroupByOrderTableRel(List<DisplayRow> visible)
    {
        var groups = new List<RowGroup>();
        var slotByKey = new Dictionary<TableCardKey, int>();

        for (var index = 0; index < visible.Count; index++)
        {
            var key = new TableCardKey(visible[index].Line.OrderId, visible[index].Line.TableId);
            if (!slotByKey.TryGetValue(key, out var slot))
            {
                slot = groups.Count;
                slotByKey.Add(key, slot);
                groups.Add(new RowGroup(DisplayCardKind.Table, key, dishName: null));
            }

            groups[slot].Indexes.Add(index);
        }

        return groups;
    }

    /// <summary>
    /// 菜品模式：按品项名分桶（D9）。桶名归一化必须与 <see cref="MergeKeyBuilder"/> 的
    /// <c>n</c> 段（<c>Trim().ToLowerInvariant()</c>）逐字一致——键里含名，键相同必然同桶。
    /// </summary>
    private static List<RowGroup> GroupByDishName(List<DisplayRow> visible)
    {
        var groups = new List<RowGroup>();
        var slotByName = new Dictionary<string, int>(StringComparer.Ordinal);

        for (var index = 0; index < visible.Count; index++)
        {
            var name = visible[index].Merge.MergeBaseName;
            var normalized = (name ?? string.Empty).Trim().ToLowerInvariant();
            if (!slotByName.TryGetValue(normalized, out var slot))
            {
                slot = groups.Count;
                slotByName.Add(normalized, slot);
                groups.Add(new RowGroup(DisplayCardKind.Dish, tableKey: null, dishName: (name ?? string.Empty).Trim()));
            }

            groups[slot].Indexes.Add(index);
        }

        return groups;
    }

    private static AssembledRow BuildRow(
        in DisplayRow row,
        DisplayAssemblyRequest request,
        in ScreenScope screen)
    {
        // 「拆成单份」以请求级（屏端开关）为准，覆盖行上的同名开关，避免两处真值
        var merge = row.Merge with { SinglePortion = request.SinglePortion };

        // 每工序一份键：只算该屏可见工序（§3.3 / §3.4）
        var keys = MergeKeyBuilder.BuildForStages(
            merge,
            request.BaseRule,
            request.StageOverrides,
            screen.VisibleStages);

        return new AssembledRow(row, keys);
    }

    private static List<DisplayCard> BuildCards(List<RowGroup> groups, AssembledRow[] assembled)
    {
        var cards = new List<DisplayCard>(groups.Count);

        foreach (var group in groups)
        {
            if (group.Kind == DisplayCardKind.Table)
            {
                var rows = new List<AssembledRow>(group.Indexes.Count);
                foreach (var index in group.Indexes)
                {
                    rows.Add(assembled[index]);
                }

                cards.Add(new DisplayCard(
                    DisplayCardKind.Table,
                    group.TableKey,
                    DishName: null,
                    Stage: null,
                    Key: null,
                    rows));
                continue;
            }

            AddDishCards(cards, group, assembled);
        }

        return cards;
    }

    /// <summary>
    /// 菜品模式的卡 = 桶内 **(工序, MergeKey)** 相同的一组行。
    /// 卡片只落在行的**当前**工序（Cook 行不进 Prep 卡），键本身按全部可见工序预算好。
    /// </summary>
    private static void AddDishCards(List<DisplayCard> cards, RowGroup group, AssembledRow[] assembled)
    {
        var rowsByKey = new Dictionary<(Stage Stage, MergeKey Key), List<AssembledRow>>();
        var keyOrder = new List<(Stage Stage, MergeKey Key)>();

        foreach (var index in group.Indexes)
        {
            var row = assembled[index];
            if (!row.TryGetCurrentKey(out var key))
            {
                // 过滤（工序可见）保证了键存在；万一缺失则跳过成卡，宁可少一卡也不误合并
                continue;
            }

            var slot = (row.Stage, key);
            if (!rowsByKey.TryGetValue(slot, out var rows))
            {
                rows = new List<AssembledRow>();
                rowsByKey.Add(slot, rows);
                keyOrder.Add(slot);
            }

            rows.Add(row);
        }

        foreach (var slot in keyOrder)
        {
            cards.Add(new DisplayCard(
                DisplayCardKind.Dish,
                TableKey: null,
                group.DishName,
                slot.Stage,
                slot.Key,
                rowsByKey[slot]));
        }
    }

    /// <summary>分组中间态：组内保存 ① 存活行的下标（保持输入顺序）。</summary>
    private sealed class RowGroup(
        DisplayCardKind kind,
        TableCardKey? tableKey,
        string? dishName)
    {
        public DisplayCardKind Kind { get; } = kind;

        public TableCardKey? TableKey { get; } = tableKey;

        public string? DishName { get; } = dishName;

        public List<int> Indexes { get; } = [];
    }
}
