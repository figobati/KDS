namespace Kds.Api.Contracts;

using System.Text.Json.Serialization;

/// <summary>
/// <c>GET /api/Terminal/{terminalId}/Config</c> 响应（本卡最小子集：窗口控制开关；PRD §10.5 其余 Config 字段后续卡增量补）。
/// </summary>
/// <param name="ErrorCode">线上错误码（成功为 <c>OK</c>）。</param>
/// <param name="TerminalId">终端 <c>Uid</c>（即本屏自己的 terminalId）。</param>
/// <param name="ConfigVersion">该屏当前配置版本。</param>
/// <param name="IsEnabled">该屏是否启用。</param>
/// <param name="EnableScreenWindowControls">该屏顶栏是否显示「最小化 / 关闭」窗口按钮（屏级独立，默认 <see langword="false"/> = kiosk 固定屏）。</param>
/// <param name="CardRows">每卡行数（屏级独立：<c>0</c> = 自动按卡片高度算（默认），<c>1~4</c> = 固定行数）。</param>
/// <param name="EnableOperate">本屏是否有操作权限（<c>TerminalState.EnableOperate</c>；屏端按钮显隐数据源，设计 sold-out-void §9.3）。</param>
/// <param name="SoldOutMode">门店沽清分流模式（<c>StoreState.SoldOutMode</c>：<c>PosConfirm</c>/<c>KdsDirect</c>/<c>PosOnly</c>；默认 <c>PosConfirm</c>）。</param>
/// <param name="SupportsUnableToCook">POS 是否支持「做不了」回执（<c>PosCapabilities</c> options，默认 <see langword="true"/>；扩展字段，默认值向后兼容既有构造）。</param>
/// <param name="SupportsSoldOut">POS 是否支持沽清回执（<c>PosCapabilities</c> options，默认 <see langword="true"/>；扩展字段，默认值向后兼容既有构造）。</param>
/// <param name="EnableCall">本屏【叫号】按钮与 <c>/Call</c> 端点开关（<c>TerminalState.EnableCall</c>）。</param>
/// <param name="EnableVoice">本屏作为播报落点是否出声（<c>TerminalState.EnableVoice</c>；<c>Screen</c> 模式 = 本屏静音开关）。</param>
/// <param name="CurrentLang">本屏当前语言（<c>TerminalState.CurrentLang</c>）。</param>
/// <param name="CallRepeatCount">本屏作为播报落点的重复次数（<c>TerminalState.CallRepeatCount</c>，1~5）。</param>
/// <param name="VoiceOutput">门店播报落点模式（<c>StoreState.VoiceOutput</c>，已归一化 <c>Screen</c>/<c>Master</c>）。</param>
/// <param name="VoiceTerminalId">指定播报屏 <c>TerminalConfig.Uid</c>（<c>StoreState.VoiceTerminalId</c>；<see langword="null"/> = 跟随发起屏）。</param>
/// <param name="TableView_SortMode">桌台模式排序（<c>TerminalConfig.TableView_SortMode</c>，值域 5 值：<c>TableOrder</c>（默认，按桌台排序号）/ <c>TableCode</c>（按桌台号）/ <c>TableName</c>（按桌台名）/ <c>Area</c>（按区域）/ <c>WaitDuration</c>（按等待时长）；读端已归一，未知值回落 <c>TableOrder</c>）。</param>
/// <param name="ItemView_SortMode">菜品模式（合并形态）排序（<c>TerminalConfig.ItemView_SortMode</c>，值域 6 值：同 TableView 5 值 + <c>DishName</c>（按菜品名）；旧别名 <c>TableFirst</c> 读端归一为 <c>TableOrder</c>，未知值回落 <c>TableOrder</c>）。</param>
public sealed record TerminalConfigResponse(
    string ErrorCode,
    Guid TerminalId,
    int ConfigVersion,
    bool IsEnabled,
    bool EnableScreenWindowControls,
    int CardRows,
    bool EnableOperate = false,
    string SoldOutMode = "PosConfirm",
    bool SupportsUnableToCook = true,
    bool SupportsSoldOut = true,
    bool EnableCall = true,
    bool EnableVoice = true,
    string CurrentLang = "zh-CN",
    int CallRepeatCount = 1,
    string VoiceOutput = "Screen",
    Guid? VoiceTerminalId = null,
    string VoiceConflictPolicy = "Queue",
    string TableView_SortMode = "TableOrder",
    string ItemView_SortMode = "TableOrder");

/// <summary><c>PUT /api/Terminal/{terminalId}/SortMode</c> 请求：作业屏写本屏「桌台模式排序 / 菜品模式排序」，两字段各自可选、至少带一个非空值。</summary>
/// <remarks>
/// 取值：<c>TableView_SortMode</c> = <c>TableOrder</c>（默认）/ <c>TableCode</c> / <c>TableName</c> / <c>Area</c> / <c>WaitDuration</c>；
/// <c>ItemView_SortMode</c> = 同 5 值 + <c>DishName</c> + 旧别名 <c>TableFirst</c>（归一为 <c>TableOrder</c>）。
/// 两字段都缺失 / <see langword="null"/> / 空白 → <c>VALIDATION_FAILED</c>（<c>SortModeRequired</c>）；
/// 任一字段取值非法 → <c>VALIDATION_FAILED</c>（<c>SortModeInvalid</c>）且两列都不写。
/// </remarks>
public sealed class TerminalSortModeRequest
{
    /// <summary>桌台模式排序（可选：<c>TableOrder</c> / <c>TableCode</c> / <c>TableName</c> / <c>Area</c> / <c>WaitDuration</c>；空白 = 未提供）。</summary>
    public string? TableView_SortMode { get; init; }

