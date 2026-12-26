using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Kds.Api.Tests;

/// <summary>
/// 语言包自检（发布门禁 G1｜PRD 09 §11.7.2 + 设计 <c>docs/Design/voice-call.md</c> §6.13）：
/// 严格模式 —— 三语 key 集全等、占位符逐 key 对齐、无重复 key、无空值、无超长文案，本卡新增 key 齐全。
/// 直接读仓库内 <c>docs/Design/lang/{zh-CN,en-US,zh-TW}.json</c>（SSOT），不 mock 自证。
/// </summary>
public sealed class VoiceLanguagePackTests
{
    private static readonly string[] Langs = ["zh-CN", "en-US", "zh-TW"];

    /// <summary>设计 §6.13 新增 key 的 zh-CN 基准值（逐条等于设计表；值变更必须同步设计）。</summary>
    private static readonly (string Key, string ZhCn)[] VoiceCallKeys =
    [
        ("tts.list.more", "等 {n} 道"),

        ("adm.tts.scene.Call", "叫号"),
        ("adm.tts.scene.AllDone", "整桌齐"),
        ("adm.tts.scene.Timeout", "超时"),
        ("adm.tts.scene.Remind", "催菜"),
        ("adm.tts.scene.SoldOut", "沽清"),

        ("adm.tts.var.tableNos", "联台桌号"),
        ("adm.tts.var.tableName", "桌台名"),
        ("adm.tts.var.dishNames", "菜名列表"),
        ("adm.tts.var.dishName", "单个菜名"),
        ("adm.tts.var.dishCount", "菜品数"),
        ("adm.tts.var.guestCount", "就餐人数"),
        ("adm.tts.var.storeName", "门店名"),

        ("adm.tts.preview.rendered", "实时预览"),
        ("adm.tts.charCount", "字数 {n}"),
        ("adm.tts.estimate", "预计播报 {s} 秒"),
        ("adm.tts.source.custom", "已自定义"),
        ("adm.tts.source.builtin", "未配置（走默认）"),
        ("adm.tts.source.disabled", "已恢复默认"),

        ("adm.tts.reset", "恢复内置默认"),
        ("adm.tts.rollback", "回滚到上一版"),
        ("adm.tts.save", "保存"),
        ("adm.tts.cancel", "取消"),
        ("adm.tts.history", "修改历史"),

        ("adm.tts.emptyConfirm", "该场景将不播报，确定？"),
        ("adm.tts.resetConfirm", "恢复内置默认将丢弃当前自定义内容，确定继续？"),
        ("adm.tts.rollbackConfirm", "回滚到上一版 v{n}？"),
        ("adm.tts.warn.long", "超过 60 字，预计播报 {s} 秒"),

        ("adm.tts.err.unknownVariable", "变量 {token} 不在可用变量中"),
        ("adm.tts.err.notAllowedInScene", "变量 {token} 不能用于「{scene}」场景"),
        ("adm.tts.err.braceUnbalanced", "花括号不配对"),
        ("adm.tts.err.tooLong", "模板正文超过 500 字上限"),
        ("adm.tts.err.controlChar", "含有不可见的控制字符"),
        ("adm.tts.err.versionConflict", "已被他人修改"),
        ("adm.tts.err.versionConflictReload", "已被他人修改，已重新加载"),
        ("adm.tts.err.saveFailed", "保存失败：{reason}"),
        ("adm.tts.err.noPrevious", "没有可回滚的上一版"),
        ("adm.tts.err.templateInvalid", "模板校验未通过，无法试播"),

        ("adm.tts.speak", "试播"),
        ("adm.tts.speaking", "试播中…"),
        ("adm.tts.speakFailed", "试播失败：{reason}"),

        ("scr.call.done", "已叫号 {tableNo}"),
        ("scr.call.cooldown", "叫号太频繁，请 {s} 秒后再试"),
        ("scr.call.failed", "叫号失败，请重试"),
    ];

    /// <summary>8 个变量的 <c>adm.tts.varDesc.{token}</c> 说明区（折叠区 8 行数据源）。</summary>
    private static readonly string[] VarDescTokens =
    [
        "tableNo", "tableNos", "tableName", "dishNames", "dishName", "dishCount", "guestCount", "storeName",
    ];

    /// <summary>旧键保留不动（PRD 09 §6.13 注：既有 tts.* / adm.tts.title/template/preview/var.* 仍在）。</summary>
    private static readonly string[] PreservedLegacyKeys =
    [
        "adm.tts.title", "adm.tts.template", "adm.tts.preview",
        "adm.tts.var.table", "adm.tts.var.dish", "adm.tts.var.qty",
        "tts.call", "tts.remind", "tts.soldOut", "tts.timeout", "scr.call.calling", "scr.call.soldOutHint",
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
    public void Voice_call_keys_from_design_6_13_exist_in_all_three_languages()
    {
        var packs = LoadPacks();

        foreach (var (key, zhCn) in VoiceCallKeys)
        {
            foreach (var lang in Langs)
            {
                Assert.True(packs[lang].Values.ContainsKey(key), $"{lang} 缺 key：{key}");
            }

            Assert.Equal(zhCn, packs["zh-CN"].Values[key]);
        }

        foreach (var token in VarDescTokens)
        {
            var key = "adm.tts.varDesc." + token;
            foreach (var lang in Langs)
            {
                Assert.True(packs[lang].Values.ContainsKey(key), $"{lang} 缺 key：{key}");
            }
        }
    }

    [Fact]
    public void Legacy_keys_are_kept_untouched()
    {
        var packs = LoadPacks();

        foreach (var key in PreservedLegacyKeys)
        {
            foreach (var lang in Langs)
            {
                Assert.True(packs[lang].Values.ContainsKey(key), $"{lang} 旧键被删：{key}");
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
