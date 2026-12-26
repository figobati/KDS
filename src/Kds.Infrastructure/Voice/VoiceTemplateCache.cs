namespace Kds.Infrastructure.Voice;

using Kds.Core.Voice;
using Kds.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>模板解析结果（设计 <c>docs/Design/voice-call.md</c> §4.5 五级回退链命中项）。</summary>
/// <param name="Kind">场景（<c>Call</c>/<c>AllDone</c>/…）。</param>
/// <param name="RequestedLang">请求语言（播报语言）。</param>
/// <param name="Lang">实际命中的模板语言（L2 回退门店默认语言 / L4 回退 zh-CN 时与请求语言不同）。</param>
/// <param name="Body">模板正文（<b>可能为空串</b>：L1/L2 命中启用行且 <c>Body=""</c> → 停在该级不播报、不回落）。</param>
/// <param name="Level">命中级别（<c>L1</c> 门店精确语言 / <c>L2</c> 门店默认语言 / <c>L3</c> 内置精确语言 / <c>L4</c> 内置 zh-CN）。</param>
public sealed record VoiceTemplateResolution(string Kind, string RequestedLang, string Lang, string Body, string Level)
{
    /// <summary>正文是否为空（空 = 该场景不播报，<c>CallLog.SkipReason=TemplateEmpty</c>）。</summary>
    public bool IsEmpty => string.IsNullOrEmpty(Body);
}

/// <summary>五级回退链命中级别（设计 §4.5；L5 = 未命中 → <see cref="VoiceTemplateCache.Resolve"/> 返回 <see langword="null"/>）。</summary>
public static class VoiceTemplateLevels
{
    /// <summary>L1：门店行 <c>(Kind, lang)</c> 且 <c>IsEnabled=true</c>。</summary>
    public const string StoreExact = "L1";

    /// <summary>L2：门店行 <c>(Kind, StoreConfig.DefaultLang)</c> 且 <c>IsEnabled=true</c>。</summary>
    public const string StoreDefaultLang = "L2";

    /// <summary>L3：内置默认（请求语言）。</summary>
    public const string BuiltinExact = "L3";

    /// <summary>L4：内置默认 zh-CN 兜底。</summary>
    public const string BuiltinFallback = "L4";
}

/// <summary>
/// 语音模板缓存（单例；设计 <c>docs/Design/voice-call.md</c> §4.5）：启动/首次 <c>Resolve</c> 时把该门店全部
/// <c>VoiceTemplate</c> 行 + 合并内置默认 → 内存字典；<see cref="Invalidate"/> 立即失效（保存 / 恢复默认 / 回滚后调用），
/// 另有 <see cref="TtlSeconds"/> 秒 TTL 兜底（防外部直接改库）。<c>Resolve</c> 命中内存不查库；重建 = 1 次
/// <c>SELECT ... FROM VoiceTemplate WHERE StoreId=@s</c>（另读 1 行 <c>StoreConfig</c> 取 <c>StoreId</c> / <c>DefaultLang</c>）。
/// </summary>
/// <remarks>
/// <para>
/// 回退链（L1 → L2 → L3 → L4 → L5）：L1/L2 命中 <c>IsEnabled=true</c> 的门店行时<span>权威</span>——
/// <c>Body=""</c> 停在该级（返回空正文，不向下回落）；<c>IsEnabled=false</c> 视为未配置、继续回退。
/// </para>
/// <para>
/// 线程安全：快照整体替换（<see cref="Volatile"/> 读写）；重建由单飞信号量保护。配置读取走独立 scope 的
/// <see cref="KdsDbContext"/>（单例缓存不持有 scoped 上下文）。
/// </para>
/// </remarks>
public sealed class VoiceTemplateCache
{
    /// <summary>兜底 TTL（秒）：外部直接改库时最多 30 秒后生效（设计 §4.5）。</summary>
    public const int TtlSeconds = 30;

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<VoiceTemplateCache> _logger;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _reloadGate = new(1, 1);
    private Snapshot _snapshot = Snapshot.Empty;

