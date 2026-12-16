using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Kds.App.Core;
using Kds.App.Platform;

namespace Kds.App.Views;

/// <summary>
/// 屏配置向导（设计 §3.7）：原生 WPF（无 WebView2、无管理员权限、不写 %ProgramData%/数据库）。
/// 字段：Profile → ServerBaseUrl → 显示器 → 作业屏终端 → DeviceKey → 开机自启；
/// 「测试连接」「保存并启动」「取消」。
/// </summary>
public partial class SetupWindow : Window
{
    private readonly ProfileStore _store = new();
    private ScreenProfile? _existingProfile;
    private IReadOnlyList<MonitorDescriptor> _monitors = Array.Empty<MonitorDescriptor>();

    public SetupWindow(string? profilePrefill, string? serverPrefill)
    {
        InitializeComponent();

        AutoStartBox.IsChecked = true;
        ProfileBox.Text = string.IsNullOrWhiteSpace(profilePrefill) ? _store.FindNextFreeProfileName() : profilePrefill!;
        ServerBox.Text = string.IsNullOrWhiteSpace(serverPrefill) ? ProfileRules.DefaultServerBaseUrl : ServerUrl.EnsureNormalized(serverPrefill);

        LoadMonitors(null);

        if (!string.IsNullOrWhiteSpace(profilePrefill))
        {
            PrefillFromExisting(profilePrefill!);
        }
    }

    private void PrefillFromExisting(string profileName)
    {
        var load = _store.Load(profileName);
        if (load.Status != ProfileLoadStatus.Loaded || load.Profile is null)
        {
            return;
        }

        _existingProfile = load.Profile;
        ServerBox.Text = load.Profile.ServerBaseUrl;
        TerminalIdBox.Text = load.Profile.TerminalId ?? string.Empty;
        AutoStartBox.IsChecked = StartupShortcut.Exists(profileName);

        if (!string.IsNullOrWhiteSpace(load.Profile.MonitorDeviceName))
        {
            LoadMonitors(load.Profile.MonitorDeviceName);
        }
        else if (load.Profile.MonitorIndex is >= 1 && load.Profile.MonitorIndex <= MonitorCombo.Items.Count)
        {
            MonitorCombo.SelectedIndex = load.Profile.MonitorIndex.Value - 1;
        }
    }

    private void LoadMonitors(string? selectDeviceName)
    {
        _monitors = MonitorEnumerator.Enumerate();
        MonitorCombo.Items.Clear();
        for (var i = 0; i < _monitors.Count; i++)
        {
            MonitorCombo.Items.Add(new MonitorItem(i + 1, _monitors[i]));
        }

        if (_monitors.Count == 0)
        {
            MonitorCombo.SelectedIndex = -1;
            return;
        }

        var targetIndex = 0;
        if (!string.IsNullOrWhiteSpace(selectDeviceName))
        {
            var found = -1;
            for (var i = 0; i < _monitors.Count; i++)
            {
                if (string.Equals(_monitors[i].DeviceName, selectDeviceName, StringComparison.OrdinalIgnoreCase))
                {
                    found = i;
                    break;
                }
            }

            if (found >= 0)
            {
                targetIndex = found;
            }
        }

        MonitorCombo.SelectedIndex = targetIndex;
    }

    private void OnRefreshMonitorsClick(object sender, RoutedEventArgs e)
    {
        var selected = (MonitorCombo.SelectedItem as MonitorItem)?.Monitor.DeviceName;
        LoadMonitors(selected);
        SetStatus($"已刷新显示器列表（{_monitors.Count} 台）。", false);
    }

