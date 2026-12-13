namespace Kds.Api.Realtime;

using Kds.Api.Configuration;
using Kds.Api.Contracts;
using Kds.Api.Services;
using Kds.Api.Snapshot;
using Kds.Core.Domain.Enums;
using Kds.Workflow.Display;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

/// <summary>
/// 实时同步服务：<c>Poll</c> 增量 + WebSocket 推送（PRD 02 §2.10 / 08 §10.5）。
/// </summary>
/// <remarks>
/// <para>
/// 两条通道吃**同一份**增量结构（<see cref="TerminalIncrementDto"/>），只是触发方式不同：
/// 推送是正常路径，<c>Poll</c> 是兜底（PRD 02 §2.10.3：只靠推送会静默漏单）。
/// </para>
/// <para>
/// 可见性一律交给 <see cref="DisplayQueryService"/> 复用组装 pipeline 的过滤段，
/// 因此推送的「可不可见」与 <c>ActiveItems</c> 的口径永远一致；不广播无关屏是**按屏过滤后逐组发送**
/// 保证的，不是靠屏端自己筛。
/// </para>
/// <para>全程吃内存投影，0 次 DB 查询（红线 1）。</para>
/// </remarks>
public sealed class TerminalSyncService(
    MasterSnapshot snapshot,
    RevisionJournal journal,
    DisplayQueryService display,
    IHubContext<KdsHub> hub,
    KdsApiOptions options,
    ILogger<TerminalSyncService> logger)
{
    private const string PolicyFailTerminalNotFound = "TerminalNotFound";

    /// <summary>
    /// 本机轻量轮询（<c>GET /api/Terminal/{terminalId}/Poll?sinceRevision=N</c>）。
    /// </summary>
    /// <param name="terminalId">终端 <c>Uid</c>。</param>
    /// <param name="sinceRevision">客户端已应用的 <c>Revision</c>（缺失 = 0，按 PRD 视为「本地 Revision 缺失」→ 全量）。</param>
    /// <param name="view"><c>?view=</c>；空 = 本屏缺省视图。</param>
    /// <param name="singlePortion"><c>?singlePortion=true</c>：屏端「拆成单份」开关。</param>
    /// <param name="now">ServerNow。</param>
    public ApiOutcome<PollResponse> Poll(
        Guid terminalId,
        long? sinceRevision,
        string? view,
        bool singlePortion,
        DateTimeOffset now)
    {
        if (!snapshot.TryGetTerminal(terminalId, out var terminal))
        {
            // 与 ActiveItems / Bump 同口径：屏不存在 → UNAUTHORIZED（重新绑定终端）
            return ApiOutcome<PollResponse>.Fail(ErrorCode.Unauthorized, PolicyFailTerminalNotFound);
        }

        if (!terminal.IsEnabled)
        {
            return ApiOutcome<PollResponse>.Fail(ErrorCode.TerminalDisabled);
        }

        if (DisplayQueryService.ResolveView(view, terminal.DefaultView, out var viewMode) is { } viewError)
        {
            return ApiOutcome<PollResponse>.Fail(viewError);
        }

        var since = sinceRevision ?? 0L;
        var window = journal.Read(since);

        if (!window.WithinWindow)
        {
            // c. 窗口外 / Revision 缺失：客户端应立刻全量（响应体里不带增量，避免半份数据）
            return ApiOutcome<PollResponse>.Ok(new PollResponse(
                ErrorCode.Ok.ToWireName(),
                RevChanged: window.LatestRevision != since,
                window.LatestRevision,
                now,
                RequiredFullSync: true,
                UpsertDetails: [],
                DeletedDetails: [],
                options.PollIntervalSeconds));
        }

        var increment = BuildIncrement(terminal, window.Entries, viewMode, singlePortion, now, window.LatestRevision);

        return ApiOutcome<PollResponse>.Ok(new PollResponse(
            ErrorCode.Ok.ToWireName(),
            RevChanged: window.LatestRevision != since,
            window.LatestRevision,
            now,
            RequiredFullSync: false,
            UpsertDetails: increment?.UpsertDetails ?? [],
            DeletedDetails: increment?.DeletedDetails ?? [],
            options.PollIntervalSeconds));
    }

    /// <summary>
    /// 把一次行变更推给**能看到这一行**的屏（PRD 08 §10.5：只推本屏可见增量）。
    /// </summary>
    /// <param name="entry">刚记录进环缓冲的变更。</param>
    /// <param name="now">ServerNow（等待时长基准）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>实际推送到的屏数（诊断 / 日志用；0 = 没有屏能看到这一行，不是错误）。</returns>
    public async Task<int> PublishAsync(RevisionEntry entry, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var pushed = 0;
        foreach (var terminal in snapshot.Terminals)
        {
            if (!terminal.IsEnabled)
            {
                continue;
            }

            var increment = BuildIncrement(
                terminal,
                [entry],
                terminal.DefaultView,
                singlePortion: false,
                now,
                entry.Revision);

            if (increment is null)
            {
                continue;
            }

            await hub.Clients
                .Group(KdsHub.GroupFor(terminal.Uid))
                .SendAsync(entry.Action, increment, cancellationToken)
                .ConfigureAwait(false);

            pushed++;
        }

        logger.LogDebug(
            "推送 {Action} revision={Revision} detailId={DetailId} → {Screens} 块屏",
            entry.Action,
            entry.Revision,
            entry.DetailId,
            pushed);

        return pushed;
    }

    /// <summary>
    /// 把窗口内的变更压成「一块屏的一份增量」：当前可见 → upsert；原本可见现在不可见 → 删除；两边都不可见 → 与这块屏无关。
    /// </summary>
    private TerminalIncrementDto? BuildIncrement(
        TerminalState terminal,
        IReadOnlyList<RevisionEntry> entries,
        DisplayViewMode view,
        bool singlePortion,
        DateTimeOffset now,
        long revision)
    {
        if (entries.Count == 0)
        {
            return null;
        }

        var upserts = new List<DetailRowDto>();
        var deleted = new List<Guid>();
        var handled = new HashSet<Guid>();

        foreach (var entry in entries)
        {
            var detailId = entry.DetailId;
            if (detailId == Guid.Empty || !handled.Add(detailId))
            {
                continue;
            }

            // upsert 一律下发「当前权威状态」而不是历史快照：同一条明细在一个窗口里变两次时，
            // 屏端只需落到最新状态（PRD 02 §2.10.4 ⑥：按 DetailId 幂等应用）。
            if (snapshot.TryGetLine(detailId, out var current)
                && display.TryBuildDetailRow(terminal, current, view, singlePortion, now, out var row))
            {
                upserts.Add(row!);
                continue;
            }

            // 现在不可见：只有「原本对这块屏可见」才算删除，否则会把别的档口的明细主键透给无关屏
            if (entry.Before is { } before && display.IsVisibleTo(terminal, before, singlePortion))
            {
                deleted.Add(detailId);
            }
        }

        return upserts.Count == 0 && deleted.Count == 0
            ? null
            : new TerminalIncrementDto(revision, now, upserts, deleted);
    }
}
