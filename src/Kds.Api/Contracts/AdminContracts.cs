namespace Kds.Api.Contracts;

using Kds.Core.Domain.Enums;

/// <summary>管理端列表响应（配置查询走内存快照，0 查库）。</summary>
/// <typeparam name="T">条目类型。</typeparam>
/// <param name="ErrorCode">线上错误码（成功为 <c>OK</c>）。</param>
/// <param name="Total">条目总数。</param>
/// <param name="Items">条目。</param>
public sealed record AdminListResponse<T>(string ErrorCode, int Total, IReadOnlyList<T> Items);

/// <summary>屏配置条目（终端管理端查询）。</summary>
/// <remarks>
/// <c>IsOnline</c> 是**运行态**而非配置（不落库、不进 <c>ConfigVersion</c>）：
/// 只说「此刻有没有 SignalR 连接」，来自 <c>TerminalPresenceService</c> 内存计数。
/// </remarks>
public sealed record AdminTerminalDto(
    Guid Uid,
    string TerminalCode,
    string TerminalName,
    string TerminalType,
    string? Role,
    IReadOnlyList<string> VisibleStages,
    IReadOnlyList<Guid> StationIds,
    IReadOnlyList<Guid> TableIds,
    IReadOnlyList<string> TableAreaIds,
    bool EnableOperate,
    bool IsEnabled,
    bool EnableScreenWindowControls,
    int CardRows,
    int ConfigVersion,
    bool IsOnline,
    bool EnableVoice = true,
    bool EnableCall = true,
    int CallRepeatCount = 1,
    bool EnablePrint = false,
    bool EnableReprint = false,
    int PrintPriority = 0,
    string VoiceConflictPolicy = "Queue");

/// <summary>档口条目（含反选规则三列，D1 口径）。</summary>
public sealed record AdminStationDto(
    Guid Uid,
    string StationCode,
    string Name,
    int SortOrder,
    bool IsEnabled,
    IReadOnlyList<Guid> IncludeTypeIds,
    IReadOnlyList<Guid> ExcludeItemIds,
    IReadOnlyList<Guid> IncludeItemIds);

/// <summary>桌台条目。</summary>
public sealed record AdminTableDto(
    Guid Uid,
    string TableCode,
    string TableName,
    string? AreaName,
    int SortOrder,
    bool IsEnabled);

/// <summary>品项条目。</summary>
/// <remarks>
/// <c>DishTypeName</c>：品类展示名 —— 快照里 <c>DishType.TypeName</c>（LocalizedText）按门店主语言解析，
/// 解析不出回落原串；<c>DishTypeId</c> 为空 / 类型不存在 / 解析为空 → <see langword="null"/>（前端据此回落占位名）。
/// </remarks>
public sealed record AdminDishDto(
    Guid Uid,
    string ItemCode,
    string Name,
    Guid? DishTypeId,
    string SaleMode,
    decimal QtyStep,
    string? Unit,
    int? TotalTimeoutSeconds,
    bool IsEnabled,
    bool IsSoldOut,
    string? DishTypeName = null);

/// <summary><c>POST/PUT /api/Admin/terminals</c> 请求：整块终端配置（PRD 04 §3.11.2 保存口径）。</summary>
/// <remarks>
/// <c>EnableOperate</c> / <c>IsEnabled</c> 省略时默认 <see langword="true"/>；
/// <c>VisibleStages</c> 空 = 回落 <c>Role</c> / <c>TerminalType</c>（<c>EffectiveStages.Resolve</c> 口径）；
/// Id 列表空 = 该维不限（PRD v7.9）。
/// </remarks>
public sealed class AdminTerminalRequest
{
    /// <summary>终端编码（必填，门店内唯一，≤64）。</summary>
    public string? TerminalCode { get; init; }

    /// <summary>终端名（必填，≤200）。</summary>
    public string? TerminalName { get; init; }

    /// <summary>屏类型（必填：<c>Station</c> / <c>Composite</c>）。</summary>
    public TerminalType? TerminalType { get; init; }

    /// <summary>屏角色（可选；等价于只看这一道工序）。</summary>
    public Stage? Role { get; init; }

    /// <summary>可见工序（<c>Prep</c>/<c>Cook</c>/<c>Expo</c> 文本列表；空 = 按角色/类型推导）。</summary>
    public IReadOnlyList<string>? VisibleStages { get; init; }

