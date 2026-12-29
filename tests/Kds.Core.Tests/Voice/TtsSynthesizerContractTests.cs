namespace Kds.Core.Tests.Voice;

using System.Reflection;
using Kds.Core.Ports.Voice;
using Xunit;

/// <summary>
/// <c>ITtsSynthesizer</c> / <c>TtsAudio</c> 契约（设计 <c>docs/Design/voice-screen-playback.md</c> §4.2）：
/// 形状与命名空间锁死；不改 <c>ITtsProvider</c> 一字（S5 的「不改 SpeakAsync 语义」）。
/// </summary>
public sealed class TtsSynthesizerContractTests
{
    [Fact]
    public void TtsAudio_IsSealedRecord_InKdsCorePortsVoice_WithPositionalOrderContentTypeBytesDurationMsProviderName()
    {
        var type = typeof(TtsAudio);

        Assert.Equal("Kds.Core.Ports.Voice", type.Namespace);
        Assert.True(type.IsSealed);
        Assert.True(typeof(TtsAudio).IsAssignableTo(typeof(TtsAudio)));
        // record 特征：编译器生成的 EqualityContract 属性
        Assert.NotNull(type.GetProperty("EqualityContract", BindingFlags.Instance | BindingFlags.NonPublic));

        var constructor = Assert.Single(type.GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        var parameters = constructor.GetParameters();
        Assert.Equal(
            ["ContentType", "Bytes", "DurationMs", "ProviderName"],
            parameters.Select(parameter => parameter.Name!).ToArray());
        Assert.Equal(
            [typeof(string), typeof(byte[]), typeof(int), typeof(string)],
            parameters.Select(parameter => parameter.ParameterType).ToArray());

        var bytes = new byte[] { 1, 2, 3 };
        var audio = new TtsAudio("audio/wav", bytes, 3184, "LocalSapi");
        Assert.Equal("audio/wav", audio.ContentType);
        Assert.Equal(bytes, audio.Bytes);
        Assert.Equal(3184, audio.DurationMs);
        Assert.Equal("LocalSapi", audio.ProviderName);

        // record：值相等（byte[] 按引用比较，与 C# record 语义一致）+ with 拷贝
        Assert.Equal(audio, new TtsAudio("audio/wav", bytes, 3184, "LocalSapi"));
        Assert.Equal(3184, audio.DurationMs);
        Assert.Equal(0, (audio with { DurationMs = 0 }).DurationMs);
        Assert.Equal(3184, audio.DurationMs);
    }

    [Fact]
    public void TtsAudio_AllProperties_AreInitOnly()
    {
        foreach (var property in typeof(TtsAudio).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var setter = property.SetMethod;
            if (setter is null)
            {
                continue;
            }

            var initOnly = setter.ReturnParameter.GetRequiredCustomModifiers()
                .Any(modifier => modifier.FullName == "System.Runtime.CompilerServices.IsExternalInit");
            Assert.True(initOnly, $"{property.Name} 必须是 init-only");
        }
    }

    [Fact]
    public void ITtsSynthesizer_HasName_AndSynthesizeAsync_ReturningTaskTtsAudio_WithRequestAndToken()
    {
        var type = typeof(ITtsSynthesizer);

        Assert.Equal("Kds.Core.Ports.Voice", type.Namespace);
        Assert.True(type.IsInterface);

        var nameProperty = type.GetProperty("Name", BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(nameProperty);
        Assert.Equal(typeof(string), nameProperty!.PropertyType);
        Assert.Null(nameProperty.SetMethod);
        Assert.Equal("LocalSapi", nameProperty.GetMethod!.Invoke(new StubSynthesizer("LocalSapi"), null));

        var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(method => !method.IsSpecialName)
            .ToArray();
        var synthesize = Assert.Single(methods);
        Assert.Equal("SynthesizeAsync", synthesize.Name);
        Assert.Equal(typeof(Task<TtsAudio>), synthesize.ReturnType);
        var parameters = synthesize.GetParameters();
        Assert.Equal(2, parameters.Length);
        Assert.Equal(typeof(TtsRequest), parameters[0].ParameterType);
        Assert.Equal("req", parameters[0].Name);
        Assert.Equal(typeof(CancellationToken), parameters[1].ParameterType);
        Assert.Equal("ct", parameters[1].Name);
    }

    [Fact]
    public void ITtsProvider_IsUnchanged_StillOnlyNameAndSpeakAsync()
    {
        // 本卡边界：不改 ITtsProvider 一字
        var methods = typeof(ITtsProvider).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(method => !method.IsSpecialName)
            .ToArray();
        var speak = Assert.Single(methods);
        Assert.Equal("SpeakAsync", speak.Name);
        Assert.Equal(typeof(Task<bool>), speak.ReturnType);
        Assert.Equal(
            [typeof(string)],
            typeof(ITtsProvider).GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Select(property => property.PropertyType)
                .ToArray());
    }

    [Fact]
    public void ContractAssembly_StaysPure_NoSpeechOrEfReferences()
    {
        var referenced = typeof(ITtsSynthesizer).Assembly.GetReferencedAssemblies().Select(name => name.Name).ToArray();
        Assert.DoesNotContain(referenced, name => name is not null && name.StartsWith("System.Speech", StringComparison.Ordinal));
        Assert.DoesNotContain(referenced, name => name is not null && name.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal));
    }

    private sealed class StubSynthesizer(string name) : ITtsSynthesizer
    {
        public string Name { get; } = name;

        public Task<TtsAudio> SynthesizeAsync(TtsRequest req, CancellationToken ct)
            => Task.FromResult(new TtsAudio("audio/wav", [], 0, Name));
    }
}
