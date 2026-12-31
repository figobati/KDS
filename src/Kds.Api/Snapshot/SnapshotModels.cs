namespace Kds.Api.Snapshot;

using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Core.Engine;
using Kds.Core.Reference;
using Kds.Workflow.Display;

/// <summary>
/// 门店级只读快照（<c>StoreConfig</c> 参与判定的字段）。
/// </summary>
/// <param name="StoreId">门店 <c>StoreId</c>。</param>
/// <param name="StoreName">门店名（LocalizedText 已按主语言解析）。</param>
/// <param name="MainLang">主语言（归集主名取它）。</param>
/// <param name="EnableWorkflowState">流转总开关（D2）；关闭 = 二态划单（D4）。</param>
/// <param name="FlowMode">流转模式（V1 恒 Auto）。</param>
/// <param name="DefaultTotalTimeoutSeconds">门店默认总超时（秒）。</param>
/// <param name="WarnRatio">预警比例。</param>
/// <param name="TreatPlacedAsFired">停留「已下单」是否把下单时刻当起菜时刻。</param>
/// <param name="EnableUndo">撤销开关。</param>
/// <param name="UndoWindowSeconds">撤销时间窗（秒）。</param>
/// <param name="UndoScope">撤销范围。</param>
/// <param name="UndoRequireSameOperator">是否只允许撤自己的操作。</param>
/// <param name="UndoPrintVoidSlip">撤销是否打作废单。</param>
/// <param name="DefaultLang">门店默认语言（自动叫号播报语言 / 模板回退第二级，设计 voice-call §4.5 / §9）。</param>
/// <param name="TtsProvider">TTS 提供者名（<c>Console</c>/<c>LocalSapi</c>/<c>Meituan</c>（仅 Screen 模式合成；Master 模式 NoTts）/预留 <c>Http</c>/<c>CustomWebhook</c>；默认 <c>Console</c>）。</param>
/// <param name="TtsVolume">TTS 音量 0~100（默认 100）。</param>
/// <param name="TtsRate">TTS 语速 -10~10（默认 0）。</param>
/// <param name="CallCooldownSeconds">同桌冷却秒数（<c>0</c> = 不冷却；负值按 0；默认 30）。</param>
/// <param name="CallQuietHours">静音时段串（逗号分隔多段 <c>HH:mm-HH:mm</c>；<see langword="null"/> = 不静音）。</param>
/// <param name="CallAutoOnAllExpo">自动叫号总开关（<c>AllDone</c>，默认 <see langword="false"/>）。</param>
/// <param name="SoldOutMode">沽清分流模式（<c>PosConfirm</c>/<c>KdsDirect</c>/<c>PosOnly</c>；默认 <c>PosConfirm</c>；设计 sold-out-void §9.3）。</param>
/// <param name="VoiceOutput">播报落点模式（已归一化：<c>Screen</c>（作业屏本地播放，默认）/ <c>Master</c>（Master 本机音箱）；非法脏值按 <c>Screen</c>；设计 voice-screen-playback §4.1）。</param>
/// <param name="VoiceTerminalId">指定播报屏 <c>TerminalConfig.Uid</c>；<see langword="null"/> = 跟随发起屏；仅 <c>VoiceOutput=Screen</c> 生效。</param>
public sealed record StoreState(
    string StoreId,
    string StoreName,
    string MainLang,
    bool EnableWorkflowState,
    FlowMode FlowMode,
    int DefaultTotalTimeoutSeconds,
    decimal WarnRatio,
    bool TreatPlacedAsFired,
    bool EnableUndo,
    int UndoWindowSeconds,
    UndoScope UndoScope,
    bool UndoRequireSameOperator,
    bool UndoPrintVoidSlip,
    string DefaultLang = "zh-CN",
    string TtsProvider = "Console",
    int TtsVolume = 100,
    int TtsRate = 0,
    int CallCooldownSeconds = 30,
    string? CallQuietHours = null,
    bool CallAutoOnAllExpo = false,
    string SoldOutMode = "PosConfirm",
    string VoiceOutput = "Screen",
    Guid? VoiceTerminalId = null)
{
    /// <summary>空门店（库未初始化时的兜底；判定一律走保守默认）。</summary>
    public static StoreState Empty { get; } = new(
        string.Empty,
        string.Empty,
        "zh-CN",
        EnableWorkflowState: true,
        FlowMode.Auto,
        DefaultTotalTimeoutSeconds: 0,
        WarnRatio: TimeoutPolicy.DefaultWarnRatio,
        TreatPlacedAsFired: false,
        EnableUndo: false,
        UndoWindowSeconds: 120,
        UndoScope.PerDetail,
        UndoRequireSameOperator: false,
        UndoPrintVoidSlip: false,
        DefaultLang: "zh-CN",
        TtsProvider: "Console",
        TtsVolume: 100,
        TtsRate: 0,
        CallCooldownSeconds: 30,
        CallQuietHours: null,
        CallAutoOnAllExpo: false,
        SoldOutMode: "PosConfirm",
        VoiceOutput: "Screen",
        VoiceTerminalId: null);

    /// <summary>撤销配置（交给 <see cref="Kds.Core.UndoPolicy"/>）。</summary>
    public UndoOptions ToUndoOptions() => new(
        EnableUndo,
        UndoWindowSeconds,
        UndoScope,
        UndoRequireSameOperator,
        UndoPrintVoidSlip);
}

