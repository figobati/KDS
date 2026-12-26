using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Kds.Api.Tests;

/// <summary>
/// 报表语言包自检（设计 <c>docs/Design/reporting.md</c> §12）：
/// 三语 key 集全等、无重复、非空、≤200 字、占位符（<c>{n}</c> / <c>{count}</c> / <c>{qty}</c> / <c>{amount}</c> / <c>{from}</c> / <c>{to}</c>）逐 key 一致，
/// §12 表 104 个新 key 三语逐字等于设计基准；C8 两个改值键按设计定值；既有复用键保留不删；
/// <c>docs/ProtoType/admin.html</c> 的 <c>ADM_I18N_EXTRA</c> 对 §12 静态标签补齐 yue/en/de/ru/ar 五语且非空。
/// 直接读仓库内 <c>docs/Design/lang/{zh-CN,en-US,zh-TW}.json</c>（SSOT），不 mock 自证。
/// </summary>
public sealed class ReportLanguagePackTests
{
    private static readonly string[] Langs = ["zh-CN", "en-US", "zh-TW"];

    /// <summary>设计 §12 新增 104 key 的三语基准值（逐字等于设计表；值变更必须同步设计）。</summary>
    private static readonly (string Key, string ZhCn, string EnUs, string ZhTw)[] ReportKeys =
    [
        ("adm.report.title", "报表", "Reports", "報表"),
        ("adm.report.range.prev", "昨日", "Previous day", "昨日"),
        ("adm.report.range.today", "今天", "Today", "今天"),
        ("adm.report.range.5d", "最近5日", "Last 5 days", "最近5日"),
        ("adm.report.range.7d", "最近7日", "Last 7 days", "最近7日"),
        ("adm.report.range.30d", "最近30日", "Last 30 days", "最近30日"),
        ("adm.report.range.3m", "最近3月", "Last 3 months", "最近3月"),
        ("adm.report.range.custom", "选择日期", "Pick dates", "選擇日期"),
        ("adm.report.filter.meal", "餐别", "Meal", "餐別"),
        ("adm.report.meal.all", "全部", "All", "全部"),
        ("adm.report.meal.breakfast", "早餐", "Breakfast", "早餐"),
        ("adm.report.meal.lunch", "午餐", "Lunch", "午餐"),
        ("adm.report.meal.dinner", "晚餐", "Dinner", "晚餐"),
        ("adm.report.meal.lateNight", "夜宵", "Late night", "夜宵"),
        ("adm.report.meal.closed", "非营业时段", "Closed hours", "非營業時段"),
        ("adm.report.meal.unspecified", "未分类", "Unspecified", "未分類"),
        ("adm.report.dataUpdatedAt", "数据更新时间", "Data updated at", "資料更新時間"),
        ("adm.report.refresh", "刷新", "Refresh", "重新整理"),
        ("adm.report.loading", "加载中…", "Loading…", "載入中…"),
        ("adm.report.loadFailed", "报表加载失败", "Failed to load report", "報表載入失敗"),
        ("adm.report.retry", "重试", "Retry", "重試"),
        ("adm.report.rangeInvalid", "日期区间不合法", "Invalid date range", "日期區間不合法"),
        ("adm.report.rangeTooLarge", "日期跨度过大（最多 92 天）", "Date range too large (max 92 days)", "日期跨度過大（最多 92 天）"),
        ("adm.report.crossMonth", "自定义区间需在同一月份内", "Custom range must stay within one month", "自訂區間需在同一月份內"),
        ("adm.report.dateInFuture", "不能选择未来日期", "Future dates are not allowed", "不能選擇未來日期"),
        ("adm.report.keywordTooLong", "搜索关键字过长", "Search keyword too long", "搜尋關鍵字過長"),
        ("adm.report.sec.kpi", "核心指标", "Key metrics", "核心指標"),
        ("adm.report.sec.loss", "损耗总览", "Loss overview", "損耗總覽"),
        ("adm.report.sec.rank.cancel", "退单菜品 TOP10", "Most cancelled dishes (Top 10)", "退單菜品 TOP10"),
        ("adm.report.sec.rank.remind", "催单菜品 TOP10", "Most reminded dishes (Top 10)", "催單菜品 TOP10"),
        ("adm.report.sec.rank.timeout", "易超时菜品 TOP10", "Most timed-out dishes (Top 10)", "易逾時菜品 TOP10"),
        ("adm.report.sec.rank.hot", "热销菜品 TOP10", "Best sellers (Top 10)", "熱銷菜品 TOP10"),
        ("adm.report.sec.hour", "时段分布", "Hourly distribution", "時段分佈"),
        ("adm.report.sec.meal", "餐段对比", "Meal-period comparison", "餐段對比"),
        ("adm.report.kpi.outputQty", "出品数", "Produced", "出品數"),
        ("adm.report.kpi.cancelledQty", "退单数", "Cancelled", "退單數"),
        ("adm.report.kpi.remindQty", "催单数", "Reminded", "催單數"),
        ("adm.report.kpi.timeoutQty", "超时数", "Timed out", "逾時數"),
        ("adm.report.kpi.cancelledAmount", "退菜金额", "Cancelled amount", "退菜金額"),
        ("adm.report.kpi.voidQty", "报损数", "Voided", "報損數"),
        ("adm.report.kpi.avgProduced", "平均出品", "Avg. produced", "平均出品"),
        ("adm.report.kpi.p50", "P50 出品", "P50 produced", "P50 出品"),
        ("adm.report.kpi.p90", "P90 出品", "P90 produced", "P90 出品"),
        ("adm.report.kpi.orders", "订单", "Orders", "訂單"),
        ("adm.report.kpi.details", "明细", "Lines", "明細"),
        ("adm.report.kpi.skipDoneRate", "越级完成率", "Skip-complete rate", "越級完成率"),
        ("adm.report.kpi.avgNote", "平均出品 = 总出品时长（起菜→制作完成）", "Avg. produced = fire → production complete", "平均出品 = 總出品時長（起菜→製作完成）"),
        ("adm.report.kpi.remindTimes", "{n} 次", "{n} times", "{n} 次"),
        ("adm.report.kpi.minutes", "{n} 分", "{n} min", "{n} 分"),
        ("adm.report.loss.cancel", "退菜", "Cancelled", "退菜"),
        ("adm.report.loss.void", "报损", "Voided", "報損"),
        ("adm.report.loss.total", "合计", "Total", "合計"),
        ("adm.report.loss.qtyUnit", "{n} 份", "{n} portions", "{n} 份"),
        ("adm.report.rank.share", "占比", "Share", "佔比"),
        ("adm.report.rank.qtyUnit", "{n} 份", "{n} portions", "{n} 份"),
        ("adm.report.compare.day", "较7日均值", "vs 7-day average", "較7日均值"),
        ("adm.report.compare.period", "较上周期", "vs previous period", "較上週期"),
        ("adm.report.compare.insufficient", "数据不足，暂无对比", "Not enough data to compare yet", "資料不足，暫無對比"),
        ("adm.report.empty", "暂无数据", "No data", "暫無資料"),
        ("adm.report.amountFromPos", "金额数据来自 POS，以 POS 账单为准", "Amounts come from POS; the POS bill prevails", "金額資料來自 POS，以 POS 帳單為準"),
        ("adm.report.amountMissing", "部分行无金额数据", "Some rows have no amount", "部分列無金額資料"),
        ("adm.report.archivePending", "更早的数据需归档卷支持，当前版本暂不可查", "Earlier data requires archive volumes (not available in this version)", "更早的資料需歸檔卷支援，目前版本暫不可查"),
        ("adm.report.archiveVolumeMissing", "该月归档数据缺失", "Archive volume for this month is missing", "該月歸檔資料缺失"),
        ("adm.report.archiveVolumeCorrupted", "该月归档数据损坏", "Archive volume for this month is corrupted", "該月歸檔資料損壞"),
        ("adm.report.tab.cancel", "退菜", "Cancelled", "退菜"),
        ("adm.report.tab.remind", "催单", "Reminded", "催單"),
        ("adm.report.tab.timeout", "超时", "Timed out", "逾時"),
        ("adm.report.tab.void", "报损", "Voided", "報損"),
        ("adm.report.tab.all", "通用", "All lines", "通用"),
        ("adm.report.detail.col.seq", "序号", "#", "序號"),
        ("adm.report.detail.col.date", "日期", "Date", "日期"),
        ("adm.report.detail.col.orderNo", "单号", "Order no.", "單號"),
        ("adm.report.detail.col.table", "台号", "Table", "枱號"),
        ("adm.report.detail.col.waiter", "服务员", "Waiter", "服務員"),
        ("adm.report.detail.col.dish", "菜品", "Dish", "菜品"),
        ("adm.report.detail.col.qty", "数量", "Qty", "數量"),
        ("adm.report.detail.col.unitPrice", "单价", "Unit price", "單價"),
        ("adm.report.detail.col.amount", "小计", "Amount", "小計"),
        ("adm.report.detail.col.orderTime", "下单时间", "Ordered at", "下單時間"),
        ("adm.report.detail.col.cancelTime", "退菜时间", "Cancelled at", "退菜時間"),
        ("adm.report.detail.col.cancelBy", "退菜人", "Cancelled by", "退菜人"),
        ("adm.report.detail.col.cancelReason", "退菜原因", "Cancel reason", "退菜原因"),
        ("adm.report.detail.col.waitSeconds", "等待时长(秒)", "Waited (s)", "等待時長(秒)"),
        ("adm.report.detail.col.remindTime", "催单时间", "Reminded at", "催單時間"),
        ("adm.report.detail.col.remindBy", "催单人", "Reminded by", "催單人"),
        ("adm.report.detail.col.remindCount", "催单次数", "Remind count", "催單次數"),
        ("adm.report.detail.col.producedAt", "制作完成时间", "Produced at", "製作完成時間"),
        ("adm.report.detail.col.producedSeconds", "出品耗时(秒)", "Produced in (s)", "出品耗時(秒)"),
        ("adm.report.detail.col.timeoutThreshold", "超时阈值(秒)", "Timeout limit (s)", "逾時閾值(秒)"),
        ("adm.report.detail.col.timeoutSeconds", "超时秒数", "Overdue (s)", "逾時秒數"),
        ("adm.report.detail.col.voidQty", "报损份数", "Voided qty", "報損份數"),
        ("adm.report.detail.col.voidTime", "报损时间", "Voided at", "報損時間"),
        ("adm.report.detail.col.voidBy", "报损人", "Voided by", "報損人"),
        ("adm.report.detail.col.voidReason", "报损原因", "Void reason", "報損原因"),
        ("adm.report.detail.col.voidRemark", "备注", "Note", "備註"),
        ("adm.report.detail.col.stage", "工序", "Stage", "工序"),
        ("adm.report.detail.total", "合计", "Total", "合計"),
        ("adm.report.detail.totalLine", "合计：{count} 条 / {qty} 份 / {amount}", "Total: {count} lines / {qty} portions / {amount}", "合計：{count} 條 / {qty} 份 / {amount}"),
        ("adm.report.detail.pageSize", "每页", "Per page", "每頁"),
        ("adm.report.detail.operatorPos", "POS 推送", "POS push", "POS 推送"),
        ("adm.report.detail.keywordPlaceholder", "菜品 / 台号 / 服务员", "Dish / table / waiter", "菜品 / 枱號 / 服務員"),
        ("adm.report.detail.export", "导出", "Export", "匯出"),
        ("adm.report.detail.noRows", "暂无明细", "No detail rows", "暫無明細"),
        ("adm.report.detail.fromTo", "{from} ~ {to}", "{from} ~ {to}", "{from} ~ {to}"),
    ];

