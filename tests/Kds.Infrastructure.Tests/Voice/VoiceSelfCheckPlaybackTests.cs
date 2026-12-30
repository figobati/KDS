namespace Kds.Infrastructure.Tests.Voice;

using Kds.Core.Domain.Enums;
using Kds.Core.Ports.Voice;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Voice;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 语音播报-卡5（设计 <c>docs/Design/voice-screen-playback.md</c> §4.14 / V10）：
/// <see cref="VoiceSelfCheckService"/> 6 条新条目（每条 1 正 1 反）与 <c>VoiceSelfCheckResult</c> 3 字段。
/// </summary>
public sealed class VoiceSelfCheckPlaybackTests
{
    private static readonly VoiceInstalledVoice[] ZhAndEnVoices =
    [
        new("Microsoft Huihui Desktop", "zh-CN", true),
        new("Microsoft Zira Desktop", "en-US", true),
    ];

    // ── ① Error VOICE_OUTPUT_INVALID ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Invalid_VoiceOutput_is_Error_while_valid_values_are_silent()
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync("Console");
        await UpdateStoreAsync(db, store => store.VoiceOutput = "both");
        var uid = Guid.NewGuid();

        await using (var context = db.CreateContext())
        {
            var invalid = await CreateService(context, CreateSynthesizerRegistry("Console"), ZhAndEnVoices).CheckAsync();
            var error = Assert.Single(invalid.Items, item => item.Code == "VOICE_OUTPUT_INVALID");
            Assert.Equal(VoiceSelfCheckSeverities.Error, error.Severity);
            Assert.Equal("Screen", invalid.VoiceOutput); // 脏值按 Screen 跑
            Assert.Null(invalid.VoiceTerminalId);
            Assert.Null(invalid.EffectiveTargetTerminalId);
        }

