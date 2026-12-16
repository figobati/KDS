using Kds.App.Core;
using Xunit;

namespace Kds.App.Tests;

/// <summary>页面 → 宿主窗口消息解析：最小化 / 关闭（app.html 顶栏按钮）。</summary>
public sealed class WebMessageCommandTests
{
    [Theory]
    [InlineData("minimize", WebMessageCommand.Minimize)]
    [InlineData("MINIMIZE", WebMessageCommand.Minimize)]
    [InlineData(" close ", WebMessageCommand.Close)]
    [InlineData("Close", WebMessageCommand.Close)]
    public void Parse_RecognizesWindowControlCommands(string message, WebMessageCommand expected)
    {
        Assert.Equal(expected, WebMessageCommands.Parse(message));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("unknown")]
    [InlineData("minimized")]
    [InlineData("{\"act\":\"minimize\"}")]
    public void Parse_ReturnsNoneForAnythingElse(string? message)
    {
        Assert.Equal(WebMessageCommand.None, WebMessageCommands.Parse(message));
    }
}
