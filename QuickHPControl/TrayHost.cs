using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace QuickHPControl;

/// <summary>
/// 托盘主进程宿主：
/// - 在独立的 AboveNormal 优先级 STA 线程上运行 Win32Tray，不加载任何 WPF Window / Mica / Theme 资源。
/// - 托盘右键菜单响应优先级第一，即使 UI 进程在 100% CPU 下卡死或正在加载，托盘菜单依然秒开秒响应。
/// </summary>
public sealed class TrayHost : IDisposable
{
    private const int TAG_ENERGY_SAVER = -5;
    private const int TAG_SHOW_WINDOW = -4;
    private const int TAG_EXIT = -3;
    private const int TAG_AUTO_START = -1;
    private const int TAG_SEPARATOR = -10;
    private const int TAG_PLACEHOLDER = -99;

    private readonly BackendService _backend;
    private readonly ManualResetEventSlim _trayReady = new ManualResetEventSlim(false);
    private readonly HashSet<int> _modeTags = new HashSet<int>();

    private Dispatcher _trayDispatcher;
    private Win32Tray _tray;
    private int _lastTrayMode = -1;
    private int _trayIconGeneration;
    private bool _autoStartChecked;
    private bool _energySaverChecked;
    private volatile bool _exiting;

    private EventWaitHandle _showWindowEvent;
    private Thread _trayThread;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public TrayHost(BackendService backend)
    {
        _backend = backend;
    }

    public void Run(bool hideOnStartup)
    {
        // 读取一次节能模式初值，托盘菜单在连接前就可用
        _energySaverChecked = EnergySaverManager.GetState() == EnergySaverManager.STATE_ON;

        // 1. 最高优先级：启动独立的高优先级托盘线程并立即创建托盘图标
        _trayThread = new Thread(TrayThreadMain)
        {
            IsBackground = false,
            Name = "Win32TrayThread",
            Priority = ThreadPriority.AboveNormal
        };
        _trayThread.SetApartmentState(ApartmentState.STA);
        _trayThread.Start();

        _trayReady.Wait();

        // 2. 绑定后台服务事件到托盘线程
        _backend.TrayModesUpdated = (modes, cur) =>
            RunOnTrayThread(() => BuildTrayMenu(true, modes, cur));
        _backend.TrayCurrentModeUpdated = cur =>
            RunOnTrayThread(() => UpdateCurrentMode(cur));
        _backend.TrayEnergySaverUpdated = on =>
            RunOnTrayThread(() => UpdateEnergySaverMenuState(on));
        _backend.TrayAutoStartUpdated = on =>
            RunOnTrayThread(() => UpdateAutoStartMenuState(on));

        // 3. 启动单实例唤醒监听与后台服务
        StartShowWindowListener();
        _backend.Start();

        // 4. 若非 --hide 启动，则异步拉起独立 UI 进程（绝不阻塞托盘）
        if (!hideOnStartup)
        {
            _backend.ShowUiProcess();
        }

        // 等待托盘线程退出
        _trayThread.Join();
    }

    private void TrayThreadMain()
    {
        try
        {
            _trayDispatcher = Dispatcher.CurrentDispatcher;
            CreateTrayIcon();
        }
        finally
        {
            _trayReady.Set();
        }

        Dispatcher.Run();
    }

    private void RunOnTrayThread(Action action)
    {
        if (_exiting) return;
        Dispatcher d = _trayDispatcher;
        if (d == null || d.HasShutdownStarted || d.HasShutdownFinished) return;
        try
        {
            d.BeginInvoke(action, DispatcherPriority.Normal);
        }
        catch { }
    }

    private void CreateTrayIcon()
    {
        _tray = new Win32Tray();
        using (Icon icon = CreateTrayIconFromGlyph("\uE9CE"))
        {
            _tray.SetIcon(icon.Handle);
        }
        _tray.SetTooltip("HP 性能控制");
        _tray.LeftClicked += () => _backend.ShowUiProcess();
        _tray.MenuItemClicked += Tray_MenuItemClicked;
        BuildTrayMenu(false);
        _tray.Visible = true;
    }

