using Kds.Core.Domain.Enums;

namespace Kds.Core.Voice;

/// <summary>
/// 一次叫号的渲染上下文（8 个变量的取值 + 播报语言）。纯数据，无行为、无 IO。
/// </summary>
/// <remarks>
/// <para>
/// 由调用方（<c>CallService</c> / 预览端点）按模板用到的变量集「按需」填值：用不到的变量留 <see langword="null"/> 即可，
/// 渲染只读模板里出现的占位符。变量空值口径（设计 §4.1）由渲染器统一实现：
/// <c>{TableName}</c> 空 → 取 <c>{TableNo}</c>；<c>{DishCount}</c> = <c>{DishNames}</c> 去重后的 N（空 → <c>"0"</c>）；
/// <c>{GuestCount}</c> null/≤0 → <c>""</c>；其余 null → <c>""</c>。
/// </para>
/// <para>
/// <see cref="DishNames"/> 传**原始顺序**（按 <c>LineNo</c> 升序解析好的菜名，可含重复）；去重与截断在渲染器里做。
/// <see cref="DishName"/> 缺省（null/空白）时取 <see cref="DishNames"/> 去重后的第 1 个（<c>Timeout</c> 可传触发超时那行）。
/// </para>
/// </remarks>
public sealed record VoiceRenderContext
{
    /// <summary>播报语言（决定分隔符与 <c>tts.list.more</c> 后缀）。</summary>
    public string Lang { get; init; } = VoiceVariables.LangZhCn;

    /// <summary>本卡桌号。</summary>
    public string? TableNo { get; init; }

    /// <summary>联台桌号（<c>A05+A06</c>，见 <see cref="VoiceVariables.JoinTableNos"/>）。</summary>
    public string? TableNos { get; init; }

    /// <summary>桌台名（本地化解析值；空则 <c>{TableName}</c> 取 <see cref="TableNo"/>）。</summary>
    public string? TableName { get; init; }

    /// <summary>本卡明细的菜名序列（已排除退菜/报损/关闭行，按 <c>LineNo</c> 升序，可含重复）。</summary>
    public IReadOnlyList<string>? DishNames { get; init; }

    /// <summary>单个菜名（仅 <c>Timeout</c> / <c>SoldOut</c> 使用；缺省取 <see cref="DishNames"/> 第 1 个）。</summary>
    public string? DishName { get; init; }

    /// <summary>就餐人数（null / ≤0 → <c>""</c>）。</summary>
    public int? GuestCount { get; init; }

    /// <summary>门店名（V1 取主语言解析值）。</summary>
    public string? StoreName { get; init; }

    /// <summary>全空上下文（所有变量取空，仅用于兜底/测试）。</summary>
    public static VoiceRenderContext Empty { get; } = new();
}

/// <summary>
/// <c>{DishNames}</c> / <c>{DishName}</c> / <c>{DishCount}</c> 的取值行（设计 §4.1 Q2 结果的一行）。
/// </summary>
/// <param name="LineNo">POS 行号（排序键）。</param>
/// <param name="Stage">行当前工序（<see cref="WorkflowStage.Cancelled"/> / <see cref="WorkflowStage.Void"/> / <see cref="WorkflowStage.Closed"/> 不入列）。</param>
/// <param name="Name">已按播报语言解析好的菜名（缺译时调用方已回退到 <c>OrderDetail.DishName</c> 快照）。</param>
public readonly record struct VoiceDishLine(int LineNo, WorkflowStage Stage, string? Name);

/// <summary>
/// Q2 结果 → <c>{DishNames}</c> 取值集合的纯函数口径（设计 §4.1 Q2：<c>WHERE WorkflowStage NOT IN ('Cancelled','Closed','Void') ORDER BY LineNo</c>）。
/// </summary>
/// <remarks>
/// SQL 已做同样过滤/排序；本类是同一条口径的 Core 侧真值（供 <c>CallService</c> 内存在必要时复用，及 Core 单测覆盖 B14/B15/B16）。
/// </remarks>
public static class VoiceDishLines
{
    /// <summary>该行是否计入 <c>{DishNames}</c>（排除 <c>Cancelled</c> / <c>Void</c> / <c>Closed</c>）。</summary>
    /// <param name="stage">行当前工序。</param>
    public static bool IsIncluded(WorkflowStage stage)
        => stage is not (WorkflowStage.Cancelled or WorkflowStage.Void or WorkflowStage.Closed);

    /// <summary>
    /// 明细行 → 菜名序列（排除退菜/报损/关闭行 → 按 <see cref="VoiceDishLine.LineNo"/> 升序 → 取非空白菜名）。
    /// <b>不去重</b>（去重在 <see cref="VoiceVariables.FormatDishNames"/> 里按出现顺序做，保证 <c>{DishCount}</c> 与 <c>{DishNames}</c> 的 N 同源）。
    /// </summary>
    /// <param name="lines">明细行序列（可乱序、可含退菜/报损行）。</param>
    public static IReadOnlyList<string> CollectDishNames(IEnumerable<VoiceDishLine>? lines)
    {
        if (lines is null)
        {
            return [];
        }

        var names = new List<string>();
        foreach (var line in lines.Where(static line => IsIncluded(line.Stage)).OrderBy(static line => line.LineNo))
        {
            if (!string.IsNullOrWhiteSpace(line.Name))
            {
                names.Add(line.Name);
            }
        }

        return names;
    }
}
