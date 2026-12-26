namespace Kds.Printing.Snapshot;

using System.Data.Common;
using System.Globalization;
using Dapper;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports;

/// <summary>
/// 快照读（设计 §9.1 / §9.3 末，红线 7「禁 N+1」）：按 hint 集合**一次**批量读全量
/// <c>PrintRule</c> / <c>PrintTemplate</c> / <c>PrinterConfig</c> / <c>TerminalConfig</c> / <c>Station</c> /
/// <c>OrderHeader</c> / <c>OrderDetail</c> / <c>DiningTable</c> / <c>OrderTableRel</c> / <c>DishItem</c> / <c>StoreConfig</c>，
/// 之后的内存分组由 <see cref="PrintSnapshotBuilder"/> / <c>PrintJobFactory</c> 完成 —— **循环体内不查库**。
/// </summary>
/// <remarks>
/// <para>
/// <b>一次往返</b>：全部 SELECT 拼成一条多结果集命令走 Dapper <c>QueryMultiple</c>（SQLite 与 SQL Server 均支持单命令多结果集）；
/// 表间关联需要「明细的 DishItemId / TableId」这类二级条件时用同一条 SQL 里的子查询（<c>IN (SELECT …)</c>）表达，
/// 不回头再发第二条命令。
/// </para>
/// <para>
/// <b>双引擎 SQL 口径</b>：只用标准子集（<c>IN @OrderIds</c> 由 Dapper 展开、<c>SELECT MIN(StoreId)</c> 取本店、
/// 不用 <c>LIMIT</c> / <c>OFFSET</c> / 方言函数）；<c>Trigger</c> 是两引擎保留字，列名加双引号并别名为 <c>RuleTrigger</c>。
/// </para>
/// <para>
/// <b>行映射口径</b>（与 <c>CompletedQueryService</c> 同）：全部按 <see langword="string"/> 读
/// （SQLite 把 Guid / decimal / DateTimeOffset 都存 TEXT），解析失败按「空值」处理、不抛异常。
/// </para>
/// </remarks>
public static class SnapshotReader
{
    private const int InLimit = 500;

    /// <summary>批量读（一条多结果集命令）。</summary>
    /// <param name="connection">库连接（调用方传 <c>KdsDbContext</c> 的连接：有活动事务时自动参与）。</param>
    /// <param name="query">查询参数。</param>
    /// <param name="transaction">
    /// 当前事务（<c>DbContext.Database.CurrentTransaction?.GetDbTransaction()</c>）：
    /// 划单写事务内调用时 <c>Microsoft.Data.Sqlite</c> 要求命令显式挂事务，否则抛「requires the command to have a transaction」。
    /// </param>
    /// <param name="cancellationToken">取消令牌。</param>
    public static async Task<SnapshotRows> ReadAsync(
        DbConnection connection,
        SnapshotQuery query,
        DbTransaction? transaction = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(query);

        // 空集合：Dapper 的 IN 展开依赖至少一个元素，用 Guid.Empty 占位（真实主键不会是全零）。
        var orderIds = query.OrderIds.Count == 0 ? new[] { Guid.Empty } : query.OrderIds.ToArray();

        var parameters = new DynamicParameters();
        parameters.Add("OrderIds", orderIds);

        var command = new CommandDefinition(BatchSql, parameters, transaction, cancellationToken: cancellationToken);
        await using var multi = await connection.QueryMultipleAsync(command).ConfigureAwait(false);

        var stores = (await multi.ReadAsync<SnapshotStoreRow>().ConfigureAwait(false)).AsList();
        var rules = (await multi.ReadAsync<SnapshotPrintRuleRow>().ConfigureAwait(false)).AsList();
        var templates = (await multi.ReadAsync<SnapshotPrintTemplateRow>().ConfigureAwait(false)).AsList();
        var printers = (await multi.ReadAsync<SnapshotPrinterConfigRow>().ConfigureAwait(false)).AsList();
        var terminals = (await multi.ReadAsync<SnapshotTerminalRow>().ConfigureAwait(false)).AsList();
        var stations = (await multi.ReadAsync<SnapshotStationRow>().ConfigureAwait(false)).AsList();
        var orders = (await multi.ReadAsync<SnapshotOrderRow>().ConfigureAwait(false)).AsList();
        var details = (await multi.ReadAsync<SnapshotOrderDetailRow>().ConfigureAwait(false)).AsList();
        var tables = (await multi.ReadAsync<SnapshotTableRow>().ConfigureAwait(false)).AsList();
        var tableRels = (await multi.ReadAsync<SnapshotOrderTableRelRow>().ConfigureAwait(false)).AsList();
        var dishes = (await multi.ReadAsync<SnapshotDishRow>().ConfigureAwait(false)).AsList();

        cancellationToken.ThrowIfCancellationRequested();

        return new SnapshotRows
        {
            Store = stores.Count == 0 ? null : stores[0],
            Rules = rules,
            Templates = templates,
            Printers = printers,
            Terminals = terminals,
            Stations = stations,
            Orders = orders,
            Details = details,
            Tables = tables,
            TableRels = tableRels,
            Dishes = dishes,
        };
    }

