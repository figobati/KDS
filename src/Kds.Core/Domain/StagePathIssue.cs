namespace Kds.Core.Domain;

/// <summary>StagePath 解析问题的严重级别（设计 §2.4）。</summary>
public enum StagePathSeverity
{
    /// <summary>警告：部分值被丢弃，路径仍可用。</summary>
    Warning = 0,

    /// <summary>错误：全部值非法，已降级为兜底路径。</summary>
    Error = 1,
}

/// <summary>StagePath 解析问题码（设计 §2.4）。</summary>
public enum StagePathIssueCode
{
    /// <summary>出现未知工序值，已丢弃该值。</summary>
    UnknownStage = 0,

    /// <summary>全部工序值非法，已降级为 <c>[Expo]</c>。</summary>
    AllInvalid = 1,
}

/// <summary>
/// 一条 StagePath 解析问题。解析结果**不抛异常**（铁律 E3），问题随快照一并返回给调用方记日志。
/// </summary>
/// <param name="Code">问题码。</param>
/// <param name="Severity">严重级别。</param>
/// <param name="Token">触发问题的原始片段（如未知工序 <c>Wok</c>）。</param>
public sealed record StagePathIssue(StagePathIssueCode Code, StagePathSeverity Severity, string? Token)
{
    /// <summary>线上码（设计 §2.4：<c>STAGE_PATH_UNKNOWN_STAGE</c> / <c>STAGE_PATH_ALL_INVALID</c>）。</summary>
    public string WireCode => Code switch
    {
        StagePathIssueCode.UnknownStage => "STAGE_PATH_UNKNOWN_STAGE",
        StagePathIssueCode.AllInvalid => "STAGE_PATH_ALL_INVALID",
        _ => "STAGE_PATH_UNKNOWN_ISSUE",
    };
}