    /// <summary>菜品模式（合并形态）排序（可选：同 TableView 5 值 + <c>DishName</c> + 旧别名 <c>TableFirst</c>；空白 = 未提供）。</summary>
    public string? ItemView_SortMode { get; init; }
}

/// <summary><c>PUT /api/Terminal/{terminalId}/CardRows</c> 请求：作业屏写本屏「每卡行数」，只改这一列。</summary>
/// <remarks>
/// 字段缺失 / <see langword="null"/> → <c>VALIDATION_FAILED</c>（<c>CardRowsRequired</c>），不得把缺失当 <see langword="0"/>；
/// 越界（不在 <c>0..4</c>）→ <c>VALIDATION_FAILED</c>（<c>CardRowsOutOfRange</c>）。
/// 形状与 <see cref="AdminTerminalCardRowsRequest"/> 逐字段相同（JSON 形状与 <c>Reason</c> 串不得变）。
/// </remarks>
public sealed class TerminalCardRowsRequest
{
    /// <summary>每卡行数（必填，int：<c>0</c> = 自动按卡片高度算，<c>1~4</c> = 固定行数）。</summary>
    /// <remarks>
    /// 显式 <see cref="JsonNumberHandling.Strict"/>：宿主 JsonOptions 基于 Web 默认（允许数字字符串），
    /// 本端点契约要求 <c>"2"</c> / <c>2.5</c> 这类非整数 JSON 一律绑定失败 400（不得静默转换）；
    /// 属性级标注只作用于本请求类型，不改全局 JsonOptions 与既有管理端端点的绑定口径。
    /// </remarks>
    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public int? CardRows { get; init; }
}

/// <summary>
/// <c>GET /api/Terminal/{terminalId}/ActiveItems</c> 响应（PRD 08 §10.5：明细行 + <c>CardSummaries[]</c> + <c>Revision</c> + <c>ServerNow</c>）。
/// </summary>
/// <param name="ErrorCode">线上错误码（成功为 <c>OK</c>）。</param>
/// <param name="Revision">投影版本号（终端据此判断增量/全量）。</param>
/// <param name="ServerNow">服务端当前时刻（终端本地时钟校准）。</param>
/// <param name="Details">本屏可见的明细行（保持输入顺序）。</param>
/// <param name="CardSummaries">卡片摘要（桌台模式 = 一条关联一卡；菜品模式 = 同键归集一卡）。</param>
/// <param name="SourceRowCount">候选行总数（含被三维过滤掉的）。</param>
/// <param name="FilteredOutCount">被工序/档口/桌台范围过滤掉的行数（不是错误）。</param>
/// <param name="Warnings">诊断告警（屏配置缺陷 / 主名为空），引擎告警码原样下发。</param>
public sealed record ActiveItemsResponse(
    string ErrorCode,
    long Revision,
    DateTimeOffset ServerNow,
    IReadOnlyList<DetailRowDto> Details,
    IReadOnlyList<CardSummaryDto> CardSummaries,
    int SourceRowCount,
    int FilteredOutCount,
    IReadOnlyList<string> Warnings);

/// <summary>明细行 DTO（渲染层只读；份数口径 = <c>Qty - CancelledQty - CompletedQty</c>）。</summary>
/// <param name="ComboNo">套餐号（<c>OrderDetail.ComboNo</c>；空/空白 → <see langword="null"/>）。</param>
/// <param name="ComboName">套餐名（按门店主语言 <c>MainLang</c> 解析；空/解析不出 → <see langword="null"/>）。</param>
/// <param name="ComboSeq">套内序号（<c>OrderDetail.ComboSeq</c>；仅组内排序用，不上屏，PRD 03 §2.12.2）。</param>
public sealed record DetailRowDto(
    Guid DetailId,
    Guid OrderId,
    Guid TableId,
    string? TableNo,
    string? TableName,
    string? AreaName,
    int LineNo,
    string DishName,
    string? Spec,
    string? Taste,
    string? Method,
    decimal Qty,
    decimal CompletedQty,
    decimal CancelledQty,
    decimal RemainingQty,
    string? Unit,
    string Stage,
    string StageStatus,
    int Version,
    bool IsRush,
    bool IsRemind,
    bool IsHold,
    bool IsGift,
    bool IsComboItem,
    decimal? GiftQty,
    bool IsTimeout,
    int TotalTimeoutSeconds,
    int WaitSeconds,
    string MergeKey,
    bool IsSoldOut = false,
    string? NoticeName = null,
    string? OrderNoticeName = null,
    bool SoldOutPending = false,
    decimal QtyStepSnapshot = 1m,
    bool IsCrossDay = false,
    int CrossDayDays = 0,
    string? SaleMode = null,
    int? TableSortOrder = null,
    bool IsWarn = false,
    string? ComboNo = null,
    string? ComboName = null,
    int? ComboSeq = null)
{
    /// <summary>
    /// 行级告警 / 降级码（设计 stage-no-station-degradation §4.2）：空数组 = 正常。
    /// V1 取值只有 <c>STAGE_NO_STATION</c>：三态门店且该行 <c>MatchedStationIds</c> 为空时；
    /// 二态门店恒 <c>[]</c>。同一行在 <c>ActiveItems</c> / <c>Poll</c> / SignalR 推送同值（都走 <c>DisplayQueryService.ToDto</c>）。
    /// </summary>
    public string[] Warnings { get; init; } = [];
}

