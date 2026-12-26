using System.Collections.Frozen;
using System.Globalization;

namespace Kds.Core.Voice;

/// <summary>
/// 语音播报模板变量白名单 + 场景×变量矩阵 + 列表分隔符/截断后缀（设计 <c>docs/Design/voice-call.md</c> §4.1 / §4.2 / §4.4）。
/// </summary>
/// <remarks>
/// <para>
/// 纯函数、0 IO。8 个变量名是契约（只增不改）；场景矩阵逐格与设计 §4.4 真值表一致。
/// </para>
/// <para>
/// 变量名区分大小写（<c>{tableno}</c> 不是白名单变量，校验期报 <c>TemplateUnknownVariable</c>）。
/// </para>
/// </remarks>
public static class VoiceVariables
{
    /// <summary>本卡桌号。</summary>
    public const string TableNo = "TableNo";

    /// <summary>联台桌号（<c>A05+A06</c>）。</summary>
    public const string TableNos = "TableNos";

    /// <summary>桌台名（空则取 <see cref="TableNo"/>）。</summary>
    public const string TableName = "TableName";

    /// <summary>菜名列表（去重、截断）。</summary>
    public const string DishNames = "DishNames";

    /// <summary>单个菜名（仅 <c>Timeout</c> / <c>SoldOut</c>）。</summary>
    public const string DishName = "DishName";

    /// <summary>去重后菜品数（= <see cref="DishNames"/> 的 N）。</summary>
    public const string DishCount = "DishCount";

    /// <summary>就餐人数。</summary>
    public const string GuestCount = "GuestCount";

    /// <summary>门店名。</summary>
    public const string StoreName = "StoreName";

    /// <summary>场景：手动叫号。</summary>
    public const string SceneCall = "Call";

    /// <summary>场景：整桌做完（自动叫号）。</summary>
    public const string SceneAllDone = "AllDone";

    /// <summary>场景：超时提醒。</summary>
    public const string SceneTimeout = "Timeout";

    /// <summary>场景：催菜。</summary>
    public const string SceneRemind = "Remind";

    /// <summary>场景：沽清。</summary>
    public const string SceneSoldOut = "SoldOut";

    /// <summary>简体中文（V1 三语之一，也是内置默认的兜底语言）。</summary>
    public const string LangZhCn = "zh-CN";

    /// <summary>英文。</summary>
    public const string LangEnUs = "en-US";

    /// <summary>繁体中文。</summary>
    public const string LangZhTw = "zh-TW";

    /// <summary><see cref="FormatDishNames"/> 最多列出的菜名个数（超出部分用 <c>tts.list.more</c> 后缀概括）。</summary>
    public const int ListMoreThreshold = 3;

    private static readonly FrozenDictionary<string, FrozenSet<string>> SceneMatrix =
        new Dictionary<string, FrozenSet<string>>(StringComparer.Ordinal)
        {
            [SceneCall] = new[] { TableNo, TableNos, TableName, DishNames, DishCount, GuestCount, StoreName }
                .ToFrozenSet(StringComparer.Ordinal),
            [SceneAllDone] = new[] { TableNo, TableNos, TableName, DishCount, GuestCount, StoreName }
                .ToFrozenSet(StringComparer.Ordinal),
            [SceneTimeout] = new[] { TableNo, TableNos, TableName, DishNames, DishName, GuestCount, StoreName }
                .ToFrozenSet(StringComparer.Ordinal),
            [SceneRemind] = new[] { TableNo, TableNos, TableName, DishNames, GuestCount, StoreName }
                .ToFrozenSet(StringComparer.Ordinal),
            [SceneSoldOut] = new[] { TableNo, TableNos, TableName, DishName, GuestCount, StoreName }
                .ToFrozenSet(StringComparer.Ordinal),
        }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>8 项变量白名单（设计 §4.1 表格顺序）。</summary>
    public static IReadOnlyList<string> All { get; } =
        [TableNo, TableNos, TableName, DishNames, DishName, DishCount, GuestCount, StoreName];

    /// <summary>5 个模板场景（设计 §4.4 表格顺序）。</summary>
    public static IReadOnlyList<string> Scenes { get; } =
        [SceneCall, SceneAllDone, SceneTimeout, SceneRemind, SceneSoldOut];

    /// <summary>V1 支持的 3 个语言（设计 §6.2 <c>Langs</c> 顺序）。</summary>
    public static IReadOnlyList<string> Langs { get; } = [LangZhCn, LangEnUs, LangZhTw];

    /// <summary>变量名是否在白名单内（区分大小写）。</summary>
    /// <param name="name">变量名（不带花括号）。</param>
    public static bool IsKnown(string? name)
        => !string.IsNullOrEmpty(name) && All.Contains(name, StringComparer.Ordinal);

    /// <summary>场景是否在 5 值闭集内。</summary>
    /// <param name="scene">场景名。</param>
    public static bool IsKnownScene(string? scene)
        => !string.IsNullOrEmpty(scene) && SceneMatrix.ContainsKey(scene);

    /// <summary>
    /// 场景矩阵判定：该场景是否允许使用该变量（设计 §4.4 真值表）。
    /// 未知场景 / 未知变量 → <see langword="false"/>。
    /// </summary>
    /// <param name="scene">场景名（<c>Call</c>/<c>AllDone</c>/<c>Timeout</c>/<c>Remind</c>/<c>SoldOut</c>）。</param>
    /// <param name="name">变量名（不带花括号）。</param>
    public static bool IsAllowed(string? scene, string? name)
    {
        if (string.IsNullOrEmpty(scene) || string.IsNullOrEmpty(name))
        {
            return false;
        }

        return SceneMatrix.TryGetValue(scene, out var allowed) && allowed.Contains(name);
    }

