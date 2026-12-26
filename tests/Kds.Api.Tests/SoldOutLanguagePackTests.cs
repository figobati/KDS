using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Kds.Api.Tests;

/// <summary>
/// 沽清/报损语言包自检（设计 <c>docs/Design/sold-out-void.md</c> §11）：
/// 三语 key 集全等、无重复、非空、≤200 字、占位符（<c>{s}</c> / <c>{n}</c> / <c>{dish}</c>）逐 key 一致，
/// §11 表 68 个新 key 三语逐字等于设计基准；既有复用键（<c>void.reason.*</c> 等）保留不动。
/// 直接读仓库内 <c>docs/Design/lang/{zh-CN,en-US,zh-TW}.json</c>（SSOT），不 mock 自证。
/// </summary>
public sealed class SoldOutLanguagePackTests
{
    private static readonly string[] Langs = ["zh-CN", "en-US", "zh-TW"];

    /// <summary>设计 §11 新增 68 key 的三语基准值（逐字等于设计表；值变更必须同步设计）。</summary>
    private static readonly (string Key, string ZhCn, string EnUs, string ZhTw)[] SoldOutKeys =
    [
        ("adm.soldOut.reason.unspecified", "未指定", "Unspecified", "未指定"),
        ("adm.soldOut.reason.outOfStock", "食材售罄", "Out of stock", "食材售罄"),
        ("adm.soldOut.reason.equipmentDown", "设备故障", "Equipment down", "設備故障"),
        ("adm.soldOut.reason.prepCapacity", "产能不足", "Capacity short", "產能不足"),
        ("adm.soldOut.reason.qualityHold", "质量不合格", "Quality hold", "品質不合格"),
        ("adm.soldOut.reason.manualStop", "临时停售", "Manual stop", "臨時停售"),
        ("adm.soldOut.reason.other", "其他", "Other", "其他"),
        ("adm.soldOut.status.requested", "申请中", "Requested", "申請中"),
        ("adm.soldOut.status.active", "生效中", "Active", "生效中"),
        ("adm.soldOut.status.rejected", "POS 已拒绝", "Rejected by POS", "POS 已拒絕"),
        ("adm.soldOut.status.ended", "已恢复", "Ended", "已恢復"),
        ("adm.soldOut.type.untilManual", "手动恢复", "Until manual", "手動恢復"),
        ("adm.soldOut.type.untilTime", "到点恢复", "Until time", "到點恢復"),
        ("adm.soldOut.type.limitedQty", "限量", "Limited quantity", "限量"),
        ("adm.soldOut.col.dish", "菜品", "Dish", "菜品"),
        ("adm.soldOut.col.type", "类型", "Type", "類型"),
        ("adm.soldOut.col.qty", "限量 / 已售", "Limit / Sold", "限量 / 已售"),
        ("adm.soldOut.col.period", "开始 / 预计恢复", "Start / Resume at", "開始 / 預計恢復"),
        ("adm.soldOut.col.reason", "原因", "Reason", "原因"),
        ("adm.soldOut.col.status", "状态", "Status", "狀態"),
        ("adm.soldOut.col.approvedBy", "审批", "Approved", "審批"),
        ("adm.soldOut.col.businessDate", "营业日", "Business date", "營業日"),
        ("adm.soldOut.filter.date", "营业日", "Business date", "營業日"),
        ("adm.soldOut.filter.all", "全部", "All", "全部"),
        ("adm.soldOut.approve", "批准", "Approve", "批准"),
        ("adm.soldOut.approved", "已批准", "Approved", "已批准"),
        ("adm.soldOut.releaseConfirm", "确认恢复售卖「{dish}」？", "Resume selling \"{dish}\"?", "確認恢復售賣「{dish}」？"),
        ("adm.soldOut.released", "已恢复售卖", "Resumed", "已恢復售賣"),
        ("adm.soldOut.limitQty", "限量份数", "Portions left", "限量份數"),
        ("adm.soldOut.endAt", "到点恢复时刻", "Resume at", "到點恢復時刻"),
        ("adm.soldOut.requestedBy", "发起人", "Requested by", "發起人"),
        ("adm.soldOut.submit", "发起沽清", "Mark sold out", "發起沽清"),
        ("adm.soldOut.alreadyActive", "该菜品已在沽清中", "Already sold out", "該菜品已在沽清中"),
        ("adm.soldOut.localOnlyHint", "POS 不支持沽清事件，本次仅在 KDS 本地生效", "POS does not support sold-out events — applied locally in KDS only", "POS 不支援沽清事件，本次僅在 KDS 本地生效"),
        ("adm.soldOut.releasePosHint", "恢复售卖仅在本机生效，POS 菜单请在 POS 侧同步恢复", "Resume applies to KDS only — restore the POS menu on the POS side", "恢復售賣僅在本機生效，POS 選單請在 POS 側同步恢復"),
        ("adm.soldOut.empty", "暂无沽清记录", "No records", "暫無沽清記錄"),
        ("adm.void.title", "报损", "Item void", "報損"),
        ("adm.void.qty", "报损份数", "Portions", "報損份數"),
        ("adm.void.reason", "报损原因", "Reason", "報損原因"),
        ("adm.void.remark", "备注", "Note", "備註"),
        ("adm.void.remarkRequired", "选择「其他」时必须填写备注", "A note is required for \"Other\"", "選擇「其他」時必須填寫備註"),
        ("adm.void.submit", "提交报损", "Submit", "提交報損"),
        ("adm.void.done", "已提交报损", "Void submitted", "已提交報損"),
        ("adm.void.exceeds", "报损份数超过可报损份数", "Exceeds voidable portions", "報損份數超過可報損份數"),
        ("adm.void.pendingReason", "待归因", "Reason missing", "待歸因"),
        ("adm.void.pendingHint", "POS 发起的报损未填原因，请补填", "POS-initiated voids without a reason — please fill in", "POS 發起的報損未填原因，請補填"),
        ("adm.void.setReason", "补填原因", "Set reason", "補填原因"),
        ("adm.void.reasonSaved", "原因已保存", "Reason saved", "原因已儲存"),
        ("adm.void.col.voidable", "可报损", "Voidable", "可報損"),
        ("adm.void.col.voidQty", "已报损", "Voided", "已報損"),
        ("adm.void.col.voidAt", "报损时间", "Voided at", "報損時間"),
        ("adm.void.col.voidBy", "报损人", "Voided by", "報損人"),
        ("adm.void.col.reason", "报损原因", "Reason", "報損原因"),
        ("scr.unableToCook.button", "做不了", "Can't do", "做不了"),
        ("scr.unableToCook.title", "做不了的原因", "Why can't you make it", "做不了的原因"),
        ("scr.unableToCook.reasonPlaceholder", "例如：鲈鱼已售完", "e.g. sea bass sold out", "例如：鱸魚已售完"),
        ("scr.unableToCook.reasonRequired", "请填写原因", "Reason required", "請填寫原因"),
        ("scr.unableToCook.submit", "提交给 POS", "Send to POS", "提交給 POS"),
        ("scr.unableToCook.done", "已通知 POS，等待服务员处理", "POS notified, waiting for staff", "已通知 POS，等待服務員處理"),
        ("scr.unableToCook.cooldown", "已提交，请 {s} 秒后再试", "Submitted, retry in {s}s", "已提交，請 {s} 秒後再試"),
        ("scr.unableToCook.failed", "提交失败，请重试", "Failed, please retry", "提交失敗，請重試"),
        ("scr.unableToCook.unsupported", "当前 POS 不支持「做不了」", "Not supported by POS", "目前 POS 不支援「做不了」"),
        ("scr.soldOut.pending", "沽清申请中", "Sold-out pending", "沽清申請中"),
        ("scr.soldOut.remain", "剩 {n} 份", "{n} left", "剩 {n} 份"),
        ("scr.soldOut.done", "已申请沽清", "Sold-out requested", "已申請沽清"),
        ("scr.soldOut.localDone", "已沽清（仅本机生效）", "Sold out (local only)", "已沽清（僅本機生效）"),
        ("scr.soldOut.failed", "沽清失败，请重试", "Sold-out failed, please retry", "沽清失敗，請重試"),
        ("scr.soldOut.posOnly", "本店仅 POS 可沽清", "POS only in this store", "本店僅 POS 可沽清"),
    ];

