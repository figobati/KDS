namespace Kds.Infrastructure.Tests.Voice;

using System.Reflection;
using Kds.Core.Ports.Voice;
using Kds.Infrastructure.Voice;
using Xunit;

/// <summary>
/// <c>ITtsProvider</c> / <c>TtsRequest</c> 契约（设计 <c>docs/Design/voice-call.md</c> §3.1）：
/// 形状与默认值锁死，T1–T5 的约定在各自行为单测里逐条对应（本类检查「契约本身」不被改形）。
/// </summary>
public sealed class TtsContractTests
{
    [Fact]
    public void TtsRequest_Defaults_MatchDesign_Volume100_Rate0_OutputDeviceNull_CallLogUidNull()
    {
        var request = new TtsRequest("A05桌，菜品已好", "zh-CN");

        Assert.Equal("A05桌，菜品已好", request.Text);
        Assert.Equal("zh-CN", request.Lang);
        Assert.Equal(100, request.Volume);
        Assert.Equal(0, request.Rate);
        Assert.Null(request.OutputDevice);
        Assert.Null(request.CallLogUid);
    }

    [Fact]
    public void TtsRequest_PositionalOrder_IsTextLangVolumeRateOutputDeviceCallLogUid()
    {
        var callLogUid = Guid.NewGuid();

        var request = new TtsRequest("A05桌", "en-US", 80, -3, "KitchenSpeaker", callLogUid);

        Assert.Equal("A05桌", request.Text);
        Assert.Equal("en-US", request.Lang);
        Assert.Equal(80, request.Volume);
        Assert.Equal(-3, request.Rate);
        Assert.Equal("KitchenSpeaker", request.OutputDevice);
        Assert.Equal(callLogUid, request.CallLogUid);
    }

    [Fact]
    public void TtsRequest_IsImmutableRecord_WithExpressionCopiesWithoutTouchingOriginal()
    {
        var original = new TtsRequest("A05桌", "zh-CN");

        var copy = original with { Volume = 50, Rate = 5 };

        Assert.Equal(100, original.Volume);
        Assert.Equal(0, original.Rate);
        Assert.Equal(50, copy.Volume);
        Assert.Equal(5, copy.Rate);
        Assert.NotSame(original, copy);
        Assert.Equal(original, new TtsRequest("A05桌", "zh-CN"));

        // 所有属性 init-only（T2：实现无法在收到后改写请求）
        foreach (var property in typeof(TtsRequest).GetProperties(BindingFlags.Public | BindingFlags.Instance))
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
    public void ITtsProvider_HasNameAndSpeakAsync_ReturningTaskBool_WithRequestAndToken()
    {
        var type = typeof(ITtsProvider);

        Assert.Equal("Kds.Core.Ports.Voice", type.Namespace);
        Assert.True(type.IsInterface);

        var nameProperty = type.GetProperty("Name", BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(nameProperty);
        Assert.Equal(typeof(string), nameProperty!.PropertyType);
        Assert.Null(nameProperty.SetMethod);
        Assert.Equal("X", nameProperty.GetMethod!.Invoke(new StubProvider("X"), null));

        var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(method => !method.IsSpecialName)
            .ToArray();
        var speak = Assert.Single(methods);
        Assert.Equal("SpeakAsync", speak.Name);
        Assert.Equal(typeof(Task<bool>), speak.ReturnType);
        var parameters = speak.GetParameters();
        Assert.Equal(2, parameters.Length);
        Assert.Equal(typeof(TtsRequest), parameters[0].ParameterType);
        Assert.Equal("req", parameters[0].Name);
        Assert.Equal(typeof(CancellationToken), parameters[1].ParameterType);
        Assert.Equal("ct", parameters[1].Name);
    }

    [Fact]
    public void T2_TtsRequest_CarriesNoConfigurationOrDatabaseState_ContractAssemblyStaysPure()
    {
        // 契约程序集不依赖 System.Speech / EF / 任何驱动（纯契约零依赖）
        var referenced = typeof(ITtsProvider).Assembly.GetReferencedAssemblies().Select(name => name.Name).ToArray();
        Assert.DoesNotContain(referenced, name => name is not null && name.StartsWith("System.Speech", StringComparison.Ordinal));
        Assert.DoesNotContain(referenced, name => name is not null && name.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal));

        // T2：实现不得再读 DB/配置 —— 两个 Provider 的公开构造函数都不依赖 DbContext / IConfiguration
        foreach (var providerType in new[] { typeof(ConsoleTtsProvider), typeof(LocalSapiTtsProvider) })
        {
            foreach (var constructor in providerType.GetConstructors())
            {
                var parameterTypes = constructor.GetParameters().Select(parameter => parameter.ParameterType).ToArray();
                Assert.DoesNotContain(typeof(Kds.Infrastructure.Persistence.KdsDbContext), parameterTypes);
                Assert.DoesNotContain(typeof(Microsoft.Extensions.Configuration.IConfiguration), parameterTypes);
            }
        }
    }

    private sealed class StubProvider(string name) : ITtsProvider
    {
        public string Name { get; } = name;

        public Task<bool> SpeakAsync(TtsRequest req, CancellationToken ct) => Task.FromResult(true);
    }
}