    /// <summary>绑定档口（必须存在）。</summary>
    public IReadOnlyList<Guid>? StationIds { get; init; }

    /// <summary>绑定桌台（必须存在）。</summary>
    public IReadOnlyList<Guid>? TableIds { get; init; }

    /// <summary>绑定桌台区域名（必须存在）。</summary>
    public IReadOnlyList<string>? TableAreaIds { get; init; }

    /// <summary>是否有划单权限（省略 = <see langword="true"/>）。</summary>
    public bool EnableOperate { get; init; } = true;

    /// <summary>是否启用（省略 = <see langword="true"/>）。</summary>
    public bool IsEnabled { get; init; } = true;

    /// <summary>每卡行数（可选：<c>0</c> = 自动按卡片高度算，<c>1~4</c> = 固定行数；省略 = 新建取 0 / 更新保持原值）。</summary>
    public int? CardRows { get; init; }
}

/// <summary><c>PUT /api/Admin/terminals/{uid}/WindowControls</c> 请求：只改该屏的窗口按钮开关，不触碰终端其它字段。</summary>
/// <remarks>字段缺失 / <see langword="null"/> → <c>VALIDATION_FAILED</c>（<c>EnableScreenWindowControlsRequired</c>），不得把缺失当 <see langword="false"/>。</remarks>
public sealed class AdminTerminalWindowControlsRequest
{
    /// <summary>该屏顶栏是否显示「最小化 / 关闭」窗口按钮（必填，bool；默认关 = kiosk 固定屏）。</summary>
    public bool? EnableScreenWindowControls { get; init; }
}

/// <summary><c>PUT /api/Admin/terminals/{uid}/CardRows</c> 请求：只改该屏的「每卡行数」，不触碰终端其它字段。</summary>
/// <remarks>
/// 字段缺失 / <see langword="null"/> → <c>VALIDATION_FAILED</c>（<c>CardRowsRequired</c>），不得把缺失当 <see langword="0"/>；
/// 越界（不在 <c>0..4</c>）→ <c>VALIDATION_FAILED</c>（<c>CardRowsOutOfRange</c>）。
/// </remarks>
public sealed class AdminTerminalCardRowsRequest
{
    /// <summary>每卡行数（必填，int：<c>0</c> = 自动按卡片高度算，<c>1~4</c> = 固定行数）。</summary>
    public int? CardRows { get; init; }
}

/// <summary>
/// <c>PUT /api/Admin/terminals/{uid}/Voice</c> 请求（设计 <c>docs/Design/voice-screen-playback.md</c> §4.11）：
/// 只改该屏的 <c>EnableVoice</c> / <c>CallRepeatCount</c>，不触碰终端其它字段。
/// </summary>
/// <remarks>
/// <c>EnableVoice</c> 缺失 / <see langword="null"/> → <c>VALIDATION_FAILED</c>（<c>EnableVoiceRequired</c>）；
/// <c>CallRepeatCount</c> 缺省 / <see langword="null"/> = 不改；给值必须 1..5，否则 <c>CallRepeatCountOutOfRange</c>。
/// </remarks>
public sealed class AdminTerminalVoiceRequest
{
    /// <summary>本屏作为播报落点是否出声（必填）。</summary>
    public bool? EnableVoice { get; init; }

    /// <summary>本屏作为播报落点的重复次数（可选，1..5；缺省 = 保持原值）。</summary>
    public int? CallRepeatCount { get; init; }

    /// <summary>本屏播报冲突策略（可选；<c>Queue</c> | <c>Preempt</c>，去空白/忽略大小写；缺省 = 保持原值）。</summary>
    public string? VoiceConflictPolicy { get; init; }
}

/// <summary>
/// <c>PUT /api/Admin/terminals/{uid}/Print</c> 请求（设计 <c>docs/Design/terminal-direct-printing.md</c> §5.2）：
/// 只改该屏的 <c>EnablePrint</c> / <c>EnableReprint</c> / <c>PrintPriority</c>，不触碰终端其它字段。
/// </summary>
/// <remarks>
/// <c>EnablePrint</c> 缺失 / <see langword="null"/> → <c>VALIDATION_FAILED</c>（<c>EnablePrintRequired</c>）；
/// <c>EnableReprint</c> 缺省 / <see langword="null"/> = 保持原值；
/// <c>PrintPriority</c> 缺省 / <see langword="null"/> = 保持原值，给值必须 <c>0..100</c>，否则 <c>PrintPriorityOutOfRange</c>。
/// </remarks>
public sealed class AdminTerminalPrintRequest
{
    /// <summary>是否允许本屏执行本地打印（必填）。</summary>
    public bool? EnablePrint { get; init; }