        // 合法值（含大小写/空白）不报
        foreach (var raw in new[] { "Screen", "screen", "  MASTER " })
        {
            await UpdateStoreAsync(db, store => store.VoiceOutput = raw);
            await using var context = db.CreateContext();
            var result = await CreateService(context, CreateSynthesizerRegistry("Console"), ZhAndEnVoices).CheckAsync();
            Assert.DoesNotContain(result.Items, item => item.Code == "VOICE_OUTPUT_INVALID");
        }
    }

    // ── ② Warn VOICE_TERMINAL_NOT_FOUND ───────────────────────────────────────────────────────────

    [Fact]
    public async Task VoiceTerminalId_missing_or_soft_deleted_warns_NOT_FOUND_but_existing_is_silent()
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync("LocalSapi");
        var missing = Guid.NewGuid();
        await UpdateStoreAsync(db, store => store.VoiceTerminalId = missing);

        // 正：未知 guid → Warn
        await using (var context = db.CreateContext())
        {
            var warn = await CreateService(context, CreateSynthesizerRegistry("LocalSapi"), ZhAndEnVoices).CheckAsync();
            var item = Assert.Single(warn.Items, i => i.Code == "VOICE_TERMINAL_NOT_FOUND");
            Assert.Equal(VoiceSelfCheckSeverities.Warn, item.Severity);
            Assert.Equal(missing, warn.VoiceTerminalId);
            Assert.Equal(missing, warn.EffectiveTargetTerminalId);
        }

        // 正：软删（IsDeleted=true）同口径 → Warn NOT_FOUND
        var deleted = Guid.NewGuid();
        await AddTerminalAsync(db, deleted, isDeleted: true);
        await UpdateStoreAsync(db, store => store.VoiceTerminalId = deleted);
        await using (var context = db.CreateContext())
        {
            var warn = await CreateService(context, CreateSynthesizerRegistry("LocalSapi"), ZhAndEnVoices).CheckAsync();
            Assert.Contains(warn.Items, i => i.Code == "VOICE_TERMINAL_NOT_FOUND" && i.Severity == VoiceSelfCheckSeverities.Warn);
        }

        // 反：存在且未软删、启用、有声、在线 → 无 NOT_FOUND
        var healthy = Guid.NewGuid();
        await AddTerminalAsync(db, healthy);
        await UpdateStoreAsync(db, store => store.VoiceTerminalId = healthy);
        var presence = new FakeVoiceScreenPresence();
        presence.SetOnline(healthy);
        await using (var context = db.CreateContext())
        {
            var ok = await CreateService(context, CreateSynthesizerRegistry("LocalSapi"), ZhAndEnVoices, presence).CheckAsync();
            Assert.DoesNotContain(ok.Items, i => i.Code == "VOICE_TERMINAL_NOT_FOUND");
        }
    }

    // ── ③ Warn VOICE_TERMINAL_DISABLED ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Disabled_voice_terminal_warns_DISABLED_and_enabled_is_silent()
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync("LocalSapi");
        var terminalId = Guid.NewGuid();
        await AddTerminalAsync(db, terminalId, isEnabled: false);
        await UpdateStoreAsync(db, store => store.VoiceTerminalId = terminalId);
        var presence = new FakeVoiceScreenPresence();
        presence.SetOnline(terminalId);

        await using (var context = db.CreateContext())
        {
            var disabled = await CreateService(context, CreateSynthesizerRegistry("LocalSapi"), ZhAndEnVoices, presence).CheckAsync();
            var warn = Assert.Single(disabled.Items, i => i.Code == "VOICE_TERMINAL_DISABLED");
            Assert.Equal(VoiceSelfCheckSeverities.Warn, warn.Severity);
            Assert.DoesNotContain(disabled.Items, i => i.Code == "VOICE_TERMINAL_MUTED");
        }

        await using (var context = db.CreateContext())
        {
            var row = await context.TerminalConfigs.SingleAsync(x => x.Uid == terminalId);
            row.IsEnabled = true;
            await context.SaveChangesAsync();
        }

        await using (var context = db.CreateContext())
        {
            var ok = await CreateService(context, CreateSynthesizerRegistry("LocalSapi"), ZhAndEnVoices, presence).CheckAsync();
            Assert.DoesNotContain(ok.Items, i => i.Code == "VOICE_TERMINAL_DISABLED");
        }
    }

    // ── ④ Warn VOICE_TERMINAL_MUTED ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Muted_voice_terminal_warns_MUTED_and_unmuted_is_silent()
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync("LocalSapi");
        var terminalId = Guid.NewGuid();
        await AddTerminalAsync(db, terminalId, enableVoice: false);
        await UpdateStoreAsync(db, store => store.VoiceTerminalId = terminalId);
        var presence = new FakeVoiceScreenPresence();
        presence.SetOnline(terminalId);

        await using (var context = db.CreateContext())
        {
            var muted = await CreateService(context, CreateSynthesizerRegistry("LocalSapi"), ZhAndEnVoices, presence).CheckAsync();
            var warn = Assert.Single(muted.Items, i => i.Code == "VOICE_TERMINAL_MUTED");
            Assert.Equal(VoiceSelfCheckSeverities.Warn, warn.Severity);
        }

        await using (var context = db.CreateContext())
        {
            var row = await context.TerminalConfigs.SingleAsync(x => x.Uid == terminalId);
            row.EnableVoice = true;
            await context.SaveChangesAsync();
        }

        await using (var context = db.CreateContext())
        {
            var ok = await CreateService(context, CreateSynthesizerRegistry("LocalSapi"), ZhAndEnVoices, presence).CheckAsync();
            Assert.DoesNotContain(ok.Items, i => i.Code == "VOICE_TERMINAL_MUTED");
        }
    }

    // ── ⑤ Info VOICE_TERMINAL_OFFLINE ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Offline_voice_terminal_reports_Info_and_online_is_silent()
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync("LocalSapi");
        var terminalId = Guid.NewGuid();
        await AddTerminalAsync(db, terminalId);
        await UpdateStoreAsync(db, store => store.VoiceTerminalId = terminalId);

        var presence = new FakeVoiceScreenPresence(); // 默认离线
        await using (var context = db.CreateContext())
        {
            var offline = await CreateService(context, CreateSynthesizerRegistry("LocalSapi"), ZhAndEnVoices, presence).CheckAsync();
            var info = Assert.Single(offline.Items, i => i.Code == "VOICE_TERMINAL_OFFLINE");
            Assert.Equal(VoiceSelfCheckSeverities.Info, info.Severity);
        }

        presence.SetOnline(terminalId);
        await using (var context = db.CreateContext())
        {
            var online = await CreateService(context, CreateSynthesizerRegistry("LocalSapi"), ZhAndEnVoices, presence).CheckAsync();
            Assert.DoesNotContain(online.Items, i => i.Code == "VOICE_TERMINAL_OFFLINE");
        }
    }

    // ── ⑥ Warn VOICE_SYNTH_NOT_SUPPORTED:{name} ───────────────────────────────────────────────────

    [Fact]
    public async Task Screen_mode_registered_provider_without_synthesizer_warns_SYNTH_NOT_SUPPORTED()
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync("CustomSynthless");
        var nonSynthRegistry = new TtsProviderRegistry([new RecordingTtsProvider("CustomSynthless")]);

        await using (var context = db.CreateContext())
        {
            var result = await CreateService(context, nonSynthRegistry, ZhAndEnVoices).CheckAsync();
            var warn = Assert.Single(result.Items, i => i.Code == "VOICE_SYNTH_NOT_SUPPORTED:CustomSynthless");
            Assert.Equal(VoiceSelfCheckSeverities.Warn, warn.Severity);
        }

        // 反：同一名字的实现实现 ITtsSynthesizer → 不告警
        var synthRegistry = new TtsProviderRegistry([new RecordingTtsSynthesizer("CustomSynthless")]);
        await using (var context = db.CreateContext())
        {
            var ok = await CreateService(context, synthRegistry, ZhAndEnVoices).CheckAsync();
            Assert.DoesNotContain(ok.Items, i => i.Code.StartsWith("VOICE_SYNTH_NOT_SUPPORTED:", StringComparison.Ordinal));
        }

        // 反：Master 模式不要求合成能力 → 不告警
        await UpdateStoreAsync(db, store => store.VoiceOutput = "Master");
        await using (var context = db.CreateContext())
        {
            var master = await CreateService(context, nonSynthRegistry, ZhAndEnVoices).CheckAsync();
            Assert.DoesNotContain(master.Items, i => i.Code.StartsWith("VOICE_SYNTH_NOT_SUPPORTED:", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Console_provider_in_screen_mode_does_not_raise_SYNTH_NOT_SUPPORTED()
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync("Console");
        var registry = new TtsProviderRegistry([new RecordingTtsProvider("Console")]);

        await using var context = db.CreateContext();
        var result = await CreateService(context, registry, ZhAndEnVoices).CheckAsync();
        Assert.DoesNotContain(result.Items, i => i.Code.StartsWith("VOICE_SYNTH_NOT_SUPPORTED:", StringComparison.Ordinal));
        Assert.Equal(TtsProviderRegistry.NoneProvider, result.EffectiveProvider);
    }

    // ── 仅合成器实现（Meituan）：Screen 生效；Master 模式 NoTts（语音-美团卡 t_ae0b8bc7）────────────────────

    [Fact]
    public async Task Meituan_synthesizer_only_is_effective_in_Screen_mode_and_none_in_Master_mode_without_warnings()
    {
        using var db = await CreateDbAsync();
        await db.AddStoreConfigAsync("Meituan");
        var registry = new TtsProviderRegistry([new RecordingTtsProvider("Console")], [new SynthesizerOnlyTts("Meituan")]);

        // Screen（默认）：EffectiveProvider = Meituan，既不是未注册也不是未实现合成器
        await using (var context = db.CreateContext())
        {
            var result = await CreateService(context, registry, ZhAndEnVoices).CheckAsync();
            Assert.Equal("Meituan", result.ActiveProvider);
            Assert.Equal("Meituan", result.EffectiveProvider);
            Assert.Equal("Screen", result.VoiceOutput);
            Assert.DoesNotContain(result.Items, i => i.Code.StartsWith("TTS_PROVIDER_NOT_IMPLEMENTED:", StringComparison.Ordinal));
            Assert.DoesNotContain(result.Items, i => i.Code.StartsWith("VOICE_SYNTH_NOT_SUPPORTED:", StringComparison.Ordinal));
        }

        // Master：Meituan 不实现 ITtsProvider → EffectiveProvider = None（Master 模式会 NoTts），但不算未注册
        await UpdateStoreAsync(db, store => store.VoiceOutput = "Master");
        await using (var context = db.CreateContext())
        {
            var result = await CreateService(context, registry, ZhAndEnVoices).CheckAsync();
            Assert.Equal("Meituan", result.ActiveProvider);
            Assert.Equal("Master", result.VoiceOutput);
            Assert.Equal(TtsProviderRegistry.NoneProvider, result.EffectiveProvider);
            Assert.DoesNotContain(result.Items, i => i.Code.StartsWith("TTS_PROVIDER_NOT_IMPLEMENTED:", StringComparison.Ordinal));
        }
    }

    // ── 夹具 ───────────────────────────────────────────────────────────────────────────────────────

    private static TtsProviderRegistry CreateSynthesizerRegistry(params string[] names)
        => new(names.Select(name => (ITtsProvider)new RecordingTtsSynthesizer(name)));

    private static VoiceSelfCheckService CreateService(
        Kds.Infrastructure.Persistence.KdsDbContext context,
        TtsProviderRegistry registry,
        IReadOnlyList<VoiceInstalledVoice> voices,
        IVoiceScreenPresence? presence = null)
        => new(context, registry, () => voices, new ListLogger<VoiceSelfCheckService>(), presence);

    private static async Task<VoiceTestDb> CreateDbAsync()
    {
        var db = new VoiceTestDb();
        await db.InitializeAsync();
        return db;
    }

    private static async Task UpdateStoreAsync(VoiceTestDb db, Action<StoreConfig> mutate)
    {
        await using var context = db.CreateContext();
        var store = await context.StoreConfigs.OrderBy(x => x.Uid).FirstAsync();
        mutate(store);
        await context.SaveChangesAsync();
    }

    private static async Task AddTerminalAsync(
        VoiceTestDb db,
        Guid uid,
        bool isEnabled = true,
        bool enableVoice = true,
        bool isDeleted = false)
    {
        await using var context = db.CreateContext();
        context.TerminalConfigs.Add(new TerminalConfig
        {
            Uid = uid,
            StoreId = "S-VOICE",
            TerminalCode = "T-" + uid.ToString("N"),
            TerminalName = "测试屏",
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
            IsEnabled = isEnabled,
            EnableCall = true,
            EnableVoice = enableVoice,
            CallRepeatCount = 1,
            ConfigVersion = 1,
            CreatedAt = VoiceTestData.Now,
            UpdatedAt = VoiceTestData.Now,
            IsDeleted = isDeleted,
        });
        await context.SaveChangesAsync();
    }
}
