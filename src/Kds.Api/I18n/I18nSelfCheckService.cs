namespace Kds.Api.I18n;

using System.Diagnostics;
using Kds.Api.Configuration;
using Kds.Api.Contracts;
using Kds.Core;
using Kds.Infrastructure.I18n;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>门店语言覆盖的轻量快照（自检读取 <c>ScreenLangPack</c> 时用）。</summary>
/// <param name="Uid">覆盖行主键（引用进报告的 <c>Keys</c>：<c>ScreenLangPack:{uid}</c>）。</param>
/// <param name="Lang">覆盖语言码。</param>
/// <param name="PackJson">覆盖 JSON 文本。</param>
public sealed record I18nSelfCheckScreenPack(Guid Uid, string Lang, string PackJson);

/// <summary>语言包自检的 DB 侧引用快照（纯函数 <see cref="I18nSelfCheckService.Evaluate"/> 的输入）。</summary>
/// <param name="StoreDefaultLang">门店默认语言（<c>StoreConfig.DefaultLang</c>）。</param>
/// <param name="StoreMainLang">门店主语言（<c>StoreConfig.MainLang</c>）。</param>
/// <param name="TerminalLangs">终端当前语言清单（<c>TerminalConfig.CurrentLang</c>）。</param>
/// <param name="ScreenPacks">门店语言覆盖行（<c>ScreenLangPack</c>）。</param>
public sealed record I18nSelfCheckDbSnapshot(
    string? StoreDefaultLang = null,
    string? StoreMainLang = null,
    IReadOnlyList<string>? TerminalLangs = null,
    IReadOnlyList<I18nSelfCheckScreenPack>? ScreenPacks = null);

/// <summary>
/// 语言包自检服务（PRD 09 §11.7.2 九项；设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §7.1–§7.4）。
/// <para>
/// 九项：<c>I18N_BASE_MISSING_KEY</c>(E) / <c>I18N_TARGET_MISSING_KEY</c>(W) / <c>I18N_EXTRA_KEY</c>(W) /
/// <c>I18N_EMPTY_VALUE</c>(W) / <c>I18N_PLACEHOLDER_MISMATCH</c>(E) / <c>I18N_PACK_PARSE_FAIL</c>(E) /
/// <c>I18N_LANG_NOT_WHITELISTED</c>(W) / <c>I18N_OVERRIDE_INVALID</c>(W) / <c>I18N_VALUE_TOO_LONG</c>(I)。
/// 基准语言固定 <c>zh-CN</c>（C10）；<c>I18N_BASE_MISSING_KEY</c> 与 <c>I18N_EXTRA_KEY</c> 按 C9 切分
/// （<c>key ∉ base</c> 且 ≥2 个目标包有 → BASE_MISSING Error；仅 1 个目标包有 → EXTRA Warn）；
/// 每 <c>(Code, Lang)</c> 1 条、<c>Keys[]</c> 截断 20 + <c>TotalCount</c>；任何读取 / 解析异常都不抛出。
/// </para>
/// <para>
/// 纯判定在静态 <see cref="Evaluate(LanguagePackCatalog, DateTimeOffset?, I18nSelfCheckDbSnapshot?)"/>（无 DB / 无写副作用，
/// G1 门禁直接调用）；实例方法 <see cref="CheckAsync"/> 实时重算（不写 OperationLog），
/// <see cref="RunAsync"/> 供启动钩子跑一次并写 1 行 <c>OperationLog(Action="I18nSelfCheck")</c>。
/// </para>
/// </summary>
public sealed class I18nSelfCheckService
{
    /// <summary>统一健康检查类别名 <c>I18n</c>（§8.1）。</summary>
    public const string CategoryI18n = "I18n";

    /// <summary>条目码：基准语言缺 key（Error）。</summary>
    public const string CodeBaseMissingKey = "I18N_BASE_MISSING_KEY";

    /// <summary>条目码：目标语言缺 key（Warn）。</summary>
    public const string CodeTargetMissingKey = "I18N_TARGET_MISSING_KEY";

    /// <summary>条目码：目标语言多出 key（Warn）。</summary>
    public const string CodeExtraKey = "I18N_EXTRA_KEY";

    /// <summary>条目码：词条内容为空（Warn）。</summary>
    public const string CodeEmptyValue = "I18N_EMPTY_VALUE";