/// <summary>卡片摘要（桌台模式带 <c>OrderId</c>/<c>TableId</c>；菜品模式带 <c>DishName</c>/<c>Stage</c>/<c>MergeKey</c>）。</summary>
public sealed record CardSummaryDto(
    string Kind,
    Guid? OrderId,
    Guid? TableId,
    string? TableNo,
    string? DishName,
    string? Stage,
    string? MergeKey,
    int RowCount,
    decimal TotalQty,
    decimal TotalRemainingQty);

/// <summary><c>POST /api/Terminal/{terminalId}/Bump</c> 请求（落库即确认，无接单步骤，D5）。</summary>
/// <param name="DetailId">明细行标识。</param>
/// <param name="Stage">请求工序（二态模式留空；三态必填）。</param>
/// <param name="Qty">本次划单份数；留空 = 剩余全部。</param>
/// <param name="Version">屏上看到的行版本（乐观锁）。</param>
/// <param name="ClientEventId">客户端幂等 ID（离线补发去重）；留空 = 服务端生成。</param>
/// <param name="OperatorName">操作员显示名（撤销归属判定用）。</param>
/// <param name="OccurredAt">命令发生时刻；留空 = 服务端 now。</param>
public sealed record BumpRequest(
    Guid DetailId,
    string? Stage,
    decimal? Qty,
    int Version,
    Guid? ClientEventId,
    string? OperatorName,
    DateTimeOffset? OccurredAt);

/// <summary>划单响应。</summary>
/// <param name="ErrorCode">线上错误码（成功为 <c>OK</c>；幂等重放为 <c>DUPLICATE_EVENT</c>）。</param>
/// <param name="DetailId">明细行标识。</param>
/// <param name="OperationUid">本次操作记录 <c>Uid</c>（撤销用）。</param>
/// <param name="Qty">本次份数。</param>
/// <param name="RemainingQty">本次划单后剩余份数。</param>
/// <param name="Version">写后行版本。</param>
/// <param name="FromStage">原工序。</param>
/// <param name="ToStage">目标工序。</param>
/// <param name="StageStatus">写后阶段状态。</param>
/// <param name="IsFullComplete">本阶段是否已划完。</param>
/// <param name="Advances">是否推进到下一站。</param>
/// <param name="NextStage">下一站（无则 null）。</param>
/// <param name="Revision">投影版本号。</param>
/// <param name="ServerNow">服务端当前时刻。</param>
/// <param name="Warnings">
/// 本次操作的降级码（设计 stage-no-station-degradation §4.3）：空数组 = 正常完成。
/// 三态 + 整行划满 + 命中档口为空 → <c>["STAGE_NO_STATION"]</c>；部分划单 / 正常推进 / 幂等重放 → <c>[]</c>。
/// 失败信封不带本字段（<see cref="ApiError"/>）。
/// </param>
public sealed record BumpResponse(
    string ErrorCode,
    Guid DetailId,
    Guid OperationUid,
    decimal Qty,
    decimal RemainingQty,
    int Version,
    string FromStage,
    string ToStage,
    string StageStatus,
    bool IsFullComplete,
    bool Advances,
    string? NextStage,
    long Revision,
    DateTimeOffset ServerNow,
    string[] Warnings);

/// <summary><c>POST /api/Terminal/{terminalId}/Undo</c> 请求（按 <c>OperationLog.Uid</c> 定位操作）。</summary>
/// <param name="OperationUid">要撤销的操作记录（划单时返回的 <c>OperationUid</c>）。</param>
/// <param name="Version">行乐观锁版本（快照版本）。</param>
/// <param name="ClientEventId">客户端幂等 ID。</param>
/// <param name="OperatorName">操作员显示名。</param>
/// <param name="OccurredAt">命令发生时刻；留空 = 服务端 now。</param>
public sealed record UndoRequest(
    Guid OperationUid,
    int Version,
    Guid? ClientEventId,
    string? OperatorName,
    DateTimeOffset? OccurredAt);

/// <summary>撤销响应。</summary>
public sealed record UndoResponse(
    string ErrorCode,
    Guid DetailId,
    Guid OperationUid,
    string RestoredStage,
    string StageStatus,
    decimal CompletedQty,
    decimal RemainingQty,
    int Version,
    long Revision,
    DateTimeOffset ServerNow);