/// <summary>
/// 屏配置快照（<c>TerminalConfig</c> 参与判定的字段；所有字符串已在投影时解析完毕，热路径不解析字符串）。
/// </summary>
/// <param name="Uid">终端 <c>Uid</c>（Rest 路径里的 <c>terminalId</c>）。</param>
/// <param name="TerminalCode">终端编码。</param>
/// <param name="TerminalName">终端名（已解析）。</param>
/// <param name="Type">屏类型。</param>
/// <param name="Role">屏角色（等价于只看这一道工序）。</param>
/// <param name="VisibleStages">有效可见工序（已由 <see cref="EffectiveStages.Resolve"/> 推导）。</param>
/// <param name="StationIds">绑定档口集合。</param>
/// <param name="TableIds">绑定桌台集合。</param>
/// <param name="TableAreaIds">绑定区域集合。</param>
/// <param name="MergeRule">屏级 7 项合并条件。</param>
/// <param name="StageOverrides">每工序覆盖（已解析）。</param>
/// <param name="EnableOperate">是否有划单权限。</param>
/// <param name="IsEnabled">是否启用。</param>
/// <param name="ConfigVersion">配置版本。</param>
/// <param name="DefaultView">缺省视图（<see cref="DisplayViewMode"/>）。</param>
/// <param name="EnableScreenWindowControls">该屏顶栏是否显示「最小化 / 关闭」窗口按钮（屏级独立，默认关 = kiosk 固定屏）。</param>
/// <param name="CardRows">每卡行数（屏级独立：<c>0</c> = 自动按卡片高度算（默认），<c>1~4</c> = 固定行数）。</param>
/// <param name="DeviceKey">终端绑定密钥（PRD 08 §10.5 Hub 鉴权；<see langword="null"/> = 未配置，放行）。</param>
/// <param name="CurrentLang">本屏当前语言（手动叫号播报语言 + 模板语言，设计 voice-call §3.4；默认 <c>zh-CN</c>）。</param>
/// <param name="EnableCall">本屏【叫号】按钮与 <c>/Call</c> 端点开关（默认 <see langword="true"/>）。</param>
/// <param name="EnableVoice">本屏发起的叫号是否出声（默认 <see langword="true"/>；关 → <c>Skipped/VoiceDisabled</c> 仍写 CallLog）。</param>
/// <param name="CallRepeatCount">本屏发起的叫号重复播报次数（1~5，夹紧在派发前；默认 1）。</param>
/// <param name="PaneLayout">分区布局原文（<c>Single</c> / <c>Split2</c> / <c>Split3</c>；V1 恒 <c>Single</c>；路由自检 #9/#10 读它判定分屏，设计 §3.3）。</param>
/// <param name="EnablePrint">本屏是否允许执行本地打印（<c>PUT /api/Admin/terminals/{uid}/Print</c> 窄写，设计 terminal-direct-printing §5.3）。</param>
/// <param name="EnableReprint">本屏是否允许补打（同上窄写）。</param>
/// <param name="PrintPriority">本屏本地打印优先级（0..100，同上窄写）。</param>
/// <param name="VoiceConflictPolicy">本屏作为播报落点的冲突策略（已归一化：<c>Queue</c>（默认，FIFO 排队）/ <c>Preempt</c>（抢占打断）；设计 voice-playback-conflict-policy §4.2 / §4.3）。</param>
public sealed record TerminalState(
    Guid Uid,
    string TerminalCode,
    string TerminalName,
    TerminalType Type,
    Stage? Role,
    EffectiveStageSet VisibleStages,
    IReadOnlySet<Guid> StationIds,
    IReadOnlySet<Guid> TableIds,
    IReadOnlySet<string> TableAreaIds,
    MergeRule MergeRule,
    MergeRuleByStage StageOverrides,
    bool EnableOperate,
    bool IsEnabled,
    int ConfigVersion,
    DisplayViewMode DefaultView,
    bool EnableScreenWindowControls,
    int CardRows,
    string? DeviceKey = null,
    string CurrentLang = "zh-CN",
    bool EnableCall = true,
    bool EnableVoice = true,
    int CallRepeatCount = 1,
    string PaneLayout = "Single",
    bool EnablePrint = false,
    bool EnableReprint = false,
    int PrintPriority = 0,
    string VoiceConflictPolicy = "Queue",
    string TableViewSortMode = "TableOrder",
    string ItemViewSortMode = "TableOrder")
{
    /// <summary>屏的三维范围（工序 × 档口 × 桌台/区域）。</summary>
    public ScreenScope Screen => new(Uid, Type, VisibleStages, StationIds, TableIds, TableAreaIds);

    /// <summary>回一份指定可见工序范围的 ScreenScope（<c>?stages=</c> 子集请求用）。</summary>
    /// <param name="stages">本次请求的可见工序（必须是本屏可见工序的子集）。</param>
    /// <returns>屏范围。</returns>
    public ScreenScope ScreenWith(EffectiveStageSet stages) =>
        new(Uid, Type, stages, StationIds, TableIds, TableAreaIds);

    /// <summary>本屏是否可见该工序。</summary>
    /// <param name="stage">工序。</param>
    public bool SeesStage(Stage stage) => VisibleStages.Contains(stage);
}

