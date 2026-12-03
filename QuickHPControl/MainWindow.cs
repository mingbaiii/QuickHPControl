using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using iNKORE.UI.WPF.Modern.Controls;

namespace QuickHPControl;

public partial class MainWindow : Window, IComponentConnector
{
    private static readonly SolidColorBrush ErrorBrush = CreateFrozenErrorBrush();

    private readonly Dictionary<int, ToggleButton> _modeButtons = new Dictionary<int, ToggleButton>();
    private readonly SemaphoreSlim _pipeLock = new SemaphoreSlim(1, 1);

    private NamedPipeClientStream _pipe;
    private StreamReader _pipeReader;
    private StreamWriter _pipeWriter;

    private DispatcherTimer _pollTimer;
    private int _pollBusy;
    private int _currentMode = -1;
    private string _lastModesKey = "";
    private bool _fanSupported;
    private int _fanCount;
    private bool _fanSetupDone;
    private bool _isUpdatingAutoStart;
    private bool _isUpdatingEnergySaver;
    private bool _isUpdatingFan;
    private bool _isClosing;
    private long _lastLogSeq;
    private int _logLineCount;
    private int _pipeFailCount;

    private const int LOG_MAX_LINES = 400;
    private const int UI_POLL_INTERVAL_MS = 1000;

    public static readonly Dictionary<int, string> ModeIcons = new Dictionary<int, string>
    {
        { 0, "\uEC4A" },  // 性能模式
        { 1, "\uE8E3" },  // 平衡模式
        { 2, "\uE9CA" },  // 最冷模式
        { 3, "\uF620" },  // 安静模式
        { 4, "\uEA95" },  // 省电模式
        { 5, "\uE99A" },  // 智能模式
        { 6, "\uF620" }   // 静音模式
    };

    public static readonly Dictionary<int, string> ModeDescriptions = new Dictionary<int, string>
    {
        { 0, "高性能优先" },
        { 1, "自动平衡性能与功耗" },
        { 2, "优先降低温度" },
        { 3, "静音风扇优先" },
        { 4, "延长电池续航" },
        { 5, "自动调节性能" },
        { 6, "最低噪音运行" }
    };

    public static readonly Dictionary<int, string> ModeNames = new Dictionary<int, string>
    {
        { 0, "性能模式" },
        { 1, "平衡模式" },
        { 2, "最冷模式" },
        { 3, "安静模式" },
        { 4, "省电模式" },
        { 5, "智能模式" },
        { 6, "静音模式" }
    };

    public static string GetModeName(int mode) => ModeNamesHelper.GetModeName(mode);

    private static SolidColorBrush CreateFrozenErrorBrush()
    {
        var b = new SolidColorBrush(Color.FromRgb(255, 80, 80));
        b.Freeze();
        return b;
    }

    public MainWindow()
    {
        InitializeComponent();
        MainNavView.SelectedItem = PerformanceItem;
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        StateChanged += MainWindow_StateChanged;
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        TxtAppVersion.Text = BackendService.GetAppVersionText();
        UpdateConnStatus("正在连接后台服务...");
        UpdateRunStatus("正在加载状态...");

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(UI_POLL_INTERVAL_MS) };
        _pollTimer.Tick += (s, args) => _ = PollBackendAsync();
        _pollTimer.Start();

