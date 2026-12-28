using Kds.Core.Archive;
using Kds.Core.Domain.Enums;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// <see cref="ArchiveChecksum"/> 验收用例：设计 docs/Design/archive-businessday-logs.md §6.3。
/// <para>固定向量：2 头 3 明细 → 期望 hex / 规范文本常量（由独立实现的规范化脚本生成，防实现自证）。</para>
/// </summary>
public sealed class ArchiveChecksumTests
{
    private const string ExpectedFixedVectorSha256 = "d06a1c3a7a0e599803468cad8c374854b3921fb9eef580e9ae143aca38c05b7d";

    private static readonly Guid G1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid G2 = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid TableId = Guid.Parse("99999999-9999-9999-9999-999999999999");
    private static readonly Guid D1 = Guid.Parse("dddddddd-dddd-dddd-dddd-ddddddddddd1");
    private static readonly Guid D2 = Guid.Parse("dddddddd-dddd-dddd-dddd-ddddddddddd2");
    private static readonly Guid D3 = Guid.Parse("dddddddd-dddd-dddd-dddd-ddddddddddd3");

    [Fact]
    public void Columns_MatchDdlWidths()
    {
        Assert.Equal(25, ArchiveChecksum.OrderHeaderColumns.Count);
        Assert.Equal(85, ArchiveChecksum.OrderDetailColumns.Count);

        Assert.Equal("OrderId", ArchiveChecksum.OrderHeaderColumns[0]);
        Assert.Equal("IsDeleted", ArchiveChecksum.OrderHeaderColumns[^1]);
        Assert.Equal("DetailId", ArchiveChecksum.OrderDetailColumns[0]);
        Assert.Equal("IsDeleted", ArchiveChecksum.OrderDetailColumns[^1]);
        Assert.Equal(ArchiveChecksum.OrderDetailColumns.Count, ArchiveChecksum.OrderDetailColumns.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void Compute_EmptyVolume_ReturnsSha256OfEmptyString()
    {
        Assert.Equal(ArchiveChecksum.EmptySha256, ArchiveChecksum.Compute([], []));
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", ArchiveChecksum.EmptySha256);
    }

    [Fact]
    public void Normalize_Null_IsEmptyString()
    {
        Assert.Equal(string.Empty, ArchiveChecksum.Normalize(null));
    }

    [Theory]
    [InlineData("1.50", "1.5")]
    [InlineData("1.5", "1.5")]
    [InlineData("2.000", "2")]
    [InlineData("0.000", "0")]
    [InlineData("-0.00", "0")]
    [InlineData("28.50", "28.5")]
    [InlineData("3.141590", "3.14159")]
    [InlineData("0.001", "0.001")]
    public void Normalize_Decimal_TrimsTrailingZeros(string raw, string expected)
    {
        var value = decimal.Parse(raw, System.Globalization.CultureInfo.InvariantCulture);

        Assert.Equal(expected, ArchiveChecksum.Normalize(value));
    }

    [Fact]
    public void Normalize_Bool_Date_Guid_Enum_FormatsPerSpec()
    {
        Assert.Equal("1", ArchiveChecksum.Normalize(true));
        Assert.Equal("0", ArchiveChecksum.Normalize(false));
        Assert.Equal("2026-10-31", ArchiveChecksum.Normalize(new DateOnly(2026, 10, 31)));
        Assert.Equal("11111111-1111-1111-1111-111111111111", ArchiveChecksum.Normalize(G1));
        Assert.Equal("DineIn", ArchiveChecksum.Normalize(OrderType.DineIn));
        Assert.Equal("Done", ArchiveChecksum.Normalize(WorkflowStage.Done));
        Assert.Equal("4", ArchiveChecksum.Normalize(4));
        Assert.Equal("7", ArchiveChecksum.Normalize((int?)7));
    }

    [Fact]
    public void Normalize_DateTimeOffset_TruncatesToSecondsWithOffset()
    {
        var withMillis = new DateTimeOffset(2026, 10, 31, 5, 30, 45, 987, TimeSpan.FromHours(8));

        Assert.Equal("2026-10-31T05:30:45+08:00", ArchiveChecksum.Normalize(withMillis));
        Assert.Equal(
            "2026-10-31T05:30:45+08:00",
            ArchiveChecksum.Normalize(new DateTimeOffset(2026, 10, 31, 5, 30, 45, TimeSpan.FromHours(8))));
    }

    [Fact]
    public void Escape_HandlesBackslashPipeNewlineCarriageReturn()
    {
        Assert.Equal("a\\|b\\\\c\\nd\\re", ArchiveChecksum.Escape("a|b\\c\nd\re"));
        Assert.Equal(string.Empty, ArchiveChecksum.Escape(null));
        Assert.Equal("plain 中文", ArchiveChecksum.Escape("plain 中文"));
    }

    [Fact]
    public void FormatHeaderLine_FixedRow_MatchesCanonicalText()
    {
        var line = ArchiveChecksum.FormatHeaderLine(new ArchiveHeaderCanonical(G1, Header1Values()));

        Assert.Equal(
            "H|11111111-1111-1111-1111-111111111111|s1|P\\|001|DineIn|4|||0|0|2026-10-31T18:12:03+08:00|2026-10-31T18:12:04+08:00|2026-10-31T18:44:10+08:00|2026-10-31|Dinner||||Normal|3||2026-10-31T18:12:04+08:00|pos|2026-10-31T18:44:10+08:00|kitchen|0\n",
            line);
    }

    [Fact]
    public void FormatDetailLine_FixedRow_MatchesCanonicalText()
    {
        var line = ArchiveChecksum.FormatDetailLine(new ArchiveDetailCanonical(D1, Detail1Values()));

        Assert.Equal(
            "D|dddddddd-dddd-dddd-dddd-ddddddddddd1|11111111-1111-1111-1111-111111111111|99999999-9999-9999-9999-999999999999|1||宫保鸡丁\\|特辣||辣|爆炒|2|2|0|1|份|A05|1|0|0|0|0|0|0|0|1||||0|||||小王|28.5|57|0||||||0|||||Done|Completed|Prep>Cook|300\\|600|2026-10-31T18:20:00+08:00|2026-10-31T18:30:11+08:00|611|2026-10-31T18:30:11+08:00|Cook||||||20|0|||0|0|2026-10-31T18:12:04+08:00|300|Store|2026-10-31T18:30:11+08:00|1087|0||2026-10-31|Dinner|0|0|||1|2026-10-31T18:12:04+08:00|pos|2026-10-31T18:30:11+08:00|kitchen|0\n",
            line);
    }

    [Fact]
    public void Compute_FixedVector_MatchesGoldenSha256()
    {
        var headers = FixedHeaders();
        var details = FixedDetails();

        var hash = ArchiveChecksum.Compute(headers, details);

        Assert.Equal(ExpectedFixedVectorSha256, hash);
        Assert.Equal(64, hash.Length);
        Assert.Equal(hash.ToLowerInvariant(), hash);
        Assert.Matches("^[0-9a-f]{64}$", hash);
    }

    [Fact]
    public void Compute_IsOrderIndependent_And_Idempotent()
    {
        var headers = FixedHeaders();
        var details = FixedDetails();
        var expected = ArchiveChecksum.Compute(headers, details);

        Assert.Equal(expected, ArchiveChecksum.Compute(headers, details));
        Assert.Equal(expected, ArchiveChecksum.Compute(Enumerable.Reverse(headers).ToList(), Enumerable.Reverse(details).ToList()));
    }

    [Fact]
    public void Compute_ChangeOneField_ChangesHash()
    {
        var headers = FixedHeaders();
        var details = FixedDetails();
        var baseline = ArchiveChecksum.Compute(headers, details);

        // 篡改 1 个字段值（备注）
        var changedHeaderValues = Header1Values();
        changedHeaderValues[14] = "改过的备注";
        var mutatedHeaders = new[]
        {
            new ArchiveHeaderCanonical(G1, changedHeaderValues),
            new ArchiveHeaderCanonical(G2, Header2Values()),
        };

        Assert.NotEqual(baseline, ArchiveChecksum.Compute(mutatedHeaders, details));

        // 篡改 1 行明细份数
        var changedDetailValues = Detail1Values();
        changedDetailValues[9] = 2.001m;
        var mutatedDetails = new[]
        {
            new ArchiveDetailCanonical(D1, changedDetailValues),
            new ArchiveDetailCanonical(D2, Detail2Values()),
            new ArchiveDetailCanonical(D3, Detail3Values()),
        };

        Assert.NotEqual(baseline, ArchiveChecksum.Compute(headers, mutatedDetails));
    }

    [Fact]
    public void Compute_DecimalScaleDifference_ProducesSameHash()
    {
        // 1.50 vs 1.5 同值：decimal 去尾零后规范文本一致 → 哈希一致
        var scaled = FixedDetails();
        var unscaled = new[]
        {
            new ArchiveDetailCanonical(D1, Detail1Values()),
            new ArchiveDetailCanonical(D2, Detail2Values()),
            new ArchiveDetailCanonical(D3, Detail3Values()),
        };

        var hA = ArchiveChecksum.Compute(FixedHeaders(), scaled);
        var hB = ArchiveChecksum.Compute(FixedHeaders(), unscaled);

        Assert.Equal(hA, hB);
        Assert.Equal(ExpectedFixedVectorSha256, hA);

        // 同值不同 scale 的单个字段
        Assert.Equal(
            ArchiveChecksum.Normalize(1.50m),
            ArchiveChecksum.Normalize(1.5m));
    }

    [Fact]
    public void FormatHeaderLine_WrongColumnCount_Throws()
    {
        Assert.Throws<ArgumentException>(() => ArchiveChecksum.FormatHeaderLine(new ArchiveHeaderCanonical(G1, [G1, "s1"])));
        Assert.Throws<ArgumentException>(() => ArchiveChecksum.FormatDetailLine(new ArchiveDetailCanonical(D1, [D1])));
    }

    [Fact]
    public void Sha256Hex_KnownInput()
    {
        Assert.Equal(ArchiveChecksum.EmptySha256, ArchiveChecksum.Sha256Hex(string.Empty));
    }

    private static List<ArchiveHeaderCanonical> FixedHeaders() =>
    [
        new ArchiveHeaderCanonical(G2, Header2Values()),
        new ArchiveHeaderCanonical(G1, Header1Values()),
    ];

    private static List<ArchiveDetailCanonical> FixedDetails() =>
    [
        new ArchiveDetailCanonical(D3, Detail3Values()),
        new ArchiveDetailCanonical(D1, Detail1Values()),
        new ArchiveDetailCanonical(D2, Detail2Values()),
    ];

    private static object?[] Header1Values() =>
    [
        G1, "s1", "P|001", OrderType.DineIn, 4, null, null, false, false,
        At(2026, 10, 31, 18, 12, 3), At(2026, 10, 31, 18, 12, 4), At(2026, 10, 31, 18, 44, 10),
        new DateOnly(2026, 10, 31), MealPeriod.Dinner, null, null, null, OrderStatus.Normal, 3, null,
        At(2026, 10, 31, 18, 12, 4), "pos", At(2026, 10, 31, 18, 44, 10), "kitchen", false,
    ];

    private static object?[] Header2Values() =>
    [
        G2, "s1", "P-002", OrderType.Takeaway, null, null, "POS2", true, false,
        At(2026, 10, 31, 19, 0, 0), At(2026, 10, 31, 19, 0, 1), null,
        new DateOnly(2026, 10, 31), MealPeriod.LateNight, "no|spice\\mild", null, null, OrderStatus.Archived, 1,
        At(2026, 11, 1, 1, 0, 0),
        At(2026, 10, 31, 19, 0, 1), null, At(2026, 11, 1, 1, 0, 0), "hq", false,
    ];

    private static object?[] Detail1Values() => Detail(D1, G1, 1, "宫保鸡丁|特辣", 2.000m, 2.0m, "份", 57.00m);

    private static object?[] Detail2Values() => Detail(D2, G1, 2, "米饭", 2.500m, 2.5m, "碗", 71.25m);

    private static object?[] Detail3Values() => Detail(D3, G2, 1, "可乐", 1.000m, 1.0m, "听", 28.50m);

    private static object?[] Detail(
        Guid detailId,
        Guid orderId,
        int lineNo,
        string dishName,
        decimal qty,
        decimal completedQty,
        string unit,
        decimal amount) =>
    [
        detailId, orderId, TableId, lineNo, null, dishName, null, "辣", "爆炒", qty,
        completedQty, 0m, 1m, unit, "A05", 1, false, 0m, false, false,
        false, false, false, true, null, null, null,
        false, null, null, null, null, "小王", 28.50m, amount, 0, null, null,
        null, null, null, 0m, null, null, null, null,
        WorkflowStage.Done, StageStatus.Completed, "Prep>Cook", "300|600",
        At(2026, 10, 31, 18, 20, 0), At(2026, 10, 31, 18, 30, 11), 611, At(2026, 10, 31, 18, 30, 11),
        Stage.Cook, null, null, null, null, null, 20, 0, null, null, 0, 0,
        At(2026, 10, 31, 18, 12, 4), 300, TimeoutSource.Store,
        At(2026, 10, 31, 18, 30, 11), 1087, false, null,
        new DateOnly(2026, 10, 31), MealPeriod.Dinner, false, 0, null, null, 1, At(2026, 10, 31, 18, 12, 4), "pos",
        At(2026, 10, 31, 18, 30, 11), "kitchen", false,
    ];

    private static DateTimeOffset At(int year, int month, int day, int hour, int minute, int second)
        => new(year, month, day, hour, minute, second, TimeSpan.FromHours(8));
}
