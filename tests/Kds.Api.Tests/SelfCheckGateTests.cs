namespace Kds.Api.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Kds.Api.Contracts;
using Kds.Api.I18n;
using Kds.Api.Printing;
using Kds.Core.Domain.Enums;
using Kds.Core.Reference;
using Kds.Core.Routing;
using Kds.Infrastructure.I18n;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 发布门禁 G1 / G2 与配置快照导出验收（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c>
/// §9.1–§9.2 / 附录 A / §13 I 组 B119–B122 / §14 卡12）。
/// <para>
/// G1 构建门禁：语言包九项严格 <c>Errors==0 &amp;&amp; Warnings==0</c>（真实三份包）+ 三语键集一致（附录 A 新增 key）+
/// 3 个种子打印模板 × 58/76/80 × <c>Single</c> × 默认字体样例渲染 0 异常 0 溢出。
/// </para>
/// <para>
/// G2 发布门禁：仓库内参考快照 <c>docs/Design/reference/ConfigSnapshot.reference.json</c> → 组装 <see cref="RouteModel"/>
/// （不连 DB）→ <see cref="RouteResolver.EvaluateSelfCheck"/> 断言 0 Error；快照内无 <c>DeviceKey</c> / <c>HqStoreToken</c> / 明文口令。
/// </para>
/// <para>
/// B121：<c>GET /api/Admin/Config/Snapshot/Export</c> 响应头 / 脱敏 / 字段清单 / 匿名 401 / 不写 <c>OperationLog</c>；
/// B122：<c>POST /api/Admin/Config/Snapshot/Import</c> 未注册（404）。
/// </para>
/// </summary>
public sealed class SelfCheckGateTests
{
    private static readonly string[] Langs = ["zh-CN", "en-US", "zh-TW"];

    private static readonly DateTimeOffset Now = new(2026, 12, 29, 10, 15, 0, TimeSpan.FromHours(8));

    private static readonly Regex PlaceholderPattern = new(@"\{([A-Za-z0-9_]+)\}", RegexOptions.Compiled);

