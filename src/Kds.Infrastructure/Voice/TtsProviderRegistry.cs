namespace Kds.Infrastructure.Voice;

using Kds.Core.Ports.Voice;

/// <summary>
/// TTS 提供者注册表（设计 <c>docs/Design/voice-call.md</c> §3.2）：<c>IEnumerable&lt;ITtsProvider&gt;</c> →
/// <c>Dictionary&lt;string, ITtsProvider&gt;</c>（<see cref="StringComparer.OrdinalIgnoreCase"/>，名字查找大小写不敏感、不裁剪空白）。
/// </summary>
/// <remarks>
/// 「可派发（会真正出声）」口径（设计 §5.3 第 4 档）：<see cref="IsDispatchable"/> 对 <b>Console</b>（只记日志）与未注册名字（<c>Http</c>/<c>CustomWebhook</c>/未识别值）
/// 返回 <see langword="false"/> → 叫号写 <c>Skipped/NoTts</c> 不入队；<see cref="ResolveEffectiveProvider"/> 据此给出 <see cref="NoneProvider"/>。
/// </remarks>
public sealed class TtsProviderRegistry
{
    /// <summary>「没有会出声的提供者」的占位名（自检 <c>EffectiveProvider</c> 用）。</summary>
    public const string NoneProvider = "None";

    private readonly Dictionary<string, ITtsProvider> _providers;

    /// <summary>构造注册表。</summary>
    /// <param name="providers">DI 注入的全部提供者（同名重复或空名 → 立即抛，配置错误要早暴露）。</param>
    public TtsProviderRegistry(IEnumerable<ITtsProvider> providers)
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
    }

    /// <summary>已注册的线上名（枚举顺序 = 注册顺序）。</summary>
    public IReadOnlyCollection<string> Names => _providers.Keys;

    /// <summary>已注册的提供者（只读视图）。</summary>
    public IReadOnlyDictionary<string, ITtsProvider> Providers => _providers;

    /// <summary>按名查实现（OrdinalIgnoreCase；null/空/未注册 → <see langword="null"/>）。</summary>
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

    /// <summary>
    /// 该名是否有「可派发（会真正出声）」的已注册实现：未注册 / <c>Console</c>（只记日志）→ <see langword="false"/>
    /// （设计 §5.3 第 4 档 <c>Skipped/NoTts</c>）。
    /// </summary>
    /// <param name="name">线上名（<c>StoreConfig.TtsProvider</c> 原值）。</param>
    /// <returns>是否可派发。</returns>
    public bool IsDispatchable(string? name)
        => Find(name) is { } provider
           && !string.Equals(provider.Name, ConsoleTtsProvider.ProviderName, StringComparison.OrdinalIgnoreCase);

    /// <summary>实际会出声的提供者名（<c>Console</c>/<c>Http</c>/<c>CustomWebhook</c>/未注册/未识别 → <see cref="NoneProvider"/>）。</summary>
    /// <param name="name">线上名（<c>StoreConfig.TtsProvider</c> 原值）。</param>
    /// <returns>生效的提供者名或 <see cref="NoneProvider"/>。</returns>
    public string ResolveEffectiveProvider(string? name)
        => IsDispatchable(name) ? Find(name)!.Name : NoneProvider;
}