    /// <summary>设计 §12 注：已存在且复用的键（复用不重加，但不得被删）。</summary>
    private static readonly string[] ReusedKeys =
    [
        "adm.report.exportCsv", "adm.report.daily", "adm.report.range", "adm.report.detail", "adm.report.noCompare",
        "adm.report.col.orderCount", "adm.report.col.timeoutRate", "adm.report.col.cancelRate", "adm.report.col.timeoutCount",
        "adm.report.col.voidQty", "adm.report.col.cancelQty", "adm.nav.report",
        "void.reason.unspecified", "void.reason.wrongDish", "void.reason.customerReject", "void.reason.tooLate",
        "void.reason.dropped", "void.reason.qualityIssue", "void.reason.guestLeft", "void.reason.operatorError",
        "void.reason.other",
        "adm.void.pendingReason",
        "adm.void.col.voidAt", "adm.void.col.voidBy", "adm.void.col.voidQty", "adm.void.col.reason",
    ];

    /// <summary>设计 §12 注：本版保留不用不删的既有键（<c>adm.report.dim.*</c> 5 键 + 4 个旧列名键）。</summary>
    private static readonly string[] ReservedKeys =
    [
        "adm.report.dim.category", "adm.report.dim.dish", "adm.report.dim.hour", "adm.report.dim.operator", "adm.report.dim.station",
        "adm.report.col.avgWait", "adm.report.col.itemQty", "adm.report.col.p90Wait", "adm.report.col.voidAmount",
    ];

