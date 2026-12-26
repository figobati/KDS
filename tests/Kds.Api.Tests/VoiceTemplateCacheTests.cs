namespace Kds.Api.Tests;

using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Voice;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

/// <summary>
/// <see cref="VoiceTemplateCache"/> 五级回退链（设计 <c>docs/Design/voice-call.md</c> §4.5；B8 / B9 / B10 口径）+ 缓存失效 / TTL。
/// </summary>
public sealed class VoiceTemplateCacheTests
{
    [Fact]
    public async Task B8_Enabled_store_row_with_empty_body_stops_fallback()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var cache = host.Services.GetRequiredService<VoiceTemplateCache>();

        // 门店默认语言 en-US 有正文；zh-CN 行启用但正文为空 → 停在 L1，不回落 en-US
        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.FirstAsync();
            store.DefaultLang = "en-US";
            var en = await db.VoiceTemplates.SingleAsync(x => x.TemplateKind == "Call" && x.Lang == "zh-CN");
            en.IsEnabled = true;
            en.Body = string.Empty;
            await db.SaveChangesAsync();
        }

        cache.Invalidate();
        var resolved = await cache.ResolveAsync("Call", "zh-CN");

        Assert.NotNull(resolved);
        Assert.Equal(VoiceTemplateLevels.StoreExact, resolved!.Level);
        Assert.Equal("zh-CN", resolved.Lang);
        Assert.Equal(string.Empty, resolved.Body);
        Assert.True(resolved.IsEmpty);
    }

    [Fact]
    public async Task B9_Disabled_store_row_falls_back_to_builtin()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var cache = host.Services.GetRequiredService<VoiceTemplateCache>();

        await using (var db = host.CreateDbContext())
        {
            var row = await db.VoiceTemplates.SingleAsync(x => x.TemplateKind == "Call" && x.Lang == "zh-CN");
            row.IsEnabled = false;
            row.Body = "已禁用的门店文案";
            await db.SaveChangesAsync();
        }

        cache.Invalidate();
        var resolved = await cache.ResolveAsync("Call", "zh-CN");

        Assert.NotNull(resolved);
        Assert.Equal(VoiceTemplateLevels.BuiltinExact, resolved!.Level);
        Assert.Equal("{TableNo}桌，菜品已好", resolved.Body);
    }

    [Fact]
    public async Task L2_Store_default_language_row_is_used_when_requested_language_has_no_row()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var cache = host.Services.GetRequiredService<VoiceTemplateCache>();

        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.FirstAsync();
            store.DefaultLang = "en-US";
            var row = await db.VoiceTemplates.SingleAsync(x => x.TemplateKind == "Call" && x.Lang == "zh-CN");
            row.Lang = "en-US";
            row.Body = "Table {TableNo}, ready";
            await db.SaveChangesAsync();
        }

        cache.Invalidate();
        var resolved = await cache.ResolveAsync("Call", "zh-TW");

        Assert.NotNull(resolved);
        Assert.Equal(VoiceTemplateLevels.StoreDefaultLang, resolved!.Level);
        Assert.Equal("en-US", resolved.Lang);
        Assert.Equal("Table {TableNo}, ready", resolved.Body);
    }

    [Fact]
    public async Task B10_Builtin_exact_then_zhCn_fallback_then_null_for_unknown_kind()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var cache = host.Services.GetRequiredService<VoiceTemplateCache>();

        // en-US 门店行禁用 → L3 内置 en-US
        await using (var db = host.CreateDbContext())
        {
            var row = await db.VoiceTemplates.SingleAsync(x => x.TemplateKind == "Call" && x.Lang == "zh-CN");
            row.IsEnabled = false;
            await db.SaveChangesAsync();
        }

        cache.Invalidate();
        var en = cache.Resolve("Call", "en-US");
        Assert.NotNull(en);
        Assert.Equal(VoiceTemplateLevels.BuiltinExact, en!.Level);
        Assert.Equal("Table {TableNo}, your dishes are ready", en.Body);

        // 门店行禁用 + zh-TW 无门店行 → L3 内置 zh-TW（有内置）
        var tw = cache.Resolve("Call", "zh-TW");
        Assert.NotNull(tw);
        Assert.Equal(VoiceTemplateLevels.BuiltinExact, tw!.Level);

        // 非三语（ja-JP）→ L4 zh-CN 内置兜底
        var ja = cache.Resolve("Call", "ja-JP");
        Assert.NotNull(ja);
        Assert.Equal(VoiceTemplateLevels.BuiltinFallback, ja!.Level);
        Assert.Equal("zh-CN", ja.Lang);
        Assert.Equal("{TableNo}桌，菜品已好", ja.Body);

        // 未知场景 → L5 空
        Assert.Null(cache.Resolve("NotAScene", "zh-CN"));
    }

    [Fact]
    public async Task Invalidate_rebuilds_immediately_and_ttl_recovers_external_db_edits()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.FromHours(8)));
        var cache = new VoiceTemplateCache(
            host.Services.GetRequiredService<IServiceScopeFactory>(),
            host.Services.GetRequiredService<ILoggerFactory>().CreateLogger<VoiceTemplateCache>(),
            clock);

        var first = await cache.ResolveAsync("Call", "zh-CN");
        Assert.Equal("{TableNo}桌，菜品已好", first!.Body);

        // 外部直接改库（不走 Invalidate）：TTL 内仍读缓存
        await using (var db = host.CreateDbContext())
        {
            var row = await db.VoiceTemplates.SingleAsync(x => x.TemplateKind == "Call" && x.Lang == "zh-CN");
            row.Body = "{TableNo}桌，外部改库的新文案";
            await db.SaveChangesAsync();
        }

        var cached = await cache.ResolveAsync("Call", "zh-CN");
        Assert.Equal("{TableNo}桌，菜品已好", cached!.Body);

        // 30s TTL 到期 → 重建读到新正文
        clock.Advance(TimeSpan.FromSeconds(VoiceTemplateCache.TtlSeconds));
        var refreshed = await cache.ResolveAsync("Call", "zh-CN");
        Assert.Equal("{TableNo}桌，外部改库的新文案", refreshed!.Body);

        // Invalidate：立即生效（不等 TTL）
        await using (var db = host.CreateDbContext())
        {
            var row = await db.VoiceTemplates.SingleAsync(x => x.TemplateKind == "Call" && x.Lang == "zh-CN");
            row.Body = "{TableNo}桌，保存后即时生效";
            await db.SaveChangesAsync();
        }

        cache.Invalidate();
        var immediate = cache.Resolve("Call", "zh-CN");
        Assert.Equal("{TableNo}桌，保存后即时生效", immediate!.Body);
    }

    [Fact]
    public async Task Cache_rows_are_scoped_by_store_id()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var cache = host.Services.GetRequiredService<VoiceTemplateCache>();

        // 另一门店的同名模板行不应被当前门店读到（种子 5 条 zh-CN 行属于当前门店）
        await using (var db = host.CreateDbContext())
        {
            db.VoiceTemplates.Add(new Kds.Infrastructure.Persistence.Entities.VoiceTemplate
            {
                Uid = Guid.NewGuid(),
                StoreId = "other-store",
                TemplateKind = "Call",
                Lang = "zh-CN",
                Body = "别家门店的文案",
                Version = 1,
                IsEnabled = true,
                CreatedAt = DateTimeOffset.Now,
                UpdatedAt = DateTimeOffset.Now,
            });
            await db.SaveChangesAsync();
        }

        cache.Invalidate();
        var resolved = await cache.ResolveAsync("Call", "zh-CN");
        Assert.Equal("{TableNo}桌，菜品已好", resolved!.Body);
        Assert.NotEqual("别家门店的文案", resolved.Body);
    }

    private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }
}
