namespace Kds.App.Core;

/// <summary>页面顶栏窗口控制按钮经 <c>window.chrome.webview.postMessage</c> 发来的宿主指令。</summary>
public enum WebMessageCommand
{
    /// <summary>空消息或未识别的文本：忽略。</summary>
    None,

    /// <summary>最小化窗口。</summary>
    Minimize,

    /// <summary>关闭窗口（作业屏 kiosk 下等同退出应用）。</summary>
    Close,
}

/// <summary>页面 → 宿主窗口消息解析（app.html 顶栏「最小化 / 关闭」按钮，浏览器直接访问时不会产生消息）。</summary>
public static class WebMessageCommands
{
    /// <summary>最小化指令文本。</summary>
    public const string MinimizeText = "minimize";

    /// <summary>关闭指令文本。</summary>
    public const string CloseText = "close";

    /// <summary>解析消息文本（去首尾空白、忽略大小写）；空值或未知文本返回 <see cref="WebMessageCommand.None"/>。</summary>
    public static WebMessageCommand Parse(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return WebMessageCommand.None;
        }

        var text = message.Trim();
        if (string.Equals(text, MinimizeText, StringComparison.OrdinalIgnoreCase))
        {
            return WebMessageCommand.Minimize;
        }

        if (string.Equals(text, CloseText, StringComparison.OrdinalIgnoreCase))
        {
            return WebMessageCommand.Close;
        }

        return WebMessageCommand.None;
    }
}
