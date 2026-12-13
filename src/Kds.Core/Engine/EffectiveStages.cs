using Kds.Core.Domain.Enums;
using Kds.Core.Reference;

namespace Kds.Core.Engine;

/// <summary>
/// 有效可见工序推导（派生量，不落库）。
/// </summary>
/// <remarks>
/// 口径（本卡 §4.2 / PRD 07 §9.2）：<c>VisibleStages</c> 非空 → 取之；
/// 空 → 按 <see cref="Stage"/> 角色推导（<c>Role</c>）；综合屏且无角色 → 全集。
/// 非综合屏既无 <c>VisibleStages</c> 又无 <c>Role</c> 时是**空集**（配置错误），不得当全集，
/// 否则不该看的工序会出现在屏上。
/// </remarks>
public static class EffectiveStages
{
    /// <summary>
    /// 解析一块屏的有效可见工序。
    /// </summary>
    /// <param name="type">终端类型。</param>
    /// <param name="role">屏角色（等价于"只看这一道工序"）；<see langword="null"/> = 未配角色。</param>
    /// <param name="visibleStagesCsv">逗号分隔的工序配置（如 <c>"Prep,Cook"</c>）；空/全非法 → 回落 <paramref name="role"/>。</param>
    /// <returns>有效可见工序集合。</returns>
    public static EffectiveStageSet Resolve(TerminalType type, Stage? role, string? visibleStagesCsv)
    {
        var configured = Parse(visibleStagesCsv);
        if (configured.Count > 0)
        {
            return new EffectiveStageSet(configured);
        }

        if (role is { } roleStage)
        {
            return EffectiveStageSet.Of(roleStage);
        }

        return type == TerminalType.Composite ? EffectiveStageSet.Full : EffectiveStageSet.Empty;
    }

    private static IReadOnlySet<Stage> Parse(string? visibleStagesCsv)
    {
        if (string.IsNullOrWhiteSpace(visibleStagesCsv))
        {
            return EffectiveStageSet.Empty.Stages;
        }

        // 规范化：去空白 → 去未知值/数字串 → 去重（集合天然去重）。
        // 运行期"不解析字符串"是热路径纪律（07 §9.2 由 Master 启动/配置变更时投影），
        // 这里是投影入口本身，只跑一次。
        var stages = new HashSet<Stage>();
        foreach (var token in visibleStagesCsv.Split(
                     ',',
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Enum.TryParse<Stage>(token, ignoreCase: true, out var stage) && Enum.IsDefined(stage))
            {
                stages.Add(stage);
            }
        }

        return stages;
    }
}