    /// <summary>
    /// 多结果集批量 SQL（结果集顺序 = <see cref="ReadAsync"/> 的读取顺序，改一处必须同步另一处）。
    /// 门店范围统一用 <c>StoreId = (SELECT MIN(StoreId) FROM StoreConfig WHERE IsDeleted = 0)</c>（门店配置单行表）。
    /// </summary>
    private const string BatchSql = """
        SELECT StoreId AS StoreId, StoreName AS StoreName, MainLang AS MainLang, DefaultLang AS DefaultLang
        FROM StoreConfig
        WHERE IsDeleted = 0
        ORDER BY StoreId;

        SELECT Uid AS Uid, StoreId AS StoreId, StationId AS StationId, Stage AS Stage, "Trigger" AS RuleTrigger,
               TemplateId AS TemplateId, PrinterId AS PrinterId,
               PrimaryLang AS PrimaryLang, SecondaryLang AS SecondaryLang,
               Copies AS Copies, IsEnabled AS IsEnabled, IsDeleted AS IsDeleted
        FROM PrintRule
        WHERE StoreId = (SELECT MIN(StoreId) FROM StoreConfig WHERE IsDeleted = 0);

        SELECT Uid AS Uid, StoreId AS StoreId, TemplateName AS TemplateName, TemplateKind AS TemplateKind,
               TasteLayout AS TasteLayout, BodyJson AS BodyJson, FontBindingsJson AS FontBindingsJson,
               LangMode AS LangMode, DualLayout AS DualLayout, Version AS Version, IsDeleted AS IsDeleted
        FROM PrintTemplate
        WHERE StoreId = (SELECT MIN(StoreId) FROM StoreConfig WHERE IsDeleted = 0);

        SELECT Uid AS Uid, StoreId AS StoreId, PrinterName AS PrinterName, ExecutorTerminalId AS ExecutorTerminalId,
               OwnerStationId AS OwnerStationId, PaperWidth AS PaperWidth, Encoding AS Encoding,
               RenderMode AS RenderMode, IsEnabled AS IsEnabled, IsDeleted AS IsDeleted
        FROM PrinterConfig
        WHERE StoreId = (SELECT MIN(StoreId) FROM StoreConfig WHERE IsDeleted = 0);

        SELECT Uid AS Uid, TerminalName AS TerminalName, PrintPriority AS PrintPriority, StaffName AS StaffName,
               IsEnabled AS IsEnabled, IsDeleted AS IsDeleted
        FROM TerminalConfig
        WHERE StoreId = (SELECT MIN(StoreId) FROM StoreConfig WHERE IsDeleted = 0);

        SELECT Uid AS Uid, StationCode AS StationCode, Name AS Name, SortOrder AS SortOrder, IsDeleted AS IsDeleted
        FROM Station
        WHERE StoreId = (SELECT MIN(StoreId) FROM StoreConfig WHERE IsDeleted = 0);

        SELECT o.OrderId AS OrderId, o.PosOrderNo AS PosOrderNo, o.OrderType AS OrderType,
               o.OrderCreateTime AS OrderCreateTime, o.BusinessDate AS BusinessDate, o.OrderStatus AS OrderStatus,
               (SELECT COUNT(*) FROM OrderHeader o2
                 WHERE o2.StoreId = o.StoreId AND o2.BusinessDate = o.BusinessDate AND o2.IsDeleted = 0
                   AND (o2.CreatedAt < o.CreatedAt
                        OR (o2.CreatedAt = o.CreatedAt AND o2.OrderId <= o.OrderId))) AS OrderSeq
        FROM OrderHeader o
        WHERE o.OrderId IN @OrderIds AND o.IsDeleted = 0;

        SELECT DetailId AS DetailId, OrderId AS OrderId, TableId AS TableId, LineNo AS LineNo,
               DishItemId AS DishItemId, DishName AS DishName, Spec AS Spec, Taste AS Taste, Method AS Method,
               Qty AS Qty, Unit AS Unit, TableNo AS TableNo, IsGift AS IsGift, IsCancel AS IsCancel,
               IsRush AS IsRush, IsRemind AS IsRemind, IsHold AS IsHold, VoidQty AS VoidQty,
               IsComboItem AS IsComboItem, ComboNo AS ComboNo, ComboName AS ComboName, ComboSeq AS ComboSeq,
               ComboItemTotal AS ComboItemTotal, IsDeleted AS IsDeleted
        FROM OrderDetail
        WHERE OrderId IN @OrderIds;

        SELECT Uid AS Uid, TableCode AS TableCode, TableName AS TableName, SortOrder AS SortOrder,
               IsDeleted AS IsDeleted
        FROM DiningTable
        WHERE Uid IN (SELECT TableId FROM OrderDetail WHERE OrderId IN @OrderIds
                      UNION SELECT TableId FROM OrderTableRel WHERE OrderId IN @OrderIds);

        SELECT Uid AS Uid, OrderId AS OrderId, TableId AS TableId, TableCodeSnapshot AS TableCodeSnapshot,
               SortOrderSnapshot AS SortOrderSnapshot, Status AS Status, IsDeleted AS IsDeleted
        FROM OrderTableRel
        WHERE OrderId IN @OrderIds;

        SELECT Uid AS Uid, ItemName AS ItemName, SaleMode AS SaleMode, Unit AS Unit, IsDeleted AS IsDeleted
        FROM DishItem
        WHERE Uid IN (SELECT DishItemId FROM OrderDetail WHERE OrderId IN @OrderIds AND DishItemId IS NOT NULL);
        """;

