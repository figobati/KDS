namespace Kds.Core.Voice;

/// <summary>
/// 样例数据 3 语言（设计 §4.5 表）：预览 / 保存校验（<c>TemplateLong</c>）/ 字数口径共用（D10 / D11）。
/// </summary>
/// <remarks>
/// <para>多语言语义一致：每语言 5 道菜（<c>{DishNames}</c> 走「前 3 + 等 5 道」分支）、4 人、同一桌号 <c>A05</c> / 联台 <c>A05+A06</c>。</para>
/// <para>返回 <see cref="VoiceRenderContext"/>，渲染器直接可用；未知语言按 <c>zh-CN</c> 样例（保存校验只允许三语，这里是脏配置兜底）。</para>
/// </remarks>
public static class VoiceTemplateSample
{
    /// <summary>样例语言（顺序同 <see cref="VoiceVariables.Langs"/>）。</summary>
    public static IReadOnlyList<string> Langs => VoiceVariables.Langs;

    /// <summary>zh-CN 样例。</summary>
    public static VoiceRenderContext ZhCn { get; } = new()
    {
        Lang = VoiceVariables.LangZhCn,
        TableNo = "A05",
        TableNos = "A05+A06",
        TableName = "鸟语花香桌",
        DishNames = ["宫保鸡丁", "米饭", "例汤", "青菜", "红烧肉"],
        DishName = "宫保鸡丁",
        GuestCount = 4,
        StoreName = "思乐餐厅",
    };

    /// <summary>zh-TW 样例。</summary>
    public static VoiceRenderContext ZhTw { get; } = new()
    {
        Lang = VoiceVariables.LangZhTw,
        TableNo = "A05",
        TableNos = "A05+A06",
        TableName = "鳥語花香桌",
        DishNames = ["宮保雞丁", "米飯", "例湯", "青菜", "紅燒肉"],
        DishName = "宮保雞丁",
        GuestCount = 4,
        StoreName = "思樂餐廳",
    };

    /// <summary>en-US 样例。</summary>
    public static VoiceRenderContext EnUs { get; } = new()
    {
        Lang = VoiceVariables.LangEnUs,
        TableNo = "A05",
        TableNos = "A05+A06",
        TableName = "Flower Room",
        DishNames = ["Kung Pao Chicken", "Steamed Rice", "Soup of the Day", "Green Vegetables", "Braised Pork"],
        DishName = "Kung Pao Chicken",
        GuestCount = 4,
        StoreName = "Sile Restaurant",
    };

    /// <summary>按语言取样例上下文；未知语言 → 返回 <see cref="ZhCn"/>。</summary>
    /// <param name="lang">BCP-47 语言。</param>
    public static VoiceRenderContext ForLang(string? lang) => lang switch
    {
        VoiceVariables.LangZhCn => ZhCn,
        VoiceVariables.LangZhTw => ZhTw,
        VoiceVariables.LangEnUs => EnUs,
        _ => ZhCn,
    };

    /// <summary>精确取样例上下文（L3 口径）：未知语言 → <see langword="null"/>。</summary>
    /// <param name="lang">BCP-47 语言。</param>
    public static VoiceRenderContext? TryGet(string? lang) => lang switch
    {
        VoiceVariables.LangZhCn => ZhCn,
        VoiceVariables.LangZhTw => ZhTw,
        VoiceVariables.LangEnUs => EnUs,
        _ => null,
    };
}
