namespace Kds.Infrastructure.Voice;

using Kds.Core.Ports.Voice;

/// <summary>
/// TTS 提供者注册表（设计 <c>docs/Design/voice-call.md</c> §3.2）：<c>IEnumerable&lt;ITtsProvider&gt;</c> →
/// <c>Dictionary&lt;string, ITtsProvider&gt;</c>（<see cref="StringComparer.OrdinalIgnoreCase"/>，名字查找大小写不敏感、不裁剪空白）。
/// </summary>
/// <remarks>
/// <para>「可派发（会真正出声）」口径（设计 §5.3 第 4 档）：<see cref="IsDispatchable"/> 对 <b>Console</b>（只记日志）与未注册名字（<c>Http</c>/<c>CustomWebhook</c>/未识别值）
/// 返回 <see langword="false"/> → 叫号写 <c>Skipped/NoTts</c> 不入队；<see cref="ResolveEffectiveProvider"/> 据此给出 <see cref="NoneProvider"/>。</para>
/// <para><b>合成器索引（语音-美团卡 t_ae0b8bc7）</b>：Screen 模式只查 <c>ITtsSynthesizer</c>（<see cref="FindSynthesizer"/>）——
/// 收录两路实现：① <c>ITtsProvider</c> 中同时实现 <c>ITtsSynthesizer</c> 的（<c>LocalSapi</c>）；
/// ② 仅实现 <c>ITtsSynthesizer</c> 的（<c>Meituan</c>，DI 注入 <c>IEnumerable&lt;ITtsSynthesizer&gt;</c>）。
/// 仅合成器实现<b>不进</b> <c>ITtsProvider</c> 索引：Master 模式（本机出声）<see cref="Find"/> 取不到 → <c>NoTts</c>。</para>
/// </remarks>
public sealed class TtsProviderRegistry
{
    /// <summary>「没有会出声的提供者」的占位名（自检 <c>EffectiveProvider</c> 用）。</summary>
    public const string NoneProvider = "None";

    private readonly Dictionary<string, ITtsProvider> _providers;
    private readonly Dictionary<string, ITtsSynthesizer> _synthesizers;

    /// <summary>构造注册表。</summary>
    /// <param name="providers">DI 注入的全部 <c>ITtsProvider</c>（同名重复或空名 → 立即抛，配置错误要早暴露）。</param>
    /// <param name="synthesizers">DI 注入的全部 <c>ITtsSynthesizer</c>（缺省 <see langword="null"/> = 只从 <paramref name="providers"/> 里收实现合成器的；同名不同实例 → 立即抛）。</param>
    public TtsProviderRegistry(
        IEnumerable<ITtsProvider> providers,
        IEnumerable<ITtsSynthesizer>? synthesizers = null)
    {
        ArgumentNullException.ThrowIfNull(providers);

        _providers = new Dictionary<string, ITtsProvider>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in providers)
        {
            if (provider is null)
            {
                continue;
            }

            var name = provider.Name;
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("ITtsProvider.Name 不能为空", nameof(providers));
            }

