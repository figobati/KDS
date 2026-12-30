namespace Kds.Infrastructure.Voice;

using Kds.Core.Ports.Voice;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

/// <summary>
/// 语音叫号基础设施装配（设计 <c>docs/Design/voice-call.md</c> §3.2 DI 注册）。
/// </summary>
/// <remarks>
/// 注册内容：<c>ITtsProvider</c>（<see cref="ConsoleTtsProvider"/> + <see cref="LocalSapiTtsProvider"/>）、
/// <see cref="TtsProviderRegistry"/>、<see cref="VoiceOptions"/>（绑定 <c>Kds:Voice</c>）、<see cref="VoiceCallQueue"/>（有界 Channel）、
/// <see cref="VoiceDispatchService"/>（单消费者 <c>BackgroundService</c>）、<see cref="VoiceSelfCheckService"/>（scoped）。
/// <para><c>VoiceTemplateCache</c>（模板缓存 §4.5）已在此注册；不在本卡：<c>CallService</c> / <c>VoiceTemplateAdminService</c>（属于 Kds.Api 的叫号/模板卡）。</para>
/// </remarks>
public static class VoiceServiceCollectionExtensions
{
    /// <summary>注册语音叫号服务（TTS 提供者 + 注册表 + 队列 + 派发 + 自检）。</summary>
    /// <param name="services">服务集合。</param>
    /// <param name="configuration">宿主配置（读 <c>Kds:Voice</c> 节；<see langword="null"/> → 全部缺省）。</param>
    /// <returns>同一个服务集合（便于链式调用）。</returns>
    public static IServiceCollection AddKdsVoice(this IServiceCollection services, IConfiguration? configuration = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton(VoiceOptions.FromConfiguration(configuration));
        services.AddSingleton<ITtsProvider, ConsoleTtsProvider>();
        // LocalSapi 同时以具体类型注册（VoiceSelfCheckService 读已装语音清单用），ITtsProvider 枚举里仍是同一个单例
        services.AddSingleton<LocalSapiTtsProvider>();
        services.AddSingleton<ITtsProvider>(provider => provider.GetRequiredService<LocalSapiTtsProvider>());
        // LocalSapi 同时实现 ITtsSynthesizer（设计 voice-screen-playback §4.2 S5）：合成端口与出声端口共用同一单例
        services.AddSingleton<ITtsSynthesizer>(provider => provider.GetRequiredService<LocalSapiTtsProvider>());
        // 美团 TTS（语音-美团卡 t_ae0b8bc7）：只实现 ITtsSynthesizer（Screen 模式合成；Master 模式 NoTts）；
        // 配置 Kds:Voice:Meituan + 环境变量 KDS_VOICE_MEITUAN_SECRET（D15：密钥不进 DB/日志/响应）
        services.AddSingleton(MeituanTtsOptions.FromConfiguration(configuration));
        services.AddSingleton<MeituanTtsProvider>();
        services.AddSingleton<ITtsSynthesizer>(provider => provider.GetRequiredService<MeituanTtsProvider>());
        services.AddSingleton<TtsProviderRegistry>();
        services.AddSingleton<VoiceCallQueue>();
        services.AddSingleton<VoiceTemplateCache>();
        // 屏端播放通道（设计 voice-screen-playback §4.6）：音频内存缓存 + 回执跟踪器（均 singleton，纯内存，无 DB 无磁盘）；
        // TimeProvider 已由宿主注册（KdsApiHost）时沿用，否则用系统时钟；在线/推送端口缺省兜底（真实实现在 Kds.Api 注册）
        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton(provider => new VoiceAudioCache(provider.GetRequiredService<VoiceOptions>(), provider.GetService<TimeProvider>()));
        services.AddSingleton(provider => new VoiceAckTracker(provider.GetService<TimeProvider>()));
        services.TryAddSingleton<IVoiceScreenPresence, NullVoiceScreenPresence>();
        services.TryAddSingleton<IVoicePlayPublisher, NullVoicePlayPublisher>();
        services.AddHostedService<VoiceDispatchService>();
        services.AddScoped<VoiceSelfCheckService>();
        return services;
    }
}