    /// <summary>条目码：占位符不一致（Error）。</summary>
    public const string CodePlaceholderMismatch = "I18N_PLACEHOLDER_MISMATCH";

    /// <summary>条目码：语言包解析失败（Error）。</summary>
    public const string CodePackParseFail = "I18N_PACK_PARSE_FAIL";

    /// <summary>条目码：语言码不在白名单（Warn）。</summary>
    public const string CodeLangNotWhitelisted = "I18N_LANG_NOT_WHITELISTED";

    /// <summary>条目码：门店语言覆盖无效（Warn）。</summary>
    public const string CodeOverrideInvalid = "I18N_OVERRIDE_INVALID";

    /// <summary>条目码：词条文字过长（Info）。</summary>
    public const string CodeValueTooLong = "I18N_VALUE_TOO_LONG";

    /// <summary>级别 <c>Error</c>。</summary>
    public const string LevelError = "Error";

    /// <summary>级别 <c>Warn</c>。</summary>
    public const string LevelWarn = "Warn";

    /// <summary>级别 <c>Info</c>。</summary>
    public const string LevelInfo = "Info";

    /// <summary>每 <c>(Code, Lang)</c> 的 <c>Keys[]</c> 截断上限（PRD §11.7.5-3）。</summary>
    public const int MaxKeysPerItem = 20;

    /// <summary>自检条目总数上限（§7.1：Code × Lang 最多 27 条，天然低于 50）。</summary>
    public const int MaxItems = 50;

    /// <summary>词条文字长度上限（<c>string.Length</c>，UTF-16 码元；超过 → <c>I18N_VALUE_TOO_LONG</c> Info）。</summary>
    public const int MaxValueLength = 200;

    /// <summary><c>OperationLog.Action</c> 值（§7.3）。</summary>
    public const string ActionName = "I18nSelfCheck";

    /// <summary><c>OperationLog.OperatorName</c> 值（§7.3）。</summary>
    public const string OperatorSystem = "System";

    /// <summary><c>OperationLog.Remark</c> 值（仅启动自动跑写；§7.3）。</summary>
    public const string RemarkStartup = "startup";

    /// <summary>结果：<c>Errors &gt; 0</c>。</summary>
    public const string ResultRejected = "Rejected";

    /// <summary>结果：<c>Warnings &gt; 0</c>。</summary>
    public const string ResultWarn = "Warn";

    /// <summary>结果：无 Error 无 Warn。</summary>
    public const string ResultSuccess = "Success";

    private const string PrefixScreenLangPack = "ScreenLangPack:";

    /// <summary>语言展示名（代码常量，不走被检查的语言包，避免自检依赖自身；§7.2）。</summary>
    private static readonly Dictionary<string, string> LangDisplayNames = new(StringComparer.Ordinal)
    {
        ["zh-CN"] = "简体中文",
        ["zh-TW"] = "繁體中文",
        ["en-US"] = "English",
    };

    private static readonly string[] CodeOrder =
    [
        CodeBaseMissingKey,
        CodeTargetMissingKey,
        CodeExtraKey,
        CodeEmptyValue,
        CodePlaceholderMismatch,
        CodePackParseFail,
        CodeLangNotWhitelisted,
        CodeOverrideInvalid,
        CodeValueTooLong,
    ];

    private readonly KdsDbContext _db;
    private readonly LanguagePackCatalog _catalog;
    private readonly I18nSelfCheckCache _cache;
    private readonly TimeProvider _clock;
    private readonly KdsApiOptions _options;
    private readonly ILogger<I18nSelfCheckService> _logger;