    private Icon CreateTrayIconFromGlyph(string glyph)
    {
        try
        {
            return CreateFluentIcon(glyph, "#57c0ff", 64);
        }
        catch
        {
            try
            {
                Icon assoc = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);
                if (assoc != null) return assoc;
            }
            catch { }

            return (Icon)SystemIcons.Application.Clone();
        }
    }

    private Icon CreateFluentIcon(string glyph, string colorHex, int size)
    {
        Color color = ColorTranslator.FromHtml(colorHex);
        using Bitmap bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(bitmap))
        {
            g.Clear(Color.Transparent);
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;
            float fontSize = size * 0.88f;
            using GraphicsPath path = new GraphicsPath();
            using Font font = new Font("Segoe Fluent Icons", fontSize, FontStyle.Regular, GraphicsUnit.Pixel);
            using SolidBrush brush = new SolidBrush(color);
            using StringFormat format = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center
            };
            path.AddString(glyph, font.FontFamily, (int)font.Style, fontSize, new RectangleF(0f, 0f, size, size), format);
            g.FillPath(brush, path);
            using Pen pen = new Pen(color, 1f) { LineJoin = LineJoin.Round };
            g.DrawPath(pen, path);
        }

        IntPtr hicon = bitmap.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(hicon).Clone();
        }
        finally
        {
            DestroyIcon(hicon);
        }
    }

    private void BuildTrayMenu(bool connected, List<int> supportedModes = null, int currentMode = -1)
    {
        if (_tray == null || _tray.IsDisposed) return;

        _tray.ClearMenuItems();
        _modeTags.Clear();

        if (connected && supportedModes != null)
        {
            if (supportedModes.Count > 0)
            {
                foreach (int mode in supportedModes)
                {
                    string modeName = ModeNamesHelper.GetModeName(mode);
                    bool isChecked = mode == currentMode;
                    _tray.AddMenuItem(modeName, mode, isChecked);
                    _modeTags.Add(mode);
                }
            }
            else
            {
                _tray.AddMenuItem("（无可用模式）", TAG_PLACEHOLDER, false, false, true);
            }
        }
        else
        {
            _tray.AddMenuItem("（加载中）", TAG_PLACEHOLDER, false, false, true);
        }

        _tray.AddMenuItem("", TAG_SEPARATOR, false, true);
        _tray.AddMenuItem("系统节能模式", TAG_ENERGY_SAVER, _energySaverChecked, false, false);
        _tray.AddMenuItem("", TAG_SEPARATOR, false, true);
        _tray.AddMenuItem("显示界面", TAG_SHOW_WINDOW);
        _tray.AddMenuItem("", TAG_SEPARATOR, false, true);
        _tray.AddMenuItem("开机自启", TAG_AUTO_START, _autoStartChecked, false, !connected);
        _tray.AddMenuItem("", TAG_SEPARATOR, false, true);
        _tray.AddMenuItem("退出", TAG_EXIT);

        if (connected && currentMode >= 0)
        {
            UpdateTrayIcon(currentMode);
        }
        _tray.RefreshShowingMenu();
    }

    private void UpdateCurrentMode(int currentMode)
    {
        if (_tray == null || _tray.IsDisposed) return;

        foreach (int tag in _modeTags)
        {
            _tray.SetMenuItemChecked(tag, tag == currentMode);
        }
        UpdateTrayIcon(currentMode);
        _tray.RefreshShowingMenu();
    }

    private void UpdateTrayIcon(int mode)
    {
        if (_tray == null || _tray.IsDisposed || mode == _lastTrayMode) return;

        _lastTrayMode = mode;
        int generation = Interlocked.Increment(ref _trayIconGeneration);
        if (!MainWindow.ModeIcons.TryGetValue(mode, out var glyph))
        {
            glyph = "\uE9CE";
        }

        _ = Task.Run(() =>
        {
            Icon icon = CreateTrayIconFromGlyph(glyph);
            IntPtr handle = icon.Handle;
            try
            {
                Dispatcher d = _trayDispatcher;
                if (d == null || d.HasShutdownStarted || d.HasShutdownFinished)
                {
                    icon.Dispose();
                    return;
                }

                d.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (_tray != null && !_tray.IsDisposed && generation == Volatile.Read(ref _trayIconGeneration))
                        {
                            _tray.SetIcon(handle);
                        }
                    }
                    finally
                    {
                        icon.Dispose();
                    }
                }), DispatcherPriority.Background);
            }
            catch
            {
                icon.Dispose();
            }
        });
    }

    private void UpdateAutoStartMenuState(bool enabled)
    {
        _autoStartChecked = enabled;
        _tray?.SetMenuItemChecked(TAG_AUTO_START, enabled);
        _tray?.RefreshShowingMenu();
    }

    private void UpdateEnergySaverMenuState(bool enabled)
    {
        _energySaverChecked = enabled;
        _tray?.SetMenuItemChecked(TAG_ENERGY_SAVER, enabled);
        _tray?.RefreshShowingMenu();
    }

    private void Tray_MenuItemClicked(int tag)
    {
        if (tag >= 0)
        {
            foreach (int t in _modeTags)
            {
                _tray.SetMenuItemChecked(t, t == tag);
            }
            _ = _backend.SetModeAsync(tag, "托盘");
            return;
        }

        switch (tag)
        {
            case TAG_SHOW_WINDOW:
                _backend.ShowUiProcess();
                break;

            case TAG_ENERGY_SAVER:
                bool newEs = !_energySaverChecked;
                _energySaverChecked = newEs;
                _tray.SetMenuItemChecked(TAG_ENERGY_SAVER, newEs);
                _ = _backend.SetEnergySaverAsync(newEs, "托盘");
                break;

            case TAG_AUTO_START:
                bool newAs = !_autoStartChecked;
                _autoStartChecked = newAs;
                _tray.SetMenuItemChecked(TAG_AUTO_START, newAs);
                _ = _backend.SetAutoStartAsync(newAs, "托盘");
                break;

            case TAG_EXIT:
                ExitApplication();
                break;
        }
    }

    private void StartShowWindowListener()
    {
        _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "Global\\QuickHPControl_ShowWindow");
        Thread thread = new Thread(() =>
        {
            while (!_exiting)
            {
                try
                {
                    EventWaitHandle evt = _showWindowEvent;
                    if (evt == null) break;
                    if (evt.WaitOne())
                    {
                        if (_exiting) break;
                        _backend.ShowUiProcess();
                    }
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch
                {
                    if (_exiting) break;
                    Thread.Sleep(100);
                }
            }
        })
        {
            IsBackground = true,
            Name = "ShowWindowListener"
        };
        thread.Start();
    }

    private void ExitApplication()
    {
        if (_exiting) return;
        _exiting = true;

        try { _showWindowEvent?.Set(); } catch { }
        try { _showWindowEvent?.Dispose(); } catch { }
        _showWindowEvent = null;

        try
        {
            if (_tray != null)
            {
                _tray.Visible = false;
                _tray.Dispose();
                _tray = null;
            }
        }
        catch { }

        _backend.Dispose();
        _trayDispatcher?.BeginInvokeShutdown(DispatcherPriority.Normal);
    }

    public void Dispose()
    {
        ExitApplication();
        _trayReady.Dispose();
    }
}
