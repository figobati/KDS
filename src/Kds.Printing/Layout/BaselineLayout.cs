namespace Kds.Printing.Layout;

/// <summary>物理行中一个 run 的垂直度量输入（未放基线）。</summary>
/// <param name="Text">run 文本。</param>
/// <param name="FontId">FontId。</param>
/// <param name="FontPx">字号（dots）。</param>
/// <param name="Ascent">字身升部（正数，<c>ceil(-Metrics.Ascent)</c>）。</param>
/// <param name="Descent">字身降部（正数，<c>ceil(Metrics.Descent)</c>）。</param>
public sealed record RowRunInput(
    string Text,
    string FontId,
    int FontPx,
    int Ascent,
    int Descent);

/// <summary>物理行中一个 run 的基线放置结果（全行共用 <see cref="BaselineY"/>）。</summary>
/// <param name="Text">run 文本。</param>
/// <param name="FontId">FontId。</param>
/// <param name="FontPx">字号（dots）。</param>
/// <param name="Ascent">字身升部（正数）。</param>
/// <param name="Descent">字身降部（正数）。</param>
/// <param name="BaselineY">共享基线 = 行顶 + 行升部。</param>
public sealed record RowRunPlacement(
    string Text,
    string FontId,
    int FontPx,
    int Ascent,
    int Descent,
    int BaselineY);

/// <summary>物理行基线对齐结果（设计 §3.3 H1）。</summary>
/// <param name="Top">行顶（dots）。</param>
/// <param name="Ascent">行升部 = max(run.Ascent)。</param>
/// <param name="Descent">行降部 = max(run.Descent)。</param>
/// <param name="LineGapDots">行间距（默认 2 dots）。</param>
/// <param name="Height">行高 = Ascent + Descent + LineGapDots。</param>
/// <param name="BaselineY">行唯一基线 = Top + Ascent（所有 run 共用）。</param>
/// <param name="Runs">各 run 放置结果。</param>
public sealed record RowBaselineResult(
    int Top,
    int Ascent,
    int Descent,
    int LineGapDots,
    int Height,
    int BaselineY,
    IReadOnlyList<RowRunPlacement> Runs);

/// <summary>
/// H1 · 多字号混排底边（baseline）对齐（设计 §3.3，写死进单测）。
/// <para>
/// 同一物理行所有 run 共用 <c>baselineY = Row.Top + Row.Ascent</c>；
/// <c>Row.Ascent = max(run.Ascent)</c>、<c>Row.Descent = max(run.Descent)</c>、
/// <c>Row.Height = Ascent + Descent + LineGapDots(默认 2)</c>。<b>禁止顶/底对齐</b>。
/// </para>
/// </summary>
public static class BaselineLayout
{
    /// <summary>默认行间距（dots，设计 §3.3 H1）。</summary>
    public const int DefaultLineGapDots = 2;

    /// <summary>
    /// 对一行 run 统一算行高与基线：所有 run 的 <see cref="RowRunPlacement.BaselineY"/> 相同。
    /// </summary>
    /// <param name="runs">同一物理行的 run 度量输入（非空）。</param>
    /// <param name="rowTop">行顶（dots）。</param>
    /// <param name="lineGapDots">行间距（默认 2，不能为负）。</param>
    /// <returns>行度量 + 各 run 放置结果。</returns>
    public static RowBaselineResult LayoutRow(
        IReadOnlyList<RowRunInput> runs,
        int rowTop,
        int lineGapDots = DefaultLineGapDots)
    {
        ArgumentNullException.ThrowIfNull(runs);
        if (runs.Count == 0)
            throw new ArgumentException("物理行至少需要一个 run。", nameof(runs));
        if (lineGapDots < 0)
            throw new ArgumentOutOfRangeException(nameof(lineGapDots), lineGapDots, "LineGapDots 不能为负。");

        var maxAscent = 0;
        var maxDescent = 0;
        foreach (var run in runs)
        {
            if (run.Ascent > maxAscent)
                maxAscent = run.Ascent;
            if (run.Descent > maxDescent)
                maxDescent = run.Descent;
        }

        var baselineY = rowTop + maxAscent;
        var height = maxAscent + maxDescent + lineGapDots;
        var placements = new RowRunPlacement[runs.Count];
        for (var i = 0; i < runs.Count; i++)
        {
            var run = runs[i];
            placements[i] = new RowRunPlacement(run.Text, run.FontId, run.FontPx, run.Ascent, run.Descent, baselineY);
        }

        return new RowBaselineResult(rowTop, maxAscent, maxDescent, lineGapDots, height, baselineY, placements);
    }
}
