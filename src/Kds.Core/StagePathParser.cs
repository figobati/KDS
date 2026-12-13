namespace Kds.Core;

using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports;

/// <summary>
/// StagePath 解析与规范化（设计 §2.4）。
/// </summary>
public static class StagePathParser
{
    /// <summary>
    /// 按优先级解析：<c>Workflow(Item) &gt; Workflow(Type) &gt; DishType.DefaultStagePath &gt; [Prep,Cook,Expo]</c>。
    /// 取第一个非空白来源，**不做交集/并集**。
    /// </summary>
    public static StagePathSnapshot Resolve(string? itemScopePath, string? typeScopePath, string? typeDefaultPath)
        => Normalize(FirstNonBlank(itemScopePath, typeScopePath, typeDefaultPath));

    /// <summary>
    /// 规范化：去空白 → 去未知值 → 去重（保留首次）→ 按 Prep,Cook,Expo 系统序重排。
    /// </summary>
    /// <remarks>
    /// 非法值不抛异常：部分未知 → 丢弃并记 <c>STAGE_PATH_UNKNOWN_STAGE</c> 警告；
    /// 全部非法 → 降级为 <c>[Expo]</c> 并记 <c>STAGE_PATH_ALL_INVALID</c> 错误（设计 §2.4）。
    /// </remarks>
    public static StagePathSnapshot Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return StagePathSnapshot.Default;
        }

        var tokens = raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
        {
            return StagePathSnapshot.Default;
        }

        // SortedSet 按枚举值排序 = 系统序（Prep 1 < Cook 2 < Expo 3），天然完成「去重 + 重排」
        var stages = new SortedSet<Stage>();
        var issues = new List<StagePathIssue>();
        var known = 0;
        foreach (var token in tokens)
        {
            if (TryParseStage(token, out var stage))
            {
                known++;
                stages.Add(stage);
                continue;
            }

            issues.Add(new StagePathIssue(StagePathIssueCode.UnknownStage, StagePathSeverity.Warning, token));
        }

        if (known == 0)
        {
            return new StagePathSnapshot(
                [Stage.Expo],
                [new StagePathIssue(StagePathIssueCode.AllInvalid, StagePathSeverity.Error, null)]);
        }

        return new StagePathSnapshot([.. stages], [.. issues]);
    }

    private static string? FirstNonBlank(params string?[] candidates)
        => candidates.FirstOrDefault(candidate => !string.IsNullOrWhiteSpace(candidate));

    private static bool TryParseStage(string token, out Stage stage)
    {
        // 契约里存 PascalCase 文本；比较用 OrdinalIgnoreCase，避免大小写差异被当成未知工序
        if (Enum.TryParse(token, ignoreCase: true, out stage) && Enum.IsDefined(stage))
        {
            return true;
        }

        stage = default;
        return false;
    }
}
