using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace QuickHPControl;

/// <summary>
/// 后台核心服务（运行在托盘主进程中，完全不依赖 WPF UI 线程）。
///
/// 负责：
/// 1. BIOS WMI 连接、轮询、看门狗自愈
/// 2. 系统睡眠/休眠/唤醒/插拔电源事件处理
/// 3. 节能模式、开机自启、风扇控制
/// 4. 通过 Named Pipe 向独立 UI 进程（--ui）提供状态快照与命令通道
/// </summary>
public sealed class BackendService : IDisposable
{
    public const string TASK_NAME = "QuickHPControlAutoStart";
    public const string UI_SHOW_EVENT_PREFIX = "Local\\QuickHPControl_UI_Show_";
    public const string UI_MUTEX_PREFIX = "Local\\QuickHPControl_UI_SingleInstance_";

    private const int POLL_INTERVAL_MS = 2000;
    private const int WATCHDOG_INTERVAL_MS = 5000;
    private const int WATCHDOG_STALE_SECONDS = 20;
    private const int LOG_MAX_LINES = 400;

    private readonly BiosWmiClient _bios = new BiosWmiClient();
    private readonly object _stateLock = new object();
    private readonly object _logLock = new object();
    private readonly object _resumeLock = new object();
    private readonly object _uiProcLock = new object();

    private Timer _pollTimer;
    private Timer _watchdogTimer;
    private CancellationTokenSource _resumeCts;
    private readonly CancellationTokenSource _shutdownCts = new CancellationTokenSource();

    private int _pollBusy;
    private int _connectBusy;
    private volatile bool _isSuspended;
    private volatile bool _isExiting;
    private DateTime _lastSuccessUtc = DateTime.UtcNow;

    // ── 状态缓存（供 UI 进程随时无阻塞读取）──
    private string _connStatus = "未连接";
    private bool _connError;
    private string _runStatus = "就绪";
    private bool _runError;
    private bool _showManualRefresh;
    private List<int> _supportedModes = new List<int>();
    private int _currentMode = -1;
    private string _powerStatus = "—";
    private string _versionText = "—";
    private bool _energySaverKnown;
    private bool _energySaverOn;
    private bool _fanSupported;
    private int _fanCount;
    private string[] _fanNames = Array.Empty<string>();
    private bool _maxFan;
    private int[] _fanLevels = Array.Empty<int>();
    private bool _autoStartEnabled;

    // ── 日志环形缓冲 ──
    private readonly List<LogEntry> _logs = new List<LogEntry>(LOG_MAX_LINES);
    private long _logSeq;

    // ── UI 子进程跟踪 ──
    private Process _uiProcess;

    // ── 托盘同步回调 ──
    public Action<List<int>, int> TrayModesUpdated { get; set; }
    public Action<int> TrayCurrentModeUpdated { get; set; }
    public Action<bool> TrayEnergySaverUpdated { get; set; }
    public Action<bool> TrayAutoStartUpdated { get; set; }

    private struct LogEntry
    {
        public long Seq;
        public string Text;
    }

    public static string GetPipeName() =>
        "QuickHPControl_IPC_" + Process.GetCurrentProcess().SessionId;

    public static string GetUiShowEventName() =>
        UI_SHOW_EVENT_PREFIX + Process.GetCurrentProcess().SessionId;

    public static string GetUiMutexName() =>
        UI_MUTEX_PREFIX + Process.GetCurrentProcess().SessionId;

    public BackendService()
    {
        _bios.LogCallback = Log;
    }

    public void Start()
    {
        Log("HP 性能控制 " + GetAppVersionText() + " 启动（BIOS 直连 + 托盘独立进程模式）");

        // 初次读取节能模式和自启状态
        _ = Task.Run(() =>
        {
            RefreshEnergySaverState();
            RefreshAutoStartStatus();
            LogHpBridgeStatus();
        });

        try
        {
            SystemEvents.PowerModeChanged += SystemEvents_PowerModeChanged;
        }
        catch (Exception ex)
        {
            Log("注册电源事件失败（不影响使用）: " + ex.Message);
        }

        StartWatchdog();
        StartPipeServer();
        _ = ConnectAsync("启动");
    }

