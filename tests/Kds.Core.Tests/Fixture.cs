using Kds.Core.Domain.Enums;
using Kds.Core.Engine;
using Kds.Core.Reference;

namespace Kds.Core.Tests;

/// <summary>
/// 测试构造工具：固定 Guid、集合替代物，以及档口/屏/明细行的构造器。
/// 只用于单测，不进入生产代码。
/// </summary>
internal static class Fixture
{
    private static readonly IReadOnlySet<Guid> NoIds = new HashSet<Guid>();

    private static readonly IReadOnlySet<string> NoNames =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>稳定 Guid：00000000-0000-0000-0000-{n:D12}。</summary>
    public static Guid Id(int n) => Guid.Parse($"00000000-0000-0000-0000-{n:D12}");

    public static IReadOnlySet<Guid> Ids(params Guid[] items) => new HashSet<Guid>(items);

    public static IReadOnlySet<string> Areas(params string[] names) =>
        new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);

    /// <summary>档口反选规则；未给出的三列一律视为空集（不是"全部"）。</summary>
    public static StationRule Rule(
        Guid stationId,
        int sortOrder = 0,
        Guid[]? includeTypes = null,
        Guid[]? excludeItems = null,
        Guid[]? includeItems = null,
        bool isEnabled = true) =>
        new(
            stationId,
            sortOrder,
            includeTypes is null ? NoIds : new HashSet<Guid>(includeTypes),
            excludeItems is null ? NoIds : new HashSet<Guid>(excludeItems),
            includeItems is null ? NoIds : new HashSet<Guid>(includeItems),
            isEnabled);

    /// <summary>屏幕三维范围；默认 Station 屏 + 空档口（即 SCREEN_NO_STATION 的误配态），用例须显式给档口。</summary>
    public static ScreenScope Screen(
        TerminalType type = TerminalType.Station,
        EffectiveStageSet? stages = null,
        IReadOnlySet<Guid>? stationIds = null,
        IReadOnlySet<Guid>? tableIds = null,
        IReadOnlySet<string>? tableAreas = null,
        Guid? terminalId = null) =>
        new(
            terminalId ?? Id(900),
            type,
            stages ?? EffectiveStageSet.Full,
            stationIds ?? NoIds,
            tableIds ?? NoIds,
            tableAreas ?? NoNames);

    public static EffectiveStageSet Stages(params Stage[] stages) => EffectiveStageSet.Of(stages);

    /// <summary>明细行的可见性入参；默认 Cook 工序 + 无命中档口 + 无桌台（用例须显式给）。</summary>
    public static LineVisibilityInput Line(
        Stage stage = Stage.Cook,
        IReadOnlySet<Guid>? matchedStationIds = null,
        Guid? tableId = null,
        string? areaName = null,
        Guid? detailId = null) =>
        new(
            detailId ?? Id(800),
            stage,
            matchedStationIds ?? NoIds,
            tableId ?? Id(700),
            areaName);
}
