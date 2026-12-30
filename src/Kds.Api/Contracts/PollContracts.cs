namespace Kds.Api.Contracts;

using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// <c>GET /api/Terminal/{terminalId}/Poll?sinceRevision=N</c> 响应（PRD 08 §10.5 / PRD 02 §2.10.2 三种情形）。
/// </summary>
/// <remarks>
/// <para>
/// 三种情形的判定全在字段上，客户端不需要看 HTTP 状态：
/// <list type="number">
/// <item>a. 无变化：<c>RevChanged = false</c>，其余增量段为空（响应体极小，绝大多数轮询走这里）；</item>
/// <item>b. 窗口内增量：<c>RevChanged = true</c> + <see cref="UpsertDetails"/> / <see cref="DeletedDetails"/>；</item>
/// <item>c. 窗口外 / Revision 缺失：<c>RequiredFullSync = true</c>，客户端立刻全量拉 <c>ActiveItems</c>。</item>
/// </list>
/// </para>
/// <para>
/// **本卡不返回 <c>UpsertHeaders</c>**：KDS 的内存投影里没有「订单头」这一层（卡片摘要走
/// <c>ActiveItems</c> 的 <c>CardSummaries</c>），凭空造一个订单头 DTO 只会让屏端多一份要维护的字段。
/// 卡片摘要变化由已下发的明细行变化隐含（同一条变化不推两遍，PRD 06 §10 口径）。
/// </para>
/// </remarks>
/// <param name="ErrorCode">线上错误码（成功为 <c>OK</c>）。</param>
/// <param name="RevChanged">服务端 <c>Revision</c> 是否已不同于客户端 <c>sinceRevision</c>。</param>
/// <param name="ServerRevision">服务端当前门店 <c>Revision</c>（客户端应用完增量后写回本地）。</param>
/// <param name="ServerNow">服务端当前时刻（终端本地时钟校准，PRD 08 §10.7「时钟漂移」）。</param>
/// <param name="RequiredFullSync">是否需要立刻全量（窗口外 / Revision 缺失 / 本地版本超前）。</param>
/// <param name="UpsertDetails">按 <c>DetailId</c> upsert 的明细行（内容为**当前**权威状态，不是历史快照）。</param>
/// <param name="DeletedDetails">该屏不再可见的明细行（推进到下一站 / 离开本屏范围）。</param>
/// <param name="PollIntervalSeconds">服务端下发的轮询间隔（PRD 02 §2.10.4 ⑤，客户端再乘 0.8~1.2 抖动）。</param>
public sealed record PollResponse(
    string ErrorCode,
    bool RevChanged,
    long ServerRevision,
    DateTimeOffset ServerNow,
    bool RequiredFullSync,
    IReadOnlyList<DetailRowDto> UpsertDetails,
    IReadOnlyList<Guid> DeletedDetails,
    int PollIntervalSeconds);

/// <summary>
/// WebSocket 增量推送载荷（Hub 方法 <c>LineCompleted</c> / <c>LineReverted</c> 的参数，PRD 08 §10.5）。
/// </summary>
/// <remarks>
/// 与 <see cref="PollResponse"/> 的增量段同形同义：屏端「先应用推送、再靠轮询补漏」两条通道
/// 吃同一个增量结构，客户端只写一套应用逻辑（PRD 02 §2.10.4 ⑥ 幂等应用：按 <c>DetailId</c> upsert）。
/// </remarks>
/// <param name="Revision">本次推送对应的门店 <c>Revision</c>（客户端据此丢弃旧序号消息）。</param>
/// <param name="ServerNow">服务端当前时刻。</param>
/// <param name="UpsertDetails">按 <c>DetailId</c> upsert 的明细行。</param>
/// <param name="DeletedDetails">该屏不再可见的明细行。</param>
public sealed record TerminalIncrementDto(
    long Revision,
    DateTimeOffset ServerNow,
    IReadOnlyList<DetailRowDto> UpsertDetails,
    IReadOnlyList<Guid> DeletedDetails);

/// <summary>
/// Hub 服务端推送 <c>ConfigChanged</c> 载荷（PRD 08 §10.5：终端配置变更，带新 <c>ConfigVersion</c>）。
/// </summary>
/// <param name="TerminalId">终端 <c>Uid</c>（只推本终端组，该值恒等于该组所属终端）。</param>
/// <param name="ConfigVersion">变更后的配置版本。</param>
/// <param name="EnableScreenWindowControls">该屏顶栏是否显示「最小化 / 关闭」窗口按钮（屏级独立，默认关）。</param>
/// <param name="CardRows">每卡行数（屏级独立：<c>0</c> = 自动（默认），<c>1~4</c> = 固定行数）。</param>
/// <param name="EnableVoice">本屏作为播报落点是否出声（<c>Screen</c> 模式本屏静音开关）。</param>
/// <param name="EnableCall">本屏【叫号】按钮开关。</param>
/// <param name="CallRepeatCount">本屏作为播报落点的重复次数（1~5）。</param>
/// <param name="VoiceConflictPolicy">本屏作为播报落点的冲突策略（<c>Queue</c> / <c>Preempt</c>）。</param>
/// <param name="TableView_SortMode">桌台模式排序（已归一 5 值之一）。</param>
/// <param name="ItemView_SortMode">菜品模式（合并形态）排序（已归一 6 值之一；旧别名 <c>TableFirst</c> 归一为 <c>TableOrder</c>）。</param>
public sealed record ConfigChangedDto(
    Guid TerminalId,
    int ConfigVersion,
    bool EnableScreenWindowControls,
    int CardRows,
    bool EnableVoice = true,
    bool EnableCall = true,
    int CallRepeatCount = 1,
    string VoiceConflictPolicy = "Queue",
    string TableView_SortMode = "TableOrder",
    string ItemView_SortMode = "TableOrder");

/// <summary>线上 JSON 口径的静态序列化选项（落 <c>OutboxMessage.Payload</c> 等不经 MVC 管道的载荷用）。</summary>
/// <remarks>PRD §1.5 / 06 §10：**JSON 强制 PascalCase**，枚举走 PascalCase 文本，不缩进。</remarks>
public static class WireJson
{
    /// <summary>共用序列化选项。</summary>
    public static readonly JsonSerializerOptions Options = Create();

    /// <summary>按线上口径序列化。</summary>
    /// <typeparam name="T">载荷类型。</typeparam>
    /// <param name="value">载荷。</param>
    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.General)
        {
            PropertyNamingPolicy = null,
            DictionaryKeyPolicy = null,
            WriteIndented = false,
        };

        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}
