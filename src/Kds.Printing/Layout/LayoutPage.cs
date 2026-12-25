namespace Kds.Printing.Layout;

/// <summary>
/// 布局输出的一页（设计 §3.1：<c>LayoutEngine</c> 产出 <c>LayoutPage { Rows[] { Runs[] } }</c>）。
/// <para>折行只产出行与 run 坐标（dots），<b>不画像素</b>（位图渲染是后续卡）。</para>
/// </summary>
/// <param name="PaperWidth">纸宽取值（<c>Mm58</c> / <c>Mm76</c> / <c>Mm80</c>）。</param>
/// <param name="WidthDots">页宽（dots，= <c>Columns × 12</c>）。</param>
/// <param name="HeightDots">页高（dots，= 所有 Row 高度之和）。</param>
/// <param name="Rows">物理行（按 Top 递增，行间无重叠）。</param>
/// <param name="Warnings">布局期收集的告警（去重保序）：<c>SecondaryMissing:{lang}</c>、<c>FontUnavailable:{FontId}</c>、<c>GlyphMissing:U+XXXX</c>。</param>
public sealed record LayoutPage(
    string PaperWidth,
    int WidthDots,
    int HeightDots,
    IReadOnlyList<LayoutRow> Rows,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 一个物理行（H1 底边对齐，设计 §3.3）：行内所有 run 共用同一条 <see cref="BaselineY"/>。
/// </summary>
/// <param name="Top">行顶（dots）。</param>
/// <param name="Height">行高 = <c>Ascent + Descent + LineGapDots(2)</c>。</param>
/// <param name="Ascent">行升部 = max(run.Ascent)。</param>
/// <param name="Descent">行降部 = max(run.Descent)。</param>
/// <param name="BaselineY">全行唯一基线 = <c>Top + Ascent</c>。</param>
/// <param name="Runs">行内 run（按 X 从左到右）。</param>
public sealed record LayoutRow(
    int Top,
    int Height,
    int Ascent,
    int Descent,
    int BaselineY,
    IReadOnlyList<LayoutRun> Runs);

/// <summary>
/// 物理行内的一个文本 run（设计 §3.1：<c>Runs[] {Text, FontId, FontPx, ScaleX, X, BaselineY, …}</c>）。
/// </summary>
/// <param name="Text">run 文本（同一 run 内字体不变）。</param>
/// <param name="FontId">生效字体 FontId（按回退链逐字切分后的该段字体；EscPos 恒为 <c>Builtin</c>）。</param>
/// <param name="FontPx">位图字号 <c>24 × hy × FontScale</c>（副语言 0.75 → 18/36/54 …）。</param>
/// <param name="ScaleX">绘制水平缩放 <c>wx / hy</c>（13 档表 <c>HorizontalScale</c>）。</param>
/// <param name="X">run 起点 X（dots）。</param>
/// <param name="BaselineY">run 基线 Y（dots，= 所在 Row 的 <see cref="LayoutRow.BaselineY"/>）。</param>
/// <param name="Width">run 宽度（dots，已 Round3）。</param>
/// <param name="Size">字号枚举值 0–12（原始档位，副语言仍为主档位 + 0.75 缩放）。</param>
/// <param name="IsSecondary">是否副语言 run（双语 SecondLine / Parenthesis 括号内）。</param>
public sealed record LayoutRun(
    string Text,
    string FontId,
    int FontPx,
    decimal ScaleX,
    decimal X,
    int BaselineY,
    decimal Width,
    int Size,
    bool IsSecondary);
