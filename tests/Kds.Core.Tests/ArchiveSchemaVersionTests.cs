using Kds.Core.Domain;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// <see cref="ArchiveSchemaVersion"/> 验收用例：设计 §6.4（当前版本 1；高于当前报 <c>ARCHIVE_SCHEMA_UNSUPPORTED</c>）。
/// </summary>
public sealed class ArchiveSchemaVersionTests
{
    [Fact]
    public void Current_IsOne()
    {
        Assert.Equal(1, ArchiveSchemaVersion.Current);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(99, false)]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    public void IsSupported_OnlyCurrentAndBelowWithinRange(int version, bool expected)
    {
        Assert.Equal(expected, ArchiveSchemaVersion.IsSupported(version));
    }

    [Fact]
    public void IsSupported_Nullable_Version_MissingIsUnsupported()
    {
        Assert.True(ArchiveSchemaVersion.IsSupported((int?)1));
        Assert.False(ArchiveSchemaVersion.IsSupported((int?)2));
        Assert.False(ArchiveSchemaVersion.IsSupported((int?)99));
        Assert.False(ArchiveSchemaVersion.IsSupported((int?)null));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(99, true)]
    public void IsTooNew_DetectsFutureSchema(int version, bool expected)
    {
        Assert.Equal(expected, ArchiveSchemaVersion.IsTooNew(version));
    }

    [Fact]
    public void FormatUnsupportedMessage_ContainsErrorCodeAndBothVersions()
    {
        var message = ArchiveSchemaVersion.FormatUnsupportedMessage(99);

        Assert.Contains("ARCHIVE_SCHEMA_UNSUPPORTED", message, StringComparison.Ordinal);
        Assert.Contains("99", message, StringComparison.Ordinal);
        Assert.Contains("1", message, StringComparison.Ordinal);
        Assert.Equal("ARCHIVE_SCHEMA_UNSUPPORTED", ArchiveSchemaVersion.UnsupportedErrorCode);
    }
}
