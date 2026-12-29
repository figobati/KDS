namespace Kds.Infrastructure.I18n;

using System.Text.Json;
using System.Text.RegularExpressions;

/// <summary>
/// 三份语言包的共享单例读取器（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §7.2 / C12 / D11）。
/// <para>
/// 探测顺序（与既有 <c>AdminReportService</c> 的私有探测同口径）：显式覆盖目录（<c>Kds:I18n:PackDir</c>，相对 exe 目录）
/// → <c>&lt;exe&gt;\lang</c> → 从 <c>AppContext.BaseDirectory</c> 与 <c>Directory.GetCurrentDirectory()</c> 各向上最多 8 层
/// 找 <c>docs/Design/lang/zh-CN.json</c> → 都找不到 = 空目录标记（不抛异常）。
/// </para>
/// <para>
/// 首次访问读盘并缓存（<see cref="LanguagePackSnapshot"/> 不可变）；<see cref="Reload()"/> 供测试 / 后续热更新；
/// 不在每次请求读盘。读取/解析失败一律落在 <see cref="LanguagePackState.FailureReason"/>，绝不抛出。
/// </para>
/// </summary>
public sealed class LanguagePackCatalog
{
    /// <summary>基准语言（固定 <c>zh-CN</c>，不随 <c>StoreConfig.MainLang</c> 漂移；C10）。</summary>
    public const string BaseLang = "zh-CN";

    /// <summary>输出目录下的语言包目录名（<c>&lt;exe&gt;\lang</c>）。</summary>
    public const string LanguageDirectoryName = "lang";

    /// <summary>白名单语言（与 <c>TemplateVocabulary.SupportedLangs</c> 同值：<c>zh-CN</c> / <c>zh-TW</c> / <c>en-US</c>）。</summary>
    public static IReadOnlyList<string> SupportedLangs { get; } = ["zh-CN", "zh-TW", "en-US"];

    /// <summary>失败原因：语言包目录不存在（<c>Reason=PackDirectoryNotFound</c>）。</summary>
    public const string ReasonPackDirectoryNotFound = "PackDirectoryNotFound";

    /// <summary>失败原因：语言包文件不存在。</summary>
    public const string ReasonFileNotFound = "FileNotFound";

    /// <summary>失败原因：读取文件失败（IO / 权限）。</summary>
    public const string ReasonReadFailed = "ReadFailed";

    /// <summary>失败原因：JSON 解析失败。</summary>
    public const string ReasonJsonParseFailed = "JsonParseFailed";

    /// <summary>失败原因：顶层不是对象。</summary>
    public const string ReasonNotObject = "NotObject";

    /// <summary>失败原因：key 为空。</summary>
    public const string ReasonEmptyKey = "EmptyKey";

    /// <summary>占位符正则（PRD 09 §11.7.5 逐字：<c>\{(?&lt;name&gt;[A-Za-z0-9_]+|\d+)(:[^}]*)?\}</c>）。</summary>
    private static readonly Regex PlaceholderPattern = new(
        @"\{(?<name>[A-Za-z0-9_]+|\d+)(:[^}]*)?\}",
        RegexOptions.Compiled);

    private readonly object _gate = new();
    private readonly string? _configuredDirectory;
    private LanguagePackSnapshot? _snapshot;

    /// <summary>构造语言包目录读取器。</summary>
    /// <param name="packDirectory">
    /// 语言包目录覆盖（<c>Kds:I18n:PackDir</c>）：绝对路径，或相对 <see cref="AppContext.BaseDirectory"/> 的路径；
    /// <see langword="null"/> / 空 = 按默认探测顺序查找。
    /// </param>
    public LanguagePackCatalog(string? packDirectory = null)
    {
        _configuredDirectory = string.IsNullOrWhiteSpace(packDirectory) ? null : packDirectory.Trim();
    }

    /// <summary>当前生效的语言包目录（找不到目录时为 <see langword="null"/>）。</summary>
    public string? PackDirectory => Snapshot.Directory;

    /// <summary>是否找到了语言包目录。</summary>
    public bool DirectoryFound => Snapshot.Directory is not null;

    /// <summary>各语言（<see cref="SupportedLangs"/>）的加载状态（含失败原因）。</summary>
    public IReadOnlyDictionary<string, LanguagePackState> Packs => Snapshot.Packs;

