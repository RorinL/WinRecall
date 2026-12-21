using System.Diagnostics;
using WinRecall;

if (args is ["caption"])
{
    using var form = new Form { Text = "WinRecall caption" };
    Console.WriteLine(form.Handle.ToInt64());
    Console.ReadLine(); // deliberately no message pump
    return 0;
}

// Only use the test executable's portable config. Never open the user's config.
var path = Path.Combine(AppContext.BaseDirectory, "config.json");
if (File.Exists(path) || File.Exists(path + ".bak"))
    throw new IOException("Test directory already contains a config or backup.");
int failures = 0;
void Test(string name, Func<bool> check)
{
    try
    {
        if (!check()) throw new Exception("unexpected result");
        Console.WriteLine("PASS " + name);
    }
    catch (Exception e)
    {
        Console.Error.WriteLine($"FAIL {name}: {e.Message}");
        failures++;
    }
    finally
    {
        File.Delete(path);
        File.Delete(path + ".bak");
    }
}

const string original = """{"rules":[{"processName":"demo"}]}""";
Test("invalid JSON survives load, save and shutdown", () =>
{
    File.WriteAllText(path, original + "!");
    using (var store = new ConfigStore()) { store.Load(); store.SaveNow(); }
    return File.ReadAllText(path) == original + "!";
});
Test("ignore null rules and retain valid siblings", () =>
{
    File.WriteAllText(path, """{"rules":[null,{"processName":"demo"}]}""");
    using var store = new ConfigStore();
    store.Load();
    return store.Data.Rules.Single().ProcessName == "demo";
});
Test("external edits survive subsequent saves", () =>
{
    File.WriteAllText(path, original);
    using (var store = new ConfigStore())
    {
        store.Load();
        File.WriteAllText(path, "{}");
        store.Data.Rules.Clear();
        store.SaveNow();
    }
    return File.ReadAllText(path) == "{}";
});
Test("keep previous version after save and shutdown", () =>
{
    File.WriteAllText(path, original);
    using (var store = new ConfigStore())
    {
        store.Load();
        store.Data.Rules.Clear();
        store.SaveNow();
    }
    return File.Exists(path + ".bak") && File.ReadAllText(path + ".bak") == original
        && !File.ReadAllText(path).Contains("demo");
});
Test("offline rule stays offline even when global target is primary", () =>
{
    var config = new AppConfigData { TargetScreenId = Screen.PrimaryScreen!.DeviceName };
    return !ScreenLocator.CanLearnOnScreen(new WindowRule { ScreenId = "offline" }, Screen.PrimaryScreen!)
        && ScreenLocator.CanLearnOnScreen(new WindowRule { ScreenId = config.TargetScreenId }, Screen.PrimaryScreen!);
});
Test("exited PID has no cached name", () =>
{
    using var store = new ConfigStore();
    File.WriteAllText(path, original);
    store.Load();
    using var ui = new Control();
    using var monitor = new WindowMonitor(ui, store);
    using var child = Process.Start(new ProcessStartInfo("cmd.exe", "/d /q")
        { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
    uint pid = (uint)child.Id;
    var name = monitor.GetProcessName(pid);
    child.StandardInput.Close();
    return child.WaitForExit(5000) && name == "cmd" && monitor.GetProcessName(pid) == "";
});
Test("read caption without waiting for another process to pump messages", () =>
{
    using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "caption")
        { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
    try
    {
        var hwnd = new IntPtr(long.Parse(child.StandardOutput.ReadLine()!));
        return NativeMethods.TryGetWindowText(hwnd) == "WinRecall caption";
    }
    finally { child.StandardInput.Close(); child.WaitForExit(5000); }
});
Test("restore on smaller monitor keeps window reachable", () =>
{
    var rule = new WindowRule { OffsetX = 3200, OffsetY = 1200, Width = 800, Height = 600 };
    return WindowMonitor.RestoreBounds(rule, new Rectangle(-1280, 0, 1280, 720),
        new Rectangle(-1280, 0, 1280, 680), new Size(700, 400)) == new Rectangle(-800, 80, 800, 600);
});
Test("changed title cannot update an old exact rule", () =>
{
    File.WriteAllText(path, original);
    using var store = new ConfigStore();
    store.Load();
    using var ui = new Control();
    using var monitor = new WindowMonitor(ui, store);
    var rule = store.Data.Rules.Single();
    rule.Title = "old";
    return monitor.MatchesBinding(rule, "demo", "old") && !monitor.MatchesBinding(rule, "demo", "new");
});
Test("retain previous log at rollover", () =>
{
    var log = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid() + ".log");
    try
    {
        File.WriteAllText(log, "last session");
        LogRotation.Rotate(log);
        return File.ReadAllText(log + ".1") == "last session";
    }
    finally { File.Delete(log); File.Delete(log + ".1"); }
});
return failures;

// Isolate diagnostics from the real user's log.
static class AppLog
{
    public static void Debug(string message) { }
    public static void Info(string message) { }
    public static void Warn(string message) { }
    public static void Error(string message) { }
}