    private static readonly Dictionary<string, (string ZhCn, string EnUs, string ZhTw)> ChangedKeys = new(StringComparer.Ordinal)
    {
        ["adm.report.col.businessDate"] = ("日期", "Date", "日期"),
        ["adm.report.newStoreHint"] = ("数据不足，暂无对比", "Not enough data to compare yet", "資料不足，暫無對比"),
    };

    private static readonly Regex Placeholder = new(@"\{[^{}]*\}", RegexOptions.Compiled);

    [Fact]
    public void Three_packs_parse_without_duplicate_keys_and_share_the_same_key_set()
    {
        var packs = LoadPacks();

        foreach (var lang in Langs)
        {
            var duplicates = packs[lang].DuplicateKeys;
            Assert.True(duplicates.Count == 0, $"{lang}.json 有重复 key：{string.Join("、", duplicates)}");
        }

        var baseKeys = packs["zh-CN"].Values.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
        Assert.NotEmpty(baseKeys);

        foreach (var lang in Langs.Skip(1))
        {
            var keys = packs[lang].Values.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
            var missing = baseKeys.Except(keys).ToArray();
            var extra = keys.Except(baseKeys).ToArray();
            Assert.True(missing.Length == 0 && extra.Length == 0,
                $"{lang} 与 zh-CN key 集不一致：缺 [{string.Join(", ", missing)}] 多 [{string.Join(", ", extra)}]");
        }
    }