    public void Log(string message)
    {
        string line = "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + message;
        lock (_logLock)
        {
            _logSeq++;
            _logs.Add(new LogEntry { Seq = _logSeq, Text = line });
            if (_logs.Count > LOG_MAX_LINES)
            {
                int removeCount = LOG_MAX_LINES / 4;
                _logs.RemoveRange(0, removeCount);
            }
        }
    }

    public static string GetAppVersionText()
    {
        try
        {
            Version v = Assembly.GetExecutingAssembly().GetName().Version;
            if (v == null) return "v3.0.0";
            return "v" + v.Major + "." + v.Minor + "." + v.Build;
        }
        catch
        {
            return "v3.0.0";
        }
    }

    private void LogHpBridgeStatus()
    {
        try
        {
            if (!HpSystemControlBridge.IsAvailable)
            {
                Log("未找到 HP 状态存储（本机可能没装 HP 组件），跳过 HP 侧同步");
                return;
            }

            string path = HpSystemControlBridge.HivePath;
            int balanced = HpSystemControlBridge.ReadStoredBalancedMode();
            int trigger = HpSystemControlBridge.ReadTriggerSource();

            Log("HP 状态存储: " + path);
            Log("  HP 记录的平衡系列 = "
                + (balanced < 0 ? "读取失败" : ModeNamesHelper.GetModeName(balanced))
                + "，triggerSource = "
                + (trigger == int.MinValue
                    ? "读取失败"
                    : trigger + (trigger == 0 ? "（UserAction，正常）" : "（Other，会被 HP 抢模式）")));
        }
        catch (Exception ex)
        {
            Log("检测 HP 状态存储异常: " + ex.Message);
        }
    }

    // ================================================================
    //  电源事件：睡眠 / 休眠 / 唤醒 / 插拔充电器
    // ================================================================

    private void SystemEvents_PowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (_isExiting) return;