    /// <summary>设计 §11 注：已存在且复用的键（复用不重加，但不得被删）。</summary>
    private static readonly string[] ReusedKeys =
    [
        "void.reason.unspecified", "void.reason.wrongDish", "void.reason.customerReject", "void.reason.tooLate",
        "void.reason.dropped", "void.reason.qualityIssue", "void.reason.guestLeft", "void.reason.operatorError",
        "void.reason.other",
        "adm.soldOut.apply", "adm.soldOut.mode.kdsDirect", "adm.soldOut.mode.posConfirm", "adm.soldOut.mode.posOnly",
        "adm.soldOut.notCancelHint", "adm.soldOut.pending", "adm.soldOut.rejected", "adm.soldOut.restore", "adm.soldOut.title",
        "cfg.store.soldOutMode.hint", "cfg.store.soldOutMode.label",
        "status.badge.soldOut", "status.void", "scr.call.soldOutHint",
    ];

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
    public void Sold_out_void_keys_from_design_11_exist_and_match_all_three_languages()
    {
        Assert.Equal(68, SoldOutKeys.Length);
        var packs = LoadPacks();

        foreach (var (key, zhCn, enUs, zhTw) in SoldOutKeys)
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
    public void Reused_keys_are_kept_untouched()
    {
        var packs = LoadPacks();

        foreach (var key in ReusedKeys)
        {
            foreach (var lang in Langs)
            {
                Assert.True(packs[lang].Values.ContainsKey(key), $"{lang} 复用键被删：{key}");
            }
        }
    }

    private static Dictionary<string, Pack> LoadPacks()
    {
        var directory = ResolveLangDirectory();
        return Langs.ToDictionary(
            lang => lang,
            lang => Pack.Load(Path.Combine(directory, lang + ".json")),
            StringComparer.Ordinal);
    }

    private static string ResolveLangDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "docs", "Design", "lang");
            if (File.Exists(Path.Combine(candidate, "zh-CN.json")))
            {
                return candidate;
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