    /// <summary>是否允许本屏补打（可选；缺省 = 保持原值）。</summary>
    public bool? EnableReprint { get; init; }

    /// <summary>本地打印优先级（可选，<c>0..100</c>；缺省 = 保持原值）。</summary>
    public int? PrintPriority { get; init; }
}

/// <summary>
/// <c>PUT /api/Admin/StoreConfig/Voice</c> 请求（设计 <c>docs/Design/voice-screen-playback.md</c> §4.11）：
/// 只改门店级 <c>VoiceOutput</c> / <c>VoiceTerminalId</c> 两列。
/// </summary>
/// <remarks>
/// <c>VoiceOutput</c> 必填（<c>Screen</c> | <c>Master</c>，大小写不敏感；否则 <c>InvalidVoiceOutput</c>）；
/// <c>VoiceTerminalId</c> 可空（非空必须是存在且未软删的终端，否则 <c>VoiceTerminalNotFound</c>；允许指向停用/静音屏）。
/// </remarks>
public sealed class AdminStoreVoiceRequest
{
    /// <summary>播报落点模式（<c>Screen</c> | <c>Master</c>，大小写不敏感，必填）。</summary>
    public string? VoiceOutput { get; init; }

    /// <summary>指定播报屏 <c>TerminalConfig.Uid</c>（<see langword="null"/> = 跟随发起屏）。</summary>
    public Guid? VoiceTerminalId { get; init; }
}

/// <summary><c>PUT /api/Admin/StoreConfig/Voice</c> 成功响应条目（<c>AdminWriteResponse&lt;AdminStoreVoiceDto&gt;.Item</c>）。</summary>
/// <param name="VoiceOutput">归一化后的播报落点模式（<c>Screen</c> / <c>Master</c>）。</param>
/// <param name="VoiceTerminalId">指定播报屏 <c>Uid</c>；<see langword="null"/> = 跟随发起屏。</param>
public sealed record AdminStoreVoiceDto(string VoiceOutput, Guid? VoiceTerminalId);

/// <summary><c>POST/PUT /api/Admin/stations</c> 请求：整块档口配置（D1 反选规则三列）。</summary>
public sealed class AdminStationRequest
{
    /// <summary>档口编码（必填，门店内唯一，≤64）。</summary>
    public string? StationCode { get; init; }

    /// <summary>档口名（必填）。</summary>
    public string? Name { get; init; }

    /// <summary>排序序号（越小越靠前）。</summary>
    public int SortOrder { get; init; }

    /// <summary>是否启用（省略 = <see langword="true"/>）。</summary>
    public bool IsEnabled { get; init; } = true;

    /// <summary>类型白名单（D1：类型命中 AND NOT 黑名单）。</summary>
    public IReadOnlyList<Guid>? IncludeTypeIds { get; init; }

    /// <summary>品项黑名单（D1：黑名单优先）。</summary>
    public IReadOnlyList<Guid>? ExcludeItemIds { get; init; }

    /// <summary>品项白名单（D1：类型未命中 AND 白名单）。</summary>
    public IReadOnlyList<Guid>? IncludeItemIds { get; init; }
}

/// <summary><c>POST/PUT /api/Admin/tables</c> 请求：整块桌台配置（B-10 桌台管理）。</summary>
/// <remarks>
/// <c>AreaName</c> 即区域（厅面）两级树的上层标识：同名即同区、无独立区域表（PRD 07 §9.7 关键约定 5）；
/// 禁止含英文逗号（<c>TerminalConfig.TableAreaIds</c> 分隔符，PRD 04 §3.11.5 用例 18）。
/// 本地新建桌台强制 <c>ExternalTableId = null</c>（不与 POS 对齐键冲突）。
/// </remarks>
public sealed class AdminTableRequest
{
    /// <summary>桌台编码（必填，门店内唯一，≤64）。</summary>
    public string? TableCode { get; init; }

    /// <summary>桌台名（必填，≤200）。</summary>
    public string? TableName { get; init; }

    /// <summary>区域（厅面）名（可空；空 = 未分区；禁含英文逗号，≤200）。</summary>
    public string? AreaName { get; init; }

