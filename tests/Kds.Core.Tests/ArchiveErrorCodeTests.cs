namespace Kds.Core.Tests;

using Kds.Core.Domain.Enums;
using Xunit;

/// <summary>
/// 归档新增 3 个 <see cref="ErrorCode"/>（设计 <c>docs/Design/archive-businessday-logs.md</c> 附录 B / Q1）：
/// 只增不改，线上码 UPPER_SNAKE 由 <see cref="ErrorCodeExtensions.ToWireName"/> 唯一派生。
/// </summary>
public sealed class ArchiveErrorCodeTests
{
    [Theory]
    [InlineData(ErrorCode.ArchiveVolumeMissing, "ARCHIVE_VOLUME_MISSING")]
    [InlineData(ErrorCode.ArchiveVolumeCorrupted, "ARCHIVE_VOLUME_CORRUPTED")]
    [InlineData(ErrorCode.ArchiveSchemaUnsupported, "ARCHIVE_SCHEMA_UNSUPPORTED")]
    public void NewArchiveErrorCodes_MapToExpectedWireNames(ErrorCode code, string expectedWireName)
    {
        Assert.Equal(expectedWireName, code.ToWireName());
    }

    [Fact]
    public void AllErrorCodeWireNames_AreUnique_AndExistingCodesUnchanged()
    {
        var codes = Enum.GetValues<ErrorCode>();
        var wireNames = codes.Select(code => code.ToWireName()).ToArray();

        Assert.Equal(wireNames.Length, wireNames.Distinct(StringComparer.Ordinal).Count());

        // 既有码只增不改（抽样锁定已发布值）。
        Assert.Equal("OK", ErrorCode.Ok.ToWireName());
        Assert.Equal("VALIDATION_FAILED", ErrorCode.ValidationFailed.ToWireName());
        Assert.Equal("ORDER_NOT_FOUND", ErrorCode.OrderNotFound.ToWireName());
        Assert.Equal("AUTH_REQUIRED", ErrorCode.AuthRequired.ToWireName());
        Assert.Equal("VOID_NOT_FOUND", ErrorCode.VoidNotFound.ToWireName());

        Assert.Contains(ErrorCode.ArchiveVolumeMissing, codes);
        Assert.Contains(ErrorCode.ArchiveVolumeCorrupted, codes);
        Assert.Contains(ErrorCode.ArchiveSchemaUnsupported, codes);
    }
}
