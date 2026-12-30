namespace Kds.Infrastructure.Tests;

using System.Text.Encodings.Web;
using System.Text.Json;
using Kds.Infrastructure.I18n;
using Xunit;

/// <summary>
/// 语言包目录单例 <see cref="LanguagePackCatalog"/> 验收（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §7.2 / §14 卡6）：
/// 探测顺序（exe/lang → 向上 8 层 docs/Design/lang）、三份包共享加载与缓存、<c>Reload()</c> 重载、
/// 解析失败分类（重复键 / 非字符串值 / 空 key / 顶层非对象 / 坏 JSON / 文件缺失 / 目录不存在）均不抛异常；
/// <c>GetString</c> 命中占位符不匹配时强制回退 <c>zh-CN</c>（B74）。
/// </summary>
public sealed class LanguagePackCatalogTests
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // ── 真实语言包：三份共享单例加载 ────────────────────────────────────────────

    [Fact]
    public void Real_packs_load_all_three_languages_with_1307_keys()
    {
        var catalog = new LanguagePackCatalog(RealLangDir());

        Assert.True(catalog.DirectoryFound);
        Assert.NotNull(catalog.PackDirectory);
        Assert.Equal(["zh-CN", "zh-TW", "en-US"], LanguagePackCatalog.SupportedLangs);

        foreach (var lang in LanguagePackCatalog.SupportedLangs)
        {
            var state = catalog.Packs[lang];
            Assert.True(state.IsLoaded, $"{lang} 应加载成功：{state.FailureReason}");
            Assert.Null(state.FailureReason);
            Assert.Equal(1307, state.KeyCount);
            Assert.Equal(1307, catalog.GetPack(lang).Count);
        }

        Assert.Equal("Add account", catalog.GetString("en-US", "adm.account.add"));
        Assert.Equal("新增帳號", catalog.GetString("zh-TW", "adm.account.add"));
        Assert.Equal("新增账号", catalog.GetString("zh-CN", "adm.account.add"));

        // 语言码大小写不敏感（沿用既有 CsvLanguagePack 口径）
        Assert.Equal("Add account", catalog.GetString("en-us", "adm.account.add"));

        var all = catalog.LoadAll();
        Assert.Equal(3, all.Count);
        Assert.All(all.Values, pack => Assert.Equal(1307, pack.Count));
    }

    [Fact]
    public void Probe_resolves_docs_design_lang_when_no_override_configured()
    {
        var catalog = new LanguagePackCatalog();

        Assert.True(catalog.DirectoryFound);
        Assert.Equal(1307, catalog.GetPack("zh-CN").Count);
        Assert.Equal(1307, catalog.GetPack("zh-TW").Count);
        Assert.Equal(1307, catalog.GetPack("en-US").Count);
    }

    // ── 目录不存在 / 文件缺失：不抛 ────────────────────────────────────────────

    [Fact]
    public void Missing_directory_returns_empty_catalog_without_throwing()
    {
        var missing = Path.Combine(Path.GetTempPath(), "kds-lang-missing-" + Guid.NewGuid().ToString("N"));
        var catalog = new LanguagePackCatalog(missing);

        Assert.False(catalog.DirectoryFound);
        Assert.Null(catalog.PackDirectory);
        foreach (var lang in LanguagePackCatalog.SupportedLangs)
        {
            var state = catalog.Packs[lang];
            Assert.False(state.IsLoaded);
            Assert.Equal(LanguagePackCatalog.ReasonPackDirectoryNotFound, state.FailureReason);
            Assert.Empty(catalog.GetPack(lang));
        }

        Assert.Equal("no.such.key", catalog.GetString("en-US", "no.such.key"));
        Assert.Equal("fallback", catalog.GetString("en-US", "no.such.key", "fallback"));
        Assert.Equal(3, catalog.LoadAll().Count);
    }

    [Fact]
    public void Missing_file_marks_only_that_language_as_failed()
    {
        var dir = CopyRealPacks();
        try
        {
            File.Delete(Path.Combine(dir, "en-US.json"));
            var catalog = new LanguagePackCatalog(dir);

            Assert.True(catalog.Packs["zh-CN"].IsLoaded);
            Assert.True(catalog.Packs["zh-TW"].IsLoaded);
            Assert.False(catalog.Packs["en-US"].IsLoaded);
            Assert.Equal(LanguagePackCatalog.ReasonFileNotFound, catalog.Packs["en-US"].FailureReason);
            Assert.Equal(1307, catalog.Packs["zh-CN"].KeyCount);
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    // ── GetString 回退链 ───────────────────────────────────────────────────────

    [Fact]
    public void GetString_unknown_key_uses_fallback_then_key_itself()
    {
        var catalog = new LanguagePackCatalog(RealLangDir());

        Assert.Equal("no.such.key", catalog.GetString("en-US", "no.such.key"));
        Assert.Equal("X", catalog.GetString("en-US", "no.such.key", "X"));
        Assert.Equal("X", catalog.GetString("fr-FR", "adm.account.add", "X"));
        Assert.Equal("adm.account.add", catalog.GetString("fr-FR", "adm.account.add"));
    }

    [Fact]
    public void GetString_falls_back_to_base_when_placeholder_mismatch()
    {
        var dir = CopyRealPacks();
        try
        {
            UpdatePack(dir, "en-US", pack => pack["adm.archive.exportOk"] = "Exported rows");
            var catalog = new LanguagePackCatalog(dir);

            Assert.Equal("已导出 {n} 行", catalog.GetString("en-US", "adm.archive.exportOk"));
            Assert.Equal("Exported rows", catalog.Packs["en-US"].Values["adm.archive.exportOk"]);
            Assert.True(catalog.Snapshot.IsPlaceholderMismatch("en-US", "adm.archive.exportOk"));
            Assert.False(catalog.Snapshot.IsPlaceholderMismatch("en-US", "adm.account.add"));
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    [Fact]
    public void ExtractPlaceholderNames_ignores_order_and_format_suffix()
    {
        Assert.Equal(
            ["amount", "count", "qty"],
            LanguagePackCatalog.ExtractPlaceholderNames("合计：{count} 条 / {qty} 份 / {amount}"));
        Assert.Equal(
            ["0", "1"],
            LanguagePackCatalog.ExtractPlaceholderNames("{1:N2} 与 {0}"));
        Assert.Empty(LanguagePackCatalog.ExtractPlaceholderNames("没有占位符"));
    }

    // ── 重载 ─────────────────────────────────────────────────────────────────

    [Fact]
    public void Reload_picks_up_file_changes()
    {
        var dir = CopyRealPacks();
        try
        {
            var catalog = new LanguagePackCatalog(dir);
            Assert.Equal("Add account", catalog.GetString("en-US", "adm.account.add"));

            UpdatePack(dir, "en-US", pack => pack["adm.account.add"] = "Add account 2");
            Assert.Equal("Add account", catalog.GetString("en-US", "adm.account.add"));

            catalog.Reload();
            Assert.Equal("Add account 2", catalog.GetString("en-US", "adm.account.add"));
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    // ── 解析失败分类（不抛）──────────────────────────────────────────────────

    [Fact]
    public void Duplicate_key_reports_parse_failure()
    {
        var dir = CopyRealPacks();
        try
        {
            var path = Path.Combine(dir, "en-US.json");
            var text = File.ReadAllText(path);
            var index = text.IndexOf('{');
            File.WriteAllText(path, text.Insert(index + 1, "\"adm.account.add\": \"dup\","));

            var catalog = new LanguagePackCatalog(dir);
            Assert.False(catalog.Packs["en-US"].IsLoaded);
            Assert.Equal("DuplicateKey:adm.account.add", catalog.Packs["en-US"].FailureReason);
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    [Fact]
    public void Non_string_value_reports_parse_failure()
    {
        var dir = CopyRealPacks();
        try
        {
            File.WriteAllText(Path.Combine(dir, "en-US.json"), "{\"adm.account.add\": 123}");
            var catalog = new LanguagePackCatalog(dir);
            Assert.Equal("NonStringValue:adm.account.add", catalog.Packs["en-US"].FailureReason);
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    [Fact]
    public void Empty_key_reports_parse_failure()
    {
        var dir = CopyRealPacks();
        try
        {
            File.WriteAllText(Path.Combine(dir, "en-US.json"), "{\"\": \"x\"}");
            var catalog = new LanguagePackCatalog(dir);
            Assert.Equal("EmptyKey", catalog.Packs["en-US"].FailureReason);
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    [Fact]
    public void Non_object_json_reports_parse_failure()
    {
        var dir = CopyRealPacks();
        try
        {
            File.WriteAllText(Path.Combine(dir, "en-US.json"), "[\"a\", \"b\"]");
            var catalog = new LanguagePackCatalog(dir);
            Assert.Equal("NotObject", catalog.Packs["en-US"].FailureReason);
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    [Fact]
    public void Invalid_json_reports_parse_failure()
    {
        var dir = CopyRealPacks();
        try
        {
            File.WriteAllText(Path.Combine(dir, "en-US.json"), "{\"adm.account.add\": ");
            var catalog = new LanguagePackCatalog(dir);
            Assert.Equal("JsonParseFailed", catalog.Packs["en-US"].FailureReason);
            Assert.True(catalog.Packs["zh-CN"].IsLoaded);
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    private static string RealLangDir() => Path.Combine(ResolveRepoRoot(), "docs", "Design", "lang");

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

    private static string CopyRealPacks()
    {
        var source = RealLangDir();
        var target = Path.Combine(Path.GetTempPath(), "kds-lang-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(target);
        foreach (var lang in LanguagePackCatalog.SupportedLangs)
        {
            File.Copy(Path.Combine(source, lang + ".json"), Path.Combine(target, lang + ".json"));
        }

        return target;
    }

    private static void UpdatePack(string directory, string lang, Action<Dictionary<string, string>> mutate)
    {
        var path = Path.Combine(directory, lang + ".json");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var document = JsonDocument.Parse(File.ReadAllText(path)))
        {
            foreach (var property in document.RootElement.EnumerateObject())
            {
                values[property.Name] = property.Value.GetString()!;
            }
        }

        mutate(values);
        File.WriteAllText(path, JsonSerializer.Serialize(values, WriteOptions));
    }

    private static void DeleteDirectory(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