    /// <summary>当前不可变快照（首次访问读盘并缓存；<see cref="Reload"/> 后替换）。</summary>
    public LanguagePackSnapshot Snapshot
    {
        get
        {
            var snapshot = Volatile.Read(ref _snapshot);
            if (snapshot is not null)
            {
                return snapshot;
            }

            lock (_gate)
            {
                return _snapshot ??= BuildSnapshot();
            }
        }
    }

    /// <summary>丢弃缓存并立即重新读盘（测试 / 后续热更新用）。</summary>
    public void Reload()
    {
        lock (_gate)
        {
            _snapshot = null;
            _snapshot = BuildSnapshot();
        }
    }

    /// <summary>取某语言已解析的 key → 文案映射（语言码大小写不敏感；失败 / 未知语言返回空字典）。</summary>
    /// <param name="lang">语言码（<c>zh-CN</c> / <c>zh-TW</c> / <c>en-US</c>）。</param>
    /// <returns>只读映射（不存在的语言返回空字典）。</returns>
    public IReadOnlyDictionary<string, string> GetPack(string lang)
    {
        var state = FindState(Snapshot, lang);
        return state?.Values ?? EmptyPack;
    }

    /// <summary>取全部支持语言的已解析映射（失败的语言返回空字典；失败原因见 <see cref="Packs"/>）。</summary>
    /// <returns>语言码 → 映射。</returns>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> LoadAll()
    {
        var snapshot = Snapshot;
        var result = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var lang in SupportedLangs)
        {
            result[lang] = snapshot.Packs[lang].Values;
        }

        return result;
    }

    /// <summary>
    /// 按语言取 key 文案（运行期回退链，PRD 09 §11.7.3）：
    /// 目标包命中且占位符与基准一致 → 目标文案；占位符不匹配 → 强制回退基准 <c>zh-CN</c>；
    /// 目标缺 key / 目标包加载失败 → 回退基准；基准也没有 → <paramref name="fallback"/> → key 原文。
    /// </summary>
    /// <param name="lang">语言码（大小写不敏感；非白名单语言直接走 fallback）。</param>
    /// <param name="key">词条 key。</param>
    /// <param name="fallback">基准也没有时返回的兜底文案；<see langword="null"/> = 返回 key 本身。</param>
    /// <returns>文案。</returns>
    public string GetString(string lang, string key, string? fallback = null)
        => Snapshot.GetString(lang, key, fallback);

    /// <summary>提取模板里的占位符名称集合（忽略顺序与格式后缀，按序数排序去重）。</summary>
    /// <param name="template">文案模板。</param>
    /// <returns>占位符名称列表。</returns>
    public static IReadOnlyList<string> ExtractPlaceholderNames(string template)
    {
        if (string.IsNullOrEmpty(template))
        {
            return [];
        }

        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (Match match in PlaceholderPattern.Matches(template))
        {
            names.Add(match.Groups["name"].Value);
        }

        return [.. names];
    }

    /// <summary>语言码是否在白名单内（序数比较，大小写不敏感）。</summary>
    /// <param name="lang">待判语言码。</param>
    /// <returns>是否白名单。</returns>
    public static bool IsSupportedLang(string? lang)
        => !string.IsNullOrWhiteSpace(lang)
            && SupportedLangs.Contains(lang.Trim(), StringComparer.OrdinalIgnoreCase);

    private static readonly IReadOnlyDictionary<string, string> EmptyPack =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private static LanguagePackState? FindState(LanguagePackSnapshot snapshot, string lang)
    {
        if (string.IsNullOrWhiteSpace(lang))
        {
            return null;
        }

        foreach (var supported in SupportedLangs)
        {
            if (string.Equals(supported, lang.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return snapshot.Packs[supported];
            }
        }

        return null;
    }

    private LanguagePackSnapshot BuildSnapshot()
    {
        var directory = ResolveDirectory();
        if (directory is null)
        {
            var missing = new Dictionary<string, LanguagePackState>(StringComparer.Ordinal);
            foreach (var lang in SupportedLangs)
            {
                missing[lang] = new LanguagePackState(lang, null, EmptyPack, ReasonPackDirectoryNotFound);
            }

            return new LanguagePackSnapshot(null, [], missing);
        }

        IReadOnlyList<string> fileNames;
        try
        {
            fileNames = Directory
                .EnumerateFiles(directory, "*.json")
                .Select(Path.GetFileName)
                .Where(name => !string.IsNullOrEmpty(name))
                .Select(name => name!)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            fileNames = [];
        }

        var states = new Dictionary<string, LanguagePackState>(StringComparer.Ordinal);
        foreach (var lang in SupportedLangs)
        {
            states[lang] = ParsePack(directory, lang);
        }

        return new LanguagePackSnapshot(directory, fileNames, states);
    }

    private static LanguagePackState ParsePack(string directory, string lang)
    {
        var path = Path.Combine(directory, lang + ".json");
        string text;
        try
        {
            if (!File.Exists(path))
            {
                return new LanguagePackState(lang, path, EmptyPack, ReasonFileNotFound);
            }

            text = File.ReadAllText(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new LanguagePackState(lang, path, EmptyPack, ReasonReadFailed);
        }

        return ParseText(lang, path, text);
    }

    /// <summary>解析语言包 JSON 文本（顶层对象；重复键 / 空 key / 非字符串值 / 坏 JSON 均判失败，不抛）。</summary>
    /// <param name="lang">语言码（仅用于状态记录）。</param>
    /// <param name="path">文件路径（可空，仅用于状态记录）。</param>
    /// <param name="text">JSON 文本。</param>
    /// <returns>解析状态。</returns>
    public static LanguagePackState ParseText(string lang, string? path, string text)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
        }
        catch (JsonException)
        {
            return new LanguagePackState(lang, path, EmptyPack, ReasonJsonParseFailed);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new LanguagePackState(lang, path, EmptyPack, ReasonNotObject);
            }

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (string.IsNullOrWhiteSpace(property.Name))
                {
                    return new LanguagePackState(lang, path, EmptyPack, ReasonEmptyKey);
                }

                if (property.Value.ValueKind != JsonValueKind.String)
                {
                    return new LanguagePackState(lang, path, EmptyPack, $"NonStringValue:{property.Name}");
                }

                if (!values.TryAdd(property.Name, property.Value.GetString()!))
                {
                    return new LanguagePackState(lang, path, EmptyPack, $"DuplicateKey:{property.Name}");
                }
            }

            return new LanguagePackState(lang, path, values, null);
        }
    }

    private string? ResolveDirectory()
    {
        if (_configuredDirectory is not null)
        {
            try
            {
                var configured = Path.IsPathRooted(_configuredDirectory)
                    ? _configuredDirectory
                    : Path.Combine(AppContext.BaseDirectory, _configuredDirectory);
                var full = Path.GetFullPath(configured);
                return Directory.Exists(full) ? full : null;
            }
            catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return null;
            }
        }

        var candidates = new List<string> { Path.Combine(AppContext.BaseDirectory, LanguageDirectoryName) };
        var starts = new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() };
        foreach (var start in starts)
        {
            try
            {
                var directory = new DirectoryInfo(start);
                for (var depth = 0; depth < 8 && directory is not null; depth++, directory = directory.Parent)
                {
                    candidates.Add(Path.Combine(directory.FullName, "docs", "Design", LanguageDirectoryName));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // 向上探测失败不抛：继续下一个起点
            }
        }

        foreach (var candidate in candidates)
        {
            try
            {
                if (File.Exists(Path.Combine(candidate, BaseLang + ".json")))
                {
                    return candidate;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
            }
        }

        return null;
    }
}

