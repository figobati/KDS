namespace Kds.Core.Archive;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;

/// <summary>
/// 卷内一行 <c>OrderHeader</c> 的规范化输入（设计 <c>docs/Design/archive-businessday-logs.md</c> §6.3）。
/// <para><see cref="Values"/> 按 <see cref="ArchiveChecksum.OrderHeaderColumns"/> 的列序给值，元素为投影后的 CLR 值（null/string/bool/decimal/DateOnly/DateTimeOffset/Guid/枚举）。</para>
/// </summary>
/// <param name="OrderId">排序键（主键，按 <c>"D"</c> 小写文本 ordinal 升序）。</param>
/// <param name="Values">列值（长度须 == <see cref="ArchiveChecksum.OrderHeaderColumns"/>.Count）。</param>
public sealed record ArchiveHeaderCanonical(Guid OrderId, IReadOnlyList<object?> Values);

/// <summary>
/// 卷内一行 <c>OrderDetail</c> 的规范化输入（设计 §6.3）。
/// <para><see cref="Values"/> 按 <see cref="ArchiveChecksum.OrderDetailColumns"/> 的列序给值。</para>
/// </summary>
/// <param name="DetailId">排序键（主键，按 <c>"D"</c> 小写文本 ordinal 升序）。</param>
/// <param name="Values">列值（长度须 == <see cref="ArchiveChecksum.OrderDetailColumns"/>.Count）。</param>
public sealed record ArchiveDetailCanonical(Guid DetailId, IReadOnlyList<object?> Values);

/// <summary>
/// 归档卷 Checksum 定稿算法（设计 §6.3）：卷内 <c>OrderHeader</c> 全表 + <c>OrderDetail</c> 全表规范化文本的 SHA-256。
/// <para>
/// 规范化：<c>OrderHeader</c> 按 <c>OrderId</c>、<c>OrderDetail</c> 按 <c>DetailId</c> 的 <c>"D"</c> 小写文本 ordinal 排序；
/// 每行前缀 <c>H|</c> / <c>D|</c>，字段按固定列序以 <c>|</c> 连接，行尾 <c>\n</c>（末行也带）；
/// 值规范化：null → 空串、bool → <c>1</c>/<c>0</c>、decimal → 去尾零、<c>DateOnly</c> → <c>yyyy-MM-dd</c>、
/// <c>DateTimeOffset</c> → 秒级 <c>yyyy-MM-ddTHH:mm:sszzz</c>、<c>Guid</c> → <c>"D"</c> 小写、
/// 枚举 → 枚举名、字符串 → 转义 <c>\</c>→<c>\\</c>、<c>|</c>→<c>\|</c>、LF→<c>\n</c>、CR→<c>\r</c>。
/// 整体 UTF-8（无 BOM）→ SHA-256 → 64 字符小写 hex（无 <c>sha256:</c> 前缀）。
/// </para>
/// <para>两套卷实现共用本函数（各自把 SQL 行投影成 canonical 记录），<b>不对文件字节求哈希</b>（VACUUM/页布局会变）。</para>
/// </summary>
public static class ArchiveChecksum
{
    /// <summary>订单头行前缀。</summary>
    public const string HeaderPrefix = "H";

    /// <summary>订单明细行前缀。</summary>
    public const string DetailPrefix = "D";

    /// <summary>空串的 SHA-256（空卷 0 行时的期望值）。</summary>
    public const string EmptySha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    /// <summary><c>OrderHeader</c> 列序（25 列 = 主库 DDL 列序 = 实体属性声明序）。</summary>
    public static readonly IReadOnlyList<string> OrderHeaderColumns =
    [
        "OrderId", "StoreId", "PosOrderNo", "OrderType", "GuestCount", "TableUids", "PosSource", "IsSharedTable", "IsHeld",
        "OrderCreateTime", "ReceivedAt", "CompletedAt", "BusinessDate", "MealPeriod", "Remark", "NoticeName", "NoticeAt",
        "OrderStatus", "Version", "HqUploadedAt", "CreatedAt", "CreatedBy", "UpdatedAt", "UpdatedBy", "IsDeleted",
    ];

    /// <summary><c>OrderDetail</c> 列序（85 列 = 主库 DDL 列序 = 实体属性声明序）。</summary>
    public static readonly IReadOnlyList<string> OrderDetailColumns =
    [
        "DetailId", "OrderId", "TableId", "LineNo", "DishItemId", "DishName", "Spec", "Taste", "Method", "Qty",
        "CompletedQty", "CancelledQty", "QtyStepSnapshot", "Unit", "TableNo", "TableSortOrder", "IsGift", "GiftQty",
        "IsCancel", "IsRush", "IsRemind", "IsAdded", "IsHold", "IsFire", "SpecialFlags", "NoticeName", "NoticeAt",
        "IsComboItem", "ComboNo", "ComboName", "ComboSeq", "ComboItemTotal", "WaiterName", "UnitPrice", "Amount",
        "RemindCount", "RemindAt", "RemindBy", "CancelAt", "CancelBy", "CancelReason", "VoidQty", "VoidReasonCode",
        "VoidRemark", "VoidAt", "VoidBy", "WorkflowStage", "StageStatus", "StagePathSnapshot", "StageStandardSeconds",
        "StageBeginTime", "StageCompleteTime", "StageElapsedSeconds", "StatusUpdatedAt", "LastBumpStage",
        "LastBumpTerminalId", "LastBumpOperator", "LastBumpAt", "CurrentStationId", "SkippedStages", "NotifyState",
        "NotifyFlags", "FirstFireAt", "LastFireAt", "HoldCount", "HoldAccumSeconds", "TotalWaitBeginTime",
        "TotalTimeoutSeconds", "TotalTimeoutSource", "ProducedAt", "ProducedSeconds", "IsTimeout", "TimeoutSeconds",
        "BusinessDate", "MealPeriod", "IsCrossDay", "CrossDayDays", "ClosedAt", "ClosedReason", "Version", "CreatedAt",
        "CreatedBy", "UpdatedAt", "UpdatedBy", "IsDeleted",
    ];

