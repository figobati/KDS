namespace Kds.Core.Voice;

/// <summary>一条内置默认模板（回退链 L3/L4 命中结果）。</summary>
/// <param name="Kind">场景。</param>
/// <param name="Lang">实际取到的内置语言（L4 兜底时为 <c>zh-CN</c>）。</param>
/// <param name="Body">内置正文。</param>
public sealed record VoiceBuiltinTemplate(string Kind, string Lang, string Body);

/// <summary>
/// 内置默认语音模板 5 场景 × 3 语言（设计 §4.5 表，**编译期常量**，逐字一致）。
/// </summary>
/// <remarks>
/// <para>
/// 回退链 L3 / L4 / L5（设计 §4.5）：<see cref="TryGet"/> 精确命中某语言（L3）；
/// <see cref="ResolveBuiltin"/> 再加 L4（该语言无内置 → <c>zh-CN</c> 内置）与 L5（返回 <see langword="null"/> = 不播报）。
/// </para>
/// <para>
/// zh-CN 五条与 <c>SeedData.SeedVoiceTemplatesAsync</c> 现有种子正文逐字相同（门禁测试守住）。
/// </para>
/// </remarks>
public static class VoiceTemplateDefaults
{
    /// <summary>L4 兜底语言。</summary>
    public const string FallbackLang = VoiceVariables.LangZhCn;

    /// <summary>Call / zh-CN。</summary>
    public const string CallZhCn = "{TableNo}桌，菜品已好";

    /// <summary>Call / zh-TW。</summary>
    public const string CallZhTw = "{TableNo}桌，菜品已好";

    /// <summary>Call / en-US。</summary>
    public const string CallEnUs = "Table {TableNo}, your dishes are ready";

    /// <summary>AllDone / zh-CN。</summary>
    public const string AllDoneZhCn = "{TableNo}桌，菜品已全部上齐";

    /// <summary>AllDone / zh-TW。</summary>
    public const string AllDoneZhTw = "{TableNo}桌，菜品已全部上齊";

    /// <summary>AllDone / en-US。</summary>
    public const string AllDoneEnUs = "Table {TableNo}, all dishes are served";

    /// <summary>Timeout / zh-CN。</summary>
    public const string TimeoutZhCn = "{TableNo}桌，{DishName}已超时";

    /// <summary>Timeout / zh-TW。</summary>
    public const string TimeoutZhTw = "{TableNo}桌，{DishName}已逾時";

    /// <summary>Timeout / en-US。</summary>
    public const string TimeoutEnUs = "Table {TableNo}, {DishName} is overtime";

    /// <summary>Remind / zh-CN。</summary>
    public const string RemindZhCn = "{TableNo}桌，请注意催菜";

    /// <summary>Remind / zh-TW。</summary>
    public const string RemindZhTw = "{TableNo}桌，請注意催菜";

    /// <summary>Remind / en-US。</summary>
    public const string RemindEnUs = "Table {TableNo}, please check the order";

    /// <summary>SoldOut / zh-CN。</summary>
    public const string SoldOutZhCn = "{DishName}已售完";

    /// <summary>SoldOut / zh-TW（与 zh-CN 同文，设计 §4.5 原表如此）。</summary>
    public const string SoldOutZhTw = "{DishName}已售完";

    /// <summary>SoldOut / en-US。</summary>
    public const string SoldOutEnUs = "{DishName} is sold out";

    /// <summary>5 个场景（顺序同 <see cref="VoiceVariables.Scenes"/>）。</summary>
    public static IReadOnlyList<string> Kinds => VoiceVariables.Scenes;

    /// <summary>3 个语言（顺序同 <see cref="VoiceVariables.Langs"/>）。</summary>
    public static IReadOnlyList<string> Langs => VoiceVariables.Langs;

    /// <summary>精确取内置默认（L3）：只认 <c>zh-CN</c> / <c>en-US</c> / <c>zh-TW</c>；未知场景/语言 → <see langword="null"/>。</summary>
    /// <param name="kind">场景。</param>
    /// <param name="lang">语言。</param>
    public static string? TryGet(string? kind, string? lang) => (kind, lang) switch
    {
        (VoiceVariables.SceneCall, VoiceVariables.LangZhCn) => CallZhCn,
        (VoiceVariables.SceneCall, VoiceVariables.LangZhTw) => CallZhTw,
        (VoiceVariables.SceneCall, VoiceVariables.LangEnUs) => CallEnUs,
        (VoiceVariables.SceneAllDone, VoiceVariables.LangZhCn) => AllDoneZhCn,
        (VoiceVariables.SceneAllDone, VoiceVariables.LangZhTw) => AllDoneZhTw,
        (VoiceVariables.SceneAllDone, VoiceVariables.LangEnUs) => AllDoneEnUs,
        (VoiceVariables.SceneTimeout, VoiceVariables.LangZhCn) => TimeoutZhCn,
        (VoiceVariables.SceneTimeout, VoiceVariables.LangZhTw) => TimeoutZhTw,
        (VoiceVariables.SceneTimeout, VoiceVariables.LangEnUs) => TimeoutEnUs,
        (VoiceVariables.SceneRemind, VoiceVariables.LangZhCn) => RemindZhCn,
        (VoiceVariables.SceneRemind, VoiceVariables.LangZhTw) => RemindZhTw,
        (VoiceVariables.SceneRemind, VoiceVariables.LangEnUs) => RemindEnUs,
        (VoiceVariables.SceneSoldOut, VoiceVariables.LangZhCn) => SoldOutZhCn,
        (VoiceVariables.SceneSoldOut, VoiceVariables.LangZhTw) => SoldOutZhTw,
        (VoiceVariables.SceneSoldOut, VoiceVariables.LangEnUs) => SoldOutEnUs,
        _ => null,
    };

    /// <summary>
    /// 内置默认解析（回退链 L3 → L4 → L5）：先取该语言内置（L3）；没有且语言不是 <c>zh-CN</c> → 取 <c>zh-CN</c> 内置（L4）；
    /// 都不中（如 <c>ja-JP</c>）→ <see langword="null"/>（L5 空，不播报）。
    /// </summary>
    /// <param name="kind">场景。</param>
    /// <param name="lang">语言。</param>
    public static VoiceBuiltinTemplate? ResolveBuiltin(string? kind, string? lang)
    {
        if (string.IsNullOrEmpty(kind) || !VoiceVariables.IsKnownScene(kind))
        {
            return null;
        }

        var exact = TryGet(kind, lang);
        if (exact is not null)
        {
            return new VoiceBuiltinTemplate(kind, lang!, exact);
        }

        if (!string.Equals(lang, FallbackLang, StringComparison.Ordinal))
        {
            var fallback = TryGet(kind, FallbackLang);
            if (fallback is not null)
            {
                return new VoiceBuiltinTemplate(kind, FallbackLang, fallback);
            }
        }

        return null;
    }
}