/// <summary>品项快照（<c>DishItem</c> 参与划单/归集的字段）。</summary>
/// <param name="Uid">品项 <c>Uid</c>。</param>
/// <param name="ItemCode">品项编码。</param>
/// <param name="Name">品项名（已按主语言解析）。</param>
/// <param name="DishTypeId">品类 <c>Uid</c>。</param>
/// <param name="SaleMode">售卖方式（称重不可分份）。</param>
/// <param name="QtyStep">份数步长。</param>
/// <param name="Unit">单位。</param>
/// <param name="TotalTimeoutSeconds">菜品级总超时（秒）。</param>
/// <param name="IsEnabled">是否启用。</param>
/// <param name="IsSoldOut">是否沽清（仍来自 <c>DishItem.IsSoldOut</c>）。</param>
public sealed record DishState(
    Guid Uid,
    string ItemCode,
    string Name,
    Guid? DishTypeId,
    SaleMode SaleMode,
    decimal QtyStep,
    string? Unit,
    int? TotalTimeoutSeconds,
    bool IsEnabled,
    bool IsSoldOut)
{
    /// <summary>档口反选用的品项身份（无品类 → <see cref="Guid.Empty"/>）。</summary>
    public ItemIdentity Identity => new(Uid, DishTypeId ?? Guid.Empty);
}