/// <summary>单个语言包的加载状态（解析成功映射 / 失败原因）。</summary>
public sealed class LanguagePackState
{
    /// <summary>构造状态。</summary>
    /// <param name="lang">语言码。</param>
    /// <param name="filePath">文件路径（目录不存在时为空）。</param>
    /// <param name="values">解析出的 key → 文案映射（失败时为空字典）。</param>
    /// <param name="failureReason">失败原因；<see langword="null"/> = 解析成功。</param>
    public LanguagePackState(string lang, string? filePath, IReadOnlyDictionary<string, string> values, string? failureReason)
    {
        Lang = lang;
        FilePath = filePath;
        Values = values;
        FailureReason = failureReason;
    }

    /// <summary>语言码。</summary>
    public string Lang { get; }

    /// <summary>文件路径（目录不存在时为空）。</summary>
    public string? FilePath { get; }

    /// <summary>解析出的 key → 文案映射（失败时为空字典）。</summary>
    public IReadOnlyDictionary<string, string> Values { get; }

    /// <summary>失败原因（<see cref="LanguagePackCatalog.ReasonFileNotFound"/> / <c>DuplicateKey:{key}</c> / <c>NonStringValue:{key}</c> 等）。</summary>
    public string? FailureReason { get; }

    /// <summary>是否解析成功。</summary>
    public bool IsLoaded => FailureReason is null;

    /// <summary>已加载的 key 数量（失败时为 0）。</summary>
    public int KeyCount => Values.Count;
}