    /// <summary>构造语言包自检服务（scoped；与请求 / 启动作用域共用 <see cref="KdsDbContext"/>）。</summary>
    /// <param name="db">主库上下文（读 ScreenLangPack / StoreConfig / TerminalConfig；启动时写 1 行 OperationLog）。</param>
    /// <param name="catalog">语言包共享单例。</param>
    /// <param name="cache">最近一次落库运行缓存（单例）。</param>
    /// <param name="clock">Master 时钟。</param>
    /// <param name="options">宿主参数（取 StoreId 兜底）。</param>
    /// <param name="logger">日志。</param>
    public I18nSelfCheckService(
        KdsDbContext db,
        LanguagePackCatalog catalog,
        I18nSelfCheckCache cache,
        TimeProvider clock,
        KdsApiOptions options,
        ILogger<I18nSelfCheckService> logger)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _db = db;
        _catalog = catalog;
        _cache = cache;
        _clock = clock;
        _options = options;
        _logger = logger;
    }

    /// <summary>
    /// 纯函数判定：按 PRD 09 §11.7.2 九项评估给定语言包目录快照与 DB 引用快照（不读库、不写库、不抛异常）。
    /// </summary>
    /// <param name="catalog">语言包目录读取器（只用其缓存快照）。</param>
    /// <param name="checkedAt">检查时刻；<see langword="null"/> = 当前本地时间。</param>
    /// <param name="db">DB 侧引用快照；<see langword="null"/> = 无 DB 引用（仅检查语言包文件本身）。</param>
    /// <returns>自检报告（<c>LastRunAt</c> / <c>LastRunResult</c> 恒为 <see langword="null"/>）。</returns>
    public static I18nSelfCheckReportDto Evaluate(
        LanguagePackCatalog catalog,
        DateTimeOffset? checkedAt = null,
        I18nSelfCheckDbSnapshot? db = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var at = checkedAt ?? DateTimeOffset.Now;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var (items, keyCounts) = EvaluateCore(catalog.Snapshot, db ?? new I18nSelfCheckDbSnapshot());
            stopwatch.Stop();
            return BuildReport(at, stopwatch.ElapsedMilliseconds, keyCounts, items);
        }
        catch (Exception exception)
        {
            stopwatch.Stop();
            var keyCounts = LanguagePackCatalog.SupportedLangs.ToDictionary(
                lang => lang,
                _ => 0,
                StringComparer.Ordinal);
            var items = new List<I18nSelfCheckItemDto>
            {
                MakeItem(
                    CodePackParseFail,
                    LevelError,
                    LanguagePackCatalog.BaseLang,
                    $"语言包文件解析失败：{exception.Message}。请重新安装或修正语言包文件。",
                    ["Exception"]),
            };
            return BuildReport(at, stopwatch.ElapsedMilliseconds, keyCounts, items);
        }
    }

    /// <summary>由报告汇总出 <c>OperationLog.Result</c>（<c>Rejected</c> / <c>Warn</c> / <c>Success</c>）。</summary>
    /// <param name="report">自检报告。</param>
    /// <returns>结果字符串。</returns>
    public static string ResolveResult(I18nSelfCheckReportDto report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (report.Summary.Errors > 0)
        {
            return ResultRejected;
        }

        return report.Summary.Warnings > 0 ? ResultWarn : ResultSuccess;
    }

    /// <summary>构造 <c>OperationLog.AfterState</c>（<c>E:{e};W:{w};I:{i};L:{langs}</c>，≤ 200 字符）。</summary>
    /// <param name="report">自检报告。</param>
    /// <returns>状态摘要。</returns>
    public static string FormatAfterState(I18nSelfCheckReportDto report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return $"E:{report.Summary.Errors};W:{report.Summary.Warnings};I:{report.Summary.Infos};L:{report.Langs.Count}";
    }

    /// <summary>
    /// 实时重算（GET 端点用；读缓存的语言包与 DB 引用，纯内存判定 &lt; 10ms），**不写** <c>OperationLog</c>；
    /// 回填缓存里的最近一次启动运行信息（<c>LastRunAt</c> / <c>LastRunResult</c>）。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>自检报告。</returns>
    public async Task<I18nSelfCheckReportDto> CheckAsync(CancellationToken cancellationToken = default)
    {
        var now = _clock.GetLocalNow();
        var dbSnapshot = await LoadDbSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var report = Evaluate(_catalog, now, dbSnapshot);
        return _cache.ApplyLastRun(report);
    }

    /// <summary>
    /// 运行一次自检；<paramref name="recordLog"/> = true 时（启动钩子）写入内存缓存并写 1 行
    /// <c>OperationLog(Action="I18nSelfCheck")</c>（写失败只记日志，绝不抛出 / 绝不阻塞启动）。
    /// </summary>
    /// <param name="recordLog">是否落 <c>OperationLog</c>（仅启动自动跑为 true；手动 / 定时 false）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>自检报告。</returns>
    public async Task<I18nSelfCheckReportDto> RunAsync(bool recordLog, CancellationToken cancellationToken = default)
    {
        var now = _clock.GetLocalNow();
        var dbSnapshot = await LoadDbSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var report = Evaluate(_catalog, now, dbSnapshot);
        var result = ResolveResult(report);

        if (recordLog)
        {
            _cache.Record(report, now, result);
            await TryWriteOperationLogAsync(report, result, now, cancellationToken).ConfigureAwait(false);
        }

        return report;
    }

    private async Task<I18nSelfCheckDbSnapshot> LoadDbSnapshotAsync(CancellationToken cancellationToken)
    {
        try
        {
            var store = await _db.StoreConfigs
                .AsNoTracking()
                .OrderBy(config => config.Uid)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            var storeId = store?.StoreId ?? _options.StoreId;

            var terminalLangs = await _db.TerminalConfigs
                .AsNoTracking()
                .Where(config => config.StoreId == storeId)
                .OrderBy(config => config.Uid)
                .Select(config => config.CurrentLang)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var packRows = await _db.ScreenLangPacks
                .AsNoTracking()
                .Where(pack => pack.StoreId == storeId)
                .OrderBy(pack => pack.Uid)
                .Select(pack => new { pack.Uid, pack.Lang, pack.PackJson })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            var screenPacks = packRows
                .Select(row => new I18nSelfCheckScreenPack(row.Uid, row.Lang, row.PackJson))
                .ToList();

            return new I18nSelfCheckDbSnapshot(store?.DefaultLang, store?.MainLang, terminalLangs, screenPacks);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "语言包自检读取 DB 引用失败（按无 DB 引用继续）");
            return new I18nSelfCheckDbSnapshot();
        }
    }

    private async Task TryWriteOperationLogAsync(
        I18nSelfCheckReportDto report,
        string result,
        DateTimeOffset runAt,
        CancellationToken cancellationToken)
    {
        try
        {
            var store = await _db.StoreConfigs
                .AsNoTracking()
                .OrderBy(config => config.Uid)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            var storeId = store?.StoreId ?? _options.StoreId;
            DateOnly? businessDate = store is null
                ? null
                : BusinessDay.BusinessDateOf(runAt, store.BusinessDayStartHour);

            _db.OperationLogs.Add(new OperationLog
            {
                Uid = Guid.NewGuid(),
                StoreId = storeId,
                TerminalId = null,
                OperatorName = OperatorSystem,
                Action = ActionName,
                IsUndoable = false,
                Result = result,
                Remark = RemarkStartup,
                AfterState = FormatAfterState(report),
                BusinessDate = businessDate,
                OccurredAt = runAt,
                CreatedAt = runAt,
            });
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "语言包自检 OperationLog 写入失败（不影响启动）");
        }
    }

    private static (List<I18nSelfCheckItemDto> Items, Dictionary<string, int> KeyCounts) EvaluateCore(
        LanguagePackSnapshot snapshot,
        I18nSelfCheckDbSnapshot db)
    {
        var items = new List<I18nSelfCheckItemDto>();
        var keyCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var lang in LanguagePackCatalog.SupportedLangs)
        {
            keyCounts[lang] = snapshot.Packs[lang].KeyCount;
        }

        if (!snapshot.DirectoryFound)
        {
            items.Add(MakeItem(
                CodePackParseFail,
                LevelError,
                LanguagePackCatalog.BaseLang,
                "语言包文件解析失败：内置语言包目录不存在。请重新安装或修正语言包文件。",
                [LanguagePackCatalog.ReasonPackDirectoryNotFound]));
            return (items, keyCounts);
        }

        const string baseLang = LanguagePackCatalog.BaseLang;
        var baseState = snapshot.Packs[baseLang];
        var baseLoaded = baseState.IsLoaded;
        var targets = LanguagePackCatalog.SupportedLangs
            .Where(lang => !string.Equals(lang, baseLang, StringComparison.Ordinal))
            .ToArray();

        // ── #6 文件解析失败 + ScreenLangPack.PackJson 解析失败（按 Lang 汇总）───────────
        var parseFailRefs = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var parseFailReasons = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var lang in LanguagePackCatalog.SupportedLangs)
        {
            var state = snapshot.Packs[lang];
            if (!state.IsLoaded)
            {
                AddUnique(parseFailRefs, lang, lang + ".json");
                AddUnique(parseFailReasons, lang, state.FailureReason ?? "ParseFailed");
            }
        }

        var parsedOverrides = new List<(I18nSelfCheckScreenPack Pack, IReadOnlyDictionary<string, string> Values)>();
        foreach (var pack in db.ScreenPacks ?? [])
        {
            var parsed = LanguagePackCatalog.ParseText(pack.Lang, null, pack.PackJson ?? string.Empty);
            if (parsed.IsLoaded)
            {
                parsedOverrides.Add((pack, parsed.Values));
            }
            else
            {
                AddUnique(parseFailRefs, pack.Lang, PrefixScreenLangPack + pack.Uid);
                AddUnique(parseFailReasons, pack.Lang, parsed.FailureReason ?? "ParseFailed");
            }
        }

        foreach (var lang in parseFailRefs.Keys.OrderBy(lang => LangOrder(lang)).ThenBy(lang => lang, StringComparer.Ordinal))
        {
            var refs = parseFailRefs[lang];
            var reasons = parseFailReasons[lang];
            var detail = string.Join("、", refs.Zip(reasons, (reference, reason) => $"{reference}（{reason}）"));
            if (reasons.Count > refs.Count)
            {
                detail = string.Join("、", reasons.Select(reason => $"{string.Join("/", refs)}（{reason}）"));
            }

            var keys = refs.Concat(reasons).ToList();
            items.Add(MakeItem(
                CodePackParseFail,
                LevelError,
                lang,
                $"语言包文件解析失败：{detail}。请重新安装或修正语言包文件。",
                keys));
        }

        // ── #1/#2/#3/#5：基准包可用时对目标包做 key 集与占位符比对 ────────────────────
        if (baseLoaded)
        {
            var loadedTargets = targets.Where(lang => snapshot.Packs[lang].IsLoaded).ToArray();
            var baseKeys = baseState.Values.Keys;

            var ownerCounts = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var target in loadedTargets)
            {
                foreach (var key in snapshot.Packs[target].Values.Keys)
                {
                    if (baseState.Values.ContainsKey(key))
                    {
                        continue;
                    }

                    if (!ownerCounts.TryGetValue(key, out var owners))
                    {
                        owners = [];
                        ownerCounts[key] = owners;
                    }

                    owners.Add(target);
                }
            }

            var baseMissing = new List<string>();
            var extraByTarget = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var (key, owners) in ownerCounts)
            {
                if (owners.Count >= 2)
                {
                    // C9：≥2 个目标包都有 → 基准缺 key（Error，Lang=zh-CN）
                    baseMissing.Add(key);
                }
                else if (owners.Count == 1)
                {
                    // C9：仅 1 个目标包有 → 该目标包多余 key（Warn，Lang=该 target）
                    if (!extraByTarget.TryGetValue(owners[0], out var list))
                    {
                        list = [];
                        extraByTarget[owners[0]] = list;
                    }

                    list.Add(key);
                }
            }

            if (baseMissing.Count > 0)
            {
                var (shown, total) = TakeKeys(baseMissing);
                items.Add(MakeItem(
                    CodeBaseMissingKey,
                    LevelError,
                    baseLang,
                    $"基准语言（简体中文）缺少 {total} 条词条，其他语言却有：{FormatKeysForMessage(shown, total)}",
                    baseMissing));
            }

            foreach (var target in targets)
            {
                if (extraByTarget.TryGetValue(target, out var extraKeys) && extraKeys.Count > 0)
                {
                    var (shown, total) = TakeKeys(extraKeys);
                    items.Add(MakeItem(
                        CodeExtraKey,
                        LevelWarn,
                        target,
                        $"{LangName(target)} 多出 {total} 条词条：{FormatKeysForMessage(shown, total)}。可能是拼写错误或已经不用了。",
                        extraKeys));
                }

                var targetState = snapshot.Packs[target];
                if (!targetState.IsLoaded)
                {
                    continue;
                }

                var missingKeys = baseKeys.Where(key => !targetState.Values.ContainsKey(key)).ToList();
                if (missingKeys.Count > 0)
                {
                    var (shown, total) = TakeKeys(missingKeys);
                    items.Add(MakeItem(
                        CodeTargetMissingKey,
                        LevelWarn,
                        target,
                        $"{LangName(target)} 缺少 {total} 条词条：{FormatKeysForMessage(shown, total)}。这些文字会显示成简体中文。",
                        missingKeys));
                }

                var mismatchedKeys = baseKeys
                    .Where(key => targetState.Values.TryGetValue(key, out var targetValue)
                        && !PlaceholdersEqual(baseState.Values[key], targetValue))
                    .ToList();
                if (mismatchedKeys.Count > 0)
                {
                    var (shown, total) = TakeKeys(mismatchedKeys);
                    items.Add(MakeItem(
                        CodePlaceholderMismatch,
                        LevelError,
                        target,
                        $"{LangName(target)} 有 {total} 条词条的变量占位不一致：{FormatKeysForMessage(shown, total)}。运行时可能显示错位或报错，已自动改用简体中文显示。",
                        mismatchedKeys));
                }
            }
        }

        // ── #4 空值 / #9 值过长：对所有已加载包（含基准）逐个检查 ──────────────────
        foreach (var lang in LanguagePackCatalog.SupportedLangs)
        {
            var state = snapshot.Packs[lang];
            if (!state.IsLoaded)
            {
                continue;
            }

            var emptyKeys = state.Values
                .Where(pair => string.IsNullOrWhiteSpace(pair.Value))
                .Select(pair => pair.Key)
                .ToList();
            if (emptyKeys.Count > 0)
            {
                var (shown, total) = TakeKeys(emptyKeys);
                items.Add(MakeItem(
                    CodeEmptyValue,
                    LevelWarn,
                    lang,
                    $"{LangName(lang)} 有 {total} 条词条的内容是空的：{FormatKeysForMessage(shown, total)}。相当于没翻译，屏幕上会显示成其他语言。",
                    emptyKeys));
            }

            var longKeys = state.Values
                .Where(pair => pair.Value.Length > MaxValueLength)
                .Select(pair => pair.Key)
                .ToList();
            if (longKeys.Count > 0)
            {
                var (shown, total) = TakeKeys(longKeys);
                items.Add(MakeItem(
                    CodeValueTooLong,
                    LevelInfo,
                    lang,
                    $"{LangName(lang)} 有 {total} 条词条文字过长（超过 {MaxValueLength} 字）：{FormatKeysForMessage(shown, total)}。可能撑破按钮或版面。",
                    longKeys));
            }
        }

        // ── #7 语言码不在白名单（目录文件名 / ScreenLangPack / 配置）─────────────────
        var invalidRefs = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var fileName in snapshot.FileNames)
        {
            var stem = Path.GetFileNameWithoutExtension(fileName);
            if (!LanguagePackCatalog.IsSupportedLang(stem))
            {
                AddUnique(invalidRefs, stem, fileName);
            }
        }

        foreach (var pack in db.ScreenPacks ?? [])
        {
            if (!string.IsNullOrWhiteSpace(pack.Lang) && !LanguagePackCatalog.IsSupportedLang(pack.Lang))
            {
                AddUnique(invalidRefs, pack.Lang.Trim(), PrefixScreenLangPack + pack.Uid);
            }
        }

        AddConfigLang(invalidRefs, db.StoreDefaultLang, "StoreConfig.DefaultLang");
        AddConfigLang(invalidRefs, db.StoreMainLang, "StoreConfig.MainLang");
        foreach (var terminalLang in db.TerminalLangs ?? [])
        {
            AddConfigLang(invalidRefs, terminalLang, "TerminalConfig.CurrentLang");
        }

        if (invalidRefs.Count > 0)
        {
            var names = string.Join(", ", invalidRefs.Keys.OrderBy(lang => lang, StringComparer.Ordinal));
            foreach (var (lang, refs) in invalidRefs.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                items.Add(MakeItem(
                    CodeLangNotWhitelisted,
                    LevelWarn,
                    lang,
                    $"发现未约定使用的语言代码：{names}。这些语言不会被加载，请检查配置或文件命名。",
                    refs));
            }
        }

        // ── #8 门店语言覆盖无效（基准包可用时才比对）────────────────────────────────
        if (baseLoaded)
        {
            var invalidOverrideKeys = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var (pack, values) in parsedOverrides)
            {
                foreach (var key in values.Keys)
                {
                    if (!baseState.Values.ContainsKey(key))
                    {
                        AddUnique(invalidOverrideKeys, pack.Lang, key);
                    }
                }
            }

            foreach (var (lang, invalidKeys) in invalidOverrideKeys.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                var (shown, total) = TakeKeys(invalidKeys);
                items.Add(MakeItem(
                    CodeOverrideInvalid,
                    LevelWarn,
                    lang,
                    $"门店语言覆盖有 {total} 条词条在内置语言包里不存在：{FormatKeysForMessage(shown, total)}。这些覆盖不会生效。",
                    invalidKeys));
            }
        }

        return (items, keyCounts);
    }

    private static I18nSelfCheckReportDto BuildReport(
        DateTimeOffset checkedAt,
        long durationMs,
        Dictionary<string, int> keyCounts,
        List<I18nSelfCheckItemDto> items)
    {
        var ordered = items
            .OrderBy(item => CodeOrderOf(item.Code))
            .ThenBy(item => LangOrder(item.Lang))
            .ThenBy(item => item.Lang, StringComparer.Ordinal)
            .Take(MaxItems)
            .ToList();

        var summary = new I18nSelfCheckSummaryDto(
            ordered.Count(item => item.Level == LevelError),
            ordered.Count(item => item.Level == LevelWarn),
            ordered.Count(item => item.Level == LevelInfo));

        return new I18nSelfCheckReportDto(
            checkedAt,
            durationMs,
            LanguagePackCatalog.BaseLang,
            LanguagePackCatalog.SupportedLangs,
            keyCounts,
            summary,
            ordered,
            LastRunAt: null,
            LastRunResult: null);
    }

    private static I18nSelfCheckItemDto MakeItem(
        string code,
        string level,
        string lang,
        string message,
        IEnumerable<string> keys)
    {
        var sorted = keys
            .Where(key => !string.IsNullOrEmpty(key))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToList();
        var total = sorted.Count;
        var truncated = total > MaxKeysPerItem;
        var shown = truncated ? sorted.Take(MaxKeysPerItem).ToArray() : sorted.ToArray();
        return new I18nSelfCheckItemDto(code, level, CategoryI18n, lang, message, shown, total, truncated);
    }

    private static (string[] Shown, int Total) TakeKeys(IReadOnlyCollection<string> keys)
    {
        var sorted = keys
            .Distinct(StringComparer.Ordinal)
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToList();
        var total = sorted.Count;
        var shown = total > MaxKeysPerItem ? sorted.Take(MaxKeysPerItem).ToArray() : sorted.ToArray();
        return (shown, total);
    }

    private static string FormatKeysForMessage(string[] shown, int total)
    {
        var joined = string.Join(", ", shown);
        return total > shown.Length ? joined + ", …" : joined;
    }

    private static string LangName(string lang)
        => LangDisplayNames.TryGetValue(lang, out var name) ? name : lang;

    private static bool PlaceholdersEqual(string baseValue, string targetValue)
    {
        var expected = LanguagePackCatalog.ExtractPlaceholderNames(baseValue);
        var actual = LanguagePackCatalog.ExtractPlaceholderNames(targetValue);
        return expected.SequenceEqual(actual, StringComparer.Ordinal);
    }

    private static int CodeOrderOf(string code)
    {
        var index = Array.IndexOf(CodeOrder, code);
        return index < 0 ? CodeOrder.Length : index;
    }

    private static int LangOrder(string lang)
    {
        for (var index = 0; index < LanguagePackCatalog.SupportedLangs.Count; index++)
        {
            if (string.Equals(LanguagePackCatalog.SupportedLangs[index], lang, StringComparison.Ordinal))
            {
                return index;
            }
        }

        return LanguagePackCatalog.SupportedLangs.Count;
    }

    private static void AddUnique(Dictionary<string, List<string>> map, string key, string value)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = [];
            map[key] = list;
        }

        if (!list.Contains(value, StringComparer.Ordinal))
        {
            list.Add(value);
        }
    }

    private static void AddConfigLang(Dictionary<string, List<string>> map, string? lang, string source)
    {
        if (string.IsNullOrWhiteSpace(lang))
        {
            return;
        }

        if (!LanguagePackCatalog.IsSupportedLang(lang))
        {
            AddUnique(map, lang.Trim(), source);
        }
    }
}
