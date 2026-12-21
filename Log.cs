using System.Text;

namespace WinRecall;

/// <summary>
/// 轻量文件日志：写入 %APPDATA%\WinRecall\winrecall.log。
/// 最多保留 500 行，达到上限后清空文件重新记录；日志不再显示在界面上。
/// 任何线程都可安全调用。
/// </summary>
public static class AppLog
{
    private const int MaxLines = 500;

    private static readonly object Sync = new();
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly string LogFilePath;

    private static int _lineCount = -1;

    static AppLog()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrEmpty(root))
        {
            root = AppContext.BaseDirectory;
        }

        LogFilePath = Path.Combine(root, "WinRecall", "winrecall.log");
    }

    public static string LogPath => LogFilePath;

    public static void Info(string message) => Write("INFO", message);

    public static void Warn(string message) => Write("WARN", message);

    public static void Error(string message) => Write("ERROR", message);

    public static void Debug(string message) => Write("DEBUG", message);

    private static void Write(string level, string message)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";

        try
        {
            lock (Sync)
            {
                string? dir = Path.GetDirectoryName(LogFilePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                if (_lineCount < 0)
                {
                    _lineCount = CountLines();
                }

                if (_lineCount >= MaxLines)
                {
                    File.WriteAllText(LogFilePath, string.Empty, Utf8NoBom);
                    _lineCount = 0;
                }

                File.AppendAllText(LogFilePath, line + Environment.NewLine, Utf8NoBom);
                _lineCount++;
            }
        }
        catch
        {
            // 日志失败不得影响主流程。
        }
    }

    private static int CountLines()
    {
        try
        {
            return File.Exists(LogFilePath) ? File.ReadLines(LogFilePath).Count() : 0;
        }
        catch
        {
            return 0;
        }
    }
}
