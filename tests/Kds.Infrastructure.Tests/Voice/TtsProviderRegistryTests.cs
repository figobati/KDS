namespace Kds.Infrastructure.Tests.Voice;

using Kds.Core.Ports.Voice;
using Kds.Infrastructure.Voice;
using Xunit;

/// <summary>
/// <see cref="TtsProviderRegistry"/>（设计 §3.2 / §5.3）：<c>IEnumerable&lt;ITtsProvider&gt;</c> → 字典 OrdinalIgnoreCase；
/// 可派发口径：Console / 未注册 / 未识别 → 不派发（<c>NoTts</c>）。
/// </summary>
public sealed class TtsProviderRegistryTests
{
    [Fact]
    public void Find_IsCaseInsensitive_AndReturnsNullForUnknownNullOrEmpty()
    {
        var console = new RecordingTtsProvider("Console");
        var sapi = new RecordingTtsProvider("LocalSapi");
        var registry = new TtsProviderRegistry([console, sapi]);

        Assert.Same(console, registry.Find("Console"));
        Assert.Same(console, registry.Find("CONSOLE"));
        Assert.Same(console, registry.Find("console"));
        Assert.Same(sapi, registry.Find("localsapi"));
        Assert.Same(sapi, registry.Find("LocalSapi"));
        Assert.Null(registry.Find("Http"));
        Assert.Null(registry.Find("Unknown"));
        Assert.Null(registry.Find(null));
        Assert.Null(registry.Find(string.Empty));
        Assert.Null(registry.Find(" LocalSapi "));

        Assert.True(registry.TryGet("localsapi", out var found));
        Assert.Same(sapi, found);
        Assert.False(registry.TryGet("CustomWebhook", out _));
        Assert.False(registry.TryGet(null, out _));
    }

    [Fact]
    public void Names_AndProviders_ExposeAllRegistered()
    {
        var registry = new TtsProviderRegistry([new RecordingTtsProvider("Console"), new RecordingTtsProvider("LocalSapi")]);

        Assert.Equal(["Console", "LocalSapi"], registry.Names);
        Assert.Equal(2, registry.Providers.Count);
        Assert.True(registry.Providers.ContainsKey("localsapi"));
    }

    [Fact]
    public void DuplicateName_CaseInsensitive_ThrowsArgumentException()
    {
        var ex = Assert.Throws<ArgumentException>(() => new TtsProviderRegistry(
            [new RecordingTtsProvider("LocalSapi"), new RecordingTtsProvider("localsapi")]));

        Assert.Contains("localsapi", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BlankName_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() => new TtsProviderRegistry([new RecordingTtsProvider(" ")]));
    }

    [Fact]
    public void NullElements_AreSkipped()
    {
        var registry = new TtsProviderRegistry([null!, new RecordingTtsProvider("Console")]);

        Assert.Equal(["Console"], registry.Names);
    }