    /// <summary>IN 展开的最大元素数（单命令参数上限 999，留余量；超出由调用方分批）。</summary>
    public static int MaxInParameters => InLimit;
}

/// <summary>批量读参数（设计 §9.3 末：按 hint 集合取全量）。</summary>
public sealed record SnapshotQuery
{
    /// <summary>本批 hint 涉及的订单主键集合（去重保序）。</summary>
    public IReadOnlyList<Guid> OrderIds { get; init; } = [];

    /// <summary>由 hint 集合构造查询（挑出非空 <see cref="PrintTaskHint.OrderId"/>，去重保序）。</summary>
    /// <param name="hints">打印提示集合。</param>
    public static SnapshotQuery FromHints(IReadOnlyList<PrintTaskHint> hints)
    {
        ArgumentNullException.ThrowIfNull(hints);
        var seen = new HashSet<Guid>();
        var orderIds = new List<Guid>(hints.Count);
        foreach (var hint in hints)
        {
            if (hint.OrderId == Guid.Empty)
                continue;
            if (seen.Add(hint.OrderId))
                orderIds.Add(hint.OrderId);
        }

        return new SnapshotQuery { OrderIds = orderIds };
    }
}

/// <summary>批量读结果（一次 Dapper 查询的全部原始行；行内值全部为库原样文本）。</summary>
public sealed record SnapshotRows
{
    /// <summary><c>StoreConfig</c> 行（门店单行表；库空时为 <see langword="null"/>）。</summary>
    public SnapshotStoreRow? Store { get; init; }

    /// <summary><c>PrintRule</c> 行（本店全量，含软删行 —— 是否可用由工厂判定）。</summary>
    public IReadOnlyList<SnapshotPrintRuleRow> Rules { get; init; } = [];

    /// <summary><c>PrintTemplate</c> 行（本店全量）。</summary>
    public IReadOnlyList<SnapshotPrintTemplateRow> Templates { get; init; } = [];