/// <summary>
/// 品项沽清快照（设计 <c>docs/Design/sold-out-void.md</c> §9.4 / C9：快照加载时由未结束 <c>SoldOutLog</c> 一次性派生，热路径 0 查库）。
/// </summary>
/// <param name="Pending">是否存在 <c>Status=Requested</c> 记录（屏上「沽清申请中」标黄）。</param>
/// <param name="ActiveEffective">是否存在 <c>Status=Active</c> 且 <see cref="SoldOutRules.IsEffective"/> 的记录（已生效沽清）。</param>
/// <param name="LimitedRemaining">Active 限量记录（<c>SoldOutType=LimitedQty</c>）的 <c>max(0, LimitQty−SoldQty)</c>，多条取最小；无则 <see langword="null"/>。</param>
public sealed record SoldOutState(bool Pending, bool ActiveEffective, decimal? LimitedRemaining);

/// <summary>档口快照（反选规则 + 展示字段）。</summary>
/// <param name="Rule">反选规则（判定唯一口径）。</param>
/// <param name="StationCode">档口编码。</param>
/// <param name="Name">档口名（已解析）。</param>
public sealed record StationState(StationRule Rule, string StationCode, string Name);

/// <summary>桌台快照（区域名参与桌台范围过滤与卡片展示）。</summary>
/// <param name="Uid">桌台 <c>Uid</c>。</param>
/// <param name="TableCode">桌台编码。</param>
/// <param name="TableName">桌台名（已解析）。</param>
/// <param name="AreaName">区域名（厅面）。</param>
/// <param name="SortOrder">排序序号。</param>
/// <param name="IsEnabled">是否启用。</param>
/// <param name="IsAutoCreated">是否系统自动创建（路由自检 #7 <c>AUTO_CREATED_TABLE</c> 读它，设计 §3.3）。</param>
public sealed record TableState(
    Guid Uid,
    string TableCode,
    string TableName,
    string? AreaName,
    int SortOrder,
    bool IsEnabled,
    bool IsAutoCreated = false);

/// <summary>
/// 行投影（内存快照的一行 = 一个 POS <c>LineNo</c>，D13）。
/// <para>
/// 除 <see cref="Line"/> 之外，把判定所需的**订单 / 品项 / 桌台现成值**一并算好，
/// 让 <c>BumpPolicy</c> / <c>DisplayAssembler</c> 直接吃这份数据，热路径 0 次查库（红线 1）。
/// </para>
/// </summary>
/// <param name="Line">行快照（策略唯一输入）。</param>
/// <param name="Merge">归集输入（主名 / 规格 / 口味 / 做法 / 订单 / 标记位 / 售卖方式）。</param>
/// <param name="MatchedStationIds">档口反选命中集合（<see cref="StationMatcher.Match"/> 结果）。</param>
/// <param name="AreaName">桌台区域名快照。</param>
/// <param name="TableNo">桌台号快照（展示用）。</param>
/// <param name="TableName">桌台名快照（展示用）。</param>
/// <param name="OrderType">订单类型（归集 <c>y</c> 段）。</param>
/// <param name="OrderCreateTime">下单时刻（超时起算兜底）。</param>
/// <param name="SaleMode">售卖方式（称重不可分份）。</param>
/// <param name="DishItemId">品项 <c>Uid</c>。</param>
/// <param name="IsTimeoutNow">实时超时判定（不是落库位 <c>IsTimeout</c>）。</param>
/// <param name="StageBeginTime">进入当前工序的时刻（阶段耗时基准，落库位 <c>OrderDetail.StageBeginTime</c>）。</param>
/// <param name="StageCompleteTime">当前工序完成时刻（未完成/部分划单为 <see langword="null"/>）。</param>
/// <param name="ItemNoticeName">单品通知名（<c>Item.Notice</c> 最近一条，原样显示；只用于屏显，不参与任何判定）。</param>
/// <param name="OrderNoticeName">整桌通知名（<c>Order.Notice</c> 最近一条，原样显示；只用于屏显，不参与任何判定）。</param>
/// <param name="ComboNo">套餐号（<c>OrderDetail.ComboNo</c> 投影；空白 → <see langword="null"/>）。</param>
/// <param name="ComboName">套餐名（<c>OrderDetail.ComboName</c> 按门店主语言 <c>MainLang</c> 解析后的单串；空 → <see langword="null"/>）。</param>
/// <param name="ComboSeq">套内序号（<c>OrderDetail.ComboSeq</c> 投影；仅组内排序，不上屏）。</param>
public sealed record LineState(
    LineSnapshot Line,
    MergeKeyInput Merge,
    IReadOnlySet<Guid> MatchedStationIds,
    string? AreaName,
    string? TableNo,
    string? TableName,
    OrderType OrderType,
    DateTimeOffset OrderCreateTime,
    SaleMode SaleMode,
    Guid? DishItemId,
    bool IsTimeoutNow,
    DateTimeOffset? StageBeginTime,
    DateTimeOffset? StageCompleteTime,
    string? ItemNoticeName = null,
    string? OrderNoticeName = null,
    int? TableSortOrder = null,
    string? ComboNo = null,
    string? ComboName = null,
    int? ComboSeq = null)
{
    /// <summary>明细行主键。</summary>
    public Guid DetailId => Line.DetailId;

    /// <summary>该行当前工序（终态行为 <see langword="false"/>，作业视图不加载终态行）。</summary>
    /// <param name="stage">工序。</param>
    public bool TryGetStage(out Stage stage) => WorkflowStageRules.TryGetStage(Line.WorkflowStage, out stage);

    /// <summary>转成组装 pipeline 的输入行（<c>Stage</c> 必须显式给，禁止强转 <see cref="LineSnapshot.WorkflowStage"/>）。</summary>
    /// <param name="stage">该行的工序。</param>
    /// <param name="singlePortion">屏端「拆成单份」开关（组装时以请求级为准）。</param>
    public DisplayRow ToDisplayRow(Stage stage, bool singlePortion) =>
        new(Line, Merge with { SinglePortion = singlePortion }, stage, MatchedStationIds, AreaName);
}