            if (!_providers.TryAdd(name, provider))
            {
                throw new ArgumentException($"重复注册的 TTS 提供者名：{name}", nameof(providers));
            }
        }

        _synthesizers = new Dictionary<string, ITtsSynthesizer>(StringComparer.OrdinalIgnoreCase);

        // ① ITtsProvider 中同时实现 ITtsSynthesizer 的（如 LocalSapi；单测只传 providers 一个参数时也能索引到）
        foreach (var pair in _providers)
        {
            if (pair.Value is ITtsSynthesizer synthesizer && IsSynthesizable(pair.Key))
            {
                _synthesizers.TryAdd(pair.Key, synthesizer);
            }
        }

        // ② 仅实现 ITtsSynthesizer 的（如 Meituan；DI 的 IEnumerable<ITtsSynthesizer> 注入）
        if (synthesizers is null)
        {
            return;
        }

        foreach (var synthesizer in synthesizers)
        {
            if (synthesizer is null)
            {
                continue;
            }

            var name = synthesizer.Name;
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("ITtsSynthesizer.Name 不能为空", nameof(synthesizers));
            }

            if (!IsSynthesizable(name))
            {
                // Console 只记日志（D14）：从不合成/出声，即便被误注册为合成器也不进索引
                continue;
            }

            if (_synthesizers.TryGetValue(name, out var existing))
            {
                if (ReferenceEquals(existing, synthesizer))
                {
                    // LocalSapi 同时注册为 ITtsProvider 与 ITtsSynthesizer（DI 同一单例）：不算重复
                    continue;
                }

                throw new ArgumentException($"重复注册的 TTS 合成器名：{name}", nameof(synthesizers));
            }

            _synthesizers.Add(name, synthesizer);
        }
    }

    /// <summary>已注册的 <c>ITtsProvider</c> 线上名（枚举顺序 = 注册顺序）。</summary>
    public IReadOnlyCollection<string> Names => _providers.Keys;

    /// <summary>已注册的 <c>ITtsProvider</c> 提供者（只读视图）。</summary>
    public IReadOnlyDictionary<string, ITtsProvider> Providers => _providers;

    /// <summary>已注册的合成器（只读视图；含仅合成实现如 <c>Meituan</c>）。</summary>
    public IReadOnlyDictionary<string, ITtsSynthesizer> Synthesizers => _synthesizers;

    /// <summary>按名查 <c>ITtsProvider</c>（本机出声；OrdinalIgnoreCase；null/空/未注册 → <see langword="null"/>）。</summary>
    /// <param name="name">线上名（如 <c>LocalSapi</c>）。</param>
    /// <returns>实现；找不到为 <see langword="null"/>。</returns>
    public ITtsProvider? Find(string? name)
        => string.IsNullOrEmpty(name) ? null : _providers.GetValueOrDefault(name);

    /// <summary>按名查实现（TryGet 形式）。</summary>
    /// <param name="name">线上名。</param>
    /// <param name="provider">找到的实现；找不到为 <see langword="null"/>。</param>
    /// <returns>是否找到。</returns>
    public bool TryGet(string? name, out ITtsProvider provider)
    {
        if (!string.IsNullOrEmpty(name) && _providers.TryGetValue(name, out var found))
        {
            provider = found;
            return true;
        }

        provider = null!;
        return false;
    }

    /// <summary>按名查合成器（Screen 模式；OrdinalIgnoreCase；null/空/未注册 → <see langword="null"/>）。</summary>
    /// <param name="name">线上名（如 <c>LocalSapi</c> / <c>Meituan</c>）。</param>
    /// <returns>实现；找不到为 <see langword="null"/>。</returns>
    public ITtsSynthesizer? FindSynthesizer(string? name)
        => string.IsNullOrEmpty(name) ? null : _synthesizers.GetValueOrDefault(name);

    /// <summary>按名查合成器（TryGet 形式）。</summary>
    /// <param name="name">线上名。</param>
    /// <param name="synthesizer">找到的合成器；找不到为 <see langword="null"/>。</param>
    /// <returns>是否找到。</returns>
    public bool TryGetSynthesizer(string? name, out ITtsSynthesizer synthesizer)
    {
        if (!string.IsNullOrEmpty(name) && _synthesizers.TryGetValue(name, out var found))
        {
            synthesizer = found;
            return true;
        }

        synthesizer = null!;
        return false;
    }

    /// <summary>
    /// 该名是否有「可派发（会真正出声）」的已注册实现：未注册 / <c>Console</c>（只记日志）→ <see langword="false"/>
    /// （设计 §5.3 第 4 档 <c>Skipped/NoTts</c>）。
    /// </summary>
    /// <param name="name">线上名（<c>StoreConfig.TtsProvider</c> 原值）。</param>
    /// <returns>是否可派发。</returns>
    public bool IsDispatchable(string? name)
        => Find(name) is { } provider
           && !string.Equals(provider.Name, ConsoleTtsProvider.ProviderName, StringComparison.OrdinalIgnoreCase);

    /// <summary>实际会出声的提供者名（<c>Console</c>/<c>Http</c>/<c>CustomWebhook</c>/未注册/未识别/仅合成器实现 → <see cref="NoneProvider"/>）。</summary>
    /// <param name="name">线上名（<c>StoreConfig.TtsProvider</c> 原值）。</param>
    /// <returns>生效的提供者名或 <see cref="NoneProvider"/>。</returns>
    public string ResolveEffectiveProvider(string? name)
        => IsDispatchable(name) ? Find(name)!.Name : NoneProvider;

    /// <summary>该名在合成器索引里可用：<c>Console</c>（只记日志）恒不可合成。</summary>
    /// <param name="name">线上名。</param>
    /// <returns>可进合成器索引返回 <see langword="true"/>。</returns>
    private static bool IsSynthesizable(string name)
        => !string.Equals(name, ConsoleTtsProvider.ProviderName, StringComparison.OrdinalIgnoreCase);
}