    /// <summary><c>PrinterConfig</c> 行（本店全量）。</summary>
    public IReadOnlyList<SnapshotPrinterConfigRow> Printers { get; init; } = [];

    /// <summary><c>TerminalConfig</c> 行（本店全量；打印机自动选择按 <c>PrintPriority</c> 排序用）。</summary>
    public IReadOnlyList<SnapshotTerminalRow> Terminals { get; init; } = [];

    /// <summary><c>Station</c> 行（本店全量）。</summary>
    public IReadOnlyList<SnapshotStationRow> Stations { get; init; } = [];

    /// <summary><c>OrderHeader</c> 行（本批 hint 涉及的订单，含派生 <c>OrderSeq</c>）。</summary>
    public IReadOnlyList<SnapshotOrderRow> Orders { get; init; } = [];

    /// <summary><c>OrderDetail</c> 行（上述订单的全部明细）。</summary>
    public IReadOnlyList<SnapshotOrderDetailRow> Details { get; init; } = [];

    /// <summary><c>DiningTable</c> 行（明细/关联涉及的桌台）。</summary>
    public IReadOnlyList<SnapshotTableRow> Tables { get; init; } = [];

    /// <summary><c>OrderTableRel</c> 行（上述订单的桌台关联，联台判定用）。</summary>
    public IReadOnlyList<SnapshotOrderTableRelRow> TableRels { get; init; } = [];

    /// <summary><c>DishItem</c> 行（明细引用的品项；<c>SaleMode</c> 决定称重菜不归集）。</summary>
    public IReadOnlyList<SnapshotDishRow> Dishes { get; init; } = [];
}

/// <summary><c>StoreConfig</c> 行（Dapper）。</summary>
public sealed class SnapshotStoreRow
{
    /// <summary><c>StoreId</c>。</summary>
    public string StoreId { get; set; } = string.Empty;

    /// <summary><c>StoreName</c>。</summary>
    public string StoreName { get; set; } = string.Empty;

    /// <summary><c>MainLang</c>（门店主语言 = 后厨语言）。</summary>
    public string? MainLang { get; set; }

    /// <summary><c>DefaultLang</c>（缺 key 兜底语言）。</summary>
    public string? DefaultLang { get; set; }
}

/// <summary><c>PrintRule</c> 行（Dapper）。</summary>
public sealed class SnapshotPrintRuleRow
{
    /// <summary><c>Uid</c>。</summary>
    public string Uid { get; set; } = string.Empty;

    /// <summary><c>StoreId</c>。</summary>
    public string StoreId { get; set; } = string.Empty;

    /// <summary><c>StationId</c>。</summary>
    public string StationId { get; set; } = string.Empty;

    /// <summary><c>Stage</c>（<c>Prep</c> / <c>Cook</c> / <c>Expo</c> / <c>*</c>）。</summary>
    public string Stage { get; set; } = string.Empty;

    /// <summary><c>Trigger</c>（列名是保留字，SQL 里别名为 <c>RuleTrigger</c>）。</summary>
    public string RuleTrigger { get; set; } = string.Empty;

    /// <summary><c>TemplateId</c>。</summary>
    public string? TemplateId { get; set; }

    /// <summary><c>PrinterId</c>。</summary>
    public string? PrinterId { get; set; }

    /// <summary><c>PrimaryLang</c>（模板语言无关：语言在绑定层选；空 ⇒ <c>StoreConfig.MainLang</c>）。</summary>
    public string? PrimaryLang { get; set; }

    /// <summary><c>SecondaryLang</c>（模板 <c>LangMode=Dual</c> 时非空）。</summary>
    public string? SecondaryLang { get; set; }

    /// <summary><c>Copies</c>。</summary>
    public string? Copies { get; set; }

    /// <summary><c>IsEnabled</c>。</summary>
    public string? IsEnabled { get; set; }

    /// <summary><c>IsDeleted</c>。</summary>
    public string? IsDeleted { get; set; }
}

/// <summary><c>PrintTemplate</c> 行（Dapper）。</summary>
public sealed class SnapshotPrintTemplateRow
{
    /// <summary><c>Uid</c>。</summary>
    public string Uid { get; set; } = string.Empty;