/// <summary>一次投影加载的完整数据（由 <see cref="SnapshotLoader"/> 产出，整体替换进 <see cref="MasterSnapshot"/>）。</summary>
/// <param name="Store">门店配置。</param>
/// <param name="Terminals">屏配置（键 = <c>TerminalConfig.Uid</c>）。</param>
/// <param name="Dishes">品项。</param>
/// <param name="Stations">档口（含反选规则）。</param>
/// <param name="Tables">桌台。</param>
/// <param name="Lines">在制行（主状态 ∈ Prep/Cook/Expo）。</param>
/// <param name="ServedStages">(档口, 工序) 是否有屏承接（<see cref="Kds.Core.Ports.IServedStageProbe"/> 的拓扑）。</param>
/// <param name="SoldOutByDish">品项沽清快照（键 = <c>DishItemId</c>；仅含存在未结束 <c>SoldOutLog</c>（Requested/Active）的品项；设计 §9.4）。</param>
/// <param name="DishTypeNames">品类展示名（键 = <c>DishType.Uid</c>；值 = 已按门店主语言解析的 <c>TypeName</c>；管理端品项列表 <c>DishTypeName</c> 取这里，0 额外查询）。</param>
public sealed record MasterSnapshotData(
    StoreState Store,
    IReadOnlyDictionary<Guid, TerminalState> Terminals,
    IReadOnlyDictionary<Guid, DishState> Dishes,
    IReadOnlyList<StationState> Stations,
    IReadOnlyDictionary<Guid, TableState> Tables,
    IReadOnlyDictionary<Guid, LineState> Lines,
    IReadOnlySet<(Guid StationId, Stage Stage)> ServedStages,
    IReadOnlyDictionary<Guid, SoldOutState> SoldOutByDish,
    IReadOnlyDictionary<Guid, string> DishTypeNames)
{
    /// <summary>空快照（库未初始化 / 加载失败时的兜底）。</summary>
    public static MasterSnapshotData Empty { get; } = new(
        StoreState.Empty,
        new Dictionary<Guid, TerminalState>(),
        new Dictionary<Guid, DishState>(),
        [],
        new Dictionary<Guid, TableState>(),
        new Dictionary<Guid, LineState>(),
        new HashSet<(Guid, Stage)>(),
        new Dictionary<Guid, SoldOutState>(),
        new Dictionary<Guid, string>());
}
