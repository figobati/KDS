namespace Kds.Infrastructure.Tests.Voice;

using Kds.Core.Domain.Enums;
using Kds.Core.Ports.Voice;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Voice;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Xunit;

/// <summary>
/// <see cref="VoiceSelfCheckService"/>（设计 §3.3）：ActiveProvider / EffectiveProvider / InstalledVoices / LangCoverage /
/// QuietHoursValid / CooldownSeconds + 缺失项 Warn（不阻断启动）。
/// </summary>
public sealed class VoiceSelfCheckServiceTests
{
    private static readonly VoiceInstalledVoice[] ZhAndEnVoices =
    [
        new("Microsoft Huihui Desktop", "zh-CN", true),
        new("Microsoft Zira Desktop", "en-US", true),
    ];

    [Fact]
    public async Task ConsoleActive_IsEffectiveNone_WithNoItems_WhenVoicesCoverAllThreeLangs()
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync("Console", quietHours: null, cooldownSeconds: 30);
        await using var context = db.CreateContext();
        var service = CreateService(context, CreateRegistry("Console", "LocalSapi"), ZhAndEnVoices);

        var result = await service.CheckAsync();

        Assert.Equal("Console", result.ActiveProvider);
        Assert.Equal(TtsProviderRegistry.NoneProvider, result.EffectiveProvider);
        Assert.Equal(2, result.InstalledVoices.Count);
        Assert.Equal(["zh-CN", "en-US", "zh-TW"], result.LangCoverage.Select(coverage => coverage.Lang));
        Assert.All(result.LangCoverage, coverage => Assert.True(coverage.Available));
        Assert.Equal("Microsoft Huihui Desktop", result.LangCoverage[0].VoiceName);
        Assert.Equal("Microsoft Zira Desktop", result.LangCoverage[1].VoiceName);
        Assert.Equal("Microsoft Huihui Desktop", result.LangCoverage[2].VoiceName); // zh-TW 无专音色 → 前缀回退 zh-CN
        Assert.True(result.QuietHoursValid);
        Assert.Equal(30, result.CooldownSeconds);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task VoicePlaybackFields_DefaultTo_Screen_null_null_WithoutBreakingExistingAssertions()
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync("Console");
        await using var context = db.CreateContext();
        var service = CreateService(context, CreateRegistry("Console", "LocalSapi"), ZhAndEnVoices);

        var result = await service.CheckAsync();

        Assert.Equal("Screen", result.VoiceOutput);
        Assert.Null(result.VoiceTerminalId);
        Assert.Null(result.EffectiveTargetTerminalId);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task VoicePlaybackFields_ScreenMode_EffectiveTargetIsConfiguredTerminal()
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync("LocalSapi");
        var terminalId = Guid.NewGuid();
        await using (var seed = db.CreateContext())
        {
            var store = seed.StoreConfigs.Single();
            store.VoiceOutput = "screen"; // 小写原值：投影时归一化为 Screen
            store.VoiceTerminalId = terminalId;
            await seed.SaveChangesAsync();
        }

        await using var context = db.CreateContext();
        var service = CreateService(context, CreateRegistry("Console", "LocalSapi"), ZhAndEnVoices);

        var result = await service.CheckAsync();