    [Fact]
    public void Placeholders_values_and_lengths_pass_strict_self_check()
    {
        var packs = LoadPacks();
        var problems = new List<string>();

        foreach (var (key, zhCn) in packs["zh-CN"].Values)
        {
            foreach (var lang in Langs)
            {
                var value = packs[lang].Values[key];
                if (string.IsNullOrWhiteSpace(value))
                {
                    problems.Add($"{lang}/{key} 空值");
                }
                else if (value.Length > 200)
                {
                    problems.Add($"{lang}/{key} 超过 200 字符（{value.Length}）");
                }
            }

            var expected = Placeholder.Matches(zhCn).Select(m => m.Value).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToArray();
            foreach (var lang in Langs.Skip(1))
            {
                var actual = Placeholder.Matches(packs[lang].Values[key]).Select(m => m.Value).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToArray();
                if (!expected.SequenceEqual(actual, StringComparer.Ordinal))
                {
                    problems.Add($"{key} 占位符不一致：zh-CN [{string.Join(",", expected)}] vs {lang} [{string.Join(",", actual)}]");
                }
            }
        }

        Assert.True(problems.Count == 0, "语言包严格自检未通过：\n" + string.Join("\n", problems));
    }

    [Fact]
    public void Report_keys_from_design_12_exist_and_match_all_three_languages()
    {
        Assert.Equal(104, ReportKeys.Length);
        var distinctKeys = ReportKeys.Select(r => r.Key).Distinct(StringComparer.Ordinal).Count();
        Assert.Equal(104, distinctKeys);
        var packs = LoadPacks();

        foreach (var (key, zhCn, enUs, zhTw) in ReportKeys)
        {
            foreach (var lang in Langs)
            {
                Assert.True(packs[lang].Values.ContainsKey(key), $"{lang} 缺 key：{key}");
            }

            Assert.Equal(zhCn, packs["zh-CN"].Values[key]);
            Assert.Equal(enUs, packs["en-US"].Values[key]);
            Assert.Equal(zhTw, packs["zh-TW"].Values[key]);
        }
    }

    [Fact]
    public void Changed_keys_follow_design_C8_values()
    {
        var packs = LoadPacks();

        foreach (var (key, expected) in ChangedKeys)
        {
            Assert.Equal(expected.ZhCn, packs["zh-CN"].Values[key]);
            Assert.Equal(expected.EnUs, packs["en-US"].Values[key]);
            Assert.Equal(expected.ZhTw, packs["zh-TW"].Values[key]);
        }

        // C8：日期列头不再叫「营业日 / Business date / 營業日」
        Assert.Equal("日期", packs["zh-CN"].Values["adm.report.col.businessDate"]);
        Assert.DoesNotContain("营业日", packs["zh-CN"].Values["adm.report.col.businessDate"], StringComparison.Ordinal);
        Assert.Equal("Date", packs["en-US"].Values["adm.report.col.businessDate"]);
        Assert.Equal("日期", packs["zh-TW"].Values["adm.report.col.businessDate"]);
    }