    /// <summary>该场景允许的变量（按白名单顺序）；未知场景 → 空。</summary>
    /// <param name="scene">场景名。</param>
    public static IReadOnlyList<string> AllowedVariables(string? scene)
    {
        if (string.IsNullOrEmpty(scene) || !SceneMatrix.TryGetValue(scene, out var allowed))
        {
            return [];
        }

        return All.Where(allowed.Contains).ToArray();
    }

    /// <summary>该变量被允许的场景（按场景顺序）；未知变量 → 空。</summary>
    /// <param name="name">变量名（不带花括号）。</param>
    public static IReadOnlyList<string> AllowedScenes(string? name)
        => string.IsNullOrEmpty(name) ? [] : Scenes.Where(scene => IsAllowed(scene, name)).ToArray();

    /// <summary>变量名 → 占位符字面（<c>TableNo</c> → <c>{TableNo}</c>）。</summary>
    /// <param name="name">变量名（不带花括号）。</param>
    public static string Token(string name) => "{" + name + "}";

    /// <summary>语言是否为 CJK 顿号列表语言（<c>zh-CN</c> / <c>zh-TW</c>，忽略大小写）。</summary>
    /// <param name="lang">BCP-47 语言。</param>
    public static bool IsCjkListLanguage(string? lang)
        => string.Equals(lang, LangZhCn, StringComparison.OrdinalIgnoreCase)
           || string.Equals(lang, LangZhTw, StringComparison.OrdinalIgnoreCase);

    /// <summary><c>{DishNames}</c> 列表分隔符：<c>zh-CN</c>/<c>zh-TW</c> = <c>、</c>，其它语言 = <c>, </c>（设计 §4.2）。</summary>
    /// <param name="lang">播报语言。</param>
    public static string Separator(string? lang) => IsCjkListLanguage(lang) ? "、" : ", ";

    /// <summary>
    /// 语言包 key <c>tts.list.more</c> 的模板（<c>{n}</c> = 去重后总数）：
    /// <c>zh-CN</c>/<c>zh-TW</c> = <c>等 {n} 道</c>，其它 = <c>and {n} more</c>。
    /// </summary>
    /// <param name="lang">播报语言。</param>
    public static string ListMoreTemplate(string? lang) => IsCjkListLanguage(lang) ? "等 {n} 道" : "and {n} more";

    /// <summary>
    /// <c>tts.list.more</c> 实际拼接后缀（<c>{n}</c> = 去重后**总数**，不是剩余数）。
    /// </summary>
    /// <param name="lang">播报语言。</param>
    /// <param name="total">去重后的菜名总数。</param>
    /// <remarks>
    /// 拉丁语系（<c>en-US</c> 等）的 <c>and {n} more</c> 前面带一个空格：设计 §4.2 例句
    /// <c>Kung Pao Chicken, Steamed Rice, Soup of the Day and 5 more</c> 要求在第三个菜名与 <c>and</c> 之间有空格，
    /// 而中文例句 <c>例汤等 5 道</c> 不带空格。CT 语言包值 <see cref="ListMoreTemplate"/> 本身不含该空格（key 值以设计 §6.13 为准）。
    /// </remarks>
    public static string ListMoreSuffix(string? lang, int total)
    {
        var n = total.ToString(CultureInfo.InvariantCulture);
        return IsCjkListLanguage(lang) ? $"等 {n} 道" : $" and {n} more";
    }

    /// <summary>
    /// 菜名去重：跳过空白项，按出现顺序保留首次（序数比较）。**不做 **<c>Trim</c>（值原样）。
    /// </summary>
    /// <param name="names">已按 <c>LineNo</c> 升序解析好的菜名序列（可含重复/空值）。</param>
    public static IReadOnlyList<string> DedupeDishNames(IEnumerable<string?>? names)
    {
        var distinct = new List<string>();
        if (names is null)
        {
            return distinct;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (seen.Add(name))
            {
                distinct.Add(name);
            }
        }

        return distinct;
    }

    /// <summary>
    /// <c>{DishNames}</c> 取值算法（设计 §4.2，写死进单测）：
    /// 去重保留首次顺序 → N == 0 → <c>""</c>；N ≤ 3 → 全部用分隔符连接；
    /// N &gt; 3 → 前 3 个连接 + <c>tts.list.more</c>（N = 去重后**总数**）。
    /// </summary>
    /// <param name="names">已按 <c>LineNo</c> 升序的菜名序列。</param>
    /// <param name="lang">播报语言（决定分隔符与后缀）。</param>
    public static string FormatDishNames(IEnumerable<string?>? names, string? lang)
    {
        var distinct = DedupeDishNames(names);
        if (distinct.Count == 0)
        {
            return string.Empty;
        }

        var separator = Separator(lang);
        if (distinct.Count <= ListMoreThreshold)
        {
            return string.Join(separator, distinct);
        }

        return string.Join(separator, distinct.Take(ListMoreThreshold)) + ListMoreSuffix(lang, distinct.Count);
    }

    /// <summary>
    /// <c>{TableNos}</c> 取值：按调用方给定顺序（SQL 已按 <c>SortOrderSnapshot, TableId</c> 升序）用 <c>+</c> 连接，跳过空白项。
    /// 单桌 = 本桌号。
    /// </summary>
    /// <param name="tableNos">关联桌台号序列。</param>
    public static string JoinTableNos(IEnumerable<string?>? tableNos)
    {
        if (tableNos is null)
        {
            return string.Empty;
        }

        var items = tableNos.Where(static code => !string.IsNullOrWhiteSpace(code)).ToArray();
        return items.Length == 0 ? string.Empty : string.Join('+', items);
    }
}
