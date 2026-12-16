using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Kds.App.Views;

/// <summary>profile 损坏对话框的三种选择（设计 §3.4）。</summary>
public enum ProfileErrorChoice
{
    /// <summary>打开配置向导。</summary>
    Setup,

    /// <summary>重试（重新读取 profile）。</summary>
    Retry,

    /// <summary>退出。</summary>
    Exit,
}

/// <summary>原生错误框/确认框（纯 WPF 窗口，不依赖第三方控件）。</summary>
public static class Dialogs
{
    /// <summary>系统原生错误框（单按钮）。</summary>
    public static void ShowError(string title, string message)
    {
        MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Error);
    }

    /// <summary>profile 损坏：显示文件路径与原因 + 「打开配置向导 / 重试 / 退出」。</summary>
    public static ProfileErrorChoice ShowProfileError(string path, string reason)
    {
        var result = ProfileErrorChoice.Exit;
        var window = CreateShellWindow("Kds.App 配置文件无效", 680);
        var panel = new StackPanel { Margin = new Thickness(24) };

        panel.Children.Add(new TextBlock
        {
            Text = "屏配置文件无效，无法启动作业屏。",
            FontSize = 19,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Ink,
        });
        panel.Children.Add(new TextBlock
        {
            Text = "文件：" + path,
            Margin = new Thickness(0, 14, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Foreground = Muted,
        });
        panel.Children.Add(new TextBlock
        {
            Text = "原因：" + reason,
            Margin = new Thickness(0, 8, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Foreground = Alarm,
        });

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 26, 0, 0),
        };
        buttons.Children.Add(MakeButton("打开配置向导", 132, false, false, () =>
        {
            result = ProfileErrorChoice.Setup;
            window.Close();
        }));
        buttons.Children.Add(MakeButton("重试", 96, true, false, () =>
        {
            result = ProfileErrorChoice.Retry;
            window.Close();
        }));
        buttons.Children.Add(MakeButton("退出", 96, false, true, () =>
        {
            result = ProfileErrorChoice.Exit;
            window.Close();
        }));
        panel.Children.Add(buttons);

        window.Content = panel;
        window.ShowDialog();
        return result;
    }

    /// <summary>模态确认框；确认返回 true。</summary>
    public static bool Confirm(Window owner, string title, string message, string confirmText, string cancelText)
    {
        var confirmed = false;
        var window = CreateShellWindow(title, 520);
        window.Owner = owner;
        window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock
        {
            Text = message,
            FontSize = 15,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Ink,
        });

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 24, 0, 0),
        };
        buttons.Children.Add(MakeButton(confirmText, 108, false, false, () =>
        {
            confirmed = true;
            window.Close();
        }));
        buttons.Children.Add(MakeButton(cancelText, 96, true, true, () =>
        {
            confirmed = false;
            window.Close();
        }));
        panel.Children.Add(buttons);

        window.Content = panel;
        window.ShowDialog();
        return confirmed;
    }

    private static Window CreateShellWindow(string title, double width)
    {
        return new Window
        {
            Title = title,
            Width = width,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Topmost = true,
            ShowInTaskbar = false,
            Background = Paper,
        };
    }

    private static Button MakeButton(string text, double minWidth, bool isDefault, bool isCancel, Action onClick)
    {
        var button = new Button
        {
            Content = text,
            MinWidth = minWidth,
            Padding = new Thickness(16, 7, 16, 7),
            Margin = new Thickness(8, 0, 0, 0),
            IsDefault = isDefault,
            IsCancel = isCancel,
            FontSize = 14,
        };
        button.Click += (_, _) => onClick();
        return button;
    }

    private static readonly Brush Paper = new SolidColorBrush(Color.FromRgb(0xF5, 0xF6, 0xF8));
    private static readonly Brush Ink = new SolidColorBrush(Color.FromRgb(0x1F, 0x24, 0x2B));
    private static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(0x55, 0x5C, 0x66));
    private static readonly Brush Alarm = new SolidColorBrush(Color.FromRgb(0xB0, 0x4A, 0x00));
}
