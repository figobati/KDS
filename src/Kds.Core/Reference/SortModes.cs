namespace Kds.Core.Reference;

/// <summary>
/// 桌台模式排序值域（设计 docs/Design/sort-modes.md §4.1 / D1）：5 个规范值，全部 PascalCase 英文码。
/// </summary>
public static class TableViewSortModes
{
    /// <summary>按桌台排序号（<c>DiningTable.SortOrder</c>，默认）。</summary>
    public const string TableOrder = "TableOrder";

    /// <summary>按桌台号（<c>TableCode</c> 自然序）。</summary>
    public const string TableCode = "TableCode";

    /// <summary>按桌台名。</summary>
    public const string TableName = "TableName";

    /// <summary>按区域。</summary>
    public const string Area = "Area";

    /// <summary>按等待时长（倒序，最久优先）。</summary>
    public const string WaitDuration = "WaitDuration";

    /// <summary>规范值全集（顺序即 UI 选项顺序）。</summary>
    public static readonly IReadOnlyList<string> All =
    [
        TableOrder,
        TableCode,
        TableName,
        Area,
        WaitDuration,
    ];
}

/// <summary>
/// 菜品模式（合并形态）排序值域（设计 docs/Design/sort-modes.md §4.1 / D1）：表级 5 值 + <see cref="DishName"/>。
/// </summary>
public static class ItemViewSortModes
{
    /// <summary>按桌台排序号（默认；旧别名 <see cref="TableFirst"/> 归一到此值）。</summary>
    public const string TableOrder = "TableOrder";

    /// <summary>按桌台号（<c>TableCode</c> 自然序）。</summary>
    public const string TableCode = "TableCode";

    /// <summary>按桌台名。</summary>
    public const string TableName = "TableName";

    /// <summary>按区域。</summary>
    public const string Area = "Area";

    /// <summary>按等待时长（倒序，最久优先）。</summary>
    public const string WaitDuration = "WaitDuration";

    /// <summary>按菜品名（仅菜品合并卡）。</summary>
    public const string DishName = "DishName";

    /// <summary>旧别名（PRD 07 旧语义「桌台优先」）：读端 / 写端都认，归一为 <see cref="TableOrder"/>；不落库。</summary>
    public const string TableFirst = "TableFirst";

    /// <summary>规范值全集（不含旧别名；顺序即 UI 选项顺序）。</summary>
    public static readonly IReadOnlyList<string> All =
    [
        TableOrder,
        TableCode,
        TableName,
        Area,
        WaitDuration,
        DishName,
    ];
}

/// <summary>
/// 排序方式归一化（设计 docs/Design/sort-modes.md §4.2）：
/// <list type="bullet">
/// <item>写端：<c>Trim()</c> + 去大小写不敏感逐一比对规范值，命中写出规范写法；不命中返回 <see langword="false"/>（调用方报 <c>SortModeInvalid</c>）。</item>
/// <item>读端：同一套归一表，任何不命中（含空串 / <see langword="null"/> / 脏值）回落默认 <see cref="TableViewSortModes.TableOrder"/>。</item>
/// </list>
/// <c>ItemView</c> 额外接受旧别名 <see cref="ItemViewSortModes.TableFirst"/> → 归一 <c>TableOrder</c>；
/// <c>TableView</c> 不接受 <c>DishName</c> / <c>TableFirst</c>。
/// </summary>
public static class SortModes
{
    /// <summary>默认排序方式（<c>TableOrder</c>，读写两端一致）。</summary>
    public const string Default = TableViewSortModes.TableOrder;

    /// <summary>桌台模式排序写端归一：去空白 + 不区分大小写命中 5 值之一；不命中返回 <see langword="false"/>。</summary>
    /// <param name="raw">原始入参。</param>
    /// <param name="normalized">命中时的规范写法；不命中为默认 <c>TableOrder</c>。</param>
    public static bool TryNormalizeTableView(string? raw, out string normalized)
    {
        normalized = Default;
        var trimmed = raw?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return false;
        }

        foreach (var candidate in TableViewSortModes.All)
        {
            if (string.Equals(trimmed, candidate, StringComparison.OrdinalIgnoreCase))
            {
                normalized = candidate;
                return true;
            }
        }

        return false;
    }

    /// <summary>菜品模式排序写端归一：去空白 + 不区分大小写命中 6 值 + 旧别名 <c>TableFirst</c>（→ <c>TableOrder</c>）；不命中返回 <see langword="false"/>。</summary>
    /// <param name="raw">原始入参。</param>
    /// <param name="normalized">命中时的规范写法；不命中为默认 <c>TableOrder</c>。</param>
    public static bool TryNormalizeItemView(string? raw, out string normalized)
    {
        normalized = Default;
        var trimmed = raw?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return false;
        }

        if (string.Equals(trimmed, ItemViewSortModes.TableFirst, StringComparison.OrdinalIgnoreCase))
        {
            normalized = Default;
            return true;
        }

        foreach (var candidate in ItemViewSortModes.All)
        {
            if (string.Equals(trimmed, candidate, StringComparison.OrdinalIgnoreCase))
            {
                normalized = candidate;
                return true;
            }
        }

        return false;
    }

    /// <summary>桌台模式排序读端归一：任何不命中（含空 / <see langword="null"/> / 脏值）回落 <c>TableOrder</c>。</summary>
    /// <param name="raw">库内原文。</param>
    public static string NormalizeTableView(string? raw)
        => TryNormalizeTableView(raw, out var normalized) ? normalized : Default;

    /// <summary>菜品模式排序读端归一：任何不命中（含空 / <see langword="null"/> / 脏值）回落 <c>TableOrder</c>；旧别名 <c>TableFirst</c> → <c>TableOrder</c>。</summary>
    /// <param name="raw">库内原文。</param>
    public static string NormalizeItemView(string? raw)
        => TryNormalizeItemView(raw, out var normalized) ? normalized : Default;

    /// <summary>桌台模式排序是否合法（写端校验口径）。</summary>
    /// <param name="raw">原始入参。</param>
    public static bool IsValidTableView(string? raw) => TryNormalizeTableView(raw, out _);

    /// <summary>菜品模式排序是否合法（写端校验口径，含旧别名 <c>TableFirst</c>）。</summary>
    /// <param name="raw">原始入参。</param>
    public static bool IsValidItemView(string? raw) => TryNormalizeItemView(raw, out _);
}