/// <summary>语言包目录的一次性不可变快照（目录、文件清单、三份包状态 + 占位符不匹配索引）。</summary>
public sealed class LanguagePackSnapshot
{
    private readonly IReadOnlyDictionary<(string Lang, string Key), bool> _placeholderMismatches;

    /// <summary>构造快照（占位符不匹配索引按基准 <c>zh-CN</c> 现算）。</summary>
    /// <param name="directory">语言包目录；<see langword="null"/> = 目录不存在。</param>
    /// <param name="fileNames">目录下 <c>*.json</c> 文件名（序数排序）。</param>
    /// <param name="packs">三份包状态。</param>
    internal LanguagePackSnapshot(
        string? directory,
        IReadOnlyList<string> fileNames,
        IReadOnlyDictionary<string, LanguagePackState> packs)
    {
        Directory = directory;
        FileNames = fileNames;
        Packs = packs;

        var mismatches = new Dictionary<(string Lang, string Key), bool>();
        var baseState = packs[LanguagePackCatalog.BaseLang];
        if (baseState.IsLoaded)
        {
            foreach (var lang in LanguagePackCatalog.SupportedLangs)
            {
                if (string.Equals(lang, LanguagePackCatalog.BaseLang, StringComparison.Ordinal))
                {
                    continue;
                }

                var target = packs[lang];
                if (!target.IsLoaded)
                {
                    continue;
                }

                foreach (var key in baseState.Values.Keys)
                {
                    if (target.Values.TryGetValue(key, out var targetValue)
                        && !PlaceholdersEqual(baseState.Values[key], targetValue))
                    {
                        mismatches[(lang, key)] = true;
                    }
                }
            }
        }

        _placeholderMismatches = mismatches;
    }

    /// <summary>语言包目录；<see langword="null"/> = 目录不存在。</summary>
    public string? Directory { get; }

    /// <summary>目录是否存在。</summary>
    public bool DirectoryFound => Directory is not null;

    /// <summary>目录下 <c>*.json</c> 文件名（用于白名单校验；序数排序）。</summary>
    public IReadOnlyList<string> FileNames { get; }

    /// <summary>三份包状态（按 <see cref="LanguagePackCatalog.SupportedLangs"/>）。</summary>
    public IReadOnlyDictionary<string, LanguagePackState> Packs { get; }

    /// <summary>某语言某 key 是否占位符与基准不一致（运行期强制回退基准）。</summary>
    /// <param name="lang">语言码。</param>
    /// <param name="key">词条 key。</param>
    /// <returns>是否不一致。</returns>
    public bool IsPlaceholderMismatch(string lang, string key)
    {
        if (string.IsNullOrWhiteSpace(lang))
        {
            return false;
        }

        foreach (var supported in LanguagePackCatalog.SupportedLangs)
        {
            if (string.Equals(supported, lang.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return _placeholderMismatches.ContainsKey((supported, key));
            }
        }

        return false;
    }

    /// <summary>按运行期回退链取文案（详见 <see cref="LanguagePackCatalog.GetString"/>）。</summary>
    /// <param name="lang">语言码（大小写不敏感）。</param>
    /// <param name="key">词条 key。</param>
    /// <param name="fallback">兜底文案；<see langword="null"/> = key 本身。</param>
    /// <returns>文案。</returns>
    public string GetString(string lang, string key, string? fallback = null)
    {
        LanguagePackState? target = null;
        if (!string.IsNullOrWhiteSpace(lang))
        {
            foreach (var supported in LanguagePackCatalog.SupportedLangs)
            {
                if (string.Equals(supported, lang.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    target = Packs[supported];
                    break;
                }
            }
        }

        if (target is null)
        {
            return fallback ?? key;
        }

        if (target.IsLoaded
            && target.Values.TryGetValue(key, out var value)
            && !_placeholderMismatches.ContainsKey((target.Lang, key)))
        {
            return value;
        }

        var baseState = Packs[LanguagePackCatalog.BaseLang];
        if (baseState.IsLoaded && baseState.Values.TryGetValue(key, out var baseValue))
        {
            return baseValue;
        }

        return fallback ?? key;
    }

    private static bool PlaceholdersEqual(string baseValue, string targetValue)
    {
        var expected = LanguagePackCatalog.ExtractPlaceholderNames(baseValue);
        var actual = LanguagePackCatalog.ExtractPlaceholderNames(targetValue);
        return expected.SequenceEqual(actual, StringComparer.Ordinal);
    }
}