        // SystemEvents 运行在专用线程上，不要阻塞它；切到线程池异步处理
        ThreadPool.QueueUserWorkItem(_ => HandlePowerModeChanged(e.Mode));
    }

    private void HandlePowerModeChanged(PowerModes mode)
    {
        if (_isExiting) return;

        try
        {
            switch (mode)
            {
                case PowerModes.Suspend:
                    Log("系统进入睡眠/休眠，暂停轮询并断开 BIOS 通道...");
                    _isSuspended = true;
                    CancelPendingResume();
                    StopPolling();
                    try { _bios.Disconnect(); } catch { }
                    lock (_stateLock)
                    {
                        _connStatus = "系统休眠中";
                        _connError = false;
                        _runStatus = "等待系统唤醒...";
                        _runError = false;
                    }
                    break;

                case PowerModes.Resume:
                    Log("系统从睡眠/休眠唤醒，准备恢复 BIOS 通道...");
                    _isSuspended = false;
                    StopPolling();
                    _lastSuccessUtc = DateTime.UtcNow;
                    StartResumeWithRetry();
                    break;

                case PowerModes.StatusChange:
                    if (_isSuspended) break;
                    // 插拔充电器时，Windows/HP 可能会自动切换电源模式与节能模式
                    RefreshEnergySaverState();
                    _ = Task.Run(() =>
                    {
                        if (_isExiting || _isSuspended) return;
                        if (_bios.IsConnected)
                        {
                            if (Interlocked.CompareExchange(ref _pollBusy, 1, 0) == 0)
                            {
                                try { RefreshAllSync(); }
                                finally { Volatile.Write(ref _pollBusy, 0); }
                            }
                        }
                        else if (Volatile.Read(ref _connectBusy) == 0)
                        {
                            _ = ConnectAsync("电源状态变更");
                        }
                    });
                    break;
            }
        }
        catch (Exception ex)
        {
            Log("处理电源事件异常: " + ex.Message);
        }
    }

    private void CancelPendingResume()
    {
        lock (_resumeLock)
        {
            if (_resumeCts != null)
            {
                try { _resumeCts.Cancel(); } catch { }
                try { _resumeCts.Dispose(); } catch { }
                _resumeCts = null;
            }
        }
    }

    private void StartResumeWithRetry()
    {
        CancellationToken token;
        lock (_resumeLock)
        {
            if (_resumeCts != null)
            {
                try { _resumeCts.Cancel(); } catch { }
                try { _resumeCts.Dispose(); } catch { }
            }
            _resumeCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            token = _resumeCts.Token;
        }

        _ = Task.Run(async () =>
        {
            int[] delays = { 800, 1500, 2500, 3500, 5000 };
            foreach (int delay in delays)
            {
                try { await Task.Delay(delay, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }

                if (_isExiting || _isSuspended || token.IsCancellationRequested) return;

                if (await ConnectAsync("唤醒恢复").ConfigureAwait(false))
                {
                    Log("唤醒后已恢复 BIOS 通道");
                    return;
                }
            }

            if (!_isExiting && !_isSuspended)
            {
                Log("唤醒后多次重连均未成功，交给看门狗继续尝试");
            }
        });
    }

    // ================================================================
    //  看门狗 & 轮询
    // ================================================================

    private void StartWatchdog()
    {
        _watchdogTimer?.Dispose();
        _watchdogTimer = new Timer(_ => WatchdogTick(), null, WATCHDOG_INTERVAL_MS, WATCHDOG_INTERVAL_MS);
    }

    private void WatchdogTick()
    {
        if (_isExiting || _isSuspended) return;
        if (Volatile.Read(ref _connectBusy) != 0) return;

        double idle = (DateTime.UtcNow - _lastSuccessUtc).TotalSeconds;

        // 修复：即使 !_bios.IsConnected（例如唤醒重试全部失败后），看门狗也要负责拉起重连
        if (!_bios.IsConnected || idle > WATCHDOG_STALE_SECONDS)
        {
            _lastSuccessUtc = DateTime.UtcNow;
            Log(!_bios.IsConnected
                ? "看门狗检测到 BIOS 通道未连接，触发自动重连"
                : "状态已 " + (int)idle + " 秒未成功刷新，触发自动重连");
            _ = ConnectAsync("看门狗");
        }
    }

    private void StartPolling()
    {
        StopPolling();
        _pollTimer = new Timer(_ => PollTick(), null, POLL_INTERVAL_MS, POLL_INTERVAL_MS);
    }

    private void StopPolling()
    {
        _pollTimer?.Dispose();
        _pollTimer = null;
        Volatile.Write(ref _pollBusy, 0);
    }

    private void PollTick()
    {
        if (_isExiting || _isSuspended) return;
        if (Volatile.Read(ref _connectBusy) != 0) return;
        if (Interlocked.CompareExchange(ref _pollBusy, 1, 0) != 0) return;

        try
        {
            if (!_bios.IsConnected)
            {
                Log("BIOS 通道已断开，尝试重新连接...");
                SetConnState("连接断开", true, "正在重新连接...", true, false);
                _ = ConnectAsync("断线重连");
                return;
            }

            if (!RefreshAllSync())
            {
                Log("读取失败，尝试重新连接...");
                SetConnState("连接异常", true, "正在重新连接...", true, false);
                _ = ConnectAsync("读取失败重连");
            }
        }
        catch (Exception ex)
        {
            Log("轮询异常: " + ex.Message);
            _ = ConnectAsync("轮询异常重连");
        }
        finally
        {
            Volatile.Write(ref _pollBusy, 0);
        }
    }

    private void SetConnState(string conn, bool connErr, string run, bool runErr, bool showManual)
    {
        lock (_stateLock)
        {
            _connStatus = conn;
            _connError = connErr;
            _runStatus = run;
            _runError = runErr;
            _showManualRefresh = showManual;
        }
    }

    // ================================================================
    //  连接与状态刷新
    // ================================================================

    public Task<bool> ConnectAsync(string reason)
    {
        return Task.Run(() => ConnectInternal(reason));
    }

    private bool ConnectInternal(string reason)
    {
        if (_isExiting || _isSuspended) return false;
        if (Interlocked.CompareExchange(ref _connectBusy, 1, 0) != 0) return false;

        try
        {
            StopPolling();
            try { _bios.Disconnect(); } catch { }

            if (_isExiting || _isSuspended) return false;

            SetConnState("正在连接 BIOS...", false, "正在打开 BIOS 接口...", false, false);

            if (!_bios.Connect())
            {
                Log("[" + reason + "] BIOS 通道连接失败: " + (_bios.GetLastError() ?? "未知错误"));
                SetConnState("连接失败", true, "无法打开 BIOS 接口，请确认以管理员身份运行", true, true);
                return false;
            }

            SetConnState("已连接", false, "正在读取状态...", false, false);

            if (!RefreshAllSync())
            {
                Log("[" + reason + "] 已打开 BIOS 接口但读取失败");
                SetConnState("读取失败", true, "已打开 BIOS 接口但读取失败", true, true);
                return false;
            }

            List<int> modes = _bios.GetSupportedModes();
            int curMode;
            lock (_stateLock)
            {
                _supportedModes = modes;
                curMode = _currentMode;
                _fanSupported = _bios.IsFanSupported;
                _fanCount = _bios.FanCount;
            }

            if (_bios.IsFanSupported)
            {
                string[] fanNames = BuildFanTypeNames();
                lock (_stateLock)
                {
                    _fanNames = fanNames;
                }
                Log("风扇控制已启用：" + _bios.FanCount + " 个风扇（" + string.Join("、", fanNames) + "）");
            }

            TrayModesUpdated?.Invoke(new List<int>(modes), curMode);
            RefreshEnergySaverState();
            StartPolling();

            SetConnState("已连接", false, "运行中", false, false);
            Log("[" + reason + "] 系统就绪，轮询已启动");
            return true;
        }
        catch (Exception ex)
        {
            Log("[" + reason + "] 连接过程异常: " + ex.Message);
            SetConnState("连接异常", true, "连接过程异常", true, true);
            return false;
        }
        finally
        {
            Volatile.Write(ref _connectBusy, 0);
        }
    }

    private bool RefreshAllSync()
    {
        try
        {
            string status = _bios.GetStatus();
            if (status == null)
            {
                Log("读取 BIOS 状态失败: " + (_bios.GetLastError() ?? "未知错误"));
                return false;
            }

            bool fanSup = _bios.IsFanSupported;
            bool maxFan = false;
            int[] levels = null;
            if (fanSup)
            {
                _bios.GetMaxFan(out maxFan);
                levels = _bios.GetFanLevels();
            }

            int mode = -1;
            string power = "—";
            string version = "—";
            bool energySaverOn = false;
            bool energySaverKnown = false;

            foreach (string part in status.Split('|'))
            {
                int idx = part.IndexOf(':');
                if (idx < 0) continue;

                string key = part.Substring(0, idx);
                string val = part.Substring(idx + 1);
                switch (key)
                {
                    case "MODE":
                        int.TryParse(val, out mode);
                        break;
                    case "POWER":
                        power = val;
                        break;
                    case "VERSION":
                        version = val;
                        break;
                    case "ESAVER":
                        energySaverKnown = val == "开" || val == "关";
                        energySaverOn = val == "开";
                        break;
                }
            }

            if (mode < 0)
            {
                Log("读取当前模式失败: " + (_bios.GetLastError() ?? "未知错误"));
                return false;
            }

            bool modeChanged;
            bool esaverChanged = false;
            lock (_stateLock)
            {
                modeChanged = _currentMode != mode;
                _currentMode = mode;
                _powerStatus = power;
                _versionText = version;
                _fanSupported = fanSup;
                _fanCount = _bios.FanCount;
                if (fanSup)
                {
                    _maxFan = maxFan;
                    _fanLevels = levels ?? Array.Empty<int>();
                }
                if (energySaverKnown)
                {
                    esaverChanged = !_energySaverKnown || _energySaverOn != energySaverOn;
                    _energySaverKnown = true;
                    _energySaverOn = energySaverOn;
                }
            }

            if (modeChanged)
            {
                TrayCurrentModeUpdated?.Invoke(mode);
            }
            if (energySaverKnown && esaverChanged)
            {
                TrayEnergySaverUpdated?.Invoke(energySaverOn);
            }

            _lastSuccessUtc = DateTime.UtcNow;
            return true;
        }
        catch (Exception ex)
        {
            Log("刷新状态异常: " + ex.Message);
            return false;
        }
    }

    private string[] BuildFanTypeNames()
    {
        int[] types = _bios.GetFanTypes();
        int count = Math.Max(1, _bios.FanCount);
        var names = new string[count];
        for (int i = 0; i < count; i++)
        {
            names[i] = (types != null && i < types.Length && types[i] > 0)
                ? BiosWmiClient.FanTypeName(types[i])
                : ("风扇 " + (i + 1));
        }
        return names;
    }

    // ================================================================
    //  写操作（托盘 & UI 共用，全部在后台执行）
    // ================================================================

    public Task<(bool ok, string error)> SetModeAsync(int mode, string source = "界面")
    {
        return Task.Run(() =>
        {
            if (!_bios.IsConnected)
            {
                return (false, "BIOS 未连接");
            }

            Log("【" + source + "】设置模式: " + ModeNamesHelper.GetModeName(mode));
            bool ok = _bios.SetMode(mode);
            if (ok)
            {
                Log("【" + source + "】设置成功");
                lock (_stateLock)
                {
                    _currentMode = mode;
                }
                RefreshAllSync();
                TrayCurrentModeUpdated?.Invoke(mode);
                return (true, (string)null);
            }

            string err = _bios.GetLastError() ?? "未知错误";
            Log("【" + source + "】设置失败: " + err);
            int cur;
            lock (_stateLock) { cur = _currentMode; }
            TrayCurrentModeUpdated?.Invoke(cur);
            return (false, err);
        });
    }

    public void RefreshEnergySaverState()
    {
        int state = EnergySaverManager.GetState();
        if (state < 0) return;
        bool on = state == EnergySaverManager.STATE_ON;
        lock (_stateLock)
        {
            _energySaverKnown = true;
            _energySaverOn = on;
        }
        TrayEnergySaverUpdated?.Invoke(on);
    }

    public Task<(bool ok, string error)> SetEnergySaverAsync(bool on, string source = "界面")
    {
        return Task.Run(async () =>
        {
            Log("【" + source + "】设置系统节能模式: " + (on ? "开" : "关"));
            bool ok = _bios.SetEnergySaver(on, out string err);
            if (ok)
            {
                Log("【" + source + "】系统节能模式已" + (on ? "开启" : "关闭"));
                lock (_stateLock)
                {
                    _energySaverKnown = true;
                    _energySaverOn = on;
                }
                TrayEnergySaverUpdated?.Invoke(on);

                await Task.Delay(600).ConfigureAwait(false);
                RefreshEnergySaverState();
                return (true, (string)null);
            }

            Log("【" + source + "】设置系统节能模式失败: " + (err ?? "未知错误"));
            RefreshEnergySaverState();
            return (false, err ?? "未知错误");
        });
    }

    public Task<(bool ok, string error)> SetMaxFanAsync(bool on)
    {
        return Task.Run(() =>
        {
            if (!_bios.IsFanSupported) return (false, "本机不支持风扇控制");
            Log("设置最大转速: " + (on ? "开" : "关"));
            bool ok = _bios.SetMaxFan(on);
            if (ok)
            {
                Log("最大转速已" + (on ? "开启" : "关闭"));
                lock (_stateLock) { _maxFan = on; }
                return (true, (string)null);
            }
            string err = _bios.GetLastError() ?? "未知错误";
            Log("设置最大转速失败: " + err);
            return (false, err);
        });
    }

    public Task<(bool ok, string error)> SetFanLevelsAsync(int[] levels)
    {
        return Task.Run(() =>
        {
            if (!_bios.IsFanSupported) return (false, "本机不支持风扇控制");
            Log("设置风扇转速级别: " + string.Join(",", levels));
            bool ok = _bios.SetFanLevels(levels);
            if (ok)
            {
                Log("转速级别已写入 BIOS（返回码 0）");
                RefreshAllSync();
                return (true, (string)null);
            }
            string err = _bios.GetLastError() ?? "未知错误";
            Log("设置转速级别失败: " + err);
            return (false, err);
        });
    }

    // ================================================================
    //  开机自启（schtasks）
    // ================================================================

    public void RefreshAutoStartStatus()
    {
        bool exists = false;
        try
        {
            using Process p = Process.Start(new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = "/query /tn \"" + TASK_NAME + "\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (p != null)
            {
                p.WaitForExit(5000);
                exists = p.ExitCode == 0;
            }
        }
        catch
        {
            exists = false;
        }

        lock (_stateLock)
        {
            _autoStartEnabled = exists;
        }
        TrayAutoStartUpdated?.Invoke(exists);
    }

    public Task<(bool ok, string error)> SetAutoStartAsync(bool enable, string source = "界面")
    {
        return Task.Run(() =>
        {
            bool ok = enable ? CreateScheduledTask() : DeleteScheduledTask();
            if (ok)
            {
                Log("【" + source + "】已" + (enable ? "启用" : "禁用") + "开机自动启动");
                lock (_stateLock) { _autoStartEnabled = enable; }
                TrayAutoStartUpdated?.Invoke(enable);
                return (true, (string)null);
            }

            Log("【" + source + "】" + (enable ? "启用" : "禁用") + "开机自启失败");
            bool cur;
            lock (_stateLock) { cur = _autoStartEnabled; }
            TrayAutoStartUpdated?.Invoke(cur);
            return (false, "计划任务操作失败");
        });
    }

    private bool CreateScheduledTask()
    {
        try
        {
            string fileName = Assembly.GetExecutingAssembly().Location;
            try
            {
                string mm = Process.GetCurrentProcess().MainModule?.FileName;
                if (!string.IsNullOrEmpty(mm)) fileName = mm;
            }
            catch { }

            string arguments = "/c schtasks.exe /create /tn \"" + TASK_NAME + "\" /tr \"\\\"" + fileName + "\\\" --hide\" /sc onlogon /rl highest /f";
            ProcessStartInfo startInfo = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = arguments,
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                Verb = "runas"
            };

            using Process p = Process.Start(startInfo);
            if (p == null) return false;
            p.WaitForExit(30000);
            if (p.ExitCode == 0)
            {
                Log("任务计划已创建: " + TASK_NAME);
                return true;
            }
            Log("schtasks 返回退出码: " + p.ExitCode);
            return false;
        }
        catch (Exception ex)
        {
            Log("创建计划任务异常: " + ex.Message);
            return false;
        }
    }

    private bool DeleteScheduledTask()
    {
        try
        {
            string arguments = "/c schtasks.exe /delete /tn \"" + TASK_NAME + "\" /f";
            ProcessStartInfo startInfo = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = arguments,
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                Verb = "runas"
            };

            using Process p = Process.Start(startInfo);
            if (p == null) return false;
            p.WaitForExit(30000);
            if (p.ExitCode == 0)
            {
                Log("任务计划已删除: " + TASK_NAME);
                return true;
            }
            Log("schtasks 删除返回退出码: " + p.ExitCode);
            return false;
        }
        catch (Exception ex)
        {
            Log("删除计划任务异常: " + ex.Message);
            return false;
        }
    }

    // ================================================================
    //  独立 UI 子进程管理
    // ================================================================

    public void ShowUiProcess()
    {
        if (_isExiting) return;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            lock (_uiProcLock)
            {
                try
                {
                    if (_uiProcess != null && !_uiProcess.HasExited)
                    {
                        // 尝试唤醒已有 UI 进程
                        try
                        {
                            using EventWaitHandle evt = EventWaitHandle.OpenExisting(GetUiShowEventName());
                            evt.Set();
                            return;
                        }
                        catch
                        {
                            // 事件未就绪，可能正在启动中；若进程刚启动则等待即可
                        }
                    }

                    string exePath = Assembly.GetExecutingAssembly().Location;
                    try
                    {
                        string mm = Process.GetCurrentProcess().MainModule?.FileName;
                        if (!string.IsNullOrEmpty(mm)) exePath = mm;
                    }
                    catch { }

                    _uiProcess?.Dispose();
                    _uiProcess = Process.Start(new ProcessStartInfo
                    {
                        FileName = exePath,
                        Arguments = "--ui",
                        UseShellExecute = false
                    });
                }
                catch (Exception ex)
                {
                    Log("启动界面进程失败: " + ex.Message);
                }
            }
        });
    }

    // ================================================================
    //  Named Pipe IPC Server（与 --ui 进程通信）
    // ================================================================

    private void StartPipeServer()
    {
        Thread t = new Thread(PipeServerLoop)
        {
            IsBackground = true,
            Name = "IpcPipeServer"
        };
        t.Start();
    }

    private void PipeServerLoop()
    {
        string pipeName = GetPipeName();
        while (!_isExiting && !_shutdownCts.IsCancellationRequested)
        {
            try
            {
                var server = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                IAsyncResult ar = server.BeginWaitForConnection(null, null);
                int signaled = WaitHandle.WaitAny(new[] { ar.AsyncWaitHandle, _shutdownCts.Token.WaitHandle });
                if (signaled != 0)
                {
                    try { server.Dispose(); } catch { }
                    break;
                }

                server.EndWaitForConnection(ar);
                // 每个连接交给线程池处理，立即继续监听下一个连接
                ThreadPool.QueueUserWorkItem(_ => HandlePipeClient(server));
            }
            catch
            {
                if (_isExiting || _shutdownCts.IsCancellationRequested) break;
                Thread.Sleep(200);
            }
        }
    }

    private void HandlePipeClient(NamedPipeServerStream server)
    {
        try
        {
            using (server)
            using (var reader = new StreamReader(server, new UTF8Encoding(false), false, 4096, true))
            using (var writer = new StreamWriter(server, new UTF8Encoding(false), 4096, true) { AutoFlush = true })
            {
                string line;
                while (!_isExiting && (line = reader.ReadLine()) != null)
                {
                    string response = ProcessPipeCommand(line);
                    writer.WriteLine(response);
                }
            }
        }
        catch
        {
            // 客户端断开或管道异常，静默关闭本次连接
        }
    }

    private string ProcessPipeCommand(string cmd)
    {
        if (string.IsNullOrEmpty(cmd)) return "ERR|empty";
        string[] parts = cmd.Split('|');
        string op = parts[0];

        switch (op)
        {
            case "PING":
                return _isExiting ? "EXITING" : "PONG";

            case "GET_STATE":
                return BuildStateSnapshot();

            case "GET_LOGS":
                long since = 0;
                if (parts.Length > 1) long.TryParse(parts[1], out since);
                return BuildLogsSnapshot(since);

            case "SET_MODE":
                if (parts.Length < 2 || !int.TryParse(parts[1], out int mode))
                    return "ERR|invalid mode";
                var modeRes = SetModeAsync(mode, "界面").GetAwaiter().GetResult();
                return modeRes.ok ? "OK" : "ERR|" + (modeRes.error ?? "失败");

            case "SET_ESAVER":
                if (parts.Length < 2) return "ERR|invalid arg";
                bool wantEs = parts[1] == "1";
                var esRes = SetEnergySaverAsync(wantEs, "界面").GetAwaiter().GetResult();
                return esRes.ok ? "OK" : "ERR|" + (esRes.error ?? "失败");

            case "SET_MAXFAN":
                if (parts.Length < 2) return "ERR|invalid arg";
                var mfRes = SetMaxFanAsync(parts[1] == "1").GetAwaiter().GetResult();
                return mfRes.ok ? "OK" : "ERR|" + (mfRes.error ?? "失败");

            case "SET_FANLEVELS":
                if (parts.Length < 2) return "ERR|invalid arg";
                string[] strs = parts[1].Split(',');
                var lvls = new List<int>();
                foreach (string s in strs)
                {
                    if (int.TryParse(s, out int v)) lvls.Add(v);
                }
                if (lvls.Count == 0) return "ERR|empty levels";
                var flRes = SetFanLevelsAsync(lvls.ToArray()).GetAwaiter().GetResult();
                return flRes.ok ? "OK" : "ERR|" + (flRes.error ?? "失败");

            case "SET_AUTOSTART":
                if (parts.Length < 2) return "ERR|invalid arg";
                var asRes = SetAutoStartAsync(parts[1] == "1", "界面").GetAwaiter().GetResult();
                return asRes.ok ? "OK" : "ERR|" + (asRes.error ?? "失败");

            case "RECONNECT":
                _ = ConnectAsync("手动刷新");
                return "OK";

            default:
                return "ERR|unknown command";
        }
    }

    private static string EncodeB64(string text) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(text ?? ""));

    private string BuildStateSnapshot()
    {
        lock (_stateLock)
        {
            long latestSeq;
            lock (_logLock) { latestSeq = _logSeq; }

            return "STATE"
                + "|CONN=" + EncodeB64(_connStatus)
                + "|CONN_ERR=" + (_connError ? "1" : "0")
                + "|RUN=" + EncodeB64(_runStatus)
                + "|RUN_ERR=" + (_runError ? "1" : "0")
                + "|MANUAL=" + (_showManualRefresh ? "1" : "0")
                + "|MODES=" + string.Join(",", _supportedModes)
                + "|MODE=" + _currentMode
                + "|POWER=" + EncodeB64(_powerStatus)
                + "|VERSION=" + EncodeB64(_versionText)
                + "|ESAVER_KNOWN=" + (_energySaverKnown ? "1" : "0")
                + "|ESAVER=" + (_energySaverOn ? "1" : "0")
                + "|FAN_SUP=" + (_fanSupported ? "1" : "0")
                + "|FAN_CNT=" + _fanCount
                + "|FAN_NAMES=" + EncodeB64(string.Join(",", _fanNames))
                + "|FAN_MAX=" + (_maxFan ? "1" : "0")
                + "|FAN_LEVELS=" + string.Join(",", _fanLevels)
                + "|AUTOSTART=" + (_autoStartEnabled ? "1" : "0")
                + "|CONNECTED=" + (_bios.IsConnected ? "1" : "0")
                + "|LOG_SEQ=" + latestSeq;
        }
    }

    private string BuildLogsSnapshot(long sinceSeq)
    {
        var sb = new StringBuilder();
        long latestSeq;
        lock (_logLock)
        {
            latestSeq = _logSeq;
            for (int i = 0; i < _logs.Count; i++)
            {
                if (_logs[i].Seq > sinceSeq)
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(_logs[i].Text);
                }
            }
        }
        return "LOGS|" + latestSeq + "|" + EncodeB64(sb.ToString());
    }

    public void Dispose()
    {
        if (_isExiting) return;
        _isExiting = true;

        try { SystemEvents.PowerModeChanged -= SystemEvents_PowerModeChanged; } catch { }
        CancelPendingResume();
        StopPolling();
        _watchdogTimer?.Dispose();
        _watchdogTimer = null;

        try { _shutdownCts.Cancel(); } catch { }
        try { _shutdownCts.Dispose(); } catch { }

        Log("程序已退出");
        Task.Run(() =>
        {
            try { _bios.Dispose(); } catch { }
        });

        lock (_uiProcLock)
        {
            try { _uiProcess?.Dispose(); } catch { }
            _uiProcess = null;
        }
    }
}

internal static class ModeNamesHelper
{
    public static string GetModeName(int mode)
    {
        switch (mode)
        {
            case 0: return "性能模式";
            case 1: return "平衡模式";
            case 2: return "最冷模式";
            case 3: return "安静模式";
            case 4: return "省电模式";
            case 5: return "智能模式";
            case 6: return "静音模式";
            default: return "未知模式(" + mode + ")";
        }
    }
}
