namespace Kds.Api.Tests;

using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using Kds.Api.Contracts;
using Kds.Api.I18n;
using Kds.Core;
using Kds.Infrastructure.I18n;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 语言包自检 9 项验收（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §7.1–§7.4 / §13 E 组 B60–B75 / §14 卡6）：
/// 真实包 0 Error 0 Warn（B60）；删 key / 加 key / 缺基准 key / 空译文 / 占位符错位 / 坏 JSON / 重复键 / 非字符串值 / 基准包坏 /
/// 语言码不在白名单 / 覆盖无效 / 覆盖坏 JSON / 值过长 / 截断 20 + TotalCount / 启动写 OperationLog / 运行期强回退 / 目录不存在。
/// 纯校验走 <see cref="I18nSelfCheckService.Evaluate(LanguagePackCatalog, DateTimeOffset?, I18nSelfCheckDbSnapshot?)"/>（不依赖宿主）；
/// 端点、DB 引用（ScreenLangPack / TerminalConfig / StoreConfig）与启动钩子走真宿主。
/// </summary>
public sealed class I18nSelfCheckTests
{
    private static readonly TimeSpan Offset = TimeSpan.FromHours(8);

    /// <summary>固定当前时刻：<c>2026-12-29 10:15 +08</c>。</summary>
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 10, 15, 0, Offset);

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private const string SelfCheckPath = "/api/Admin/I18n/SelfCheck";

    // ── B60 真实三份包：0 Error 0 Warn，Items 空 ──────────────────────────────

    [Fact]
    public void B60_Evaluate_real_packs_has_zero_errors_warnings_and_1303_keys()
    {
        var catalog = new LanguagePackCatalog(RealLangDir());
        var report = I18nSelfCheckService.Evaluate(catalog, Now);

        Assert.Equal(Now, report.CheckedAt);
        Assert.Equal("zh-CN", report.BaseLang);
        Assert.Equal(["zh-CN", "zh-TW", "en-US"], report.Langs);
        Assert.Equal(1303, report.KeyCounts["zh-CN"]);
        Assert.Equal(1303, report.KeyCounts["zh-TW"]);
        Assert.Equal(1303, report.KeyCounts["en-US"]);
        Assert.Equal(0, report.Summary.Errors);
        Assert.Equal(0, report.Summary.Warnings);
        Assert.Equal(0, report.Summary.Infos);
        Assert.Empty(report.Items);
        Assert.Null(report.LastRunAt);
        Assert.Null(report.LastRunResult);
    }

    [Fact]
    public async Task B60_GetSelfCheck_returns_ok_envelope_with_real_packs()
    {
        await using var host = await KdsApiTestHost.StartAsync(clock: new ArchiveFixedClock(Now));

        var payload = await host.GetAsync<I18nSelfCheckResponse>(SelfCheckPath);

        Assert.Equal("OK", payload.ErrorCode);
        var item = payload.Item;
        Assert.Equal("zh-CN", item.BaseLang);
        Assert.Equal(["zh-CN", "zh-TW", "en-US"], item.Langs);
        Assert.Equal(1303, item.KeyCounts["zh-CN"]);
        Assert.Equal(1303, item.KeyCounts["zh-TW"]);
        Assert.Equal(1303, item.KeyCounts["en-US"]);
        Assert.Equal(0, item.Summary.Errors);
        Assert.Equal(0, item.Summary.Warnings);
        Assert.Equal(0, item.Summary.Infos);
        Assert.Empty(item.Items);
        Assert.Equal(Now, item.CheckedAt);
        Assert.True(item.DurationMs >= 0);
        // 启动钩子刚跑过一次：LastRun* 来自内存缓存
        Assert.Equal(Now, item.LastRunAt);
        Assert.Equal("Success", item.LastRunResult);
    }

    // ── B61 目标包缺 key ───────────────────────────────────────────────────────

    [Fact]
    public void B61_Target_missing_key_emits_warn_for_that_language_only()
    {
        WithTempPacks(dir =>
        {
            UpdatePack(dir, "en-US", pack => pack.Remove("adm.account.add"));
            var report = I18nSelfCheckService.Evaluate(new LanguagePackCatalog(dir), Now);

            var item = Assert.Single(report.Items);
            Assert.Equal("I18N_TARGET_MISSING_KEY", item.Code);
            Assert.Equal("Warn", item.Level);
            Assert.Equal("I18n", item.Category);
            Assert.Equal("en-US", item.Lang);
            Assert.Equal(["adm.account.add"], item.Keys);
            Assert.Equal(1, item.TotalCount);
            Assert.False(item.Truncated);
            Assert.Contains("English", item.Message);
            Assert.Contains("adm.account.add", item.Message);
            Assert.Equal(0, report.Summary.Errors);
            Assert.Equal(1, report.Summary.Warnings);
            Assert.DoesNotContain(report.Items, i => i.Lang == "zh-TW");
        });
    }

    // ── B62 多余 key（仅 1 个目标包有）→ EXTRA_KEY ────────────────────────────

    [Fact]
    public void B62_Extra_key_in_single_target_emits_extra_key_warn()
    {
        WithTempPacks(dir =>
        {
            UpdatePack(dir, "zh-TW", pack => pack["zz.extra.key"] = "多餘");
            var report = I18nSelfCheckService.Evaluate(new LanguagePackCatalog(dir), Now);

            var item = Assert.Single(report.Items);
            Assert.Equal("I18N_EXTRA_KEY", item.Code);
            Assert.Equal("Warn", item.Level);
            Assert.Equal("zh-TW", item.Lang);
            Assert.Equal(["zz.extra.key"], item.Keys);
            Assert.Equal(1, item.TotalCount);
            Assert.Equal(0, report.Summary.Errors);
            Assert.DoesNotContain(report.Items, i => i.Code == "I18N_BASE_MISSING_KEY");
        });
    }

    // ── B63 基准缺 key（≥2 个目标包都有）→ BASE_MISSING_KEY Error，不报 EXTRA ──

    [Fact]
    public void B63_Base_missing_key_present_in_both_targets_emits_error_and_no_extra()
    {
        WithTempPacks(dir =>
        {
            UpdatePack(dir, "zh-CN", pack => pack.Remove("adm.account.add"));
            var report = I18nSelfCheckService.Evaluate(new LanguagePackCatalog(dir), Now);

            var item = Assert.Single(report.Items);
            Assert.Equal("I18N_BASE_MISSING_KEY", item.Code);
            Assert.Equal("Error", item.Level);
            Assert.Equal("zh-CN", item.Lang);
            Assert.Equal(["adm.account.add"], item.Keys);
            Assert.Equal(1, item.TotalCount);
            Assert.True(report.Summary.Errors >= 1);
            Assert.Equal(0, report.Summary.Warnings);
            Assert.DoesNotContain(report.Items, i => i.Code == "I18N_EXTRA_KEY");
            Assert.DoesNotContain(report.Items, i => i.Code == "I18N_TARGET_MISSING_KEY");
        });
    }

    // ── B64 空值 / 纯空格 ──────────────────────────────────────────────────────

    [Fact]
    public void B64_Whitespace_value_emits_empty_value_warn()
    {
        WithTempPacks(dir =>
        {
            UpdatePack(dir, "zh-TW", pack => pack["adm.account.add"] = "   ");
            var report = I18nSelfCheckService.Evaluate(new LanguagePackCatalog(dir), Now);

            var item = Assert.Single(report.Items);
            Assert.Equal("I18N_EMPTY_VALUE", item.Code);
            Assert.Equal("Warn", item.Level);
            Assert.Equal("zh-TW", item.Lang);
            Assert.Equal(["adm.account.add"], item.Keys);
            Assert.Equal(1, item.TotalCount);
            Assert.Equal(0, report.Summary.Errors);
        });
    }

    // ── B65 占位符不匹配 ──────────────────────────────────────────────────────

    [Fact]
    public void B65_Placeholder_mismatch_emits_error_and_disappears_when_fixed()
    {
        WithTempPacks(dir =>
        {
            UpdatePack(dir, "en-US", pack => pack["adm.archive.exportOk"] = "Exported rows");
            var report = I18nSelfCheckService.Evaluate(new LanguagePackCatalog(dir), Now);

            var item = Assert.Single(report.Items);
            Assert.Equal("I18N_PLACEHOLDER_MISMATCH", item.Code);
            Assert.Equal("Error", item.Level);
            Assert.Equal("en-US", item.Lang);
            Assert.Equal(["adm.archive.exportOk"], item.Keys);
            Assert.Equal(1, item.TotalCount);
            Assert.True(report.Summary.Errors >= 1);
            Assert.Contains("English", item.Message);

            // 反向改回 → 消失
            UpdatePack(dir, "en-US", pack => pack["adm.archive.exportOk"] = "Exported {n} rows");
            var fixedReport = I18nSelfCheckService.Evaluate(new LanguagePackCatalog(dir), Now);
            Assert.DoesNotContain(fixedReport.Items, i => i.Code == "I18N_PLACEHOLDER_MISMATCH");
            Assert.Equal(0, fixedReport.Summary.Errors);
        });
    }

    // ── B66 坏 JSON / 重复键 / 非字符串值 ────────────────────────────────────

    [Fact]
    public void B66_Truncated_invalid_json_emits_pack_parse_fail_error_without_throwing()
    {
        WithTempPacks(dir =>
        {
            File.WriteAllText(Path.Combine(dir, "en-US.json"), "{\"adm.account.add\": \"Add");
            var report = I18nSelfCheckService.Evaluate(new LanguagePackCatalog(dir), Now);

            var item = Assert.Single(report.Items);
            Assert.Equal("I18N_PACK_PARSE_FAIL", item.Code);
            Assert.Equal("Error", item.Level);
            Assert.Equal("en-US", item.Lang);
            Assert.Contains("en-US.json", item.Keys);
            Assert.Contains("解析失败", item.Message);
            Assert.Equal(0, report.KeyCounts["en-US"]);
            // 不连环误报 1303 条 TARGET_MISSING
            Assert.DoesNotContain(report.Items, i => i.Code == "I18N_TARGET_MISSING_KEY");
            Assert.True(report.Summary.Errors >= 1);
        });
    }

    [Fact]
    public void B66_Duplicate_key_emits_pack_parse_fail_error()
    {
        WithTempPacks(dir =>
        {
            var path = Path.Combine(dir, "en-US.json");
            var text = File.ReadAllText(path);
            var index = text.IndexOf('{');
            File.WriteAllText(path, text.Insert(index + 1, "\"adm.account.add\": \"dup\","));

            var report = I18nSelfCheckService.Evaluate(new LanguagePackCatalog(dir), Now);

            var item = Assert.Single(report.Items);
            Assert.Equal("I18N_PACK_PARSE_FAIL", item.Code);
            Assert.Equal("Error", item.Level);
            Assert.Equal("en-US", item.Lang);
            Assert.Contains("DuplicateKey:adm.account.add", item.Message);
            Assert.True(report.Summary.Errors >= 1);
        });
    }

    [Fact]
    public void B66_Non_string_value_emits_pack_parse_fail_error()
    {
        WithTempPacks(dir =>
        {
            File.WriteAllText(Path.Combine(dir, "en-US.json"), "{\"adm.account.add\": 123}");
            var report = I18nSelfCheckService.Evaluate(new LanguagePackCatalog(dir), Now);

            var item = Assert.Single(report.Items);
            Assert.Equal("I18N_PACK_PARSE_FAIL", item.Code);
            Assert.Equal("Error", item.Level);
            Assert.Equal("en-US", item.Lang);
            Assert.Contains("NonStringValue:adm.account.add", item.Message);
            Assert.True(report.Summary.Errors >= 1);
        });
    }

    // ── B67 基准包坏：只报 1 条基准 parse fail，无 1303 条噪声，仍执行 #7 ──────

    [Fact]
    public void B67_Broken_base_pack_emits_single_parse_fail_and_no_target_noise()
    {
        WithTempPacks(dir =>
        {
            File.WriteAllText(Path.Combine(dir, "zh-CN.json"), "{bad");
            File.WriteAllText(Path.Combine(dir, "ja-JP.json"), "{}");

            var report = I18nSelfCheckService.Evaluate(new LanguagePackCatalog(dir), Now);

            var baseParseFail = Assert.Single(report.Items, i => i.Code == "I18N_PACK_PARSE_FAIL");
            Assert.Equal("zh-CN", baseParseFail.Lang);
            Assert.Equal("Error", baseParseFail.Level);
            Assert.DoesNotContain(report.Items, i => i.Code == "I18N_BASE_MISSING_KEY");
            Assert.DoesNotContain(report.Items, i => i.Code == "I18N_TARGET_MISSING_KEY");
            Assert.DoesNotContain(report.Items, i => i.Code == "I18N_EXTRA_KEY");
            Assert.DoesNotContain(report.Items, i => i.Code == "I18N_PLACEHOLDER_MISMATCH");
            Assert.Equal(0, report.KeyCounts["zh-CN"]);

            // #7 仍执行（目录里的 ja-JP.json 非法码）
            var langItem = Assert.Single(report.Items, i => i.Code == "I18N_LANG_NOT_WHITELISTED");
            Assert.Equal("Warn", langItem.Level);
            Assert.Equal("ja-JP", langItem.Lang);
            Assert.Contains("ja-JP.json", langItem.Keys);
        });
    }

    // ── B68 语言码不在白名单（目录文件 + ScreenLangPack + 配置） ───────────────

    [Fact]
    public void B68_Non_whitelisted_lang_codes_report_sources()
    {
        WithTempPacks(dir =>
        {
            File.WriteAllText(Path.Combine(dir, "ja-JP.json"), "{}");
            var packUid = Guid.NewGuid();
            var db = new I18nSelfCheckDbSnapshot(
                StoreDefaultLang: "zh-CN",
                StoreMainLang: "en-US",
                TerminalLangs: ["zh-Hans", "zh-CN"],
                ScreenPacks: [new I18nSelfCheckScreenPack(packUid, "ja-JP", "{}")]);

            var report = I18nSelfCheckService.Evaluate(new LanguagePackCatalog(dir), Now, db);
            var findings = report.Items.Where(i => i.Code == "I18N_LANG_NOT_WHITELISTED").ToList();

            var ja = Assert.Single(findings, i => i.Lang == "ja-JP");
            Assert.Equal("Warn", ja.Level);
            Assert.Contains("ja-JP.json", ja.Keys);
            Assert.Contains($"ScreenLangPack:{packUid}", ja.Keys);

            var hans = Assert.Single(findings, i => i.Lang == "zh-Hans");
            Assert.Contains("TerminalConfig.CurrentLang", hans.Keys);

            Assert.DoesNotContain(findings, i => i.Lang is "zh-CN" or "zh-TW" or "en-US");
            Assert.Equal(0, report.Summary.Errors);
        });
    }

    [Fact]
    public async Task B68_Host_reports_store_and_terminal_language_codes()
    {
        await using var host = await KdsApiTestHost.StartAsync(clock: new ArchiveFixedClock(Now));
        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.OrderBy(row => row.Uid).FirstAsync();
            store.DefaultLang = "zh-Hans";
            var terminal = await db.TerminalConfigs.OrderBy(row => row.Uid).FirstAsync();
            terminal.CurrentLang = "zh-Hans";
            await db.SaveChangesAsync();
        }

        var payload = await host.GetAsync<I18nSelfCheckResponse>(SelfCheckPath);
        var item = Assert.Single(
            payload.Item.Items,
            i => i.Code == "I18N_LANG_NOT_WHITELISTED" && i.Lang == "zh-Hans");
        Assert.Equal("Warn", item.Level);
        Assert.Contains("StoreConfig.DefaultLang", item.Keys);
        Assert.Contains("TerminalConfig.CurrentLang", item.Keys);
    }

    // ── B69 ScreenLangPack 覆盖无效 / 合法覆盖不报 ────────────────────────────

    [Fact]
    public async Task B69_Override_with_unknown_key_emits_override_invalid_warn()
    {
        await using var host = await KdsApiTestHost.StartAsync(clock: new ArchiveFixedClock(Now));
        Guid packUid;
        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.OrderBy(row => row.Uid).FirstAsync();
            packUid = Guid.NewGuid();
            db.ScreenLangPacks.Add(new ScreenLangPack
            {
                Uid = packUid,
                StoreId = store.StoreId,
                Lang = "en-US",
                PackJson = "{\"not.a.key\":\"x\"}",
                Version = 1,
                UpdatedAt = Now,
            });
            await db.SaveChangesAsync();
        }

        var payload = await host.GetAsync<I18nSelfCheckResponse>(SelfCheckPath);
        var item = Assert.Single(payload.Item.Items, i => i.Code == "I18N_OVERRIDE_INVALID");
        Assert.Equal("Warn", item.Level);
        Assert.Equal("en-US", item.Lang);
        Assert.Equal(["not.a.key"], item.Keys);
        Assert.Equal(1, item.TotalCount);
        Assert.Equal(0, payload.Item.Summary.Errors);

        // 合法覆盖 → 不报
        await using (var db = host.CreateDbContext())
        {
            var row = await db.ScreenLangPacks.SingleAsync(x => x.Uid == packUid);
            row.PackJson = "{\"adm.account.add\":\"Add account!\"}";
            await db.SaveChangesAsync();
        }

        var after = await host.GetAsync<I18nSelfCheckResponse>(SelfCheckPath);
        Assert.DoesNotContain(after.Item.Items, i => i.Code == "I18N_OVERRIDE_INVALID");
    }

    // ── B70 ScreenLangPack JSON 坏 ────────────────────────────────────────────

    [Fact]
    public async Task B70_Override_with_broken_json_emits_pack_parse_fail_error_with_uid_ref()
    {
        await using var host = await KdsApiTestHost.StartAsync(clock: new ArchiveFixedClock(Now));
        Guid packUid;
        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.OrderBy(row => row.Uid).FirstAsync();
            packUid = Guid.NewGuid();
            db.ScreenLangPacks.Add(new ScreenLangPack
            {
                Uid = packUid,
                StoreId = store.StoreId,
                Lang = "zh-TW",
                PackJson = "{bad",
                Version = 1,
                UpdatedAt = Now,
            });
            await db.SaveChangesAsync();
        }

        var payload = await host.GetAsync<I18nSelfCheckResponse>(SelfCheckPath);
        var item = Assert.Single(payload.Item.Items, i => i.Code == "I18N_PACK_PARSE_FAIL" && i.Lang == "zh-TW");
        Assert.Equal("Error", item.Level);
        Assert.Contains($"ScreenLangPack:{packUid}", item.Keys);
        Assert.True(payload.Item.Summary.Errors >= 1);
    }

    // ── B71 值过长（Info）─────────────────────────────────────────────────────

    [Fact]
    public void B71_Value_longer_than_200_chars_emits_info_only()
    {
        WithTempPacks(dir =>
        {
            UpdatePack(dir, "zh-TW", pack => pack["adm.account.add"] = new string('長', 201));
            var report = I18nSelfCheckService.Evaluate(new LanguagePackCatalog(dir), Now);

            var item = Assert.Single(report.Items);
            Assert.Equal("I18N_VALUE_TOO_LONG", item.Code);
            Assert.Equal("Info", item.Level);
            Assert.Equal("zh-TW", item.Lang);
            Assert.Equal(["adm.account.add"], item.Keys);
            Assert.Equal(1, item.TotalCount);
            Assert.Equal(0, report.Summary.Errors);
            Assert.Equal(0, report.Summary.Warnings);
            Assert.True(report.Summary.Infos >= 1);
        });
    }

    // ── B72 截断 20 条 + TotalCount ───────────────────────────────────────────

    [Fact]
    public void B72_Truncates_keys_to_20_and_reports_total_count()
    {
        WithTempPacks(dir =>
        {
            var removed = new List<string>();
            UpdatePack(dir, "en-US", pack =>
            {
                var keys = pack.Keys.OrderBy(k => k, StringComparer.Ordinal).Take(35).ToList();
                foreach (var key in keys)
                {
                    pack.Remove(key);
                    removed.Add(key);
                }
            });

            var report = I18nSelfCheckService.Evaluate(new LanguagePackCatalog(dir), Now);

            var item = Assert.Single(report.Items, i => i.Code == "I18N_TARGET_MISSING_KEY");
            Assert.Equal("Warn", item.Level);
            Assert.Equal("en-US", item.Lang);
            Assert.Equal(20, item.Keys.Count);
            Assert.Equal(35, item.TotalCount);
            Assert.True(item.Truncated);
            Assert.Equal(removed.Take(20).ToArray(), item.Keys.ToArray());
            Assert.Contains("35", item.Message);
            Assert.Contains("…", item.Message);
            Assert.Equal(1303 - 35, report.KeyCounts["en-US"]);
            Assert.Equal(1303, report.KeyCounts["zh-CN"]);
        });
    }

    // ── B73 启动写 OperationLog（恰 1 行；GET 不追加）──────────────────────────

    [Fact]
    public async Task B73_Startup_writes_single_i18n_operation_log_and_get_does_not_append()
    {
        await using var host = await KdsApiTestHost.StartAsync(clock: new ArchiveFixedClock(Now));

        DateOnly expectedBusinessDate;
        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.OrderBy(row => row.Uid).FirstAsync();
            expectedBusinessDate = BusinessDay.BusinessDateOf(Now, store.BusinessDayStartHour);
            var logs = await db.OperationLogs.AsNoTracking().Where(row => row.Action == "I18nSelfCheck").ToListAsync();
            var log = Assert.Single(logs);
            Assert.Equal("System", log.OperatorName);
            Assert.Equal("Success", log.Result);
            Assert.Equal("startup", log.Remark);
            Assert.Equal("E:0;W:0;I:0;L:3", log.AfterState);
            Assert.Null(log.TerminalId);
            Assert.Equal(expectedBusinessDate, log.BusinessDate);
            Assert.Equal(Now, log.OccurredAt);
            Assert.Equal(Now, log.CreatedAt);
        }

        // GET 实时重算但不写 OperationLog
        var payload = await host.GetAsync<I18nSelfCheckResponse>(SelfCheckPath);
        Assert.Equal("OK", payload.ErrorCode);
        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(1, await db.OperationLogs.AsNoTracking().CountAsync(row => row.Action == "I18nSelfCheck"));
        }
    }

    // ── B74 占位符不匹配运行期强回退基准 ─────────────────────────────────────

    [Fact]
    public void B74_Placeholder_mismatch_get_string_falls_back_to_base()
    {
        WithTempPacks(dir =>
        {
            UpdatePack(dir, "en-US", pack => pack["adm.archive.exportOk"] = "Exported rows");
            var catalog = new LanguagePackCatalog(dir);

            Assert.Equal("已导出 {n} 行", catalog.GetString("en-US", "adm.archive.exportOk"));
            var report = I18nSelfCheckService.Evaluate(catalog, Now);
            Assert.Contains(report.Items, i => i.Code == "I18N_PLACEHOLDER_MISMATCH" && i.Level == "Error");
        });
    }

    // ── B75 目录不存在：200 + 1 条 Error，不崩 ────────────────────────────────

    [Fact]
    public async Task B75_Missing_pack_directory_returns_200_with_single_parse_fail_error()
    {
        var missing = Path.Combine(Path.GetTempPath(), "kds-lang-missing-" + Guid.NewGuid().ToString("N"));
        await using var host = await KdsApiTestHost.StartAsync(
            clock: new ArchiveFixedClock(Now),
            i18nPackDir: missing);

        var payload = await host.GetAsync<I18nSelfCheckResponse>(SelfCheckPath);

        Assert.Equal("OK", payload.ErrorCode);
        var item = Assert.Single(payload.Item.Items);
        Assert.Equal("I18N_PACK_PARSE_FAIL", item.Code);
        Assert.Equal("Error", item.Level);
        Assert.Contains("目录不存在", item.Message);
        Assert.Equal(1, payload.Item.Summary.Errors);
        Assert.Equal(0, payload.Item.Summary.Warnings);
        Assert.Equal(0, payload.Item.KeyCounts["zh-CN"]);
        Assert.Equal(0, payload.Item.KeyCounts["zh-TW"]);
        Assert.Equal(0, payload.Item.KeyCounts["en-US"]);

        // 启动钩子照写 1 行，Result=Rejected（有 Error），不阻止启动
        await using var db = host.CreateDbContext();
        var log = await db.OperationLogs.AsNoTracking().SingleAsync(row => row.Action == "I18nSelfCheck");
        Assert.Equal("Rejected", log.Result);
        Assert.Equal("E:1;W:0;I:0;L:3", log.AfterState);
    }

    // ── 端点门禁：RequireAdminSession（匿名 401）──────────────────────────────

    [Fact]
    public async Task GetSelfCheck_requires_admin_session()
    {
        await using var host = await KdsApiTestHost.StartAsync(clock: new ArchiveFixedClock(Now));
        var anonymous = host.CreateAnonymousClient();

        using var response = await anonymous.GetAsync(SelfCheckPath);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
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

    private static void WithTempPacks(Action<string> action)
    {
        var source = RealLangDir();
        var target = Path.Combine(Path.GetTempPath(), "kds-i18n-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(target);
        try
        {
            foreach (var lang in LanguagePackCatalog.SupportedLangs)
            {
                File.Copy(Path.Combine(source, lang + ".json"), Path.Combine(target, lang + ".json"));
            }

            action(target);
        }
        finally
        {
            try
            {
                Directory.Delete(target, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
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
}