    /// <summary><c>StoreId</c>。</summary>
    public string StoreId { get; set; } = string.Empty;

    /// <summary><c>TemplateName</c>。</summary>
    public string TemplateName { get; set; } = string.Empty;

    /// <summary><c>TemplateKind</c>。</summary>
    public string TemplateKind { get; set; } = string.Empty;

    /// <summary><c>TasteLayout</c>。</summary>
    public string TasteLayout { get; set; } = string.Empty;

    /// <summary><c>BodyJson</c>（模板树 JSON）。</summary>
    public string BodyJson { get; set; } = string.Empty;

    /// <summary><c>FontBindingsJson</c>。</summary>
    public string? FontBindingsJson { get; set; }

    /// <summary><c>LangMode</c>（<c>Single</c> / <c>Dual</c>；只定类型，不含具体语言）。</summary>
    public string? LangMode { get; set; }

    /// <summary><c>DualLayout</c>。</summary>
    public string? DualLayout { get; set; }

    /// <summary><c>Version</c>。</summary>
    public string? Version { get; set; }

    /// <summary><c>IsDeleted</c>。</summary>
    public string? IsDeleted { get; set; }
}

/// <summary><c>PrinterConfig</c> 行（Dapper）。</summary>
public sealed class SnapshotPrinterConfigRow
{
    /// <summary><c>Uid</c>。</summary>
    public string Uid { get; set; } = string.Empty;

    /// <summary><c>StoreId</c>。</summary>
    public string StoreId { get; set; } = string.Empty;

    /// <summary><c>PrinterName</c>。</summary>
    public string PrinterName { get; set; } = string.Empty;

    /// <summary><c>ExecutorTerminalId</c>（空 = MasterDirect；非空 = TerminalDirect）。</summary>
    public string? ExecutorTerminalId { get; set; }

    /// <summary><c>OwnerStationId</c>。</summary>
    public string? OwnerStationId { get; set; }

    /// <summary><c>PaperWidth</c>（<c>Mm58</c> / <c>Mm76</c> / <c>Mm80</c>）。</summary>
    public string? PaperWidth { get; set; }

    /// <summary><c>Encoding</c>。</summary>
    public string? Encoding { get; set; }

    /// <summary><c>RenderMode</c>（<c>Image</c> / <c>EscPos</c>）。</summary>
    public string? RenderMode { get; set; }

    /// <summary><c>IsEnabled</c>。</summary>
    public string? IsEnabled { get; set; }

    /// <summary><c>IsDeleted</c>。</summary>
    public string? IsDeleted { get; set; }
}

/// <summary><c>TerminalConfig</c> 行（Dapper，仅自动选打印机排序用）。</summary>
public sealed class SnapshotTerminalRow
{
    /// <summary><c>Uid</c>。</summary>
    public string Uid { get; set; } = string.Empty;

    /// <summary><c>TerminalName</c>。</summary>
    public string TerminalName { get; set; } = string.Empty;

    /// <summary><c>PrintPriority</c>。</summary>
    public string? PrintPriority { get; set; }

    /// <summary><c>StaffName</c>。</summary>
    public string? StaffName { get; set; }

    /// <summary><c>IsEnabled</c>。</summary>
    public string? IsEnabled { get; set; }

    /// <summary><c>IsDeleted</c>。</summary>
    public string? IsDeleted { get; set; }
}

/// <summary><c>Station</c> 行（Dapper）。</summary>
public sealed class SnapshotStationRow
{
    /// <summary><c>Uid</c>。</summary>
    public string Uid { get; set; } = string.Empty;

    /// <summary><c>StationCode</c>。</summary>
    public string StationCode { get; set; } = string.Empty;

    /// <summary><c>Name</c>（LocalizedText JSON 或纯文本）。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary><c>SortOrder</c>。</summary>
    public string? SortOrder { get; set; }

    /// <summary><c>IsDeleted</c>。</summary>
    public string? IsDeleted { get; set; }
}

/// <summary><c>OrderHeader</c> 行（Dapper，含派生 <c>OrderSeq</c>）。</summary>
public sealed class SnapshotOrderRow
{
    /// <summary><c>OrderId</c>。</summary>
    public string OrderId { get; set; } = string.Empty;