    /// <summary>构造缓存。</summary>
    /// <param name="scopes">作用域工厂（重建时取 scoped 的 <see cref="KdsDbContext"/>）。</param>
    /// <param name="logger">日志。</param>
    /// <param name="clock">时钟（TTL 判定；缺省 <see cref="TimeProvider.System"/>）。</param>
    public VoiceTemplateCache(IServiceScopeFactory scopes, ILogger<VoiceTemplateCache> logger, TimeProvider? clock = null)
    {
        _scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>立即失效（保存 / 恢复默认 / 回滚事务提交后调用）：下一次 <c>Resolve</c> 同步重建。</summary>
    public void Invalidate() => Volatile.Write(ref _snapshot, Snapshot.Empty);

    /// <summary>同步解析（按需重建）。</summary>
    /// <param name="kind">场景（<c>Call</c>/<c>AllDone</c>/<c>Timeout</c>/<c>Remind</c>/<c>SoldOut</c>）。</param>
    /// <param name="lang">请求语言（如 <c>zh-CN</c>）。</param>
    /// <returns>命中项；L5 空（如该语言与 <c>zh-CN</c> 均无内置且门店未配）→ <see langword="null"/>。</returns>
    public VoiceTemplateResolution? Resolve(string kind, string lang)
        => ResolveCore(EnsureFreshAsync(CancellationToken.None).GetAwaiter().GetResult(), kind, lang);

    /// <summary>异步解析（按需重建；叫号链路用）。</summary>
    /// <param name="kind">场景。</param>
    /// <param name="lang">请求语言。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>命中项；L5 空 → <see langword="null"/>。</returns>
    public async Task<VoiceTemplateResolution?> ResolveAsync(string kind, string lang, CancellationToken cancellationToken = default)
    {
        var snapshot = await EnsureFreshAsync(cancellationToken).ConfigureAwait(false);
        return ResolveCore(snapshot, kind, lang);
    }

    private bool IsFresh(Snapshot snapshot)
        => snapshot.LoadedAt != DateTimeOffset.MinValue
           && _clock.GetUtcNow() - snapshot.LoadedAt < TimeSpan.FromSeconds(TtlSeconds);

    private async Task<Snapshot> EnsureFreshAsync(CancellationToken cancellationToken)
    {
        var current = Volatile.Read(ref _snapshot);
        if (IsFresh(current))
        {
            return current;
        }

        await _reloadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            current = Volatile.Read(ref _snapshot);
            if (IsFresh(current))
            {
                return current;
            }

            var fresh = await LoadAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _snapshot, fresh);
            return fresh;
        }
        finally
        {
            _reloadGate.Release();
        }
    }

    private async Task<Snapshot> LoadAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<KdsDbContext>();

        var store = await db.StoreConfigs
            .AsNoTracking()
            .OrderBy(x => x.Uid)
            .Select(x => new { x.StoreId, x.DefaultLang })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        var storeId = store?.StoreId ?? string.Empty;
        var defaultLang = string.IsNullOrWhiteSpace(store?.DefaultLang)
            ? VoiceVariables.LangZhCn
            : store!.DefaultLang;

        var rows = await db.VoiceTemplates
            .AsNoTracking()
            .Where(x => x.StoreId == storeId)
            .Select(x => new { x.TemplateKind, x.Lang, x.Body, x.IsEnabled })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var map = new Dictionary<(string Kind, string Lang), StoredTemplate>(KeyComparer.Instance);
        foreach (var row in rows)
        {
            map[(row.TemplateKind, row.Lang)] = new StoredTemplate(row.Body, row.IsEnabled);
        }

        _logger.LogDebug(
            "VoiceTemplateCache 重建：StoreId={StoreId} DefaultLang={DefaultLang} Rows={Rows}",
            storeId,
            defaultLang,
            map.Count);

        return new Snapshot(storeId, defaultLang, map, _clock.GetUtcNow());
    }

    private static VoiceTemplateResolution? ResolveCore(Snapshot snapshot, string kind, string lang)
    {
        if (string.IsNullOrWhiteSpace(kind))
        {
            return null;
        }

        var requested = string.IsNullOrWhiteSpace(lang) ? snapshot.DefaultLang : lang.Trim();

        // L1：门店行 (Kind, lang) 启用 → 权威（含空正文：停在此级不回落）
        if (snapshot.Rows.TryGetValue((kind, requested), out var exact) && exact.IsEnabled)
        {
            return new VoiceTemplateResolution(kind, requested, requested, exact.Body, VoiceTemplateLevels.StoreExact);
        }

        // L2：门店行 (Kind, DefaultLang)
        if (!string.Equals(requested, snapshot.DefaultLang, StringComparison.OrdinalIgnoreCase)
            && snapshot.Rows.TryGetValue((kind, snapshot.DefaultLang), out var storeDefault)
            && storeDefault.IsEnabled)
        {
            return new VoiceTemplateResolution(
                kind,
                requested,
                snapshot.DefaultLang,
                storeDefault.Body,
                VoiceTemplateLevels.StoreDefaultLang);
        }

        // L3 / L4：内置默认（精确语言 → zh-CN 兜底）；L5 空 → null
        var builtin = VoiceTemplateDefaults.ResolveBuiltin(kind, requested);
        if (builtin is null)
        {
            return null;
        }

        var level = string.Equals(builtin.Lang, requested, StringComparison.OrdinalIgnoreCase)
            ? VoiceTemplateLevels.BuiltinExact
            : VoiceTemplateLevels.BuiltinFallback;

        return new VoiceTemplateResolution(kind, requested, builtin.Lang, builtin.Body, level);
    }

    private sealed record StoredTemplate(string Body, bool IsEnabled);

    private sealed record Snapshot(
        string StoreId,
        string DefaultLang,
        IReadOnlyDictionary<(string Kind, string Lang), StoredTemplate> Rows,
        DateTimeOffset LoadedAt)
    {
        public static Snapshot Empty { get; } = new(
            string.Empty,
            VoiceVariables.LangZhCn,
            new Dictionary<(string Kind, string Lang), StoredTemplate>(KeyComparer.Instance),
            DateTimeOffset.MinValue);
    }

    /// <summary>(Kind, Lang) 键比较器：忽略大小写（DB 值可能被手改为小写）。</summary>
    private sealed class KeyComparer : IEqualityComparer<(string Kind, string Lang)>
    {
        public static KeyComparer Instance { get; } = new();

        public bool Equals((string Kind, string Lang) x, (string Kind, string Lang) y)
            => string.Equals(x.Kind, y.Kind, StringComparison.OrdinalIgnoreCase)
               && string.Equals(x.Lang, y.Lang, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Kind, string Lang) obj)
            => HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Kind ?? string.Empty),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Lang ?? string.Empty));
    }
}
