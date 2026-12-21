namespace WinRecall;

/// <summary>
/// Ctrl+右键教学菜单的构建与执行。
/// 只负责 UI 与用户选择；实际移动/写规则由 WindowMonitor 完成。
/// 选中项的执行与菜单释放都必须离开当前 Click/Closed 调用栈，
/// 否则 ToolStripDropDown.OnItemClicked 会访问已释放的菜单（ObjectDisposedException）。
/// </summary>
public sealed class TeachMenu : IDisposable
{
    private readonly Control _ui;
    private readonly ConfigStore _store;
    private readonly WindowMonitor _monitor;
    private ContextMenuStrip? _menu;

    public TeachMenu(Control uiAnchor, ConfigStore store, WindowMonitor monitor)
    {
        _ui = uiAnchor;
        _store = store;
        _monitor = monitor;
    }

    public void Show(Point screenPoint)
    {
        IntPtr hwnd = NativeMethods.WindowFromPoint(new NativeMethods.POINT { X = screenPoint.X, Y = screenPoint.Y });
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        hwnd = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindowVisible(hwnd))
        {
            return;
        }

        NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId)
        {
            return;
        }

        string className = NativeMethods.GetClassNameSafe(hwnd);
        if (className is "Progman" or "WorkerW" or "Shell_TrayWnd")
        {
            return;
        }

        if (NativeMethods.IsWindowCloaked(hwnd))
        {
            return;
        }

        string processName = _monitor.GetProcessName(pid);
        if (string.IsNullOrEmpty(processName))
        {
            AppLog.Warn("教学：无法确定目标窗口的进程名");
            return;
        }

        string title = NativeMethods.TryGetWindowText(hwnd);
        CloseMenu();

        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem(
            $"{processName} — {(string.IsNullOrEmpty(title) ? "(无标题)" : Truncate(title, 60))}")
        {
            Enabled = false
        });
        menu.Items.Add(new ToolStripSeparator());

        Screen[] screens = ScreenLocator.AllScreens;
        for (int i = 0; i < screens.Length; i++)
        {
            Screen screen = screens[i];
            string label =
                $"屏幕 {i + 1}: {screen.DeviceName} ({screen.Bounds.Width}x{screen.Bounds.Height} @ {screen.Bounds.X},{screen.Bounds.Y})" +
                (screen.Primary ? " [主屏]" : string.Empty);

            var submenu = new ToolStripMenuItem(label);
            string capturedDeviceName = screen.DeviceName;
            string capturedSignature = ScreenLocator.GetSignature(screen);

            var rememberTitle = new ToolStripMenuItem("移动 + 记住（进程+标题）")
            {
                Enabled = !string.IsNullOrEmpty(title)
            };
            rememberTitle.Click += (_, _) => RunMenuAction(
                $"移动+记住(进程+标题) -> {capturedDeviceName}",
                () => Teach(hwnd, capturedDeviceName, capturedSignature, TeachRememberMode.ProcessAndTitle));

            var rememberProcess = new ToolStripMenuItem("移动 + 记住（仅该进程）");
            rememberProcess.Click += (_, _) => RunMenuAction(
                $"移动+记住(仅进程) -> {capturedDeviceName}",
                () => Teach(hwnd, capturedDeviceName, capturedSignature, TeachRememberMode.ProcessOnly));

            submenu.DropDownItems.Add(rememberTitle);
            submenu.DropDownItems.Add(rememberProcess);
            menu.Items.Add(submenu);
        }

        menu.Items.Add(new ToolStripSeparator());

        var moveOnly = new ToolStripMenuItem("临时移到目标屏");
        moveOnly.Click += (_, _) => RunMenuAction("临时移到目标屏", () =>
        {
            Screen target = ScreenLocator.ResolveTargetScreen(_store.Data);
            Teach(hwnd, target.DeviceName, ScreenLocator.GetSignature(target), TeachRememberMode.None);
        });

        var moveToPrimary = new ToolStripMenuItem("移回主屏（不记忆）");
        moveToPrimary.Click += (_, _) => RunMenuAction("移回主屏", () => MoveToPrimary(hwnd));

        var deleteRules = new ToolStripMenuItem("删除此窗口的规则并移回主屏");
        deleteRules.Click += (_, _) => RunMenuAction("删除规则并移回主屏", () => DeleteRules(hwnd));

        var refreshScreens = new ToolStripMenuItem("刷新屏幕列表");
        refreshScreens.Click += (_, _) => RunMenuAction(
            "刷新屏幕列表",
            () => AppLog.Info($"屏幕列表已刷新：共 {ScreenLocator.AllScreens.Length} 块屏"));

        menu.Items.Add(moveOnly);
        menu.Items.Add(moveToPrimary);
        menu.Items.Add(deleteRules);
        menu.Items.Add(refreshScreens);

        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_menu, menu))
            {
                _menu = null;
            }

            // 只负责延迟释放；真正的操作已在 Click 时排队，不依赖本事件。
            try
            {
                _ui.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        menu.Dispose();
                    }
                    catch
                    {
                        // 已释放。
                    }
                }));
            }
            catch
            {
                try
                {
                    menu.Dispose();
                }
                catch
                {
                    // 已释放。
                }
            }
        };

        _menu = menu;
        AppLog.Info($"教学菜单: [{processName}] '{Truncate(title, 40)}'，{screens.Length} 块屏");
        menu.Show(screenPoint);
    }

    public void Dispose() => CloseMenu();

    /// <summary>
    /// 鼠标在菜单外部按下时关闭菜单。
    /// 本工具调用菜单时自身通常不在前台，系统可能不把鼠标捕获交给菜单，
    /// 因此不依赖 ToolStrip 的自动关闭，而是由全局鼠标钩子显式处理。
    /// </summary>
    public void CloseIfOutside(Point screenPoint)
    {
        if (_menu == null)
        {
            return;
        }

        IntPtr hwnd = NativeMethods.WindowFromPoint(new NativeMethods.POINT { X = screenPoint.X, Y = screenPoint.Y });
        if (hwnd != IntPtr.Zero)
        {
            IntPtr root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
            if (root != IntPtr.Zero && Control.FromHandle(root) is ToolStripDropDown)
            {
                // 点在菜单或子菜单上，交给 ToolStrip 自己处理。
                return;
            }
        }

        CloseMenu();
    }

    /// <summary>
    /// 在菜单项 Click 中只排队，等当前消息处理结束后再执行；
    /// 同时避免在 ToolStrip 的关闭流程中同步移动窗口。
    /// </summary>
    private void RunMenuAction(string description, Action action)
    {
        AppLog.Info($"教学菜单选择: {description}");

        try
        {
            _ui.BeginInvoke(new Action(() =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    AppLog.Error($"教学菜单操作失败: {ex.Message}");
                }
                finally
                {
                    // 某些情况下点选子菜单项只收起子菜单，这里确保整棵菜单一起关闭。
                    CloseMenu();
                }
            }));
        }
        catch (Exception ex)
        {
            AppLog.Error($"教学菜单调度失败: {ex.Message}");
        }
    }

    private void Teach(IntPtr hwnd, string deviceName, string signature, TeachRememberMode mode)
    {
        try
        {
            Screen? screen = ScreenLocator.FindByDeviceName(deviceName) ?? ScreenLocator.FindBySignature(signature);
            if (screen == null)
            {
                AppLog.Warn($"教学：目标屏不可用 [{deviceName}]，未执行移动");
                return;
            }

            if (_monitor.MoveForTeaching(hwnd, screen, mode))
            {
                AppLog.Info($"教学完成：目标 {screen.DeviceName}，记忆模式 {mode}");
            }
            else
            {
                AppLog.Warn("教学移动失败或窗口已失效");
            }
        }
        catch (Exception ex)
        {
            AppLog.Error($"教学执行失败: {ex.Message}");
        }
    }

    private void DeleteRules(IntPtr hwnd)
    {
        try
        {
            int removed = _monitor.DeleteRulesForWindow(hwnd);
            if (removed == 0)
            {
                AppLog.Info("没有找到可删除的规则，仍将窗口移回主屏");
            }

            // 删除规则只是让本工具不再施放；某些应用（如 Win11 记事本）会自行记住窗口位置，
            // 因此无论是否删到规则都顺手移回主屏，让应用自身保存的位置也回到主屏。
            MoveToPrimary(hwnd);
        }
        catch (Exception ex)
        {
            AppLog.Error($"删除规则失败: {ex.Message}");
        }
    }

    private void MoveToPrimary(IntPtr hwnd)
    {
        Screen? primary = Screen.PrimaryScreen ?? ScreenLocator.AllScreens.FirstOrDefault();
        if (primary == null)
        {
            return;
        }

        if (!_monitor.MoveForTeaching(hwnd, primary, TeachRememberMode.None))
        {
            AppLog.Warn("移回主屏失败或窗口已失效");
        }
    }

    private void CloseMenu()
    {
        ContextMenuStrip? menu = _menu;
        _menu = null;

        if (menu == null)
        {
            return;
        }

        try
        {
            menu.Close();
        }
        catch
        {
            // 菜单可能已经关闭。
        }

        try
        {
            menu.Dispose();
        }
        catch
        {
            // 已释放。
        }
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}