    /// <summary><c>PosOrderNo</c>。</summary>
    public string PosOrderNo { get; set; } = string.Empty;

    /// <summary><c>OrderType</c>。</summary>
    public string OrderType { get; set; } = string.Empty;

    /// <summary><c>OrderCreateTime</c>。</summary>
    public string OrderCreateTime { get; set; } = string.Empty;

    /// <summary><c>BusinessDate</c>。</summary>
    public string? BusinessDate { get; set; }

    /// <summary><c>OrderStatus</c>。</summary>
    public string? OrderStatus { get; set; }

    /// <summary>当日订单序号（同 <c>BusinessDate</c> 内按 <c>CreatedAt</c>, <c>OrderId</c> 升序 1 起）。</summary>
    public string? OrderSeq { get; set; }
}

/// <summary><c>OrderDetail</c> 行（Dapper）。</summary>
public sealed class SnapshotOrderDetailRow
{
    /// <summary><c>DetailId</c>。</summary>
    public string DetailId { get; set; } = string.Empty;

    /// <summary><c>OrderId</c>。</summary>
    public string OrderId { get; set; } = string.Empty;

    /// <summary><c>TableId</c>。</summary>
    public string TableId { get; set; } = string.Empty;

    /// <summary><c>LineNo</c>。</summary>
    public string? LineNo { get; set; }

    /// <summary><c>DishItemId</c>。</summary>
    public string? DishItemId { get; set; }

    /// <summary><c>DishName</c>（LocalizedText JSON 或纯文本）。</summary>
    public string DishName { get; set; } = string.Empty;

    /// <summary><c>Spec</c>。</summary>
    public string? Spec { get; set; }

    /// <summary><c>Taste</c>（LocalizedText JSON 或纯文本）。</summary>
    public string? Taste { get; set; }

    /// <summary><c>Method</c>（LocalizedText JSON 或纯文本）。</summary>
    public string? Method { get; set; }

    /// <summary><c>Qty</c>。</summary>
    public string? Qty { get; set; }

    /// <summary><c>Unit</c>。</summary>
    public string? Unit { get; set; }

    /// <summary><c>TableNo</c>（POS 桌台号快照，纯文本）。</summary>
    public string? TableNo { get; set; }

    /// <summary><c>IsGift</c>。</summary>
    public string? IsGift { get; set; }

    /// <summary><c>IsCancel</c>。</summary>
    public string? IsCancel { get; set; }

    /// <summary><c>IsRush</c>。</summary>
    public string? IsRush { get; set; }

    /// <summary><c>IsRemind</c>。</summary>
    public string? IsRemind { get; set; }

    /// <summary><c>IsHold</c>。</summary>
    public string? IsHold { get; set; }

    /// <summary><c>VoidQty</c>。</summary>
    public string? VoidQty { get; set; }

    /// <summary><c>IsComboItem</c>。</summary>
    public string? IsComboItem { get; set; }

    /// <summary><c>ComboNo</c>。</summary>
    public string? ComboNo { get; set; }

    /// <summary><c>ComboName</c>（LocalizedText JSON 或纯文本）。</summary>
    public string? ComboName { get; set; }

    /// <summary><c>ComboSeq</c>。</summary>
    public string? ComboSeq { get; set; }

    /// <summary><c>ComboItemTotal</c>。</summary>
    public string? ComboItemTotal { get; set; }

    /// <summary><c>IsDeleted</c>。</summary>
    public string? IsDeleted { get; set; }
}

/// <summary><c>DiningTable</c> 行（Dapper）。</summary>
public sealed class SnapshotTableRow
{
    /// <summary><c>Uid</c>。</summary>
    public string Uid { get; set; } = string.Empty;

    /// <summary><c>TableCode</c>（纯文本）。</summary>
    public string TableCode { get; set; } = string.Empty;

    /// <summary><c>TableName</c>（LocalizedText JSON 或纯文本；空 ⇒ 用 <see cref="TableCode"/>）。</summary>
    public string? TableName { get; set; }

    /// <summary><c>SortOrder</c>。</summary>
    public string? SortOrder { get; set; }

    /// <summary><c>IsDeleted</c>。</summary>
    public string? IsDeleted { get; set; }
}

