using Kds.Core.Domain;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// <see cref="ArchiveVolumeStateMachine"/> 验收用例：设计 §4.4 卷五态迁移表逐格覆盖。
/// </summary>
public sealed class ArchiveVolumeStateTests
{
    public static TheoryData<string, string, bool> TransitionGrid => new()
    {
        // Writing
        { "Writing", "Writing", false },
        { "Writing", "Sealed", true },
        { "Writing", "Uploaded", false },
        { "Writing", "Corrupted", true },
        { "Writing", "Deleted", false },

        // Sealed
        { "Sealed", "Writing", false },
        { "Sealed", "Sealed", false },
        { "Sealed", "Uploaded", true },
        { "Sealed", "Corrupted", true },
        { "Sealed", "Deleted", false },

        // Uploaded
        { "Uploaded", "Writing", false },
        { "Uploaded", "Sealed", false },
        { "Uploaded", "Uploaded", false },
        { "Uploaded", "Corrupted", false },
        { "Uploaded", "Deleted", true },

        // Corrupted（只允许 → Sealed：从备份恢复并重校验通过）
        { "Corrupted", "Writing", false },
        { "Corrupted", "Sealed", true },
        { "Corrupted", "Uploaded", false },
        { "Corrupted", "Corrupted", false },
        { "Corrupted", "Deleted", false },

        // Deleted（终态）
        { "Deleted", "Writing", false },
        { "Deleted", "Sealed", false },
        { "Deleted", "Uploaded", false },
        { "Deleted", "Corrupted", false },
        { "Deleted", "Deleted", false },
    };

    [Theory]
    [MemberData(nameof(TransitionGrid))]
    public void CanTransition_MatchesDesignGrid(string from, string to, bool expected)
    {
        Assert.Equal(expected, ArchiveVolumeStateMachine.CanTransition(from, to));
    }

    [Fact]
    public void CanTransition_UnknownStatus_ReturnsFalse()
    {
        Assert.False(ArchiveVolumeStateMachine.CanTransition("Bogus", "Sealed"));
        Assert.False(ArchiveVolumeStateMachine.CanTransition("Writing", "Bogus"));
        Assert.False(ArchiveVolumeStateMachine.CanTransition(null, "Sealed"));
        Assert.False(ArchiveVolumeStateMachine.CanTransition("Writing", null));
    }

    [Fact]
    public void EnsureTransition_Legal_DoesNotThrow()
    {
        ArchiveVolumeStateMachine.EnsureTransition(ArchiveVolumeStatuses.Writing, ArchiveVolumeStatuses.Sealed);
        ArchiveVolumeStateMachine.EnsureTransition(ArchiveVolumeStatuses.Sealed, ArchiveVolumeStatuses.Corrupted);
        ArchiveVolumeStateMachine.EnsureTransition(ArchiveVolumeStatuses.Corrupted, ArchiveVolumeStatuses.Sealed);
        ArchiveVolumeStateMachine.EnsureTransition(ArchiveVolumeStatuses.Uploaded, ArchiveVolumeStatuses.Deleted);
    }

    [Theory]
    [InlineData("Writing", "Deleted")]
    [InlineData("Writing", "Writing")]
    [InlineData("Sealed", "Writing")]
    [InlineData("Sealed", "Deleted")]
    [InlineData("Uploaded", "Corrupted")]
    [InlineData("Corrupted", "Deleted")]
    [InlineData("Deleted", "Writing")]
    public void EnsureTransition_Illegal_Throws(string from, string to)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => ArchiveVolumeStateMachine.EnsureTransition(from, to));
        Assert.Contains(from, ex.Message, StringComparison.Ordinal);
        Assert.Contains(to, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Statuses_ContainsExactlyFiveStatuses()
    {
        Assert.Equal(5, ArchiveVolumeStatuses.All.Count);
        Assert.Contains("Writing", ArchiveVolumeStatuses.All);
        Assert.Contains("Sealed", ArchiveVolumeStatuses.All);
        Assert.Contains("Uploaded", ArchiveVolumeStatuses.All);
        Assert.Contains("Corrupted", ArchiveVolumeStatuses.All);
        Assert.Contains("Deleted", ArchiveVolumeStatuses.All);

        foreach (var status in ArchiveVolumeStatuses.All)
        {
            Assert.True(ArchiveVolumeStatuses.IsKnown(status));
        }

        Assert.False(ArchiveVolumeStatuses.IsKnown("writing"));
        Assert.False(ArchiveVolumeStatuses.IsKnown(null));
    }
}
