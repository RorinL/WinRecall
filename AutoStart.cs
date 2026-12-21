using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace WinRecall;

/// <summary>
/// 开机自启：通过任务计划程序创建登录任务（最高权限，登录时不弹 UAC），
/// 并以 --tray 参数启动，直接驻留托盘。开关状态保存在系统任务计划里，不写入 config.json。
/// 任务 XML 显式关闭了“仅电池时不启动/改用电池时停止”并取消 3 天运行时长限制。
/// </summary>
public static class AutoStart
{
    public const string TaskName = "WinRecall";

    private const string TrayArgument = "--tray";
    private const string TaskXmlNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    public static bool IsEnabled()
    {
        return RunSchTasks("/Query", "/TN", TaskName) == 0;
    }

    public static bool SetEnabled(bool enabled, out string? error)
    {
        error = null;

        if (enabled)
        {
            string? exePath = Environment.ProcessPath;
            string? sid = WindowsIdentity.GetCurrent().User?.Value;
            if (string.IsNullOrEmpty(exePath) || string.IsNullOrEmpty(sid))
            {
                error = "无法获取程序路径或当前用户 SID";
                return false;
            }

            string? taskXmlPath = null;
            try
            {
                taskXmlPath = Path.Combine(Path.GetTempPath(), $"WinRecall-task-{Guid.NewGuid():N}.xml");

                // 任务计划程序要求 XML 为 Unicode；用 XmlWriter 显式写成 UTF-16。
                var writerSettings = new XmlWriterSettings { Encoding = Encoding.Unicode, Indent = true };
                using (XmlWriter writer = XmlWriter.Create(taskXmlPath, writerSettings))
                {
                    BuildTaskXml(exePath, sid).Save(writer);
                }

                int code = RunSchTasks(out string output, "/Create", "/TN", TaskName, "/XML", taskXmlPath, "/F");
                if (code == 0)
                {
                    AppLog.Info($"开机自启已启用：\"{exePath}\" {TrayArgument}");
                    return true;
                }

                error = $"创建计划任务失败（schtasks 退出码 {code}）{FormatOutput(output)}";
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (!string.IsNullOrEmpty(taskXmlPath))
                {
                    try
                    {
                        File.Delete(taskXmlPath);
                    }
                    catch
                    {
                        // 临时文件删除失败不影响结果。
                    }
                }
            }
        }

        int deleteCode = RunSchTasks(out string deleteOutput, "/Delete", "/TN", TaskName, "/F");
        if (deleteCode == 0)
        {
            AppLog.Info("开机自启已关闭");
            return true;
        }

        if (!IsEnabled())
        {
            // 任务本来就不存在。
            return true;
        }

        error = $"删除计划任务失败（schtasks 退出码 {deleteCode}）{FormatOutput(deleteOutput)}";
        return false;
    }

    private static string FormatOutput(string output)
    {
        output = output.Trim();
        return string.IsNullOrEmpty(output) ? string.Empty : $"：{output}";
    }

    private static XDocument BuildTaskXml(string exePath, string sid)
    {
        XNamespace ns = TaskXmlNamespace;
        string now = DateTime.Now.ToString("yyyy-MM-dd'T'HH:mm:ss");
        string author = $"{Environment.UserDomainName}\\{Environment.UserName}";

        return new XDocument(
            new XDeclaration("1.0", "utf-16", null),
            new XElement(ns + "Task", new XAttribute("version", "1.2"),
                new XElement(ns + "RegistrationInfo",
                    new XElement(ns + "Date", now),
                    new XElement(ns + "Author", author),
                    new XElement(ns + "URI", @"\WinRecall")),
                new XElement(ns + "Principals",
                    new XElement(ns + "Principal", new XAttribute("id", "Author"),
                        new XElement(ns + "UserId", sid),
                        new XElement(ns + "LogonType", "InteractiveToken"),
                        new XElement(ns + "RunLevel", "HighestAvailable"))),
                new XElement(ns + "Settings",
                    new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"),
                    new XElement(ns + "DisallowStartIfOnBatteries", "false"),
                    new XElement(ns + "StopIfGoingOnBatteries", "false"),
                    new XElement(ns + "AllowHardTerminate", "true"),
                    new XElement(ns + "StartWhenAvailable", "true"),
                    new XElement(ns + "RunOnlyIfNetworkAvailable", "false"),
                    new XElement(ns + "IdleSettings",
                        new XElement(ns + "StopOnIdleEnd", "false"),
                        new XElement(ns + "RestartOnIdle", "false")),
                    new XElement(ns + "AllowStartOnDemand", "true"),
                    new XElement(ns + "Enabled", "true"),
                    new XElement(ns + "Hidden", "false"),
                    new XElement(ns + "RunOnlyIfIdle", "false"),
                    new XElement(ns + "WakeToRun", "false"),
                    new XElement(ns + "ExecutionTimeLimit", "PT0S"),
                    new XElement(ns + "Priority", "7")),
                new XElement(ns + "Triggers",
                    new XElement(ns + "LogonTrigger",
                        new XElement(ns + "Enabled", "true"),
                        new XElement(ns + "StartBoundary", now))),
                new XElement(ns + "Actions", new XAttribute("Context", "Author"),
                    new XElement(ns + "Exec",
                        new XElement(ns + "Command", exePath),
                        new XElement(ns + "Arguments", TrayArgument)))));
    }

    private static int RunSchTasks(params string[] arguments) => RunSchTasks(out _, arguments);

    private static int RunSchTasks(out string output, params string[] arguments)
    {
        output = string.Empty;

        try
        {
            var startInfo = new ProcessStartInfo("schtasks.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            foreach (string argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            using Process? process = Process.Start(startInfo);
            if (process == null)
            {
                return -1;
            }

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(15000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // 忽略终止失败。
                }

                output = "schtasks 超时";
                return -1;
            }

            output = (stdoutTask.GetAwaiter().GetResult() + stderrTask.GetAwaiter().GetResult()).Trim();
            return process.ExitCode;
        }
        catch (Exception ex)
        {
            output = ex.Message;
            AppLog.Warn($"调用 schtasks 失败: {ex.Message}");
            return -1;
        }
    }
}
