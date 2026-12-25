namespace Kds.Printing.Rules;

using Kds.Core.Domain.Enums;

/// <summary>
/// <c>PrintRule.Stage</c> 值域与匹配规则：<c>Prep</c> / <c>Cook</c> / <c>Expo</c>（三态门店）或 <c>*</c>（二态门店）。
/// <para>
/// <c>*</c> 不是工序阶段（不是 <see cref="Stage"/> 的成员），只能在 <c>EnableWorkflowState=false</c> 的二态门店出现：
/// 此时划单 hint 的 <c>Stage</c> 为空，规则用 <c>*</c> 承接。值与模式必须一致（三态门店写 <c>*</c>、二态门店写 <c>Prep</c> 都是错配，
/// 保存期拦截 <c>StageModeMismatch</c>，运行期不跨模式命中，见设计 §C6 / 边界用例 B19）。
/// </para>
/// </summary>
public static class PrintRuleStage
{
    /// <summary>二态门店通配值：匹配 <c>Stage=null</c> 的划单。</summary>
    public const string All = "*";

    /// <summary>三态门店允许的工序阶段值（与 <see cref="Stage"/> 枚举名一致，按枚举值升序）。</summary>
    public static IReadOnlyList<string> WorkflowStages { get; } = ["Prep", "Cook", "Expo"];

    /// <summary>全部允许值：三态阶段 + <c>*</c>。</summary>
    public static IReadOnlyList<string> Allowed { get; } = ["Prep", "Cook", "Expo", All];

    /// <summary>是否为允许的取值（严格：大小写敏感、不做 Trim）。</summary>
    /// <param name="stage">取自 <c>PrintRule.Stage</c> 的值。</param>
    /// <returns>值在 <see cref="Allowed"/> 内为 <see langword="true"/>。</returns>
    public static bool IsAllowed(string? stage)
        => stage is not null && Allowed.Contains(stage, StringComparer.Ordinal);

    /// <summary>把保存请求的 <c>Stage</c> 文本规范成落库值（<c>prep</c> / <c>Pre</c> 等大小写不敏感写法按枚举名归一）。</summary>
    /// <param name="raw">请求里的原始文本。</param>
    /// <param name="stage">规范化后的取值（失败为 <see langword="null"/>）。</param>
    /// <param name="errorReason">失败原因码（成功为 <see langword="null"/>）。</param>
    /// <returns>是否合法。</returns>
    public static bool TryNormalize(string? raw, out string? stage, out string? errorReason)
    {
        stage = null;
        errorReason = null;

        var trimmed = raw?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            errorReason = "StageRequired";
            return false;
        }

        if (string.Equals(trimmed, All, StringComparison.Ordinal))
        {
            stage = All;
            return true;
        }

        foreach (var candidate in WorkflowStages)
        {
            if (string.Equals(trimmed, candidate, StringComparison.OrdinalIgnoreCase))
            {
                stage = candidate;
                return true;
            }
        }

        errorReason = $"StageInvalid:{trimmed}";
        return false;
    }

    /// <summary>取值是否属于二态门店专用（<c>*</c>）。</summary>
    /// <param name="stage">规则取值。</param>
    /// <returns>是 <c>*</c> 为 <see langword="true"/>。</returns>
    public static bool IsTwoStateWildcard(string? stage)
        => string.Equals(stage, All, StringComparison.Ordinal);

    /// <summary>规则取值与门店流转模式是否匹配（保存期校验 <c>StageModeMismatch</c>）。</summary>
    /// <param name="stage">规则取值。</param>
    /// <param name="enableWorkflowState">门店 <c>StoreConfig.EnableWorkflowState</c>：<see langword="false"/> = 二态门店。</param>
    /// <returns>匹配为 <see langword="true"/>。</returns>
    public static bool IsStageModeCompatible(string? stage, bool enableWorkflowState)
        => IsAllowed(stage) && IsTwoStateWildcard(stage) != enableWorkflowState;

    /// <summary>
    /// 路由命中判定：规则取值是否匹配实际划单阶段。
    /// <para>
    /// <c>*</c> 只匹配 <paramref name="actualStage"/> 为 <see langword="null"/>（二态门店划单）；
    /// <c>Prep</c> / <c>Cook</c> / <c>Expo</c> 只在阶段相等时命中 —— 不跨模式误配（B19）。
    /// </para>
    /// </summary>
    /// <param name="ruleStage">规则上的 <c>Stage</c>。</param>
    /// <param name="actualStage">本次划单的阶段；二态门店为 <see langword="null"/>。</param>
    /// <returns>命中为 <see langword="true"/>。</returns>
    public static bool Matches(string? ruleStage, Stage? actualStage)
    {
        if (IsTwoStateWildcard(ruleStage))
        {
            return actualStage is null;
        }

        return actualStage is not null
            && string.Equals(ruleStage, actualStage.Value.ToString(), StringComparison.Ordinal);
    }
}