    private void OnTerminalSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TerminalIdBox is null)
        {
            return;
        }

        if (TerminalCombo.SelectedItem is TerminalItem item)
        {
            TerminalIdBox.Text = item.Option.Uid.ToString("D");
        }
    }

    private async void OnLoadTerminalsClick(object sender, RoutedEventArgs e)
    {
        if (!TryGetServerUrl(out var server, out var serverError))
        {
            SetStatus(serverError, true);
            return;
        }

        LoadTerminalsButton.IsEnabled = false;
        SetStatus("正在读取终端列表…", false);
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            var result = await FetchTerminalsAsync(http, server);
            if (!result.Ok)
            {
                SetStatus("读取终端列表失败（可手工粘贴 GUID）：" + result.Error, true);
                return;
            }

            TerminalCombo.Items.Clear();
            foreach (var option in result.Items)
            {
                TerminalCombo.Items.Add(new TerminalItem(option));
            }

            if (result.Items.Count == 0)
            {
                SetStatus("服务返回 0 个终端，可手工粘贴 GUID。", false);
                return;
            }

            var current = TerminalIdBox.Text.Trim();
            var matchIndex = 0;
            for (var i = 0; i < result.Items.Count; i++)
            {
                if (string.Equals(result.Items[i].Uid.ToString("D"), current, StringComparison.OrdinalIgnoreCase))
                {
                    matchIndex = i;
                    break;
                }
            }

            TerminalCombo.SelectedIndex = matchIndex;
            TerminalIdBox.Text = result.Items[matchIndex].Uid.ToString("D");
            SetStatus($"已读取 {result.Items.Count} 个终端。", false);
        }
        finally
        {
            LoadTerminalsButton.IsEnabled = true;
        }
    }

    private async void OnTestConnectionClick(object sender, RoutedEventArgs e)
    {
        if (!TryGetServerUrl(out var server, out var serverError))
        {
            SetStatus(serverError, true);
            return;
        }

        TestConnectionButton.IsEnabled = false;
        SetStatus("正在测试连接…", false);
        try
        {
            using (var pageHttp = new HttpClient(new HttpClientHandler { UseProxy = false })
            {
                Timeout = TimeSpan.FromSeconds(10)
            })
            {
                var page = await WebProbe.GetAsync(pageHttp, server + "/app.html", CancellationToken.None);
                if (page.Status != ProbeStatus.Ok)
                {
                    SetStatus("测试连接失败：app.html 不可访问 —— " + page.Message, true);
                    return;
                }
            }

            using (var apiHttp = new HttpClient(new HttpClientHandler { UseProxy = false })
            {
                Timeout = TimeSpan.FromSeconds(10)
            })
            {
                var terminals = await FetchTerminalsAsync(apiHttp, server);
                if (!terminals.Ok)
                {
                    SetStatus("测试连接失败：/api/Admin/terminals 异常 —— " + terminals.Error, true);
                    return;
                }

                SetStatus($"连接成功：app.html 可访问，终端 {terminals.Items.Count} 个。", false);
            }
        }
        finally
        {
            TestConnectionButton.IsEnabled = true;
        }
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        var profileName = ProfileBox.Text.Trim();
        var nameError = ProfileRules.ValidateName(profileName);
        if (nameError is not null)
        {
            SetStatus(nameError, true);
            return;
        }

        if (!TryGetServerUrl(out var server, out var serverError))
        {
            SetStatus(serverError, true);
            return;
        }

        var terminalText = TerminalIdBox.Text.Trim();
        string terminalId = string.Empty;
        if (terminalText.Length > 0)
        {
            if (!Guid.TryParse(terminalText, out var terminalGuid))
            {
                SetStatus("终端 ID 不是合法 GUID：可点「读取终端列表」选择，或手工粘贴 GUID。", true);
                return;
            }

            terminalId = terminalGuid.ToString("D");
        }

        var monitorItem = MonitorCombo.SelectedItem as MonitorItem;
        var keepExisting = _existingProfile is not null && string.Equals(_existingProfile.Profile, profileName, StringComparison.Ordinal);

        var deviceKeyProtected = string.Empty;
        var plainKey = DeviceKeyBox.Password;
        if (!string.IsNullOrEmpty(plainKey))
        {
            try
            {
                deviceKeyProtected = DeviceKeyProtection.Protect(plainKey);
            }
            catch (Exception ex)
            {
                SetStatus("DeviceKey 加密失败：" + ex.Message, true);
                return;
            }
        }
        else if (keepExisting)
        {
            deviceKeyProtected = _existingProfile!.DeviceKeyProtected ?? string.Empty;
        }

        var profile = new ScreenProfile
        {
            SchemaVersion = ScreenProfile.CurrentSchemaVersion,
            Profile = profileName,
            ServerBaseUrl = server,
            MonitorDeviceName = monitorItem?.Monitor.DeviceName,
            MonitorIndex = monitorItem?.Position,
            Fullscreen = true,
            Kiosk = true,
            TerminalId = terminalId,
            DeviceKeyProtected = deviceKeyProtected,
            Operator = keepExisting ? _existingProfile!.Operator ?? string.Empty : string.Empty,
            PollMilliseconds = keepExisting ? _existingProfile!.PollMilliseconds : null,
        };

        try
        {
            _store.Save(profile);
        }
        catch (Exception ex)
        {
            SetStatus("保存 profile 失败：" + ex.Message, true);
            ShellLog.Error("保存 profile 失败", ex);
            return;
        }

        var exePath = Environment.ProcessPath ?? string.Empty;
        try
        {
            if (AutoStartBox.IsChecked == true)
            {
                StartupShortcut.CreateOrUpdate(profileName, exePath);
            }
            else
            {
                StartupShortcut.Delete(profileName);
            }
        }
        catch (Exception ex)
        {
            ShellLog.Error("更新 Startup 快捷方式失败", ex);
            SetStatus("profile 已保存，但更新开机自启快捷方式失败：" + ex.Message, true);
            return;
        }

        try
        {
            if (string.IsNullOrEmpty(exePath))
            {
                throw new InvalidOperationException("无法确定 Kds.App.exe 路径");
            }

            Process.Start(new ProcessStartInfo(exePath, $"--mode screen --profile {profileName}")
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty,
            });
        }
        catch (Exception ex)
        {
            ShellLog.Error("向导启动作业屏失败", ex);
            SetStatus("profile 已保存，但启动作业屏失败：" + ex.Message, true);
            return;
        }

        ShellLog.Info($"向导保存 profile={profileName}（{server}），已启动作业屏");
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private bool TryGetServerUrl(out string server, out string error)
    {
        server = string.Empty;
        if (!ServerUrl.TryNormalize(ServerBox.Text, out server, out var reason))
        {
            error = "Master 地址非法：" + reason;
            return false;
        }

        error = string.Empty;
        return true;
    }

    private void SetStatus(string text, bool isError)
    {
        StatusText.Text = text;
        StatusText.Foreground = isError
            ? new SolidColorBrush(Color.FromRgb(0xB0, 0x4A, 0x00))
            : new SolidColorBrush(Color.FromRgb(0x55, 0x5C, 0x66));
    }

    private static async Task<(bool Ok, IReadOnlyList<TerminalOption> Items, string Error)> FetchTerminalsAsync(HttpClient http, string serverBaseUrl)
    {
        var url = serverBaseUrl + "/api/Admin/terminals";
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseContentRead);
            var body = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
            {
                return (false, Array.Empty<TerminalOption>(), $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}".Trim());
            }

            if (!TerminalList.TryParse(body, out var items, out var parseError))
            {
                return (false, Array.Empty<TerminalOption>(), parseError);
            }

            return (true, items, string.Empty);
        }
        catch (TaskCanceledException)
        {
            return (false, Array.Empty<TerminalOption>(), "请求超时");
        }
        catch (HttpRequestException ex)
        {
            return (false, Array.Empty<TerminalOption>(), "无法连接服务：" + ex.Message);
        }
    }

    private sealed record MonitorItem(int Position, MonitorDescriptor Monitor)
    {
        public override string ToString() => MonitorOrder.FormatLabel(Position, Monitor);
    }

    private sealed record TerminalItem(TerminalOption Option)
    {
        public override string ToString() => TerminalList.FormatLabel(Option);
    }
}
