namespace Kds.Core.Domain;

/// <summary>
/// 归档卷五态常量（设计 <c>docs/Design/archive-businessday-logs.md</c> §4.4）：禁止散写状态字符串。
/// </summary>
public static class ArchiveVolumeStatuses
{
    /// <summary>写入中（当月卷只允许 1 个）。</summary>
    public const string Writing = "Writing";

    /// <summary>已封卷（只读）。</summary>
    public const string Sealed = "Sealed";

    /// <summary>已上传（V2；只读，到期可删）。</summary>
    public const string Uploaded = "Uploaded";

    /// <summary>已损坏（写失败 / 校验失败 / 巡检失败；只能从备份恢复为 Sealed）。</summary>
    public const string Corrupted = "Corrupted";

    /// <summary>已删除（终态）。</summary>
    public const string Deleted = "Deleted";

    /// <summary>五态全集（顺序固定）。</summary>
    public static readonly IReadOnlyList<string> All = [Writing, Sealed, Uploaded, Corrupted, Deleted];

    /// <summary>是否为已知状态（大小写敏感，与库内枚举名一致）。</summary>
    /// <param name="status">待判定的状态字符串。</param>
    /// <returns>属于五态之一返回 <see langword="true"/>。</returns>
    public static bool IsKnown(string? status) => status is not null && All.Contains(status, StringComparer.Ordinal);
}

/// <summary>
/// 归档卷五态状态机（设计 §4.4）：合法迁移表逐格定死，非法迁移拒绝（不写库）。
/// <para>
/// 合法迁移：<c>Writing→Sealed</c>（封卷成功）、<c>Writing→Corrupted</c>（写失败/校验失败）、
/// <c>Sealed→Uploaded</c>（V2 上传成功）、<c>Sealed→Corrupted</c>（巡检/重校验失败）、
/// <c>Uploaded→Deleted</c>（V2 到期删除）、<c>Corrupted→Sealed</c>（从备份恢复并重校验通过）。
/// 同态迁移（no-op）与 <c>Deleted</c> 出发的迁移一律非法。
/// </para>
/// </summary>
public static class ArchiveVolumeStateMachine
{
    private static readonly IReadOnlyDictionary<string, string[]> AllowedTransitions =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            [ArchiveVolumeStatuses.Writing] = [ArchiveVolumeStatuses.Sealed, ArchiveVolumeStatuses.Corrupted],
            [ArchiveVolumeStatuses.Sealed] = [ArchiveVolumeStatuses.Uploaded, ArchiveVolumeStatuses.Corrupted],
            [ArchiveVolumeStatuses.Uploaded] = [ArchiveVolumeStatuses.Deleted],
            [ArchiveVolumeStatuses.Corrupted] = [ArchiveVolumeStatuses.Sealed],
            [ArchiveVolumeStatuses.Deleted] = [],
        };

    /// <summary>判定 <paramref name="from"/> → <paramref name="to"/> 是否为合法迁移（未知状态恒假）。</summary>
    /// <param name="from">当前状态。</param>
    /// <param name="to">目标状态。</param>
    /// <returns>合法返回 <see langword="true"/>。</returns>
    public static bool CanTransition(string? from, string? to)
    {
        if (from is null || to is null)
        {
            return false;
        }

        return AllowedTransitions.TryGetValue(from, out var targets)
            && targets.Contains(to, StringComparer.Ordinal);
    }

    /// <summary>合法迁移时通过；非法迁移抛 <see cref="InvalidOperationException"/>（调用方不得写库）。</summary>
    /// <param name="from">当前状态。</param>
    /// <param name="to">目标状态。</param>
    /// <exception cref="InvalidOperationException">迁移不在 §4.4 合法表内。</exception>
    public static void EnsureTransition(string? from, string? to)
    {
        if (!CanTransition(from, to))
        {
            throw new InvalidOperationException($"archive volume illegal transition {from}->{to}");
        }
    }

    /// <summary>返回目标状态（校验通过后）；非法迁移抛 <see cref="InvalidOperationException"/>。</summary>
    /// <param name="from">当前状态。</param>
    /// <param name="to">目标状态。</param>
    /// <returns><paramref name="to"/>。</returns>
    public static string Transition(string? from, string? to)
    {
        EnsureTransition(from, to);
        return to!;
    }
}