    private static readonly Regex SensitiveKeyPattern = new(
        "(password|pwd|token|secret|apikey|connectionstring|devicekey|authorization)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Iso8601SecondsPattern = new(
        @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}[+-]\d{2}:\d{2}$",
        RegexOptions.Compiled);

    /// <summary>附录 A 新增 98 key（三语必须齐全且键集一致）。</summary>
    private static readonly string[] AppendixAKeys =
    [
        "adm.health.action.exportCsv",
        "adm.health.action.fix",
        "adm.health.action.recheck",
        "adm.health.cat.Archive",
        "adm.health.cat.CrossDay",
        "adm.health.cat.Database",
        "adm.health.cat.I18n",
        "adm.health.cat.Logs",
        "adm.health.cat.Printing",
        "adm.health.cat.Routing",
        "adm.health.cat.Voice",
        "adm.health.db.DbConnectionFileInvalid",
        "adm.health.empty",
        "adm.health.i18n.I18N_BASE_MISSING_KEY",
        "adm.health.i18n.I18N_EMPTY_VALUE",
        "adm.health.i18n.I18N_EXTRA_KEY",
        "adm.health.i18n.I18N_LANG_NOT_WHITELISTED",
        "adm.health.i18n.I18N_OVERRIDE_INVALID",
        "adm.health.i18n.I18N_PACK_PARSE_FAIL",
        "adm.health.i18n.I18N_PLACEHOLDER_MISMATCH",
        "adm.health.i18n.I18N_TARGET_MISSING_KEY",
        "adm.health.i18n.I18N_VALUE_TOO_LONG",
        "adm.health.print.DEAD_LETTER",
        "adm.health.print.ENCODING_MISMATCH",
        "adm.health.print.FONT_LANG_UNSUPPORTED",
        "adm.health.print.FONT_MISSING",
        "adm.health.print.PRINTER_NO_EXECUTOR",
        "adm.health.print.PRINTER_UNREACHABLE",
        "adm.health.print.QUEUE_BACKLOG",
        "adm.health.print.RENDER_MODE_DOWNGRADED",
        "adm.health.print.RULE_WITHOUT_PRINTER",
        "adm.health.print.RULE_WITHOUT_TEMPLATE",
        "adm.health.print.SECONDARY_LANG_MISSING",
        "adm.health.print.TEMPLATE_NODE_UNSUPPORTED",
        "adm.health.print.TEMPLATE_RENDER_FAIL",
        "adm.health.report.exportedAt",
        "adm.health.report.signedBy",
        "adm.health.route.AUTO_CREATED_TABLE",
        "adm.health.route.MULTI_STATION_SAME_STAGE",
        "adm.health.route.PANE_COVERAGE_GAP",
        "adm.health.route.PANE_STATION_OVERLAP",
        "adm.health.route.ROLE_NO_SCREEN",
        "adm.health.route.SCREEN_DISABLED_BUT_BOUND",
        "adm.health.route.SCREEN_NO_STATION",
        "adm.health.route.STAGE_NO_STATION",
        "adm.health.route.STATION_NO_SCREEN",
        "adm.health.route.TABLE_NO_SCREEN",
        "adm.routing.abnormal.ACTIVE_NO_SCREEN",
        "adm.routing.abnormal.ITEM_DISABLED",
        "adm.routing.abnormal.MULTI_STATION_SAME_STAGE",
        "adm.routing.abnormal.NO_STATION",
        "adm.routing.abnormal.SKIPPED_STAGE",
        "adm.routing.abnormal.SOLD_OUT",
        "adm.routing.empty",
        "adm.routing.export",
        "adm.routing.filter.onlyAbnormal",
        "adm.routing.filter.role",
        "adm.routing.filter.station",
        "adm.routing.filter.type",
        "adm.routing.matrix.title",
        "adm.routing.search",
        "adm.routing.state.Active",
        "adm.routing.state.ActiveNoScreen",
        "adm.routing.state.None",
        "adm.routing.state.Skipped",
        "adm.routing.title",
        "adm.routing.trace.tableScopeAll",
        "adm.routing.trace.title",
        "adm.setup.ackWarn",
        "adm.setup.auth.sql",
        "adm.setup.auth.windows",
        "adm.setup.back",
        "adm.setup.copyToClipboard",
        "adm.setup.done.startMaster",
        "adm.setup.field.auth",
        "adm.setup.field.database",
        "adm.setup.field.encrypt",
        "adm.setup.field.password",
        "adm.setup.field.server",
        "adm.setup.field.sqlitePath",
        "adm.setup.field.trustCert",
        "adm.setup.field.user",
        "adm.setup.mode.auto",
        "adm.setup.mode.existing",
        "adm.setup.next",
        "adm.setup.provider.sqlite",
        "adm.setup.provider.sqlserver",
        "adm.setup.recheck",
        "adm.setup.rememberPassword",
        "adm.setup.retry",
        "adm.setup.step1",
        "adm.setup.step2",
        "adm.setup.step3",
        "adm.setup.step4",
        "adm.setup.step5",
        "adm.setup.stopConfirm",
        "adm.setup.test",
        "adm.setup.title",
    ];

    // ═══════════════════════════ G1 ① / B119 语言包严格 ═══════════════════════════

    [Fact]
    public void B119_G1_I18n_self_check_real_packs_has_zero_errors_and_zero_warnings()
    {
        var catalog = new LanguagePackCatalog(RealLangDir());

        var report = I18nSelfCheckService.Evaluate(catalog, Now);

        Assert.Equal(0, report.Summary.Errors);
        Assert.Equal(0, report.Summary.Warnings);
        Assert.Equal(0, report.Summary.Infos);
        Assert.Empty(report.Items);
        Assert.Equal("zh-CN", report.BaseLang);
        Assert.Equal(["zh-CN", "zh-TW", "en-US"], report.Langs);
        Assert.Equal(1307, report.KeyCounts["zh-CN"]);
        Assert.Equal(1307, report.KeyCounts["zh-TW"]);
        Assert.Equal(1307, report.KeyCounts["en-US"]);
    }

    [Fact]
    public void Three_packs_share_identical_key_sets_and_cover_all_appendix_A_keys()
    {
        var packs = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var lang in Langs)
        {
            var path = Path.Combine(RealLangDir(), lang + ".json");
            var text = File.ReadAllText(path);
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(text)
                ?? throw new InvalidOperationException($"{lang}.json 解析为空");
            packs[lang] = parsed;
        }

        // 三语键集一致（含新增 98 key 后共 1307）
        var baseKeys = packs["zh-CN"].Keys.ToHashSet(StringComparer.Ordinal);
        Assert.Equal(1307, baseKeys.Count);
        foreach (var lang in Langs)
        {
            Assert.Equal(baseKeys.Count, packs[lang].Count);
            Assert.True(
                baseKeys.SetEquals(packs[lang].Keys),
                $"{lang} 与 zh-CN 键集不一致：缺 {string.Join(",", baseKeys.Except(packs[lang].Keys).Take(10))} / 多 {string.Join(",", packs[lang].Keys.Except(baseKeys).Take(10))}");
        }

        // 附录 A 全部 key 三语齐全（值非空、≤200 字；占位符三语一致）
        foreach (var key in AppendixAKeys)
        {
            foreach (var lang in Langs)
            {
                Assert.True(packs[lang].TryGetValue(key, out var value), $"{lang} 缺附录 A key：{key}");
                Assert.False(string.IsNullOrWhiteSpace(value), $"{lang} {key} 值为空");
                Assert.True(value!.Length <= 200, $"{lang} {key} 超过 200 字（{value.Length}）");
            }

            var basePh = Placeholders(packs["zh-CN"][key]);
            foreach (var lang in Langs)
            {
                Assert.Equal(basePh, Placeholders(packs[lang][key]));
            }
        }
    }

    // ═══════════════════════════ G1 ② 打印模板样例渲染 ═══════════════════════════

    [Fact]
    public async Task G1_Seed_print_templates_render_samples_on_58_76_80_without_exception_or_overflow()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        List<PrintTemplate> templates;
        await using (var db = host.CreateDbContext())
        {
            templates = await db.PrintTemplates
                .AsNoTracking()
                .Where(template => !template.IsDeleted)
                .OrderBy(template => template.TemplateKind)
                .ToListAsync();
        }

        Assert.Equal(["ItemSlip", "ItemSummary", "OrderSummary"], templates.Select(template => template.TemplateKind).ToArray());
        Assert.All(templates, template =>
        {
            Assert.Equal("Single", template.LangMode);
            Assert.Equal("{}", template.FontBindingsJson);
        });

        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<PrintSelfCheckService>();

        var failures = new List<string>();
        foreach (var template in templates)
        {
            foreach (var paperWidth in new[] { "Mm58", "Mm76", "Mm80" })
            {
                var failure = service.RenderTemplateSample(template, paperWidth);
                if (failure is not null)
                {
                    failures.Add($"{template.TemplateKind}/{paperWidth}: {failure}");
                }
            }
        }

        Assert.True(failures.Count == 0, "种子打印模板样例渲染失败：\n" + string.Join("\n", failures));

        // 反用例：坏模板不抛异常，返回失败原因
        var broken = new PrintTemplate
        {
            Uid = Guid.NewGuid(),
            StoreId = host.Options.StoreId,
            TemplateName = "坏模板",
            TemplateKind = "ItemSlip",
            TasteLayout = "OwnLine",
            BodyJson = "{ not-json",
            FontBindingsJson = "{}",
            LangMode = "Single",
            DualLayout = "SecondLine",
        };
        Assert.Equal("InvalidTemplate", service.RenderTemplateSample(broken, "Mm58"));
    }

    // ═══════════════════════════ G2 / B120 参考快照路由自检 ═══════════════════════════

    [Fact]
    public void B120_G2_reference_snapshot_routing_self_check_has_zero_errors()
    {
        var snapshot = JsonNode.Parse(File.ReadAllText(ReferenceSnapshotPath()))!.AsObject();
        var model = BuildRouteModel(snapshot);

        // 防空文件蒙混：参考门店必须有品项 / 档口 / 屏 / 桌台
        Assert.Equal(12, model.Items.Count);
        Assert.Equal(5, model.Stations.Count);
        Assert.Equal(5, model.Screens.Count);
        Assert.Equal(12, model.Tables.Count);

        var findings = RouteResolver.EvaluateSelfCheck(model);

        var errors = findings.Where(finding => finding.Level == RoutingLevels.Error).ToList();
        Assert.True(
            errors.Count == 0,
            "参考快照路由自检出现 Error：\n" + string.Join("\n", errors.Select(finding => $"{finding.Code} {finding.Action}")));

        // 参考配置只允许 Info 的 AUTO_CREATED_TABLE
        Assert.All(findings, finding =>
        {
            Assert.Equal(RoutingLevels.Info, finding.Level);
            Assert.Equal(RoutingSelfCheckCodes.AutoCreatedTable, finding.Code);
        });
        Assert.All(findings, finding => Assert.Contains(finding.Code, RoutingSelfCheckCodes.All));
    }

    [Fact]
    public void B120_reference_snapshot_contains_no_device_key_store_token_or_plaintext_password()
    {
        var text = File.ReadAllText(ReferenceSnapshotPath());
        var snapshot = JsonNode.Parse(text)!.AsObject();

        // 顶层契约（§9.2）
        var requiredTopLevel = new[]
        {
            "SnapshotVersion", "StoreId", "ExportedAt", "StoreConfig", "Stations", "TerminalConfigs",
            "TerminalPanes", "PrintRules", "PrintTemplates", "Workflows", "DishTypes", "DishItems",
            "DiningTables", "ScreenLangPacks",
        };
        foreach (var key in requiredTopLevel)
        {
            Assert.True(snapshot.ContainsKey(key), $"参考快照缺顶层字段：{key}");
        }

        Assert.Equal("1.0", snapshot["SnapshotVersion"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(snapshot["StoreId"]!.GetValue<string>()));
        Assert.Matches(Iso8601SecondsPattern, snapshot["ExportedAt"]!.GetValue<string>());

        // 敏感兜底扫描：DeviceKey / HqStoreToken 键名不得出现；命中敏感键名规则的值必须已打码 ***
        var violations = new List<string>();
        WalkObject(snapshot, (key, value, path) =>
        {
            if (string.Equals(key, "DeviceKey", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "HqStoreToken", StringComparison.OrdinalIgnoreCase))
            {
                violations.Add($"{path}/{key} 键名不应出现");
                return;
            }

            if (SensitiveKeyPattern.IsMatch(key))
            {
                var raw = value is null ? string.Empty : value.ToJsonString();
                if (!string.Equals(raw, "\"***\"", StringComparison.Ordinal))
                {
                    violations.Add($"{path}/{key} 敏感值未打码：{raw}");
                }
            }
        });

        Assert.True(violations.Count == 0, "参考快照敏感扫描未通过：\n" + string.Join("\n", violations));
        Assert.DoesNotContain("\"DeviceKey\"", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"HqStoreToken\"", text, StringComparison.OrdinalIgnoreCase);
    }

    // ═══════════════════════════ B121 / B122 配置快照导出与导入 ═══════════════════════════

    [Fact]
    public async Task B121_Config_snapshot_export_strips_secrets_sets_headers_and_B122_import_is_404()
    {
        const string deviceKey = "dk-secret-device-key-98765";
        const string hqToken = "hq-secret-store-token-54321";
        const string hqPassword = "hqPassw0rd!xyz";

        await using var host = await KdsApiTestHost.StartAsync();

        string storeId;
        await using (var db = host.CreateDbContext())
        {
            var terminal = await db.TerminalConfigs.OrderBy(item => item.TerminalCode).FirstAsync();
            terminal.DeviceKey = deviceKey;

            var store = await db.StoreConfigs.OrderBy(item => item.Uid).FirstAsync();
            store.HqStoreToken = hqToken;
            store.HqEndpoint = $"https://hq.user:{hqPassword}@hq.example.test/api";
            storeId = store.StoreId;
            await db.SaveChangesAsync();
        }

        int operationLogCountBefore;
        await using (var db = host.CreateDbContext())
        {
            operationLogCountBefore = await db.OperationLogs
                .AsNoTracking()
                .CountAsync(row => row.Action != "I18nSelfCheck" && row.Action != "RoutingSelfCheck");
        }

        using var response = await host.Client.GetAsync("/api/Admin/Config/Snapshot/Export");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("utf-8", response.Content.Headers.ContentType?.CharSet);

        var disposition = response.Content.Headers.ContentDisposition;
        Assert.NotNull(disposition);
        Assert.Equal("attachment", disposition!.DispositionType);
        Assert.Matches(
            $@"^ConfigSnapshot-{Regex.Escape(storeId)}-\d{{8}}-\d{{6}}\.json$",
            disposition.FileName!.Trim('"'));
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString(), StringComparison.OrdinalIgnoreCase);

        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.False(
            bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF,
            "导出 JSON 不应带 UTF-8 BOM");
        var text = Encoding.UTF8.GetString(bytes);

        // 脱敏：DeviceKey 键名不存在；秘密值/明文口令不出现在响应字节中；HqEndpoint userinfo 打码
        Assert.DoesNotContain("\"DeviceKey\"", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"HqStoreToken\"", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(deviceKey, text, StringComparison.Ordinal);
        Assert.DoesNotContain(hqToken, text, StringComparison.Ordinal);
        Assert.DoesNotContain(hqPassword, text, StringComparison.Ordinal);
        Assert.Contains("https://***@hq.example.test/api", text, StringComparison.Ordinal);

        var snapshot = JsonNode.Parse(text)!.AsObject();
        var requiredTopLevel = new[]
        {
            "SnapshotVersion", "StoreId", "ExportedAt", "StoreConfig", "Stations", "TerminalConfigs",
            "TerminalPanes", "PrintRules", "PrintTemplates", "Workflows", "DishTypes", "DishItems",
            "DiningTables", "ScreenLangPacks",
        };
        foreach (var key in requiredTopLevel)
        {
            Assert.True(snapshot.ContainsKey(key), $"导出缺顶层字段：{key}");
        }

        Assert.Equal("1.0", snapshot["SnapshotVersion"]!.GetValue<string>());
        Assert.Equal(storeId, snapshot["StoreId"]!.GetValue<string>());
        Assert.Matches(Iso8601SecondsPattern, snapshot["ExportedAt"]!.GetValue<string>());

        var terminalNodes = snapshot["TerminalConfigs"]!.AsArray();
        Assert.NotEmpty(terminalNodes);
        Assert.All(terminalNodes, node => Assert.False(node!.AsObject().ContainsKey("DeviceKey")));

        // 不导出订单 / 日志 / 账号 / 会话 / 语音模板（不在契约字段清单内）
        foreach (var excluded in new[] { "OrderHeaders", "OrderDetails", "OperationLogs", "UserAccounts", "VoiceTemplates", "PrintJobs" })
        {
            Assert.False(snapshot.ContainsKey(excluded), $"导出不应包含 {excluded}");
        }

        // 只读导出：不写 OperationLog
        await using (var db = host.CreateDbContext())
        {
            var operationLogCountAfter = await db.OperationLogs
                .AsNoTracking()
                .CountAsync(row => row.Action != "I18nSelfCheck" && row.Action != "RoutingSelfCheck");
            Assert.Equal(operationLogCountBefore, operationLogCountAfter);
        }

        // B122：导入本期不实现（路由未注册 → 404）
        using var importResponse = await host.Client.PostAsync(
            "/api/Admin/Config/Snapshot/Import",
            JsonContent.Create(new { SnapshotVersion = "1.0" }));
        Assert.Equal(HttpStatusCode.NotFound, importResponse.StatusCode);

        // 匿名 401（RequireAdminSession）
        using var anonymousClient = host.CreateAnonymousClient();
        using var anonymousResponse = await anonymousClient.GetAsync("/api/Admin/Config/Snapshot/Export");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);
        var error = KdsApiTestHost.Parse<ApiError>(await anonymousResponse.Content.ReadAsStringAsync());
        Assert.Equal("AUTH_REQUIRED", error.ErrorCode);
    }

    // ═══════════════════════════ helpers ═══════════════════════════

    private static HashSet<string> Placeholders(string value) =>
        PlaceholderPattern.Matches(value).Select(match => match.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

    private static void WalkObject(JsonNode node, Action<string, JsonNode?, string> visit, string path = "")
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var pair in obj)
                {
                    visit(pair.Key, pair.Value, path);
                    if (pair.Value is JsonObject or JsonArray)
                    {
                        WalkObject(pair.Value, visit, path + "/" + pair.Key);
                    }
                }

                break;
            case JsonArray array:
                for (var index = 0; index < array.Count; index++)
                {
                    if (array[index] is JsonObject or JsonArray)
                    {
                        WalkObject(array[index]!, visit, $"{path}[{index}]");
                    }
                }

                break;
        }
    }

    /// <summary>由参考快照（§9.2 导出契约字段）组装 <see cref="RouteModel"/>（不连 DB，口径同 RoutingSnapshotBuilder）。</summary>
    private static RouteModel BuildRouteModel(JsonObject snapshot)
    {
        var dishTypes = new Dictionary<Guid, (string Name, string? StagePath)>();
        foreach (var node in snapshot["DishTypes"]!.AsArray())
        {
            var obj = node!.AsObject();
            dishTypes[Guid.Parse(obj["Uid"]!.GetValue<string>())] = (
                ResolveDisplayName(obj["TypeName"]?.GetValue<string>()),
                obj["DefaultStagePath"]?.GetValue<string>());
        }

        var stations = new List<RouteStation>();
        foreach (var node in snapshot["Stations"]!.AsArray())
        {
            var obj = node!.AsObject();
            var rule = StationRule.Create(
                Guid.Parse(obj["Uid"]!.GetValue<string>()),
                obj["SortOrder"]?.GetValue<int>() ?? 0,
                RouteResolver.ParseGuidSet(obj["IncludeTypeIds"]?.GetValue<string>()),
                RouteResolver.ParseGuidSet(obj["ExcludeItemIds"]?.GetValue<string>()),
                RouteResolver.ParseGuidSet(obj["IncludeItemIds"]?.GetValue<string>()),
                obj["IsEnabled"]?.GetValue<bool>() ?? true);
            stations.Add(new RouteStation(
                rule,
                obj["StationCode"]?.GetValue<string>() ?? string.Empty,
                ResolveDisplayName(obj["Name"]?.GetValue<string>()),
                obj["IsDeleted"]?.GetValue<bool>() ?? false));
        }

        var items = new List<RouteItem>();
        foreach (var node in snapshot["DishItems"]!.AsArray())
        {
            var obj = node!.AsObject();
            var typeText = obj["DishTypeId"]?.GetValue<string>();
            Guid? dishTypeId = string.IsNullOrWhiteSpace(typeText) ? null : Guid.Parse(typeText);
            var typeName = string.Empty;
            string? stagePath = null;
            if (dishTypeId is { } typeUid && dishTypes.TryGetValue(typeUid, out var dishType))
            {
                typeName = dishType.Name;
                stagePath = dishType.StagePath;
            }

            items.Add(new RouteItem(
                Guid.Parse(obj["Uid"]!.GetValue<string>()),
                obj["ItemCode"]?.GetValue<string>() ?? string.Empty,
                ResolveDisplayName(obj["ItemName"]?.GetValue<string>()),
                dishTypeId,
                typeName,
                stagePath,
                obj["IsEnabled"]?.GetValue<bool>() ?? true,
                obj["IsSoldOut"]?.GetValue<bool>() ?? false,
                obj["IsDeleted"]?.GetValue<bool>() ?? false));
        }

        var screens = new List<RouteScreen>();
        foreach (var node in snapshot["TerminalConfigs"]!.AsArray())
        {
            var obj = node!.AsObject();
            var roleText = obj["Role"]?.GetValue<string>();
            Stage? role = string.IsNullOrWhiteSpace(roleText) ? null : Enum.Parse<Stage>(roleText);
            screens.Add(new RouteScreen(
                Guid.Parse(obj["Uid"]!.GetValue<string>()),
                obj["TerminalCode"]?.GetValue<string>() ?? string.Empty,
                ResolveDisplayName(obj["TerminalName"]?.GetValue<string>()),
                Enum.Parse<TerminalType>(obj["TerminalType"]!.GetValue<string>()),
                role,
                VisibleStages: obj["VisibleStages"]?.GetValue<string>(),
                StationIds: obj["StationIds"]?.GetValue<string>(),
                TableIds: obj["TableIds"]?.GetValue<string>(),
                TableAreaIds: obj["TableAreaIds"]?.GetValue<string>(),
                IsEnabled: obj["IsEnabled"]?.GetValue<bool>() ?? true,
                IsDeleted: obj["IsDeleted"]?.GetValue<bool>() ?? false,
                PaneLayout: string.IsNullOrWhiteSpace(obj["PaneLayout"]?.GetValue<string>())
                    ? RoutePaneLayouts.Single
                    : obj["PaneLayout"]!.GetValue<string>(),
                EnableOperate: obj["EnableOperate"]?.GetValue<bool>() ?? true,
                IsOnline: false));
        }

        var tables = new List<RouteTable>();
        foreach (var node in snapshot["DiningTables"]!.AsArray())
        {
            var obj = node!.AsObject();
            tables.Add(new RouteTable(
                Guid.Parse(obj["Uid"]!.GetValue<string>()),
                obj["TableCode"]?.GetValue<string>() ?? string.Empty,
                ResolveDisplayName(obj["TableName"]?.GetValue<string>()),
                obj["AreaName"]?.GetValue<string>(),
                obj["SortOrder"]?.GetValue<int>() ?? 0,
                obj["IsEnabled"]?.GetValue<bool>() ?? true,
                obj["IsAutoCreated"]?.GetValue<bool>() ?? false,
                obj["IsDeleted"]?.GetValue<bool>() ?? false));
        }

        var panes = new List<RoutePane>();
        if (snapshot["TerminalPanes"] is JsonArray paneNodes)
        {
            foreach (var node in paneNodes)
            {
                var obj = node!.AsObject();
                panes.Add(new RoutePane(
                    Guid.Parse(obj["Uid"]!.GetValue<string>()),
                    Guid.Parse(obj["TerminalId"]!.GetValue<string>()),
                    obj["PaneIndex"]?.GetValue<int>() ?? 0,
                    obj["StationIds"]?.GetValue<string>(),
                    obj["IsDeleted"]?.GetValue<bool>() ?? false,
                    obj["PaneTitle"]?.GetValue<string>()));
            }
        }

        return new RouteModel(screens, stations, items, tables, panes);
    }

    private static string ResolveDisplayName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        if (!raw.TrimStart().StartsWith('{'))
        {
            return raw;
        }

        try
        {
            var node = JsonNode.Parse(raw)?.AsObject();
            return node?["zh-CN"]?.GetValue<string>() ?? node?.FirstOrDefault().Value?.GetValue<string>() ?? raw;
        }
        catch (JsonException)
        {
            return raw;
        }
    }

    private static string RealLangDir() => Path.Combine(ResolveRepoRoot(), "docs", "Design", "lang");

    private static string ReferenceSnapshotPath() =>
        Path.Combine(ResolveRepoRoot(), "docs", "Design", "reference", "ConfigSnapshot.reference.json");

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
}