        _ = PollBackendAsync();
    }

    private void MainWindow_Closing(object sender, CancelEventArgs e)
    {
        _isClosing = true;
        _pollTimer?.Stop();
        _pollTimer = null;
        ClosePipe();
    }

    private void MainWindow_StateChanged(object sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            // 最小化即退出独立 UI 进程以释放 WPF/Mica 资源；托盘主进程始终保持常驻
            Close();
        }
    }

    private void MainNavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.IsSettingsSelected)
        {
            PerformancePage.Visibility = Visibility.Collapsed;
            SettingsPage.Visibility = Visibility.Visible;
            TxtLog.ScrollToEnd();
        }
        else if (args.SelectedItem is NavigationViewItem { Tag: var tag })
        {
            string tagStr = tag?.ToString();
            PerformancePage.Visibility = tagStr == "performance" ? Visibility.Visible : Visibility.Collapsed;
            SettingsPage.Visibility = Visibility.Collapsed;
        }
    }

    // ================================================================
    //  Named Pipe 通信（全异步，绝不阻塞 UI 线程）
    // ================================================================

    private async Task<string> SendPipeCommandAsync(string command)
    {
        await _pipeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        EnsurePipeConnected();
                        _pipeWriter.WriteLine(command);
                        string resp = _pipeReader.ReadLine();
                        if (resp != null)
                        {
                            return resp;
                        }
                    }
                    catch
                    {
                        ClosePipe();
                    }
                }
                return null;
            }).ConfigureAwait(false);
        }
        finally
        {
            _pipeLock.Release();
        }
    }

    private void EnsurePipeConnected()
    {
        if (_pipe != null && _pipe.IsConnected) return;

        ClosePipe();
        var client = new NamedPipeClientStream(".", BackendService.GetPipeName(), PipeDirection.InOut, PipeOptions.None);
        client.Connect(1000);
        _pipe = client;
        _pipeReader = new StreamReader(client, new UTF8Encoding(false), false, 4096, true);
        _pipeWriter = new StreamWriter(client, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
    }

    private void ClosePipe()
    {
        try { _pipeReader?.Dispose(); } catch { }
        try { _pipeWriter?.Dispose(); } catch { }
        try { _pipe?.Dispose(); } catch { }
        _pipeReader = null;
        _pipeWriter = null;
        _pipe = null;
    }

    // ================================================================
    //  轮询后台状态 & 日志
    // ================================================================

    private async Task PollBackendAsync()
    {
        if (_isClosing) return;
        if (Interlocked.CompareExchange(ref _pollBusy, 1, 0) != 0) return;

        try
        {
            string stateResp = await SendPipeCommandAsync("GET_STATE");
            if (_isClosing) return;

            if (stateResp == null)
            {
                _pipeFailCount++;
                UpdateConnStatus("后台服务未响应", true);
                UpdateRunStatus("正在重试连接后台服务...", true);
                if (_pipeFailCount >= 5)
                {
                    // 检查后台是否正在退出
                    string ping = await SendPipeCommandAsync("PING");
                    if (ping == "EXITING")
                    {
                        Close();
                    }
                }
                return;
            }

            _pipeFailCount = 0;
            ApplyStateSnapshot(stateResp, out long latestSeq);

            if (latestSeq > _lastLogSeq)
            {
                string logsResp = await SendPipeCommandAsync("GET_LOGS|" + _lastLogSeq);
                if (!_isClosing && logsResp != null)
                {
                    ApplyLogsSnapshot(logsResp);
                }
            }
        }
        catch
        {
            // UI 轮询异常绝不导致窗口崩溃
        }
        finally
        {
            Volatile.Write(ref _pollBusy, 0);
        }
    }

    private static string DecodeB64(string b64)
    {
        if (string.IsNullOrEmpty(b64)) return "";
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(b64)); }
        catch { return ""; }
    }

    private void ApplyStateSnapshot(string raw, out long latestLogSeq)
    {
        latestLogSeq = 0;
        if (!raw.StartsWith("STATE|")) return;

        string conn = "—", run = "—", power = "—", version = "—", modesStr = "", fanNamesStr = "", fanLevelsStr = "";
        bool connErr = false, runErr = false, manual = false, esKnown = false, esOn = false, fanSup = false, maxFan = false, autoStart = false;
        int mode = -1, fanCnt = 0;

        string[] parts = raw.Split('|');
        for (int i = 1; i < parts.Length; i++)
        {
            int idx = parts[i].IndexOf('=');
            if (idx < 0) continue;
            string k = parts[i].Substring(0, idx);
            string v = parts[i].Substring(idx + 1);

            switch (k)
            {
                case "CONN": conn = DecodeB64(v); break;
                case "CONN_ERR": connErr = v == "1"; break;
                case "RUN": run = DecodeB64(v); break;
                case "RUN_ERR": runErr = v == "1"; break;
                case "MANUAL": manual = v == "1"; break;
                case "MODES": modesStr = v; break;
                case "MODE": int.TryParse(v, out mode); break;
                case "POWER": power = DecodeB64(v); break;
                case "VERSION": version = DecodeB64(v); break;
                case "ESAVER_KNOWN": esKnown = v == "1"; break;
                case "ESAVER": esOn = v == "1"; break;
                case "FAN_SUP": fanSup = v == "1"; break;
                case "FAN_CNT": int.TryParse(v, out fanCnt); break;
                case "FAN_NAMES": fanNamesStr = DecodeB64(v); break;
                case "FAN_MAX": maxFan = v == "1"; break;
                case "FAN_LEVELS": fanLevelsStr = v; break;
                case "AUTOSTART": autoStart = v == "1"; break;
                case "LOG_SEQ": long.TryParse(v, out latestLogSeq); break;
            }
        }

        UpdateConnStatus(conn, connErr);
        UpdateRunStatus(run, runErr);
        BtnManualRefresh.Visibility = manual ? Visibility.Visible : Visibility.Collapsed;

        TxtPowerStatus.Text = power;
        TxtVersionSettings.Text = version;

        _currentMode = mode;
        TxtCurrentMode.Text = mode < 0 ? "—" : GetModeName(mode);

        if (modesStr != _lastModesKey)
        {
            _lastModesKey = modesStr;
            var modes = new List<int>();
            foreach (string s in modesStr.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (int.TryParse(s, out int m)) modes.Add(m);
            }
            CreateModeButtons(modes);
        }
        UpdateModeButtons();

        if (esKnown)
        {
            ApplyEnergySaverUi(esOn);
        }

        _isUpdatingAutoStart = true;
        ToggleAutoStart.IsOn = autoStart;
        _isUpdatingAutoStart = false;

        _fanSupported = fanSup;
        _fanCount = fanCnt;
        if (fanSup)
        {
            if (!_fanSetupDone)
            {
                _fanSetupDone = true;
                _isUpdatingFan = true;
                SliderFanLevel.Maximum = BiosWmiClient.FAN_LEVEL_MAX;
                SliderFanLevel.Value = 0;
                _isUpdatingFan = false;
                FanHeaderText.Visibility = Visibility.Visible;
                FanSection.Visibility = Visibility.Visible;
                UpdateFanLevelLabel();
            }

            var lvls = new List<int>();
            foreach (string s in fanLevelsStr.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (int.TryParse(s, out int lv)) lvls.Add(lv);
            }
            UpdateFanUi(maxFan, lvls.ToArray());
        }
        else
        {
            FanHeaderText.Visibility = Visibility.Collapsed;
            FanSection.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyLogsSnapshot(string raw)
    {
        if (!raw.StartsWith("LOGS|")) return;
        string[] parts = raw.Split('|');
        if (parts.Length < 3) return;
        if (!long.TryParse(parts[1], out long seq)) return;

        string text = DecodeB64(parts[2]);
        if (string.IsNullOrEmpty(text))
        {
            _lastLogSeq = seq;
            return;
        }

        string[] lines = text.Split('\n');
        var sb = new StringBuilder();
        foreach (string line in lines)
        {
            sb.Append(line).Append('\n');
            _logLineCount++;
        }
        TxtLog.AppendText(sb.ToString());

        if (_logLineCount > LOG_MAX_LINES)
        {
            int removeLines = _logLineCount - (LOG_MAX_LINES - LOG_MAX_LINES / 4);
            if (removeLines > 0 && removeLines < TxtLog.LineCount)
            {
                int cut = TxtLog.GetCharacterIndexFromLineIndex(removeLines);
                if (cut > 0)
                {
                    TxtLog.Text = TxtLog.Text.Substring(cut);
                    _logLineCount -= removeLines;
                }
            }
        }

        if (SettingsPage.Visibility == Visibility.Visible)
        {
            TxtLog.ScrollToEnd();
        }
        _lastLogSeq = seq;
    }

    private void UpdateConnStatus(string text, bool isError = false)
    {
        TxtConnStatusSettings.Text = text;
        TxtConnStatusSettings.Foreground = isError
            ? ErrorBrush
            : (TryFindResource("TextFillColorSecondaryBrush") as Brush ?? SystemColors.ControlTextBrush);
    }

    private void UpdateRunStatus(string text, bool isError = false)
    {
        TxtRunStatusSettings.Text = text;
        TxtRunStatusSettings.Foreground = isError
            ? ErrorBrush
            : (TryFindResource("TextFillColorSecondaryBrush") as Brush ?? SystemColors.ControlTextBrush);
    }

    // ================================================================
    //  模式切换 UI
    // ================================================================

    private void CreateModeButtons(List<int> modes)
    {
        ModePanel.Children.Clear();
        _modeButtons.Clear();

        foreach (int mode in modes)
        {
            ToggleButton btn = new ToggleButton
            {
                Tag = mode,
                Width = 148,
                Height = 88,
                Margin = new Thickness(4, 4, 4, 4),
                IsChecked = mode == _currentMode
            };

            StackPanel panel = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            if (ModeIcons.TryGetValue(mode, out var icon))
            {
                panel.Children.Add(new FontIcon
                {
                    Glyph = icon,
                    FontSize = 22,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 0, 0, 4),
                    FontFamily = new FontFamily("Segoe Fluent Icons")
                });
            }

            panel.Children.Add(new TextBlock
            {
                Text = GetModeName(mode),
                FontWeight = FontWeights.SemiBold,
                FontSize = 13,
                HorizontalAlignment = HorizontalAlignment.Center
            });

            if (ModeDescriptions.TryGetValue(mode, out var desc))
            {
                panel.Children.Add(new TextBlock
                {
                    Text = desc,
                    FontSize = 11,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = 124,
                    TextAlignment = TextAlignment.Center,
                    Margin = new Thickness(0, 2, 0, 0)
                });
            }

            btn.Content = panel;
            btn.Click += ModeButton_Click;
            _modeButtons[mode] = btn;
            ModePanel.Children.Add(btn);
        }
    }

    private void SetModeButtonsEnabled(bool enabled)
    {
        foreach (var kv in _modeButtons)
        {
            kv.Value.IsEnabled = enabled;
        }
    }

    private void UpdateModeButtons()
    {
        foreach (var kv in _modeButtons)
        {
            kv.Value.IsChecked = kv.Key == _currentMode;
        }
    }

    private async void BtnManualRefresh_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            BtnManualRefresh.Visibility = Visibility.Collapsed;
            await SendPipeCommandAsync("RECONNECT");
            await PollBackendAsync();
        }
        catch { }
    }

    private async void ModeButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is not ToggleButton { Tag: int mode }) return;
            if (mode == _currentMode)
            {
                UpdateModeButtons();
                return;
            }

            SetModeButtonsEnabled(false);
            string resp = await SendPipeCommandAsync("SET_MODE|" + mode);
            if (resp != null && resp.StartsWith("OK"))
            {
                _currentMode = mode;
            }
            await PollBackendAsync();
            SetModeButtonsEnabled(true);
        }
        catch
        {
            SetModeButtonsEnabled(true);
        }
    }

    // ================================================================
    //  系统节能模式
    // ================================================================

    private void ApplyEnergySaverUi(bool on)
    {
        _isUpdatingEnergySaver = true;
        ToggleEnergySaver.IsOn = on;
        _isUpdatingEnergySaver = false;
    }

    private async void ToggleEnergySaver_Toggled(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!IsLoaded || _isUpdatingEnergySaver) return;

            bool want = ToggleEnergySaver.IsOn;
            ToggleEnergySaver.IsEnabled = false;
            string resp = await SendPipeCommandAsync("SET_ESAVER|" + (want ? "1" : "0"));
            if (resp == null || !resp.StartsWith("OK"))
            {
                ApplyEnergySaverUi(!want);
            }
            await PollBackendAsync();
            ToggleEnergySaver.IsEnabled = true;
        }
        catch
        {
            ToggleEnergySaver.IsEnabled = true;
        }
    }

    // ================================================================
    //  风扇控制
    // ================================================================

    private void UpdateFanUi(bool maxFan, int[] levels)
    {
        _isUpdatingFan = true;
        ToggleMaxFan.IsOn = maxFan;
        _isUpdatingFan = false;

        if (levels == null || levels.Length == 0)
        {
            TxtFanDetail.Text = "当前转速级别读取失败";
            return;
        }

        var parts = new List<string>();
        for (int i = 0; i < levels.Length; i++)
        {
            parts.Add("风扇 " + (i + 1) + " = " + levels[i]);
        }
        TxtFanDetail.Text = "当前 BIOS 转速级别：" + string.Join(" · ", parts);
    }

    private void UpdateFanLevelLabel()
    {
        if (TxtFanLevelValue == null) return;
        TxtFanLevelValue.Text = (int)Math.Round(SliderFanLevel.Value) + " / " + (int)SliderFanLevel.Maximum;
    }

    private void SliderFanLevel_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingFan) return;
        UpdateFanLevelLabel();
    }

    private async void ToggleMaxFan_Toggled(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_isUpdatingFan || !_fanSupported) return;
            bool want = ToggleMaxFan.IsOn;
            string resp = await SendPipeCommandAsync("SET_MAXFAN|" + (want ? "1" : "0"));
            if (resp == null || !resp.StartsWith("OK"))
            {
                _isUpdatingFan = true;
                ToggleMaxFan.IsOn = !want;
                _isUpdatingFan = false;
            }
            await PollBackendAsync();
        }
        catch { }
    }

    private async void BtnApplyFanLevel_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!_fanSupported) return;

            int level = (int)Math.Round(SliderFanLevel.Value);
            int count = Math.Max(1, _fanCount);
            var payload = new string[count];
            for (int i = 0; i < count; i++)
            {
                payload[i] = level.ToString();
            }

            BtnApplyFanLevel.IsEnabled = false;
            await SendPipeCommandAsync("SET_FANLEVELS|" + string.Join(",", payload));
            await PollBackendAsync();
            BtnApplyFanLevel.IsEnabled = true;
        }
        catch
        {
            BtnApplyFanLevel.IsEnabled = true;
        }
    }

    // ================================================================
    //  开机自启
    // ================================================================

    private async void ToggleAutoStart_Toggled(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!IsLoaded || _isUpdatingAutoStart) return;

            bool want = ToggleAutoStart.IsOn;
            ToggleAutoStart.IsEnabled = false;
            string resp = await SendPipeCommandAsync("SET_AUTOSTART|" + (want ? "1" : "0"));
            if (resp == null || !resp.StartsWith("OK"))
            {
                _isUpdatingAutoStart = true;
                ToggleAutoStart.IsOn = !want;
                _isUpdatingAutoStart = false;
            }
            await PollBackendAsync();
            ToggleAutoStart.IsEnabled = true;
        }
        catch
        {
            ToggleAutoStart.IsEnabled = true;
        }
    }
}
