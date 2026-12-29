namespace Kds.App.Tests.Printing;

using Kds.App.Printing;
using Xunit;

/// <summary>错误码映射矩阵（设计 §4.6 / §8.2 T5）。</summary>
public sealed class PrintErrorMapperTests
{
    // T5：Win32 错误码 → 白名单 ErrorCode
    [Theory]
    [InlineData(1801, "PRINTER_OFFLINE")]
    [InlineData(5, "IO_ERROR")]
    [InlineData(1722, "IO_ERROR")]
    public void T5_Win32Error_MapsToWhitelistedErrorCode(int win32Error, string expectedErrorCode)
    {
        var outcome = PrintErrorMapper.MapWin32Error(win32Error);

        Assert.Equal(expectedErrorCode, PrintErrorMapper.ToErrorCode(outcome));
        Assert.True(PrintErrorMapper.IsErrorCodeWhitelisted(expectedErrorCode));
    }

    // T5：JobStatus 位 → 结局 / 成功
    [Theory]
    [InlineData(PrintJobStatusFlags.PaperOut, PrintJobOutcome.PaperOut)]
    [InlineData(PrintJobStatusFlags.Offline, PrintJobOutcome.PrinterOffline)]
    [InlineData(PrintJobStatusFlags.UserIntervention, PrintJobOutcome.IoError)]
    [InlineData(PrintJobStatusFlags.Error, PrintJobOutcome.IoError)]
    [InlineData(PrintJobStatusFlags.BlockedDevQ, PrintJobOutcome.IoError)]
    [InlineData(PrintJobStatusFlags.Printed, PrintJobOutcome.Success)]
    public void T5_JobStatusFlags_MapToOutcome(PrintJobStatusFlags status, PrintJobOutcome expected)
    {
        Assert.Equal(expected, PrintErrorMapper.MapJobStatus(status, jobGone: false));
        var mapped = PrintErrorMapper.MapJobStatus(status, jobGone: false);
        Assert.True(mapped == PrintJobOutcome.Success || PrintErrorMapper.IsErrorCodeWhitelisted(PrintErrorMapper.ToErrorCode(mapped)));
    }

    // T5：作业消失且无错误位 → 成功；优先级：缺纸 > 离线 > 错误 > 已打印
    [Fact]
    public void T5_JobDisappearedWithoutErrors_IsSuccess_AndPriorityOrderHolds()
    {
        Assert.Equal(PrintJobOutcome.Success, PrintErrorMapper.MapJobStatus(PrintJobStatusFlags.None, jobGone: true));
        Assert.Equal(PrintJobOutcome.Success, PrintErrorMapper.MapJobStatus(PrintJobStatusFlags.Printing, jobGone: true));
        Assert.Equal(PrintJobOutcome.PaperOut, PrintErrorMapper.MapJobStatus(PrintJobStatusFlags.PaperOut | PrintJobStatusFlags.Offline, jobGone: false));
        Assert.Equal(PrintJobOutcome.PrinterOffline, PrintErrorMapper.MapJobStatus(PrintJobStatusFlags.Offline | PrintJobStatusFlags.Error, jobGone: false));

        // 仍在队列中（无终态）→ TryMap 返回 false
        Assert.False(PrintErrorMapper.TryMapJobStatus(PrintJobStatusFlags.Printing | PrintJobStatusFlags.Spooling, jobGone: false, out _));

        // 错误名 / 状态位名可读
        Assert.Equal("ERROR_INVALID_PRINTER_NAME", PrintErrorMapper.Win32ErrorName(1801));
        Assert.Equal("RPC_S_SERVER_UNAVAILABLE", PrintErrorMapper.Win32ErrorName(1722));
        Assert.Contains("JOB_STATUS_PAPEROUT", PrintErrorMapper.DescribeJobStatus((uint)PrintJobStatusFlags.PaperOut));
        Assert.Equal("JOB_STATUS_NONE", PrintErrorMapper.DescribeJobStatus(0));

        // 白名单：COVER_OPEN 在枚举里存在但映射表的默认值 UNKNOWN 也在白名单
        Assert.True(PrintErrorMapper.IsErrorCodeWhitelisted("UNKNOWN"));
        Assert.True(PrintErrorMapper.IsErrorCodeWhitelisted("COVER_OPEN"));
        Assert.False(PrintErrorMapper.IsErrorCodeWhitelisted("LEASE_EXPIRED"));
        Assert.Null(PrintErrorMapper.ToErrorCode(PrintJobOutcome.Success));
    }
}
