using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace QuickHPControl;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // 防止未观察到的后台 Task 异常在任何情况下影响进程
        TaskScheduler.UnobservedTaskException += (s, e) => e.SetObserved();
        AppDomain.CurrentDomain.UnhandledException += (s, e) => { _ = e.ExceptionObject; };

        bool isEsaverTest = false;
        bool isUiMode = false;
        bool isHide = false;

        if (args != null)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--esaver-test") isEsaverTest = true;
                else if (args[i] == "--ui") isUiMode = true;
                else if (args[i] == "--hide") isHide = true;
            }
        }

        if (isEsaverTest)
        {
            RunEnergySaverSelfTest();
            return;
        }

        if (isUiMode)
        {
            RunUiProcess();
            return;
        }

        RunTrayBackendProcess(isHide);
    }

    private static void RunTrayBackendProcess(bool hideOnStartup)
    {
        using var singleInstanceMutex = new Mutex(true, "Global\\QuickHPControl_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            SignalExistingInstance();
            return;
        }

        try
        {
            using var backend = new BackendService();
            using var trayHost = new TrayHost(backend);
            trayHost.Run(hideOnStartup);
        }
        finally
        {
            try { singleInstanceMutex.ReleaseMutex(); } catch { }
        }
    }

    private static void RunUiProcess()
    {
        using var uiMutex = new Mutex(true, BackendService.GetUiMutexName(), out bool createdNew);
        if (!createdNew)
        {
            try
            {
                using var evt = EventWaitHandle.OpenExisting(BackendService.GetUiShowEventName());
                evt.Set();
            }
            catch { }
            return;
        }

        try
        {
            var app = new App();
            app.InitializeComponent();
            app.Run();
        }
        finally
        {
            try { uiMutex.ReleaseMutex(); } catch { }
        }
    }

    private static void SignalExistingInstance()
    {
        try
        {
            using EventWaitHandle evt = EventWaitHandle.OpenExisting("Global\\QuickHPControl_ShowWindow");
            evt.Set();
        }
        catch { }
    }

    private static void RunEnergySaverSelfTest()
    {
        var sb = new StringBuilder();
        string path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "QuickHPControl-esaver-test.txt");

        try
        {
            sb.AppendLine("QuickHPControl 节能模式 WNF 通道自检");
            sb.AppendLine("时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("WNF 状态名: 0x41C6013DA3BC3075");
            sb.AppendLine();

            int baseline = EnergySaverManager.GetState();
            sb.AppendLine("基线 EnergySaverState = " + baseline
                          + " (" + EnergySaverManager.Describe(baseline) + ")");

            if (baseline < 0)
            {
                sb.AppendLine("读取失败，终止。");
            }
            else
            {
                bool toOn = baseline != EnergySaverManager.STATE_ON;

                sb.AppendLine();
                sb.AppendLine(">>> 切到 " + (toOn ? "开" : "关"));
                bool ok1 = EnergySaverManager.SetEnabled(toOn, out string err1);
                sb.AppendLine("    SetEnabled -> " + (ok1 ? "成功" : "失败")
                              + (err1 != null ? "  (" + err1 + ")" : ""));
                sb.AppendLine("    读回 = " + EnergySaverManager.Describe(EnergySaverManager.GetState()));

                Thread.Sleep(1200);
                sb.AppendLine("    +1.2s = " + EnergySaverManager.Describe(EnergySaverManager.GetState()));

                sb.AppendLine();
                sb.AppendLine(">>> 还原到 " + baseline);
                bool ok2 = EnergySaverManager.SetEnabled(baseline == EnergySaverManager.STATE_ON, out string err2);
                sb.AppendLine("    SetEnabled -> " + (ok2 ? "成功" : "失败")
                              + (err2 != null ? "  (" + err2 + ")" : ""));

                Thread.Sleep(1200);
                int fin = EnergySaverManager.GetState();
                sb.AppendLine("    最终 = " + fin + " (" + EnergySaverManager.Describe(fin) + ")");
                sb.AppendLine();
                sb.AppendLine(fin == baseline ? "结论: ✓ 通道可用，已还原" : "结论: ✗ 未还原，请手动检查");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine("异常: " + ex);
        }

        sb.AppendLine();
        sb.AppendLine("[DONE]");

        try { System.IO.File.WriteAllText(path, sb.ToString(), Encoding.UTF8); }
        catch { }
    }
}