    [Fact]
    public void Reused_and_reserved_keys_are_kept()
    {
        var packs = LoadPacks();

        foreach (var key in ReusedKeys.Concat(ReservedKeys))
        {
            foreach (var lang in Langs)
            {
                Assert.True(packs[lang].Values.ContainsKey(key), $"{lang} 既有键被删：{key}");
            }
        }
    }

    [Fact]
    public void Admin_i18n_extra_covers_static_report_labels_in_five_languages()
    {
        var extra = LoadAdminI18nExtra();
        var missing = new List<string>();
        var expected = 0;

        foreach (var (key, zhCn, _, _) in ReportKeys)
        {
            if (zhCn.Contains('{'))
            {
                continue; // 带占位符的模板字符串不是静态标签，不进 ADM_I18N_EXTRA
            }

            expected++;
            if (!extra.TryGetValue(zhCn, out var langs) || langs.Count == 0)
            {
                missing.Add($"{key}（{zhCn}）");
                continue;
            }

            foreach (var field in new[] { "yue", "en", "de", "ru", "ar" })
            {
                if (!langs.TryGetValue(field, out var text) || string.IsNullOrWhiteSpace(text))
                {
                    missing.Add($"{key}（{zhCn}）缺 {field}");
                }
            }
        }

        Assert.True(expected > 0);
        Assert.True(missing.Count == 0, "admin.html ADM_I18N_EXTRA 报表标签缺失：\n" + string.Join("\n", missing));
    }

    private static Dictionary<string, Pack> LoadPacks()
    {
        var directory = Path.Combine(ResolveRepoRoot(), "docs", "Design", "lang");
        return Langs.ToDictionary(
            lang => lang,
            lang => Pack.Load(Path.Combine(directory, lang + ".json")),
            StringComparer.Ordinal);
    }

    /// <summary>解析 <c>docs/ProtoType/admin.html</c> 里 <c>ADM_I18N_EXTRA</c> 的「中文标签 → 五语」词条（跳过计算键与注释行）。</summary>
    private static Dictionary<string, Dictionary<string, string>> LoadAdminI18nExtra()
    {
        var html = File.ReadAllText(Path.Combine(ResolveRepoRoot(), "docs", "ProtoType", "admin.html"));
        var begin = html.IndexOf("const ADM_I18N_EXTRA={", StringComparison.Ordinal);
        var end = html.IndexOf("Object.assign(KDS_I18N,ADM_I18N_EXTRA)", begin, StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin, "admin.html 找不到 ADM_I18N_EXTRA 词典块");
        var block = html[begin..end];

        var entry = new Regex(@"^\s{2}(?:'((?:[^'\\]|\\.)*)'|""((?:[^""\\]|\\.)*)"")\s*:\s*\{(?<body>[^{}]*)\}\s*,?\s*$", RegexOptions.Multiline);
        var field = new Regex(@"(yue|en|de|ru|ar)\s*:\s*(?:'((?:[^'\\]|\\.)*)'|""((?:[^""\\]|\\.)*)"")");

        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (Match m in entry.Matches(block))
        {
            var key = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            key = key.Replace("\\'", "'", StringComparison.Ordinal).Replace("\\\"", "\"", StringComparison.Ordinal);
            var langs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Match f in field.Matches(m.Groups["body"].Value))
            {
                var value = f.Groups[2].Success ? f.Groups[2].Value : f.Groups[3].Value;
                langs[f.Groups[1].Value] = value
                    .Replace("\\'", "'", StringComparison.Ordinal)
                    .Replace("\\\"", "\"", StringComparison.Ordinal);
            }

            result[key] = langs;
        }

        Assert.True(result.Count >= 200, $"ADM_I18N_EXTRA 解析异常，仅得到 {result.Count} 条");
        return result;
    }

    private static string ResolveRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "docs", "Design", "lang", "zh-CN.json")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException("找不到 docs/Design/lang/zh-CN.json（测试需在仓库内运行）");
    }

    private sealed class Pack
    {
        private Pack(Dictionary<string, string> values, List<string> duplicateKeys)
        {
            Values = values;
            DuplicateKeys = duplicateKeys;
        }

        public Dictionary<string, string> Values { get; }

        public List<string> DuplicateKeys { get; }

        public static Pack Load(string path)
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            var duplicates = new List<string>();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                var value = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString()! : property.Value.GetRawText();
                if (!values.TryAdd(property.Name, value))
                {
                    duplicates.Add(property.Name);
                }
            }

            return new Pack(values, duplicates);
        }
    }
}
