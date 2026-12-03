using System;
using System.Threading;
using System.Windows;

namespace QuickHPControl;

/// <summary>
/// 独立 UI 进程（QuickHPControl.exe --ui）的 WPF Application。
/// 托盘图标与 BIOS/电源管理均在主进程中运行，本进程只负责展示界面并与后台服务通信。
/// </summary>
public partial class App : Application
{
    private EventWaitHandle _uiShowEvent;
    private volatile bool _exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        base.ShutdownMode = ShutdownMode.OnMainWindowClose;
        base.DispatcherUnhandledException += (s, args) => args.Handled = true;

        var mainWindow = new MainWindow();
        base.MainWindow = mainWindow;

        StartUiShowListener();
        mainWindow.Show();
        mainWindow.Activate();
    }

    public void ShowMainWindow()
    {
        if (_exiting || base.MainWindow == null) return;
        base.MainWindow.Show();
        if (base.MainWindow.WindowState == WindowState.Minimized)
        {
            base.MainWindow.WindowState = WindowState.Normal;
        }
        base.MainWindow.Activate();
    }

    private void StartUiShowListener()
    {
        _uiShowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, BackendService.GetUiShowEventName());
        Thread thread = new Thread(() =>
        {
            while (!_exiting)
            {
                try
                {
                    EventWaitHandle evt = _uiShowEvent;
                    if (evt == null) break;
                    if (evt.WaitOne())
                    {
                        if (_exiting) break;
                        if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                        {
                            Dispatcher.BeginInvoke(new Action(ShowMainWindow));
                        }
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
            Name = "UiShowListener"
        };
        thread.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _exiting = true;
        try { _uiShowEvent?.Set(); } catch { }
        try { _uiShowEvent?.Dispose(); } catch { }
        _uiShowEvent = null;
        base.OnExit(e);
    }
}
