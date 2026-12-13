namespace Kds.Core.Engine;

/// <summary>
/// 引擎警告：配置降级 / 数据缺失是**正常返回**（E3：策略不抛异常），由 Workflow 统一记日志。
/// </summary>
/// <param name="Code">警告码，取值见 <see cref="EngineWarningCodes"/>。</param>
/// <param name="Detail">可选补充（如原始 JSON 片段），仅用于诊断。</param>
public readonly record struct EngineWarning(string Code, string? Detail = null)
{
    /// <inheritdoc />
    public override string ToString() => Detail is null ? Code : $"{Code}: {Detail}";
}

/// <summary>引擎警告码（字符串常量，追加不改旧值）。</summary>
public static class EngineWarningCodes
{
    /// <summary>归集主名解析为空（LocalizedText 全空 / JSON 非法）。</summary>
    public const string MergeNameEmpty = "MERGE_NAME_EMPTY";

    /// <summary><c>MergeRuleByStageJson</c> 非法或含未知键；已按屏级规则降级。</summary>
    public const string MergeRuleJsonInvalid = "MERGE_RULE_JSON_INVALID";
}