    /// <summary>座位数（可选；提供时必须 &gt; 0）。</summary>
    public int? SeatCount { get; init; }

    /// <summary>排序序号（越小越靠前）。</summary>
    public int SortOrder { get; init; }

    /// <summary>是否启用（省略 = <see langword="true"/>）。</summary>
    public bool IsEnabled { get; init; } = true;
}

/// <summary><c>POST/PUT /api/Admin/dishes</c> 请求：整块品项配置（B-09 菜品管理）。</summary>
/// <remarks>
/// <para>
/// <c>Name</c> 为主语言名（必填）；多语言名可用 <c>Names</c>（language → text，如 <c>{"zh-CN":"宫保鸡丁","en-US":"Kung Pao Chicken"}</c>），
/// 同时给 <c>Name</c> 时以 <c>Name</c> 覆盖主语言项。落库统一为 LocalizedText JSON（PRD 07 §9.16）。
/// </para>
/// <para>
/// <c>StationIds</c> 即「菜品档口」：DishItem 表没有档口列（§9.5），档口路由由 <c>Station</c> 反选三列承载（D1 / §9.10），
/// 故写入时把本菜品 Uid 同步进目标档口的 <c>IncludeItemIds</c> 白名单、并从其余档口白名单移除（黑名单 <c>ExcludeItemIds</c> 不动，D1 黑名单优先）；
/// 引用的档口 Uid 必须存在（否则 <c>StationNotFound</c>）。
/// </para>
/// <para>
/// <c>DishItemCode</c> / <c>ItemName</c> 是卡面口径别名，优先取 <c>ItemCode</c> / <c>Name</c>。
/// <c>IsSoldOut</c> 不由此请求写入（沽清走沽清流程，更新时保留现值）。
/// </para>
/// </remarks>
public sealed class AdminDishRequest
{
    /// <summary>品项编码（必填，门店内唯一，≤64）。</summary>
    public string? ItemCode { get; init; }

    /// <summary>品项编码别名（卡面口径 <c>DishItemCode</c>；<c>ItemCode</c> 为空时取它）。</summary>
    public string? DishItemCode { get; init; }

    /// <summary>主语言名（必填，与 <c>Names</c> 至少给一个）。</summary>
    public string? Name { get; init; }

    /// <summary>主语言名别名（卡面口径 <c>ItemName</c>；<c>Name</c> 为空时取它）。</summary>
    public string? ItemName { get; init; }

    /// <summary>多语言名映射（语言 → 文本；<c>Name</c> 覆盖主语言项）。</summary>
    public IReadOnlyDictionary<string, string>? Names { get; init; }

    /// <summary>所属品类 <c>DishType.Uid</c>（可选；提供时必须存在）。</summary>
    public Guid? DishTypeId { get; init; }

    /// <summary>售卖模式（省略 = <see cref="SaleMode.ByPiece"/>）。</summary>
    public SaleMode? SaleMode { get; init; }

    /// <summary>份数步长（省略 = 1；必须 &gt; 0）。</summary>
    public decimal QtyStep { get; init; } = 1m;

    /// <summary>计量单位（可选，≤16）。</summary>
    public string? Unit { get; init; }

    /// <summary>品项级总超时（秒；可选；提供时必须 &gt; 0）。</summary>
    public int? TotalTimeoutSeconds { get; init; }

    /// <summary>展示排序（越小越靠前）。</summary>
    public int SortOrder { get; init; }

    /// <summary>是否启用（省略 = <see langword="true"/>）。</summary>
    public bool IsEnabled { get; init; } = true;

    /// <summary>菜品档口（必须存在；写入为各档口 <c>IncludeItemIds</c> 绑定）。</summary>
    public IReadOnlyList<Guid>? StationIds { get; init; }
}

/// <summary>管理端配置写入响应（<c>POST</c> / <c>PUT</c> / <c>DELETE</c>）：<c>ErrorCode=OK</c> + 写入后的条目。</summary>
/// <typeparam name="T">条目类型（<see cref="AdminTerminalDto"/> / <see cref="AdminStationDto"/> / <see cref="AdminTableDto"/> / <see cref="AdminDishDto"/>）。</typeparam>
/// <param name="ErrorCode">线上错误码（成功为 <c>OK</c>）。</param>
/// <param name="Item">写入后的配置（取自刷新后的内存投影）。</param>
public sealed record AdminWriteResponse<T>(string ErrorCode, T Item);
