using System.Collections.ObjectModel;
using System.Text.Json;
using Kds.Core.Domain.Enums;

namespace Kds.Core.Engine;

/// <summary>
/// <c>TerminalConfig.MergeRuleByStageJson</c> 的解析结果（设计文档 §3.4，PRD v7.5）：
/// 键 = 工序；缺键 = 该工序无覆盖（用屏级 7 项）。
/// </summary>
/// <remarks>
/// 解析口径（E3：**不抛异常**）：
/// <list type="bullet">
/// <item>空串 / <c>null</c> / 全空白 → 空覆盖集，无 Warning；</item>
/// <item>根不是对象、项不是对象、开关值不是布尔 → 整份非法 → 空覆盖集 + <see cref="EngineWarningCodes.MergeRuleJsonInvalid"/>；</item>
/// <item>未知工序键 / 未知开关键 → 跳过该项并记 Warning（其余合法项照常生效），不静默失效。</item>
/// </list>
/// </remarks>
/// <param name="ByStage">每工序的覆盖项；不存在的工序 = 用屏级值。</param>
public sealed record MergeRuleByStage(IReadOnlyDictionary<Stage, MergeRuleOverride> ByStage)
{
    /// <summary>空覆盖集：三工序统一用屏级 7 项。</summary>
    public static MergeRuleByStage Empty { get; } =
        new(new ReadOnlyDictionary<Stage, MergeRuleOverride>(new Dictionary<Stage, MergeRuleOverride>()));

    /// <summary>解析诊断（非空表示配置已降级，需要 Master 记日志）。</summary>
    public IReadOnlyList<EngineWarning> Warnings { get; init; } = Array.Empty<EngineWarning>();

    /// <summary>解析 <c>MergeRuleByStageJson</c>；任何非法输入都不抛异常。</summary>
    /// <param name="json">JSON 文本，如 <c>{ "Prep": { "Merge_Timeout": false } }</c>。</param>
    public static MergeRuleByStage Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Empty;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return Invalid();
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Invalid();
            }

            var byStage = new Dictionary<Stage, MergeRuleOverride>();
            var warnings = new List<EngineWarning>();

            foreach (var stageProperty in document.RootElement.EnumerateObject())
            {
                if (!TryParseStage(stageProperty.Name, out var stage))
                {
                    warnings.Add(new EngineWarning(
                        EngineWarningCodes.MergeRuleJsonInvalid,
                        $"unknown stage '{stageProperty.Name}'"));
                    continue;
                }

                if (stageProperty.Value.ValueKind != JsonValueKind.Object)
                {
                    return Invalid();
                }

                var switches = new bool?[SwitchCount];
                foreach (var switchProperty in stageProperty.Value.EnumerateObject())
                {
                    var slot = SwitchSlot(switchProperty.Name);
                    if (slot < 0)
                    {
                        warnings.Add(new EngineWarning(
                            EngineWarningCodes.MergeRuleJsonInvalid,
                            $"unknown switch '{switchProperty.Name}'"));
                        continue;
                    }

                    if (switchProperty.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        return Invalid();
                    }

                    switches[slot] = switchProperty.Value.GetBoolean();
                }

                byStage[stage] = new MergeRuleOverride(
                    Merge_DiffOrder: switches[0],
                    Merge_DiffFlavor: switches[1],
                    Merge_DineInTakeaway: switches[2],
                    Merge_ComboAndNormal: switches[3],
                    Merge_Timeout: switches[4],
                    Merge_Rush: switches[5],
                    Merge_Hold: switches[6]);
            }

            var result = new MergeRuleByStage(new ReadOnlyDictionary<Stage, MergeRuleOverride>(byStage));
            return warnings.Count == 0 ? result : result with { Warnings = warnings };
        }
    }

    /// <summary>某工序的生效规则：该工序有覆盖则覆盖，否则整份继承屏级。</summary>
    /// <param name="stage">工序。</param>
    /// <param name="baseRule">屏级 7 项。</param>
    public MergeRule Resolve(Stage stage, MergeRule baseRule)
        => ByStage.TryGetValue(stage, out var overrides) ? baseRule.OverrideWith(overrides) : baseRule;

    private const int SwitchCount = 7;

    private static MergeRuleByStage Invalid()
        => Empty with
        {
            Warnings = new[] { new EngineWarning(EngineWarningCodes.MergeRuleJsonInvalid) },
        };

    private static bool TryParseStage(string name, out Stage stage)
    {
        switch (name.Trim().ToLowerInvariant())
        {
            case "prep":
                stage = Stage.Prep;
                return true;
            case "cook":
                stage = Stage.Cook;
                return true;
            case "expo":
                stage = Stage.Expo;
                return true;
            default:
                stage = default;
                return false;
        }
    }

    /// <summary>开关键 → 槽位（0..6）；未知键返回 -1。大小写不敏感（配置手写容错）。</summary>
    private static int SwitchSlot(string name)
    {
        switch (name.Trim().ToLowerInvariant())
        {
            case "merge_difforder":
                return 0;
            case "merge_diffflavor":
                return 1;
            case "merge_dineintakeaway":
                return 2;
            case "merge_comboandnormal":
                return 3;
            case "merge_timeout":
                return 4;
            case "merge_rush":
                return 5;
            case "merge_hold":
                return 6;
            default:
                return -1;
        }
    }
}