    [Theory]
    [InlineData("LocalSapi", true)]
    [InlineData("localsapi", true)]
    [InlineData("Console", false)]
    [InlineData("console", false)]
    [InlineData("Http", false)]
    [InlineData("CustomWebhook", false)]
    [InlineData("Unknown", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void IsDispatchable_OnlyNonConsoleRegisteredProviders_AreDispatchable(string? name, bool expected)
    {
        var registry = new TtsProviderRegistry([new RecordingTtsProvider("Console"), new RecordingTtsProvider("LocalSapi")]);

        Assert.Equal(expected, registry.IsDispatchable(name));
    }

    [Fact]
    public void ReservedProvider_IsNotDispatchable_UntilAnImplementationIsRegistered()
    {
        var withoutImplementation = new TtsProviderRegistry([new RecordingTtsProvider("Console"), new RecordingTtsProvider("LocalSapi")]);
        Assert.False(withoutImplementation.IsDispatchable("Http"));
        Assert.Equal(TtsProviderRegistry.NoneProvider, withoutImplementation.ResolveEffectiveProvider("Http"));

        var withImplementation = new TtsProviderRegistry([new RecordingTtsProvider("Http")]);
        Assert.True(withImplementation.IsDispatchable("http"));
        Assert.Equal("Http", withImplementation.ResolveEffectiveProvider("http"));
    }

    [Fact]
    public void ResolveEffectiveProvider_ConsoleOrUnregistered_IsNone_LocalSapiIsItself()
    {
        var registry = new TtsProviderRegistry([new RecordingTtsProvider("Console"), new RecordingTtsProvider("LocalSapi")]);

        Assert.Equal("LocalSapi", registry.ResolveEffectiveProvider("LocalSapi"));
        Assert.Equal("LocalSapi", registry.ResolveEffectiveProvider("localsapi"));
        Assert.Equal(TtsProviderRegistry.NoneProvider, registry.ResolveEffectiveProvider("Console"));
        Assert.Equal(TtsProviderRegistry.NoneProvider, registry.ResolveEffectiveProvider("CustomWebhook"));
        Assert.Equal(TtsProviderRegistry.NoneProvider, registry.ResolveEffectiveProvider("Unknown"));
        Assert.Equal(TtsProviderRegistry.NoneProvider, registry.ResolveEffectiveProvider(null));
    }

    // ── 合成器索引（语音-美团卡 t_ae0b8bc7）：Screen 模式只查 ITtsSynthesizer；Master 模式查 ITtsProvider ─────

    [Fact]
    public void SynthesizerOnlyProvider_IsIndexedForScreen_butNotDispatchableInMaster()
    {
        var console = new RecordingTtsProvider("Console");
        var meituan = new SynthOnlyTts("Meituan");
        var registry = new TtsProviderRegistry([console], [meituan]);

        Assert.Same(meituan, registry.FindSynthesizer("Meituan"));
        Assert.Same(meituan, registry.FindSynthesizer("meituan")); // 大小写不敏感
        Assert.Equal(["Meituan"], registry.Synthesizers.Keys);
        Assert.Null(registry.Find("Meituan")); // 不实现 ITtsProvider → Master 模式取不到出声实现
        Assert.False(registry.IsDispatchable("Meituan"));
        Assert.Equal(TtsProviderRegistry.NoneProvider, registry.ResolveEffectiveProvider("Meituan"));
        Assert.Equal(["Console"], registry.Names); // Names 仍是 ITtsProvider 注册名
    }

    [Fact]
    public void ProviderImplementingBothInterfaces_IsIndexedAsSynthesizer_EvenFromSingleArgumentConstructor()
    {
        var localSapi = new RecordingTtsSynthesizer("LocalSapi");
        var registry = new TtsProviderRegistry([new RecordingTtsProvider("Console"), localSapi]);

        Assert.Same(localSapi, registry.Find("LocalSapi"));
        Assert.Same(localSapi, registry.FindSynthesizer("localsapi"));
        Assert.Equal(["LocalSapi"], registry.Synthesizers.Keys);
    }

    [Fact]
    public void SameInstancePassedAsProviderAndSynthesizer_IsNotTreatedAsDuplicate()
    {
        var localSapi = new RecordingTtsSynthesizer("LocalSapi");
        var registry = new TtsProviderRegistry([localSapi], [localSapi]);

        Assert.Same(localSapi, registry.FindSynthesizer("LocalSapi"));
    }

    [Fact]
    public void DuplicateSynthesizerName_DifferentInstances_ThrowsArgumentException()
    {
        var ex = Assert.Throws<ArgumentException>(() => new TtsProviderRegistry(
            [],
            [new SynthOnlyTts("Meituan"), new SynthOnlyTts("meituan")]));

        Assert.Contains("meituan", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BlankSynthesizerName_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() => new TtsProviderRegistry([], [new SynthOnlyTts(" ")]));
    }

    [Fact]
    public void NullSynthesizerElements_AreSkipped()
    {
        var meituan = new SynthOnlyTts("Meituan");
        var registry = new TtsProviderRegistry([], [null!, meituan]);

        Assert.Equal(["Meituan"], registry.Synthesizers.Keys);
    }

    [Fact]
    public void FindSynthesizer_UnknownNullOrEmpty_ReturnsNull()
    {
        var registry = new TtsProviderRegistry([new RecordingTtsProvider("Console")], [new SynthOnlyTts("Meituan")]);

        Assert.Null(registry.FindSynthesizer("Http"));
        Assert.Null(registry.FindSynthesizer("Console"));
        Assert.Null(registry.FindSynthesizer(null));
        Assert.Null(registry.FindSynthesizer(string.Empty));
        Assert.Null(registry.FindSynthesizer(" Meituan "));
    }

    [Fact]
    public void ConsoleNamedSynthesizer_IsNeverIndexed_because_Console_never_synthesizes()
    {
        var registry = new TtsProviderRegistry(
            [new RecordingTtsSynthesizer("Console")],
            [new SynthOnlyTts("Console")]);

        Assert.Null(registry.FindSynthesizer("Console"));
        Assert.Null(registry.FindSynthesizer("console"));
        Assert.Empty(registry.Synthesizers);
        Assert.Equal(TtsProviderRegistry.NoneProvider, registry.ResolveEffectiveProvider("Console"));
    }

    private sealed class SynthOnlyTts(string name) : ITtsSynthesizer
    {
        public string Name { get; } = name;

        public Task<TtsAudio> SynthesizeAsync(TtsRequest req, CancellationToken ct)
            => Task.FromResult(new TtsAudio("audio/wav", [0x52, 0x49, 0x46, 0x46], 0, Name));
    }
}
