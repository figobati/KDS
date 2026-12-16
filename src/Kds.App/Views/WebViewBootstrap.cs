using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Kds.App.Views;

/// <summary>
/// 动态创建 WebView2 控件的初始化辅助：先把控件挂进可视树并等其 Loaded，
/// 再 EnsureCoreWebView2Async（WPF WebView2 要求控件已在窗口可视树内完成加载）。
/// </summary>
internal static class WebViewBootstrap
{
    public static async Task AttachAsync(ContentControl host, WebView2 webView, CoreWebView2Environment environment)
    {
        host.Content = webView;

        if (!webView.IsLoaded)
        {
            var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            RoutedEventHandler? handler = null;
            handler = (_, _) =>
            {
                webView.Loaded -= handler;
                loaded.TrySetResult(true);
            };
            webView.Loaded += handler;

            // 兜底超时：极端情况下（父容器被折叠等）不无限等待，直接尝试初始化
            await Task.WhenAny(loaded.Task, Task.Delay(TimeSpan.FromSeconds(3)));
        }

        await webView.EnsureCoreWebView2Async(environment);
    }
}
