namespace Kds.Api.Outbox;

/// <summary>
/// 沽清申请 / 沽清通知里的单个沽清目标（<c>outbound.schema.json</c> 的 <c>ItemSoldOutRequest.Payload.Items[]</c>）。
/// </summary>
/// <remarks>
/// <para>
/// <c>Target</c> 至少给出 <see cref="DishItemId"/> / <see cref="ItemCode"/> / <see cref="DishTypeId"/> /
/// <see cref="TypeCode"/> 之一（schema <c>minProperties: 1</c>）；四项全空的目标会被
/// <see cref="PosReceipts.ItemSoldOutRequest"/> 直接拒（不产生必然被 POS 拒收的报文）。
/// </para>
/// <para>
/// 可选字段为 <see langword="null"/> 时不写入 payload（出站 schema 对可选字段仍校验类型，
/// 写 <c>null</c> 会违反 <c>string</c> / <c>number</c> 约束）。
/// </para>
/// </remarks>
/// <param name="DishItemId">品项 <c>Uid</c>（V1 主用法：品项级沽清）。</param>
/// <param name="ItemCode">品项编码（POS 对齐键；幂等键优先取它）。</param>
/// <param name="DishTypeId">品类 <c>Uid</c>（品类级沽清，少见，一般用批量品项替代）。</param>
/// <param name="TypeCode">品类编码。</param>
/// <param name="SoldOutType">时效类型：<see cref="PosReceipts.SoldOutTypeUntilManual"/> /
/// <see cref="PosReceipts.SoldOutTypeUntilTime"/> / <see cref="PosReceipts.SoldOutTypeLimitedQty"/>；缺省由 POS 按默认 <c>UntilManual</c> 处理。</param>
/// <param name="LimitQty">限量份数（仅 <c>LimitedQty</c>，必须为正数）。</param>
/// <param name="EndAt">预定恢复时刻（仅 <c>UntilTime</c>）。</param>
public sealed record SoldOutRequestItem(
    Guid? DishItemId = null,
    string? ItemCode = null,
    Guid? DishTypeId = null,
    string? TypeCode = null,
    string? SoldOutType = null,
    decimal? LimitQty = null,
    DateTimeOffset? EndAt = null);
