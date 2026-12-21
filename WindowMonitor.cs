using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace WinRecall;

public enum TeachRememberMode
{
    None,
    ProcessAndTitle,
    ProcessOnly
}

/// <summary>
/// 窗口监听核心：WinEventHook（CREATE/SHOW + NAMECHANGE + LOCATIONCHANGE）→ 规则匹配 →
/// SetWindowPos/SetWindowPlacement 施放 → 父子继承兜底 → 被动自动记忆。
/// hook 回调内只做过滤和入队，所有重活通过 BeginInvoke 回到 UI 线程。
/// </summary>
public sealed class WindowMonitor : IDisposable
{
    private const int Tolerance = 4;
    private const long IgnoreWindowMs = 1500;
    private const long AutoLearnSuppressMs = 3000;
    private const long AutoLearnQuietMs = 700;
    private const int MaxTitleRetries = 3;

    private static readonly string[] ExcludedClassNames =
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "#32768",
        "tooltips_class32",
        "SysShadow",
        "MSCTFIME UI",
        "IME"
    };

    private readonly ConfigStore _store;
    private readonly Control _ui;
    private readonly NativeMethods.WinEventDelegate _winEventProc;
    private readonly List<IntPtr> _hooks = new();
    private readonly List<System.Windows.Forms.Timer> _retryTimers = new();
    private readonly System.Windows.Forms.Timer _autoLearnTimer;

    private readonly ConcurrentDictionary<IntPtr, byte> _pendingEvaluate = new();
    private readonly ConcurrentDictionary<IntPtr, byte> _pendingLocation = new();
    private readonly ConcurrentDictionary<IntPtr, byte> _pendingDestroy = new();
    private readonly ConcurrentDictionary<IntPtr, string> _boundWindows = new();

    private readonly Dictionary<IntPtr, long> _ignoreUntil = new();
    private readonly Dictionary<IntPtr, long> _autoLearnSuppressUntil = new();
    private readonly Dictionary<IntPtr, long> _lastChange = new();
    private readonly Dictionary<IntPtr, int> _titleRetries = new();
    private readonly Dictionary<string, Regex> _regexCache = new();

    private int _drainQueued;
    private bool _running;
    private bool _disposed;

    public WindowMonitor(Control uiAnchor, ConfigStore store)
    {
        _ui = uiAnchor;
        _store = store;
        _winEventProc = OnWinEvent;
        _autoLearnTimer = new System.Windows.Forms.Timer { Interval = (int)AutoLearnQuietMs };
        _autoLearnTimer.Tick += (_, _) => ScanAutoLearn();
    }

    public bool IsRunning => _running;

    public bool HooksInstalled => _hooks.Count > 0;

    // ---------------------------------------------------------------- 启停

    public bool Start()
    {
        if (_disposed)
        {
            return false;
        }

        if (_running)
        {
            return true;
        }

        if (!_ui.IsHandleCreated)
        {
            AppLog.Error("无法启动：UI 线程窗口句柄尚未创建");
            return false;
        }

        try
        {
            IntPtr createShow = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_OBJECT_CREATE,
                NativeMethods.EVENT_OBJECT_SHOW,
                IntPtr.Zero,
                _winEventProc,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);

            IntPtr nameChange = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_OBJECT_NAMECHANGE,
                NativeMethods.EVENT_OBJECT_NAMECHANGE,
                IntPtr.Zero,
                _winEventProc,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);

            IntPtr locationChange = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_OBJECT_LOCATIONCHANGE,
                NativeMethods.EVENT_OBJECT_LOCATIONCHANGE,
                IntPtr.Zero,
                _winEventProc,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);

            if (createShow == IntPtr.Zero || nameChange == IntPtr.Zero || locationChange == IntPtr.Zero)
            {
                if (createShow != IntPtr.Zero)
                {
                    NativeMethods.UnhookWinEvent(createShow);
                }

                if (nameChange != IntPtr.Zero)
                {
                    NativeMethods.UnhookWinEvent(nameChange);
                }

                if (locationChange != IntPtr.Zero)
                {
                    NativeMethods.UnhookWinEvent(locationChange);
                }

                AppLog.Error($"WinEventHook 安装失败，错误码={Marshal.GetLastWin32Error()}");
                return false;
            }

            _hooks.Add(createShow);
            _hooks.Add(nameChange);
            _hooks.Add(locationChange);
            _running = true;
            _autoLearnTimer.Start();
            AppLog.Info("运行已启动：WinEventHook CREATE/SHOW + NAMECHANGE + LOCATIONCHANGE");
            RescanExistingWindows("启动");
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Error($"启动运行异常: {ex.Message}");
            Stop();
            return false;
        }
    }

    public void Stop()
    {
        bool wasRunning = _running;
        _running = false;

        foreach (IntPtr hook in _hooks)
        {
            try
            {
                NativeMethods.UnhookWinEvent(hook);
            }
            catch
            {
                // 卸载失败不阻塞停止流程。
            }
        }

        _hooks.Clear();
        _autoLearnTimer.Stop();

        foreach (System.Windows.Forms.Timer timer in _retryTimers)
        {
            timer.Stop();
            timer.Dispose();
        }

        _retryTimers.Clear();
        _pendingEvaluate.Clear();
        _pendingLocation.Clear();
        _pendingDestroy.Clear();
        _ignoreUntil.Clear();
        _autoLearnSuppressUntil.Clear();
        _lastChange.Clear();
        _titleRetries.Clear();
        _boundWindows.Clear();
        _regexCache.Clear();

        if (wasRunning)
        {
            AppLog.Info("运行已停止：所有 WinEventHook 已卸载");
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
        _autoLearnTimer.Dispose();
    }

    // ---------------------------------------------------------------- Hook 回调

    private void OnWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        try
        {
            if (hwnd == IntPtr.Zero || idObject != NativeMethods.OBJID_WINDOW || idChild != 0)
            {
                return;
            }

            if (eventType == NativeMethods.EVENT_OBJECT_DESTROY)
            {
                _pendingDestroy[hwnd] = 0;
                RequestDrain();
                return;
            }

            if (eventType == NativeMethods.EVENT_OBJECT_LOCATIONCHANGE)
            {
                // LOCATIONCHANGE 极频繁：只跟踪已经命中过规则的窗口。
                if (!_boundWindows.ContainsKey(hwnd))
                {
                    return;
                }

                _pendingLocation[hwnd] = 0;
            }
            else
            {
                _pendingEvaluate[hwnd] = 0;
            }

            RequestDrain();
        }
        catch
        {
            // hook 回调绝不能把异常抛回 user32。
        }
    }

    private void RequestDrain()
    {
        if (Interlocked.Exchange(ref _drainQueued, 1) == 1)
        {
            return;
        }

        if (_ui.IsDisposed || !_ui.IsHandleCreated)
        {
            Interlocked.Exchange(ref _drainQueued, 0);
            return;
        }

        try
        {
            _ui.BeginInvoke(new Action(Drain));
        }
        catch (Exception)
        {
            Interlocked.Exchange(ref _drainQueued, 0);
        }
    }

    private void Drain()
    {
        Interlocked.Exchange(ref _drainQueued, 0);
        if (!_running || _disposed)
        {
            return;
        }

        DrainKeys(_pendingDestroy, Cleanup);
        DrainKeys(_pendingEvaluate, hwnd => Evaluate(hwnd, null));
        DrainKeys(_pendingLocation, OnLocationChanged);
    }

    /// <summary>
    /// WinEventHook 只覆盖启动后的事件；启动监控时补扫当前已经存在的窗口。
    /// </summary>
    private int RescanExistingWindows(string reason)
    {
        if (!_running || _disposed)
        {
            return 0;
        }

        int count = 0;
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (!IsEligibleWindow(hwnd, out uint pid))
            {
                return true;
            }

            count++;
            Evaluate(hwnd, null);
            return true;
        }, IntPtr.Zero);

        AppLog.Info($"窗口重扫({reason})：检查 {count} 个顶层窗口");
        return count;
    }

    /// <summary>
    /// 新增/更新规则后，立即重新评估该进程当前已经存在的所有顶层窗口。
    /// </summary>
    private int RescanProcessWindows(string processName)
    {
        if (!_running || _disposed || string.IsNullOrEmpty(processName))
        {
            return 0;
        }

        int count = 0;
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (!IsEligibleWindow(hwnd, out uint pid) ||
                !string.Equals(GetProcessName(pid), processName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            count++;
            Evaluate(hwnd, null);
            return true;
        }, IntPtr.Zero);

        AppLog.Info($"窗口重扫(规则更新)：进程 [{processName}] 检查 {count} 个顶层窗口");
        return count;
    }

    private static void DrainKeys(ConcurrentDictionary<IntPtr, byte> queue, Action<IntPtr> action)
    {
        foreach (IntPtr hwnd in queue.Keys)
        {
            if (queue.TryRemove(hwnd, out _))
            {
                try
                {
                    action(hwnd);
                }
                catch (Exception ex)
                {
                    AppLog.Error($"窗口事件处理异常 (hwnd=0x{hwnd.ToInt64():X}): {ex.Message}");
                }
            }
        }
    }

    // ---------------------------------------------------------------- 事件评估

    private void Evaluate(IntPtr hwnd, string? knownTitle)
    {
        if (!_running || _disposed)
        {
            return;
        }

        if (IsIgnored(hwnd))
        {
            return;
        }

        if (!IsEligibleWindow(hwnd, out uint pid))
        {
            return;
        }

        string title = knownTitle ?? NativeMethods.TryGetWindowText(hwnd);

        if (knownTitle == null && string.IsNullOrEmpty(title))
        {
            int attempt = _titleRetries.TryGetValue(hwnd, out int previous) ? previous + 1 : 1;
            _titleRetries[hwnd] = attempt;
            if (attempt <= MaxTitleRetries)
            {
                ScheduleTitleRecheck(hwnd, attempt);
                return;
            }
        }
        else if (!string.IsNullOrEmpty(title))
        {
            _titleRetries.Remove(hwnd);
        }

        string processName = GetProcessName(pid);
        if (string.IsNullOrEmpty(processName))
        {
            AppLog.Debug($"无法获取进程名 (pid={pid})，跳过 hwnd=0x{hwnd.ToInt64():X}");
            return;
        }

        WindowRule? rule = FindBestRule(processName, title);
        if (rule != null)
        {
            Screen screen = ScreenLocator.ResolveRuleScreen(rule, _store.Data);
            ApplyRule(hwnd, rule, screen);
            return;
        }

        _boundWindows.TryRemove(hwnd, out _);
        _lastChange.Remove(hwnd);

        // 有该进程的规则但没命中：常见于游戏标题带动态后缀（如 "... (2)"）而规则是 Exact。
        if (_store.Data.Rules.Any(r =>
                r.Enabled && string.Equals(r.ProcessName, processName, StringComparison.OrdinalIgnoreCase)))
        {
            AppLog.Debug($"规则存在但未命中: [{processName}] '{Truncate(title, 60)}'（检查标题/匹配模式）");
        }

        TryInherit(hwnd, pid, processName, title);
    }

    private void ScheduleTitleRecheck(IntPtr hwnd, int attempt)
    {
        int delay = attempt switch
        {
            1 => 120,
            2 => 300,
            _ => 700
        };

        var timer = new System.Windows.Forms.Timer { Interval = delay };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            timer.Dispose();
            _retryTimers.Remove(timer);

            if (!_running || _disposed)
            {
                return;
            }

            if (!NativeMethods.IsWindow(hwnd) || !NativeMethods.IsWindowVisible(hwnd))
            {
                _titleRetries.Remove(hwnd);
                return;
            }

            string title = NativeMethods.TryGetWindowText(hwnd);
            if (string.IsNullOrEmpty(title))
            {
                int next = attempt + 1;
                _titleRetries[hwnd] = next;
                if (next <= MaxTitleRetries)
                {
                    ScheduleTitleRecheck(hwnd, next);
                }
                else
                {
                    Evaluate(hwnd, string.Empty);
                }
            }
            else
            {
                _titleRetries.Remove(hwnd);
                Evaluate(hwnd, title);
            }
        };

        _retryTimers.Add(timer);
        timer.Start();
    }

    private static bool IsEligibleWindow(IntPtr hwnd, out uint pid)
    {
        pid = 0;

        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
        {
            return false;
        }

        if (!NativeMethods.IsWindowVisible(hwnd))
        {
            return false;
        }

        if (NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT) != hwnd)
        {
            return false;
        }

        long style = NativeMethods.GetStyle(hwnd);
        if ((style & NativeMethods.WS_CHILD) != 0)
        {
            return false;
        }

        long exStyle = NativeMethods.GetExStyle(hwnd);
        if ((exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0)
        {
            return false;
        }

        if ((exStyle & NativeMethods.WS_EX_NOACTIVATE) != 0)
        {
            return false;
        }

        Rectangle bounds = NativeMethods.GetWindowBounds(hwnd);
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return false;
        }

        string className = NativeMethods.GetClassNameSafe(hwnd);
        foreach (string excluded in ExcludedClassNames)
        {
            if (string.Equals(excluded, className, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        // 排除已关闭但 HWND 残留的 UWP 幽灵窗口。
        if (NativeMethods.IsWindowCloaked(hwnd))
        {
            return false;
        }

        NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
        return pid != 0 && pid != (uint)Environment.ProcessId;
    }

    private bool IsIgnored(IntPtr hwnd)
    {
        if (!_ignoreUntil.TryGetValue(hwnd, out long until))
        {
            return false;
        }

        if (Environment.TickCount64 < until)
        {
            return true;
        }

        _ignoreUntil.Remove(hwnd);
        return false;
    }

    private void Cleanup(IntPtr hwnd)
    {
        _ignoreUntil.Remove(hwnd);
        _autoLearnSuppressUntil.Remove(hwnd);
        _lastChange.Remove(hwnd);
        _titleRetries.Remove(hwnd);
        _boundWindows.TryRemove(hwnd, out _);
    }

    // ---------------------------------------------------------------- 规则匹配

    public string GetProcessName(uint pid)
    {
        if (pid == 0)
        {
            return string.Empty;
        }

        string name = string.Empty;

        try
        {
            using Process process = Process.GetProcessById((int)pid);
            name = process.ProcessName;
        }
        catch
        {
            // 受保护进程/已退出：回退到 QueryFullProcessImageName。
        }

        if (string.IsNullOrEmpty(name))
        {
            string? path = NativeMethods.TryGetProcessImagePath(pid);
            if (!string.IsNullOrEmpty(path))
            {
                name = Path.GetFileNameWithoutExtension(path);
            }
        }

        return name;
    }

    private WindowRule? FindBestRule(string processName, string title)
    {
        WindowRule? best = null;
        int bestScore = 0;

        foreach (WindowRule rule in _store.Data.Rules)
        {
            if (!rule.Enabled)
            {
                continue;
            }

            if (!string.Equals(rule.ProcessName, processName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int score = ScoreRule(rule, title);
            if (score <= 0)
            {
                continue;
            }

            if (best == null || score > bestScore || (score == bestScore && IsNewer(rule, best)))
            {
                best = rule;
                bestScore = score;
            }
        }

        return best;
    }

    private int ScoreRule(WindowRule rule, string title)
    {
        if (string.IsNullOrEmpty(rule.Title))
        {
            return 1;
        }

        if (string.IsNullOrEmpty(title))
        {
            return 0;
        }

        return rule.TitleMatch switch
        {
            TitleMatchMode.Exact => string.Equals(rule.Title, title, StringComparison.OrdinalIgnoreCase) ? 3 : 0,
            TitleMatchMode.Contains => title.Contains(rule.Title, StringComparison.OrdinalIgnoreCase) ? 2 : 0,
            TitleMatchMode.Wildcard => WildcardMatch(rule, title) ? 2 : 0,
            _ => 0
        };
    }

    private static bool IsNewer(WindowRule candidate, WindowRule current)
    {
        if (candidate.LastUsedUtc != current.LastUsedUtc)
        {
            return candidate.LastUsedUtc > current.LastUsedUtc;
        }

        return candidate.CreatedUtc > current.CreatedUtc;
    }

    private bool WildcardMatch(WindowRule rule, string title)
    {
        string key = rule.Id + "\u0001" + rule.Title;
        if (!_regexCache.TryGetValue(key, out Regex? regex))
        {
            string pattern = "^" + Regex.Escape(rule.Title).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
            regex = new Regex(
                pattern,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(250));
            _regexCache[key] = regex;
        }

        try
        {
            return regex.IsMatch(title);
        }
        catch (RegexMatchTimeoutException)
        {
            AppLog.Warn($"通配符匹配超时: {rule.Title}");
            return false;
        }
    }

    // ---------------------------------------------------------------- 施放

    internal static Rectangle RestoreBounds(WindowRule rule, Rectangle bounds, Rectangle work, Size current)
    {
        var size = rule.RestoreSize && rule.Width > 0 && rule.Height > 0
            ? new Size(rule.Width, rule.Height) : current;
        var desired = new Rectangle(new Point(bounds.X + rule.OffsetX, bounds.Y + rule.OffsetY), size);
        // 保留有意跨屏、贴边和全屏的窗口，仅在标题栏区域完全不可达时纠正。
        var topBand = new Rectangle(desired.X, desired.Y, desired.Width, Math.Min(32, desired.Height));
        if (topBand.IntersectsWith(work)) return desired;
        var clamped = ScreenLocator.ClampIntoWorkingArea(desired, work);
        return new Rectangle(clamped.Location, size);
    }

    private bool ApplyRule(IntPtr hwnd, WindowRule rule, Screen screen)
    {
        _boundWindows[hwnd] = rule.Id;

        if (NativeMethods.IsIconic(hwnd))
        {
            return false;
        }

        Rectangle current = NativeMethods.GetWindowBounds(hwnd);
        if (current.Width <= 0 || current.Height <= 0)
        {
            return false;
        }

        var desired = RestoreBounds(rule, screen.Bounds, screen.WorkingArea, current.Size);
        int left = desired.Left;
        int top = desired.Top;
        bool restoreSize = rule.RestoreSize && rule.Width > 0 && rule.Height > 0;
        bool moved;

        if (NativeMethods.IsZoomed(hwnd))
        {
            moved = ApplyMaximized(hwnd, left, top, restoreSize ? rule.Width : 0, restoreSize ? rule.Height : 0);
        }
        else
        {
            bool samePosition = Math.Abs(current.X - left) <= Tolerance && Math.Abs(current.Y - top) <= Tolerance;
            bool sameSize = !restoreSize ||
                            (Math.Abs(current.Width - rule.Width) <= Tolerance &&
                             Math.Abs(current.Height - rule.Height) <= Tolerance);

            if (samePosition && sameSize)
            {
                moved = false;
            }
            else if (restoreSize)
            {
                moved = MoveAndResize(hwnd, left, top, rule.Width, rule.Height);
            }
            else
            {
                moved = MoveOnly(hwnd, left, top);
            }
        }

        _ignoreUntil[hwnd] = Environment.TickCount64 + IgnoreWindowMs;
        _autoLearnSuppressUntil[hwnd] = Environment.TickCount64 + AutoLearnSuppressMs;

        if (moved)
        {
            rule.LastUsedUtc = DateTime.UtcNow;
            _store.NotifyChanged();
            AppLog.Info(
                $"apply: [{rule.ProcessName}] '{(string.IsNullOrEmpty(rule.Title) ? "(仅进程)" : Truncate(rule.Title, 40))}' -> " +
                $"{screen.DeviceName} ({left},{top}){(restoreSize ? $" {rule.Width}x{rule.Height}" : " 保持尺寸")}");
            ScheduleApplyVerification(hwnd, rule, screen.DeviceName, left, top, restoreSize ? rule.Width : 0, restoreSize ? rule.Height : 0);
        }

        return moved;
    }

    private void ScheduleApplyVerification(
        IntPtr hwnd,
        WindowRule rule,
        string screenDeviceName,
        int expectedX,
        int expectedY,
        int expectedWidth,
        int expectedHeight)
    {
        var verifyTimer = new System.Windows.Forms.Timer { Interval = 450 };
        verifyTimer.Tick += (_, _) =>
        {
            verifyTimer.Stop();
            verifyTimer.Dispose();
            _retryTimers.Remove(verifyTimer);

            if (!NativeMethods.IsWindow(hwnd) || !NativeMethods.IsWindowVisible(hwnd))
            {
                return;
            }

            Rectangle actual = NativeMethods.GetWindowBounds(hwnd);
            bool positionOk = Math.Abs(actual.X - expectedX) <= Tolerance &&
                              Math.Abs(actual.Y - expectedY) <= Tolerance;
            bool sizeOk = expectedWidth <= 0 ||
                          (Math.Abs(actual.Width - expectedWidth) <= Tolerance &&
                           Math.Abs(actual.Height - expectedHeight) <= Tolerance);

            if (!positionOk || !sizeOk)
            {
                AppLog.Warn(
                    $"apply复核失败: [{rule.ProcessName}] hwnd=0x{hwnd.ToInt64():X} " +
                    $"实际 {actual.X},{actual.Y} {actual.Width}x{actual.Height}，" +
                    $"期望 {screenDeviceName} {expectedX},{expectedY} " +
                    $"{(expectedWidth > 0 ? $"{expectedWidth}x{expectedHeight}" : "保持尺寸")}");
            }
        };

        _retryTimers.Add(verifyTimer);
        verifyTimer.Start();
    }

    private bool ApplyMaximized(IntPtr hwnd, int left, int top, int width, int height)
    {
        if (!NativeMethods.TryGetWindowPlacement(hwnd, out NativeMethods.WINDOWPLACEMENT placement))
        {
            AppLog.Warn($"GetWindowPlacement 失败 (hwnd=0x{hwnd.ToInt64():X}) 错误码={Marshal.GetLastWin32Error()}");
            return false;
        }

        NativeMethods.RECT normal = placement.rcNormalPosition;
        int targetWidth = width > 0 ? width : Math.Max(1, normal.Right - normal.Left);
        int targetHeight = height > 0 ? height : Math.Max(1, normal.Bottom - normal.Top);

        bool unchanged = normal.Left == left && normal.Top == top &&
                         (width <= 0 || (normal.Right - normal.Left == targetWidth && normal.Bottom - normal.Top == targetHeight));
        if (unchanged)
        {
            return false;
        }

        placement.rcNormalPosition = new NativeMethods.RECT
        {
            Left = left,
            Top = top,
            Right = left + targetWidth,
            Bottom = top + targetHeight
        };

        if (!NativeMethods.SetWindowPlacementSafe(hwnd, ref placement))
        {
            AppLog.Warn($"SetWindowPlacement 失败 (hwnd=0x{hwnd.ToInt64():X}) 错误码={Marshal.GetLastWin32Error()}");
            return false;
        }

        return true;
    }

    /// <summary>
    /// 仅移动语义：始终带 SWP_NOSIZE，绝不改变窗口尺寸。
    /// </summary>
    private bool MoveOnly(IntPtr hwnd, int x, int y) =>
        SetWindowPosition(hwnd, x, y, 0, 0, NativeMethods.SWP_NOSIZE);

    /// <summary>
    /// 移动并恢复/夹取尺寸：必须不带 SWP_NOSIZE，否则记忆的宽高会被忽略。
    /// </summary>
    private bool MoveAndResize(IntPtr hwnd, int x, int y, int width, int height) =>
        SetWindowPosition(hwnd, x, y, width, height, 0u);

    private bool SetWindowPosition(IntPtr hwnd, int x, int y, int width, int height, uint extraFlags)
    {
        uint flags = NativeMethods.SWP_NOACTIVATE |
                     NativeMethods.SWP_NOZORDER |
                     NativeMethods.SWP_NOOWNERZORDER |
                     NativeMethods.SWP_ASYNCWINDOWPOS |
                     extraFlags;

        if (!NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, x, y, width, height, flags))
        {
            AppLog.Warn(
                $"SetWindowPos 失败 (hwnd=0x{hwnd.ToInt64():X}) 错误码={Marshal.GetLastWin32Error()}" +
                "（受保护进程/UIPI 常见）");
            return false;
        }

        return true;
    }

    // ---------------------------------------------------------------- 父子继承（不落盘）

    private void TryInherit(IntPtr hwnd, uint pid, string processName, string title)
    {
        if (!_store.Data.InheritFromParent)
        {
            return;
        }

        Rectangle current = NativeMethods.GetWindowBounds(hwnd);
        if (current.Width <= 0 || current.Height <= 0)
        {
            return;
        }

        Screen target = ScreenLocator.ResolveTargetScreen(_store.Data);
        Screen? currentScreen = ScreenLocator.ScreenFromPoint(
            new Point(current.X + (current.Width / 2), current.Y + (current.Height / 2)));

        if (currentScreen != null &&
            string.Equals(currentScreen.DeviceName, target.DeviceName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!ParentResolver.TryGetParentInfo(pid, out uint parentPid, out string parentName))
        {
            return;
        }

        bool parentMatchesRule = _store.Data.Rules.Any(r =>
            r.Enabled && string.Equals(r.ProcessName, parentName, StringComparison.OrdinalIgnoreCase));

        IntPtr parentWindow = NativeMethods.FindVisibleTopLevelWindow(parentPid);
        bool parentOnTarget = parentWindow != IntPtr.Zero &&
                              target.Bounds.Contains(NativeMethods.GetWindowBounds(parentWindow));

        if (!parentMatchesRule && !parentOnTarget)
        {
            return;
        }

        Rectangle workArea = target.WorkingArea;
        bool moved;

        if (IsDialogLike(hwnd))
        {
            // 对话框：在目标屏工作区居中，尺寸夹取到不超过工作区（因此不带 SWP_NOSIZE）。
            int width = Math.Min(current.Width, workArea.Width);
            int height = Math.Min(current.Height, workArea.Height);
            int x = workArea.Left + ((workArea.Width - width) / 2);
            int y = workArea.Top + ((workArea.Height - height) / 2);
            Rectangle rect = ScreenLocator.ClampIntoWorkingArea(new Rectangle(x, y, width, height), workArea);
            moved = MoveAndResize(hwnd, rect.X, rect.Y, rect.Width, rect.Height);
        }
        else
        {
            // 普通子窗口：相对父窗口位置级联偏移 (24,24)，仅移动（带 SWP_NOSIZE）。
            Rectangle parentRect = parentWindow != IntPtr.Zero ? NativeMethods.GetWindowBounds(parentWindow) : workArea;
            Screen parentScreen = ScreenLocator.ScreenFromPoint(
                new Point(parentRect.X + (parentRect.Width / 2), parentRect.Y + (parentRect.Height / 2))) ?? target;

            int dx = parentRect.X - parentScreen.Bounds.X + 24;
            int dy = parentRect.Y - parentScreen.Bounds.Y + 24;
            Rectangle desired = new(target.Bounds.X + dx, target.Bounds.Y + dy, current.Width, current.Height);
            Rectangle rect = ScreenLocator.ClampIntoWorkingArea(desired, workArea);
            moved = MoveOnly(hwnd, rect.X, rect.Y);
        }

        _ignoreUntil[hwnd] = Environment.TickCount64 + IgnoreWindowMs;

        if (moved)
        {
            AppLog.Info(
                $"继承放置（不记忆）: [{processName}] '{Truncate(title, 40)}' 父进程 {parentName} -> {target.DeviceName}" +
                $"（{(IsDialogLike(hwnd) ? "对话框居中" : "级联偏移")}）");
        }
    }

    private static bool IsDialogLike(IntPtr hwnd)
    {
        if (string.Equals(NativeMethods.GetClassNameSafe(hwnd), "#32770", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        long style = NativeMethods.GetStyle(hwnd);
        if ((style & NativeMethods.WS_DLGFRAME) != 0)
        {
            return true;
        }

        return (style & NativeMethods.WS_POPUP) != 0 && (style & NativeMethods.WS_CAPTION) == 0;
    }

    // ---------------------------------------------------------------- 自动记忆

    private void OnLocationChanged(IntPtr hwnd)
    {
        if (!_running || !_store.Data.AutoLearnOnMove)
        {
            return;
        }

        if (!_boundWindows.ContainsKey(hwnd))
        {
            return;
        }

        if (IsIgnored(hwnd))
        {
            return;
        }

        long now = Environment.TickCount64;
        if (_autoLearnSuppressUntil.TryGetValue(hwnd, out long suppressUntil))
        {
            if (now < suppressUntil)
            {
                return;
            }

            _autoLearnSuppressUntil.Remove(hwnd);
        }

        _lastChange[hwnd] = now;
    }

    private void ScanAutoLearn()
    {
        if (!_running || _disposed)
        {
            return;
        }

        if (!_store.Data.AutoLearnOnMove)
        {
            _lastChange.Clear();
            return;
        }

        long now = Environment.TickCount64;
        List<IntPtr>? ready = null;

        foreach (KeyValuePair<IntPtr, long> pair in _lastChange)
        {
            if (now - pair.Value >= AutoLearnQuietMs)
            {
                ready ??= new List<IntPtr>();
                ready.Add(pair.Key);
            }
        }

        if (ready == null)
        {
            return;
        }

        foreach (IntPtr hwnd in ready)
        {
            _lastChange.Remove(hwnd);
            try
            {
                LearnFromWindow(hwnd);
            }
            catch (Exception ex)
            {
                AppLog.Error($"自动记忆失败 (hwnd=0x{hwnd.ToInt64():X}): {ex.Message}");
            }
        }
    }

    internal bool MatchesBinding(WindowRule rule, string processName, string title) =>
        FindBestRule(processName, title)?.Id == rule.Id;

    private void LearnFromWindow(IntPtr hwnd)
    {
        if (!NativeMethods.IsWindow(hwnd) || !NativeMethods.IsWindowVisible(hwnd))
        {
            _boundWindows.TryRemove(hwnd, out _);
            return;
        }

        if (!_boundWindows.TryGetValue(hwnd, out string? ruleId))
        {
            return;
        }

        WindowRule? rule = _store.Data.Rules.FirstOrDefault(r => r.Id == ruleId);
        if (rule == null)
        {
            _boundWindows.TryRemove(hwnd, out _);
            return;
        }

        NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        string processName = GetProcessName(pid);
        if (!MatchesBinding(rule, processName, NativeMethods.TryGetWindowText(hwnd)))
        {
            _boundWindows.TryRemove(hwnd, out _);
            return;
        }

        Rectangle rect = GetRestoreRect(hwnd);
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return;
        }

        Screen? screen = ScreenLocator.ScreenFromPoint(
            new Point(rect.X + (rect.Width / 2), rect.Y + (rect.Height / 2)));
        if (screen == null)
        {
            return;
        }

        // DO NOT REMOVE: prevents rule poisoning when Sunshine is not streaming.
        // 虚拟屏离线时窗口会被暂时放到主屏；此时若把主屏坐标写回规则，规则就永久坏掉了。
        if (!ScreenLocator.CanLearnOnScreen(rule, screen))
        {
            AppLog.Warn($"自动记忆已跳过：规则屏幕离线或非主屏规则回退到主屏 [{rule.ProcessName}]");
            return;
        }

        int offsetX = rect.X - screen.Bounds.X;
        int offsetY = rect.Y - screen.Bounds.Y;

        bool changed = rule.X != rect.X ||
                       rule.Y != rect.Y ||
                       rule.OffsetX != offsetX ||
                       rule.OffsetY != offsetY ||
                       rule.Width != rect.Width ||
                       rule.Height != rect.Height ||
                       !string.Equals(rule.ScreenId, screen.DeviceName, StringComparison.OrdinalIgnoreCase);

        if (!changed)
        {
            return;
        }

        rule.X = rect.X;
        rule.Y = rect.Y;
        rule.OffsetX = offsetX;
        rule.OffsetY = offsetY;
        rule.Width = rect.Width;
        rule.Height = rect.Height;
        rule.ScreenId = screen.DeviceName;
        rule.ScreenSignature = ScreenLocator.GetSignature(screen);
        rule.LastUsedUtc = DateTime.UtcNow;

        AppLog.Info(
            $"自动记忆: [{rule.ProcessName}] '{(string.IsNullOrEmpty(rule.Title) ? "(仅进程)" : Truncate(rule.Title, 40))}' -> " +
            $"{screen.DeviceName} ({rect.X},{rect.Y}) {rect.Width}x{rect.Height}");
        _store.NotifyChanged();
    }

    private static bool IsCloseRect(Rectangle a, Rectangle b) =>
        Math.Abs(a.X - b.X) <= Tolerance &&
        Math.Abs(a.Y - b.Y) <= Tolerance &&
        Math.Abs(a.Width - b.Width) <= Tolerance &&
        Math.Abs(a.Height - b.Height) <= Tolerance;

    private static Rectangle GetRestoreRect(IntPtr hwnd)
    {
        if ((NativeMethods.IsZoomed(hwnd) || NativeMethods.IsIconic(hwnd)) &&
            NativeMethods.TryGetWindowPlacement(hwnd, out NativeMethods.WINDOWPLACEMENT placement))
        {
            return NativeMethods.RectToRectangle(placement.rcNormalPosition);
        }

        return NativeMethods.GetWindowBounds(hwnd);
    }

    // ---------------------------------------------------------------- 教学入口

    /// <summary>
    /// Ctrl+右键教学：把窗口平移到目标屏（保持相对屏幕原点的偏移并夹取进工作区），
    /// 按需写入规则并持久化。
    /// </summary>
    public bool MoveForTeaching(IntPtr hwnd, Screen target, TeachRememberMode mode)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd) || !NativeMethods.IsWindowVisible(hwnd))
        {
            return false;
        }

        NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId)
        {
            return false;
        }

        bool maximized = NativeMethods.IsZoomed(hwnd);
        Rectangle current = GetRestoreRect(hwnd);
        if (current.Width <= 0 || current.Height <= 0)
        {
            return false;
        }

        Screen sourceScreen = ScreenLocator.ScreenFromPoint(
            new Point(current.X + (current.Width / 2), current.Y + (current.Height / 2))) ?? target;

        int offsetX = current.X - sourceScreen.Bounds.X;
        int offsetY = current.Y - sourceScreen.Bounds.Y;
        Rectangle desired = new(target.Bounds.X + offsetX, target.Bounds.Y + offsetY, current.Width, current.Height);
        Rectangle rect = ScreenLocator.ClampIntoWorkingArea(desired, target.WorkingArea);

        bool moved = maximized
            ? ApplyMaximized(hwnd, rect.X, rect.Y, rect.Width, rect.Height)
            : MoveAndResize(hwnd, rect.X, rect.Y, rect.Width, rect.Height);

        // 窗口已经在目标位置时 ApplyMaximized 会返回 false（表示无需移动），
        // 但教学仍应继续写规则，因此再比较一次最终矩形。
        if (!moved)
        {
            moved = IsCloseRect(GetRestoreRect(hwnd), rect);
        }

        _ignoreUntil[hwnd] = Environment.TickCount64 + IgnoreWindowMs;

        if (!moved)
        {
            AppLog.Warn($"教学移动失败 (hwnd=0x{hwnd.ToInt64():X})");
            return false;
        }

        // 不在 UI 线程 Sleep 等待：低层鼠标钩子在同一线程回调，
        // 阻塞接近 LowLevelHooksTimeout（约 300ms）会被系统静默摘除，导致 Ctrl+右键失效。
        // 规则仍按目标矩形立即写入；移动结果稍后由一次性定时器校验并记日志。
        if (!IsCloseRect(GetRestoreRect(hwnd), rect))
        {
            var verifyTimer = new System.Windows.Forms.Timer { Interval = 350 };
            verifyTimer.Tick += (_, _) =>
            {
                verifyTimer.Stop();
                verifyTimer.Dispose();
                _retryTimers.Remove(verifyTimer);

                if (!NativeMethods.IsWindow(hwnd))
                {
                    return;
                }

                Rectangle actual = GetRestoreRect(hwnd);
                if (!IsCloseRect(actual, rect))
                {
                    AppLog.Warn(
                        $"教学：窗口未停留在目标位置（实际 {actual.X},{actual.Y} {actual.Width}x{actual.Height}，" +
                        $"期望 {rect.X},{rect.Y} {rect.Width}x{rect.Height}）；规则仍按目标位置保存");
                }
            };

            _retryTimers.Add(verifyTimer);
            verifyTimer.Start();
        }

        string processName = GetProcessName(pid);
        if (string.IsNullOrEmpty(processName))
        {
            AppLog.Warn("教学：无法确定进程名，窗口已移动但未写入规则");
            return false;
        }

        if (mode == TeachRememberMode.None)
        {
            AppLog.Info($"教学：仅移动 [{processName}] '{Truncate(NativeMethods.TryGetWindowText(hwnd), 40)}' -> {target.DeviceName}");
            return true;
        }

        string windowTitle = NativeMethods.TryGetWindowText(hwnd);
        bool rememberTitle = mode == TeachRememberMode.ProcessAndTitle && !string.IsNullOrEmpty(windowTitle);
        if (mode == TeachRememberMode.ProcessAndTitle && string.IsNullOrEmpty(windowTitle))
        {
            AppLog.Warn("教学：窗口没有标题，回退为“仅该进程”规则");
        }

        string ruleTitle = rememberTitle ? windowTitle : string.Empty;
        int offsetToScreenX = rect.X - target.Bounds.X;
        int offsetToScreenY = rect.Y - target.Bounds.Y;

        WindowRule? existing = _store.Data.Rules.FirstOrDefault(r =>
            string.Equals(r.ProcessName, processName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.Title, ruleTitle, StringComparison.OrdinalIgnoreCase));

        if (existing != null)
        {
            existing.X = rect.X;
            existing.Y = rect.Y;
            existing.OffsetX = offsetToScreenX;
            existing.OffsetY = offsetToScreenY;
            existing.Width = rect.Width;
            existing.Height = rect.Height;
            existing.ScreenId = target.DeviceName;
            existing.ScreenSignature = ScreenLocator.GetSignature(target);
            existing.RestoreSize = true;
            existing.Enabled = true;
            existing.LastUsedUtc = DateTime.UtcNow;
            AppLog.Info($"教学：已更新规则 [{processName}] '{(string.IsNullOrEmpty(ruleTitle) ? "(仅进程)" : Truncate(ruleTitle, 40))}'");
        }
        else
        {
            _store.Data.Rules.Add(new WindowRule
            {
                ProcessName = processName,
                Title = ruleTitle,
                TitleMatch = TitleMatchMode.Exact,
                ScreenId = target.DeviceName,
                ScreenSignature = ScreenLocator.GetSignature(target),
                X = rect.X,
                Y = rect.Y,
                OffsetX = offsetToScreenX,
                OffsetY = offsetToScreenY,
                Width = rect.Width,
                Height = rect.Height,
                RestoreSize = true,
                Enabled = true,
                CreatedUtc = DateTime.UtcNow,
                LastUsedUtc = DateTime.UtcNow
            });
            AppLog.Info($"教学：新增规则 [{processName}] '{(string.IsNullOrEmpty(ruleTitle) ? "(仅进程)" : Truncate(ruleTitle, 40))}' -> {target.DeviceName}");
        }

        _boundWindows[hwnd] = existing?.Id ?? _store.Data.Rules[^1].Id;
        _store.NotifyChanged();
        RescanProcessWindows(processName);
        return true;
    }

    /// <summary>
    /// 删除规则后，把曾被该规则施放、且当前仍打开的窗口移回主屏。
    /// 这样会自行保存窗口位置的应用（如 Win11 记事本）下次启动时落在主屏，
    /// 而不是继续出现在虚拟屏。
    /// </summary>
    public int MoveWindowsBoundToRules(IEnumerable<string> ruleIds)
    {
        var ids = new HashSet<string>(ruleIds, StringComparer.Ordinal);
        if (ids.Count == 0)
        {
            return 0;
        }

        Screen? primary = Screen.PrimaryScreen ?? ScreenLocator.AllScreens.FirstOrDefault();
        if (primary == null)
        {
            return 0;
        }

        List<IntPtr> targets = _boundWindows
            .Where(pair => ids.Contains(pair.Value))
            .Select(pair => pair.Key)
            .ToList();

        int moved = 0;
        foreach (IntPtr hwnd in targets)
        {
            _boundWindows.TryRemove(hwnd, out _);

            if (!NativeMethods.IsWindow(hwnd) || !NativeMethods.IsWindowVisible(hwnd))
            {
                continue;
            }

            Rectangle current = GetRestoreRect(hwnd);
            if (current.Width <= 0 || current.Height <= 0)
            {
                continue;
            }

            Screen source = ScreenLocator.ScreenFromPoint(
                new Point(current.X + (current.Width / 2), current.Y + (current.Height / 2))) ?? primary;

            int offsetX = current.X - source.Bounds.X;
            int offsetY = current.Y - source.Bounds.Y;
            Rectangle desired = new(primary.Bounds.X + offsetX, primary.Bounds.Y + offsetY, current.Width, current.Height);
            Rectangle rect = ScreenLocator.ClampIntoWorkingArea(desired, primary.WorkingArea);

            bool ok = NativeMethods.IsZoomed(hwnd)
                ? ApplyMaximized(hwnd, rect.X, rect.Y, rect.Width, rect.Height)
                : MoveAndResize(hwnd, rect.X, rect.Y, rect.Width, rect.Height);

            if (!ok)
            {
                ok = IsCloseRect(GetRestoreRect(hwnd), rect);
            }

            if (!ok)
            {
                continue;
            }

            _ignoreUntil[hwnd] = Environment.TickCount64 + IgnoreWindowMs;
            moved++;
        }

        if (moved > 0)
        {
            AppLog.Info($"删除规则后已把 {moved} 个窗口移回主屏");
        }

        return moved;
    }

    /// <summary>删除与该窗口（进程名 + 当前标题、或该进程的“仅进程”规则）相关的规则。</summary>
    public int DeleteRulesForWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return 0;
        }

        NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        string processName = GetProcessName(pid);
        if (string.IsNullOrEmpty(processName))
        {
            return 0;
        }

        string title = NativeMethods.TryGetWindowText(hwnd);
        List<WindowRule> toRemove = _store.Data.Rules
            .Where(r => string.Equals(r.ProcessName, processName, StringComparison.OrdinalIgnoreCase) &&
                        (string.IsNullOrEmpty(r.Title) || string.Equals(r.Title, title, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (toRemove.Count == 0)
        {
            return 0;
        }

        var removedIds = new HashSet<string>(toRemove.Select(r => r.Id));
        foreach (WindowRule rule in toRemove)
        {
            _store.Data.Rules.Remove(rule);
        }

        foreach (IntPtr boundHwnd in _boundWindows.Keys)
        {
            if (_boundWindows.TryGetValue(boundHwnd, out string? ruleId) && removedIds.Contains(ruleId))
            {
                _boundWindows.TryRemove(boundHwnd, out _);
            }
        }

        _store.NotifyChanged();
        AppLog.Info($"已删除 {toRemove.Count} 条规则（进程 {processName}）");
        return toRemove.Count;
    }

    private static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text.Length <= max ? text : text[..max] + "…";
    }
}