    /// <summary>单个字段值规范化（§6.3 取值规则：null/布尔/decimal/日期/时间/Guid/枚举/字符串转义）。</summary>
    /// <param name="value">列值（可为 null）。</param>
    /// <returns>规范化后的文本（不含分隔符）。</returns>
    public static string Normalize(object? value) => value switch
    {
        null => string.Empty,
        string text => Escape(text),
        bool flag => flag ? "1" : "0",
        decimal number => NormalizeDecimal(number),
        DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTimeOffset time => TruncateToSecond(time).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
        Guid guid => guid.ToString("D"),
        Enum enumValue => enumValue.ToString(),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    /// <summary>字符串转义：<c>\</c>→<c>\\</c>、<c>|</c>→<c>\|</c>、LF→<c>\n</c>、CR→<c>\r</c>。</summary>
    /// <param name="value">原始字符串（可为 null）。</param>
    /// <returns>转义后的文本。</returns>
    public static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length + 8);
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '|':
                    builder.Append("\\|");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                default:
                    builder.Append(ch);
                    break;
            }
        }

        return builder.ToString();
    }

    /// <summary>decimal 去尾零（<c>1.50</c> 与 <c>1.5</c> 同文本；<c>0.000</c> → <c>0</c>）。</summary>
    /// <param name="value">decimal 值。</param>
    /// <returns>无尾零的 InvariantCulture 文本。</returns>
    public static string NormalizeDecimal(decimal value)
    {
        if (value == 0m)
        {
            return "0";
        }

        return value.ToString("0.############################", CultureInfo.InvariantCulture);
    }

    /// <summary>时间截断到秒（写库统一秒级；毫秒/更高精度被丢弃）。</summary>
    /// <param name="value">带偏移时间。</param>
    /// <returns>秒级 <see cref="DateTimeOffset"/>（保留原偏移）。</returns>
    public static DateTimeOffset TruncateToSecond(DateTimeOffset value)
        => new(value.Ticks - (value.Ticks % TimeSpan.TicksPerSecond), value.Offset);

    /// <summary>把一行 <c>OrderHeader</c> 规范化成文本行 <c>H|…\n</c>（校验列数）。</summary>
    /// <param name="row">订单头行。</param>
    /// <returns>规范文本行（含行尾 <c>\n</c>）。</returns>
    /// <exception cref="ArgumentException">值数量与 <see cref="OrderHeaderColumns"/> 列数不一致。</exception>
    public static string FormatHeaderLine(ArchiveHeaderCanonical row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return FormatLine(HeaderPrefix, row.Values, OrderHeaderColumns.Count, nameof(ArchiveHeaderCanonical));
    }

    /// <summary>把一行 <c>OrderDetail</c> 规范化成文本行 <c>D|…\n</c>（校验列数）。</summary>
    /// <param name="row">订单明细行。</param>
    /// <returns>规范文本行（含行尾 <c>\n</c>）。</returns>
    /// <exception cref="ArgumentException">值数量与 <see cref="OrderDetailColumns"/> 列数不一致。</exception>
    public static string FormatDetailLine(ArchiveDetailCanonical row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return FormatLine(DetailPrefix, row.Values, OrderDetailColumns.Count, nameof(ArchiveDetailCanonical));
    }

    /// <summary>
    /// 计算卷 Checksum（§6.3 定稿）：订单头（按 OrderId）+ 明细（按 DetailId）排序后逐行规范化 → SHA-256 小写 hex。
    /// </summary>
    /// <param name="headers">卷内 <c>OrderHeader</c> 全表行（顺序无关）。</param>
    /// <param name="details">卷内 <c>OrderDetail</c> 全表行（顺序无关）。</param>
    /// <returns>64 字符小写 hex（空卷 = <see cref="EmptySha256"/>）。</returns>
    public static string Compute(IEnumerable<ArchiveHeaderCanonical> headers, IEnumerable<ArchiveDetailCanonical> details)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(details);

        var builder = new StringBuilder();
        foreach (var header in headers.OrderBy(x => x.OrderId.ToString("D"), StringComparer.Ordinal))
        {
            builder.Append(FormatHeaderLine(header));
        }

        foreach (var detail in details.OrderBy(x => x.DetailId.ToString("D"), StringComparer.Ordinal))
        {
            builder.Append(FormatDetailLine(detail));
        }

        return Sha256Hex(builder.ToString());
    }

    /// <summary>对已规范化文本求 SHA-256 → 64 字符小写 hex。</summary>
    /// <param name="canonicalText">规范文本（UTF-8，无 BOM）。</param>
    /// <returns>64 字符小写 hex。</returns>
    public static string Sha256Hex(string canonicalText)
    {
        ArgumentNullException.ThrowIfNull(canonicalText);
        var bytes = Encoding.UTF8.GetBytes(canonicalText);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    private static string FormatLine(string prefix, IReadOnlyList<object?> values, int expectedCount, string paramName)
    {
        if (values is null)
        {
            throw new ArgumentException("行值为 null", paramName);
        }

        if (values.Count != expectedCount)
        {
            throw new ArgumentException($"列数不一致：实际 {values.Count}，期望 {expectedCount}", paramName);
        }

        var builder = new StringBuilder();
        builder.Append(prefix);
        foreach (var value in values)
        {
            builder.Append('|');
            builder.Append(Normalize(value));
        }

        builder.Append('\n');
        return builder.ToString();
    }
}
