namespace Kds.Core.Domain;

using Kds.Core.Domain.Enums;

/// <summary>
/// 运行期告警 / 降级码（设计 <c>docs/Design/stage-no-station-degradation.md</c> §4.1）。
/// </summary>
/// <remarks>
/// <para>
/// 这两码**不是** HTTP 错误码：永远不会作为失败信封的 <c>ErrorCode</c> 返回，
/// 只出现在 <c>Warnings[]</c> / <c>OperationLog.WarningCodes</c> / 自检码面。
/// </para>
/// <para>
/// <see cref="StageNoStation"/> 复用 <see cref="ErrorCode.StageNoStation"/> 的既有线上值
/// （与 <c>DisplayWarningCodes.ScreenNoStation</c> 同一做法：「与 ErrorCode 同一个线上码，不另立新码」）。
/// </para>
/// </remarks>
public static class StageWarningCodes
{
    /// <summary>该行命中档口集合为空（三态 ∧ 整行划满时触发有痕降级）。线上码 = <c>STAGE_NO_STATION</c>。</summary>
    public static string StageNoStation => ErrorCode.StageNoStation.ToWireName();

    /// <summary><c>OrderDetail.DishItemId</c> 在 <c>DishItem</c> 表查不到（主数据缺失 / 菜单未同步先到单）。诊断码，仅落留痕与日志。</summary>
    public const string DishItemNotFound = "DISH_ITEM_NOT_FOUND";

    /// <summary><c>OperationLog.WarningCodes</c> 列长度上限（nvarchar(200)）。</summary>
    public const int MaxColumnLength = 200;

    /// <summary>
    /// 把告警码集合格式化成 <c>OperationLog.WarningCodes</c> 列值：分号分隔、去重、保持首次出现顺序；
    /// 空集合返回 <see langword="null"/>（不是空串）；超长按码边界截断到 <see cref="MaxColumnLength"/> 以内。
    /// </summary>
    /// <param name="codes">告警码集合；可为 <see langword="null"/> 或空。</param>
    public static string? ToColumnValue(IReadOnlyList<string>? codes)
    {
        if (codes is null || codes.Count == 0)
        {
            return null;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var joined = new List<string>(codes.Count);
        var length = 0;
        foreach (var code in codes)
        {
            if (string.IsNullOrEmpty(code) || !seen.Add(code))
            {
                continue;
            }

            // +1 为分隔符 ';'
            var extra = joined.Count == 0 ? code.Length : code.Length + 1;
            if (length + extra > MaxColumnLength)
            {
                break;
            }

            joined.Add(code);
            length += extra;
        }

        return joined.Count == 0 ? null : string.Join(';', joined);
    }
}
