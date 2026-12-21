using System.Security.Principal;

namespace WinRecall;

internal static class Program
{
    private const string GlobalMutexName = @"Global\WinRecall.SingleInstance";
    private const string LocalMutexName = @"Local\WinRecall.SingleInstance";

    [STAThread]
    private static void Main(string[] args)
    {
        Mutex mutex;
        try
        {
            mutex = new Mutex(initiallyOwned: false, name: GlobalMutexName);
        }
        catch (UnauthorizedAccessException)
        {
            // 极少数会话/权限环境下 Global 命名对象不可用，退回会话级互斥。
            mutex = new Mutex(initiallyOwned: false, name: LocalMutexName);
        }

        bool owned = false;
        try
        {
            try
            {
                owned = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                // 上一个实例异常退出，接管互斥体。
                owned = true;
            }
            catch (UnauthorizedAccessException)
            {
                owned = false;
            }

            if (!owned)
            {
                MessageBox.Show(
                    "WinRecall 已经在运行。",
                    "WinRecall",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                return;
            }

            RunApplication(args);
        }
        finally
        {
            if (owned)
            {
                try
                {
                    mutex.ReleaseMutex();
                }
                catch
                {
                    // 忽略释放失败。
                }
            }

            mutex.Dispose();
        }
    }

    private static void RunApplication(string[] args)
    {
        bool startHidden = args.Any(a => string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase));

        // manifest 已经声明 PerMonitorV2；这里的调用是防御性兜底。
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        // UI 线程异常不再弹出 .NET 崩溃对话框，改为写日志并给出可读提示。
        Application.ThreadException += (_, e) =>
        {
            AppLog.Error($"UI 线程异常: {e.Exception}");
            MessageBox.Show(
                $"发生未处理的界面异常，已写入日志：\n{e.Exception.Message}\n\n{AppLog.LogPath}",
                "WinRecall",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AppLog.Error($"未处理异常: {e.ExceptionObject}");

        try
        {
            AppLog.Info($"启动 PID {Environment.ProcessId}，托盘启动 {startHidden}");
            Application.Run(new MainForm(startHidden));
            AppLog.Info($"消息循环结束 PID {Environment.ProcessId}");
        }
        catch (Exception ex)
        {
            AppLog.Error($"未处理异常: {ex}");
            MessageBox.Show(
                ex.ToString(),
                "WinRecall 启动失败",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }

    public static bool IsAdministrator()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}