        Assert.Equal("Screen", result.VoiceOutput);
        Assert.Equal(terminalId, result.VoiceTerminalId);
        Assert.Equal(terminalId, result.EffectiveTargetTerminalId);
    }

    [Fact]
    public async Task VoicePlaybackFields_MasterMode_EffectiveTargetIsNull_ButVoiceTerminalIdPreserved()
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync("LocalSapi");
        var terminalId = Guid.NewGuid();
        await using (var seed = db.CreateContext())
        {
            var store = seed.StoreConfigs.Single();
            store.VoiceOutput = "MASTER";
            store.VoiceTerminalId = terminalId;
            await seed.SaveChangesAsync();
        }

        await using var context = db.CreateContext();
        var service = CreateService(context, CreateRegistry("Console", "LocalSapi"), ZhAndEnVoices);

        var result = await service.CheckAsync();

        Assert.Equal("Master", result.VoiceOutput);
        Assert.Equal(terminalId, result.VoiceTerminalId);
        Assert.Null(result.EffectiveTargetTerminalId); // Master 模式下 VoiceTerminalId 被忽略
    }

    [Fact]
    public async Task VoicePlaybackFields_InvalidValue_NormalizesToScreen()
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync("LocalSapi");
        await using (var seed = db.CreateContext())
        {
            var store = seed.StoreConfigs.Single();
            store.VoiceOutput = "both";
            await seed.SaveChangesAsync();
        }

        await using var context = db.CreateContext();
        var service = CreateService(context, CreateRegistry("Console", "LocalSapi"), ZhAndEnVoices);

        var result = await service.CheckAsync();

        Assert.Equal("Screen", result.VoiceOutput);
        Assert.Null(result.EffectiveTargetTerminalId);
    }

    [Fact]
    public async Task LocalSapiActive_WithVoices_EffectiveIsLocalSapi_NoWarnings()
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync("LocalSapi");
        await using var context = db.CreateContext();
        var service = CreateService(context, CreateRegistry("Console", "LocalSapi"), ZhAndEnVoices);

        var result = await service.CheckAsync();

        Assert.Equal("LocalSapi", result.ActiveProvider);
        Assert.Equal("LocalSapi", result.EffectiveProvider);
        Assert.True(result.QuietHoursValid);
        Assert.Equal(30, result.CooldownSeconds);
        Assert.Empty(result.Items);
        Assert.All(result.LangCoverage, coverage => Assert.True(coverage.Available));
    }

    [Fact]
    public async Task MissingVoices_LangCoverageFalse_AndWarnsTtsVoiceUnavailable_PerMissingLang()
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync("LocalSapi");
        await using var context = db.CreateContext();
        var service = CreateService(context, CreateRegistry("Console", "LocalSapi"), []);

        var result = await service.CheckAsync();

        Assert.Equal("LocalSapi", result.EffectiveProvider);
        Assert.Empty(result.InstalledVoices);
        Assert.All(result.LangCoverage, coverage =>
        {
            Assert.False(coverage.Available);
            Assert.Null(coverage.VoiceName);
        });

        var voiceWarnings = result.Items.Where(item => item.Code.StartsWith("TtsVoiceUnavailable:", StringComparison.Ordinal)).ToArray();
        Assert.Equal(3, voiceWarnings.Length);
        Assert.All(voiceWarnings, item => Assert.Equal(VoiceSelfCheckSeverities.Warn, item.Severity));
        Assert.Equal(
            ["TtsVoiceUnavailable:zh-CN", "TtsVoiceUnavailable:en-US", "TtsVoiceUnavailable:zh-TW"],
            voiceWarnings.Select(item => item.Code));
    }

    [Fact]
    public async Task PartialVoices_OnlyMissingLangsWarn_AndDisabledVoicesDoNotCount()
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync("LocalSapi");
        await using var context = db.CreateContext();
        VoiceInstalledVoice[] voices = [new("Microsoft Huihui Desktop", "zh-CN", false)];
        var service = CreateService(context, CreateRegistry("Console", "LocalSapi"), voices);

        var result = await service.CheckAsync();

        Assert.All(result.LangCoverage, coverage => Assert.False(coverage.Available));
        Assert.Equal(3, result.Items.Count(item => item.Code.StartsWith("TtsVoiceUnavailable:", StringComparison.Ordinal)));
        Assert.Single(result.InstalledVoices); // 已装清单照实列出（含 Enabled=false），由 Enabled 区分可用性
    }

    [Theory]
    [InlineData("Http")]
    [InlineData("CustomWebhook")]
    [InlineData("Bogus")]
    public async Task UnregisteredProvider_WarnsProviderNotImplemented_AndEffectiveIsNone(string providerName)
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync(providerName);
        await using var context = db.CreateContext();
        var service = CreateService(context, CreateRegistry("Console", "LocalSapi"), ZhAndEnVoices);

        var result = await service.CheckAsync();

        Assert.Equal(providerName, result.ActiveProvider);
        Assert.Equal(TtsProviderRegistry.NoneProvider, result.EffectiveProvider);
        var warn = Assert.Single(result.Items, item => item.Code.StartsWith("TTS_PROVIDER_NOT_IMPLEMENTED:", StringComparison.Ordinal));
        Assert.Equal(VoiceSelfCheckSeverities.Warn, warn.Severity);
        Assert.Equal("TTS_PROVIDER_NOT_IMPLEMENTED:" + providerName, warn.Code);
        Assert.Contains("NoTts", warn.Message);
    }

    [Fact]
    public async Task LocalSapiConfiguredButNotRegistered_WarnsProviderNotImplemented()
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync("LocalSapi");
        await using var context = db.CreateContext();
        var service = CreateService(context, CreateRegistry("Console"), ZhAndEnVoices);

        var result = await service.CheckAsync();

        Assert.Equal(TtsProviderRegistry.NoneProvider, result.EffectiveProvider);
        Assert.Contains(result.Items, item => item.Code == "TTS_PROVIDER_NOT_IMPLEMENTED:LocalSapi");
    }

    [Theory]
    [InlineData("14:00~17:00")]
    [InlineData("25:00-26:00")]
    [InlineData("17:00-17:00")]
    [InlineData("14:00-17:00,bad")]
    public async Task InvalidQuietHours_IsError_VoiceQuietHoursInvalid(string quietHours)
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync("Console", quietHours: quietHours);
        await using var context = db.CreateContext();
        var service = CreateService(context, CreateRegistry("Console", "LocalSapi"), ZhAndEnVoices);

        var result = await service.CheckAsync();

        Assert.False(result.QuietHoursValid);
        var error = Assert.Single(result.Items, item => item.Code == "VoiceQuietHoursInvalid");
        Assert.Equal(VoiceSelfCheckSeverities.Error, error.Severity);
        Assert.Contains(quietHours, error.Message);
    }

    [Theory]
    [InlineData("14:00-17:00")]
    [InlineData("14:00-17:00,22:00-02:00")]
    [InlineData(null)]
    [InlineData("")]
    public async Task ValidQuietHours_HasNoQuietHoursItems(string? quietHours)
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync("Console", quietHours: quietHours);
        await using var context = db.CreateContext();
        var service = CreateService(context, CreateRegistry("Console", "LocalSapi"), ZhAndEnVoices);

        var result = await service.CheckAsync();

        Assert.True(result.QuietHoursValid);
        Assert.DoesNotContain(result.Items, item => item.Code == "VoiceQuietHoursInvalid");
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-5, 0)]
    public async Task ZeroOrNegativeCooldown_ClampedToZero_AndWarnsCallCooldownZero(int configured, int expected)
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync("Console", cooldownSeconds: configured);
        await using var context = db.CreateContext();
        var service = CreateService(context, CreateRegistry("Console", "LocalSapi"), ZhAndEnVoices);

        var result = await service.CheckAsync();

        Assert.Equal(expected, result.CooldownSeconds);
        var warn = Assert.Single(result.Items, item => item.Code == "CallCooldownZero");
        Assert.Equal(VoiceSelfCheckSeverities.Warn, warn.Severity);
    }

    [Fact]
    public async Task NoStoreConfigRow_UsesDefaults_ConsoleAnd30Seconds()
    {
        using var db = await CreateDbAsync();
        await using var context = db.CreateContext();
        var service = CreateService(context, CreateRegistry("Console", "LocalSapi"), ZhAndEnVoices);

        var result = await service.CheckAsync();

        Assert.Equal("Console", result.ActiveProvider);
        Assert.Equal(TtsProviderRegistry.NoneProvider, result.EffectiveProvider);
        Assert.Equal(30, result.CooldownSeconds);
        Assert.True(result.QuietHoursValid);
        Assert.Equal(2, result.InstalledVoices.Count);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task VoiceEnumerationThrowing_IsTreatedAsEmpty_DoesNotThrow_LogsWarning()
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync("LocalSapi");
        await using var context = db.CreateContext();
        var logger = new ListLogger<VoiceSelfCheckService>();
        var service = new VoiceSelfCheckService(
            context,
            CreateRegistry("Console", "LocalSapi"),
            () => throw new InvalidOperationException("SAPI unavailable"),
            logger);

        var result = await service.CheckAsync();

        Assert.Empty(result.InstalledVoices);
        Assert.All(result.LangCoverage, coverage => Assert.False(coverage.Available));
        Assert.Equal(3, result.Items.Count(item => item.Code.StartsWith("TtsVoiceUnavailable:", StringComparison.Ordinal)));
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task RealLocalSapiProvider_CheckNeverThrows_OnThisMachine()
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync("LocalSapi");
        await using var context = db.CreateContext();
        var sapi = new LocalSapiTtsProvider(new ListLogger<LocalSapiTtsProvider>());
        var service = new VoiceSelfCheckService(
            context,
            CreateRegistry("Console", "LocalSapi"),
            sapi,
            new ListLogger<VoiceSelfCheckService>());

        var result = await service.CheckAsync();

        Assert.Equal("LocalSapi", result.EffectiveProvider);
        Assert.Equal(3, result.LangCoverage.Count);
        Assert.NotNull(result.InstalledVoices);
    }

    [Fact]
    public async Task VoiceConflictPolicy_DirtyValue_WarnsOncePerTerminal_WithTerminalCodeAndRawValue()
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync("Console");
        await AddTerminalAsync(db, "SCR-DIRTY-01", "Interrupt");

        await using var context = db.CreateContext();
        var service = CreateService(context, CreateRegistry("Console", "LocalSapi"), ZhAndEnVoices);

        var result = await service.CheckAsync();

        var item = Assert.Single(result.Items, x => x.Code == "VOICE_CONFLICT_POLICY_INVALID");
        Assert.Equal(VoiceSelfCheckSeverities.Warn, item.Severity);
        Assert.Contains("SCR-DIRTY-01", item.Message);
        Assert.Contains("Interrupt", item.Message);
    }

    [Fact]
    public async Task VoiceConflictPolicy_DirtyValuesOnMultipleTerminals_WarnPerTerminal()
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync("Console");
        await AddTerminalAsync(db, "SCR-DIRTY-01", "Interrupt");
        await AddTerminalAsync(db, "SCR-DIRTY-02", "Both");
        await AddTerminalAsync(db, "SCR-OK-01", "Preempt");

        await using var context = db.CreateContext();
        var service = CreateService(context, CreateRegistry("Console", "LocalSapi"), ZhAndEnVoices);

        var result = await service.CheckAsync();

        var items = result.Items.Where(x => x.Code == "VOICE_CONFLICT_POLICY_INVALID").ToArray();
        Assert.Equal(2, items.Length);
        Assert.All(items, x => Assert.Equal(VoiceSelfCheckSeverities.Warn, x.Severity));
        Assert.Contains(items, x => x.Message.Contains("SCR-DIRTY-01") && x.Message.Contains("Interrupt"));
        Assert.Contains(items, x => x.Message.Contains("SCR-DIRTY-02") && x.Message.Contains("Both"));
        Assert.DoesNotContain(items, x => x.Message.Contains("SCR-OK-01"));
    }

    [Theory]
    [InlineData("Queue")]
    [InlineData("Preempt")]
    [InlineData(" preempt ")]
    [InlineData("queue")]
    public async Task VoiceConflictPolicy_ValidValues_ProduceNoItems(string raw)
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync("Console");
        await AddTerminalAsync(db, "SCR-OK-01", raw);

        await using var context = db.CreateContext();
        var service = CreateService(context, CreateRegistry("Console", "LocalSapi"), ZhAndEnVoices);

        var result = await service.CheckAsync();

        Assert.DoesNotContain(result.Items, x => x.Code == "VOICE_CONFLICT_POLICY_INVALID");
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task VoiceConflictPolicy_SoftDeletedTerminal_IsIgnored()
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync("Console");
        await AddTerminalAsync(db, "SCR-DELETED-01", "Interrupt", isDeleted: true);

        await using var context = db.CreateContext();
        var service = CreateService(context, CreateRegistry("Console", "LocalSapi"), ZhAndEnVoices);

        var result = await service.CheckAsync();

        Assert.DoesNotContain(result.Items, x => x.Code == "VOICE_CONFLICT_POLICY_INVALID");
        Assert.Empty(result.Items);
    }

    [Fact]
    public void VoiceSelfCheckResult_FieldSet_IsUnchanged_ByConflictPolicySelfCheck()
    {
        // B40：自检新增 VOICE_CONFLICT_POLICY_INVALID 但 VoiceSelfCheckResult 字段集不变
        var propertyNames = typeof(VoiceSelfCheckResult).GetProperties().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(
            new[]
            {
                "ActiveProvider",
                "CooldownSeconds",
                "EffectiveProvider",
                "EffectiveTargetTerminalId",
                "InstalledVoices",
                "Items",
                "LangCoverage",
                "QuietHoursValid",
                "VoiceOutput",
                "VoiceTerminalId",
            },
            propertyNames);
    }

    private static async Task AddTerminalAsync(VoiceTestDb db, string terminalCode, string voiceConflictPolicy, bool isDeleted = false)
    {
        await using var context = db.CreateContext();
        context.TerminalConfigs.Add(new TerminalConfig
        {
            Uid = Guid.NewGuid(),
            StoreId = "S-VOICE",
            TerminalCode = terminalCode,
            TerminalName = "测试屏" + terminalCode,
            TerminalType = TerminalType.Station,
            BaseGroupMode = "TableMode",
            DefaultView = "BaseGroupView",
            CurrentLang = "zh-CN",
            PageSize = 20,
            ItemView_DetailMode = "SinglePortion",
            ItemView_SortMode = "TableFirst",
            SingleView_SortMode = "WaitDuration",
            TableView_SortMode = "TableOrder",
            CardSize = "S",
            DishSortMode = "OrderSeq",
            PaneLayout = "Single",
            EnableOperate = true,
            IsEnabled = true,
            EnableCall = true,
            EnableVoice = true,
            CallRepeatCount = 1,
            ConfigVersion = 1,
            VoiceConflictPolicy = voiceConflictPolicy,
            CreatedAt = VoiceTestData.Now,
            UpdatedAt = VoiceTestData.Now,
            IsDeleted = isDeleted,
        });
        await context.SaveChangesAsync();
    }

    private static TtsProviderRegistry CreateRegistry(params string[] names)
        => new(names.Select(name => (ITtsProvider)new RecordingTtsSynthesizer(name)));

    private static VoiceSelfCheckService CreateService(
        Kds.Infrastructure.Persistence.KdsDbContext context,
        TtsProviderRegistry registry,
        IReadOnlyList<VoiceInstalledVoice> voices)
        => new(context, registry, () => voices, new ListLogger<VoiceSelfCheckService>());

    private static async Task<VoiceTestDb> CreateDbAsync()
    {
        var db = new VoiceTestDb();
        await db.InitializeAsync();
        return db;
    }
}