/// <summary><c>OrderTableRel</c> 行（Dapper；联台判定用）。</summary>
public sealed class SnapshotOrderTableRelRow
{
    /// <summary><c>Uid</c>。</summary>
    public string Uid { get; set; } = string.Empty;

    /// <summary><c>OrderId</c>。</summary>
    public string OrderId { get; set; } = string.Empty;

    /// <summary><c>TableId</c>。</summary>
    public string TableId { get; set; } = string.Empty;

    /// <summary><c>TableCodeSnapshot</c>。</summary>
    public string? TableCodeSnapshot { get; set; }

    /// <summary><c>SortOrderSnapshot</c>。</summary>
    public string? SortOrderSnapshot { get; set; }

    /// <summary><c>Status</c>（<c>Active</c> / <c>Closed</c>）。</summary>
    public string? Status { get; set; }

    /// <summary><c>IsDeleted</c>。</summary>
    public string? IsDeleted { get; set; }
}

/// <summary><c>DishItem</c> 行（Dapper）。</summary>
public sealed class SnapshotDishRow
{
    /// <summary><c>Uid</c>。</summary>
    public string Uid { get; set; } = string.Empty;

    /// <summary><c>ItemName</c>。</summary>
    public string ItemName { get; set; } = string.Empty;

    /// <summary><c>SaleMode</c>（<c>ByPiece</c> / <c>ByWeight</c> …）。</summary>
    public string? SaleMode { get; set; }

    /// <summary><c>Unit</c>。</summary>
    public string? Unit { get; set; }

    /// <summary><c>IsDeleted</c>。</summary>
    public string? IsDeleted { get; set; }
}

/// <summary>库行文本 → 强类型值的容错解析（解析不出按「空值」，绝不抛异常）。</summary>
public static class SnapshotRowValues
{
    /// <summary>解析 Guid（空 / 全零 / 非法 → <see langword="null"/>）。</summary>
    /// <param name="raw">库行文本。</param>
    public static Guid? GuidOrNull(string? raw)
        => Guid.TryParse(raw, out var value) && value != Guid.Empty ? value : null;

    /// <summary>解析必填 Guid（失败返回 <see cref="Guid.Empty"/>）。</summary>
    /// <param name="raw">库行文本。</param>
    public static Guid GuidOrEmpty(string? raw)
        => Guid.TryParse(raw, out var value) ? value : Guid.Empty;

    /// <summary>解析 int（失败返回 <paramref name="fallback"/>）。</summary>
    /// <param name="raw">库行文本。</param>
    /// <param name="fallback">解析失败时的缺省值。</param>
    public static int IntOr(string? raw, int fallback = 0)
        => int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;

    /// <summary>解析 decimal（失败返回 <paramref name="fallback"/>）。</summary>
    /// <param name="raw">库行文本。</param>
    /// <param name="fallback">解析失败时的缺省值。</param>
    public static decimal DecimalOr(string? raw, decimal fallback = 0m)
        => decimal.TryParse(raw, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;

    /// <summary>解析布尔（<c>1/0</c> 与 <c>true/false</c> 都认；其余按 <see langword="false"/>）。</summary>
    /// <param name="raw">库行文本。</param>
    public static bool BoolOrFalse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        var trimmed = raw.Trim();
        return trimmed is "1" or "true" or "True" or "TRUE" or "-1";
    }

    /// <summary>解析 <see cref="DateTimeOffset"/>（带时区 ISO 8601 文本；失败返回 <see langword="null"/>）。</summary>
    /// <param name="raw">库行文本。</param>
    public static DateTimeOffset? DateTimeOffsetOrNull(string? raw)
        => DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value)
            ? value
            : null;

    /// <summary>解析枚举名（严格 Ordinal；空 / 非法返回 <see langword="null"/>）。</summary>
    /// <typeparam name="TEnum">枚举类型。</typeparam>
    /// <param name="raw">库行文本。</param>
    public static TEnum? EnumOrNull<TEnum>(string? raw)
        where TEnum : struct, Enum
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        foreach (var name in Enum.GetNames<TEnum>())
        {
            if (string.Equals(name, raw.Trim(), StringComparison.Ordinal))
                return Enum.Parse<TEnum>(name);
        }

        return null;
    }
}
