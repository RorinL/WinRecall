using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32;

namespace WinRecall;

/// <summary>
/// 主界面：运行启停、目标屏选择、规则列表、托盘。
/// 关闭窗口仅隐藏到托盘，托盘“退出”才真正结束。
/// </summary>
public sealed class MainForm : Form
{
    private readonly ConfigStore _store;
    private readonly WindowMonitor _monitor;
    private readonly MouseHook _mouseHook;
    private readonly TeachMenu _teachMenu;

    private readonly Button _toggleButton = new();
    private readonly Label _statusLabel = new();
    private readonly ComboBox _screenCombo = new();
    private readonly Button _refreshScreensButton = new();
    private readonly CheckBox _autoStartCheck = new();
    private readonly ListView _rulesList = new();
    private readonly Button _deleteRuleButton = new();
    private readonly NotifyIcon _tray = new();
    private readonly ToolStripMenuItem _trayStart = new("启动运行");
    private readonly ToolStripMenuItem _trayStop = new("停止运行");

    private bool _suppressScreenEvent;
    private bool _suppressAutoStartEvent;
    private bool _startHidden;
    private bool _reallyExit;
    private bool _shutdown;
    private bool _trayHintShown;

    public MainForm(bool startHidden = false)
    {
        Text = "WinRecall — 窗口位置记忆";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(700, 360);
        ClientSize = new Size(740, 430);
        Icon = LoadAppIcon();
        Font = new Font("Segoe UI", 9F);

        _startHidden = startHidden;
        if (startHidden)
        {
            _trayHintShown = true;
            ShowInTaskbar = false;
            WindowState = FormWindowState.Minimized;
        }

        _store = new ConfigStore();
        _store.Load();
        _monitor = new WindowMonitor(this, _store);
        _mouseHook = new MouseHook(this) { SuppressCtrlRightClick = _store.Data.SuppressCtrlRightClick };
        _teachMenu = new TeachMenu(this, _store, _monitor);

        BuildUi();
        BuildTray();

        _store.Changed += OnConfigChanged;
        _store.SaveWarningChanged += OnSaveWarningChanged;
        _mouseHook.TeachRequested += OnTeachRequested;
        _mouseHook.MouseDownAnywhere += OnMouseDownAnywhere;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        AppLog.Warn(
            "提示：若脚本运行在 Windows Terminal 中，所有标签页共用一个顶层窗口，移动会整窗移动、标题也会随活动标签变化；" +
            "建议使用经典 conhost 或独立窗口启动脚本。");
    }

    // ---------------------------------------------------------------- UI 构建

    private static Icon LoadAppIcon(Size? preferredSize = null)
    {
        try
        {
            using Stream? stream = typeof(MainForm).Assembly.GetManifestResourceStream("WinRecall.icon.ico");
            if (stream != null)
            {
                return preferredSize.HasValue
                    ? new Icon(stream, preferredSize.Value)
                    : new Icon(stream);
            }
        }
        catch
        {
            // 资源加载失败时退回系统图标。
        }

        return SystemIcons.Application;
    }

    private void BuildUi()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, Program.IsAdministrator() ? 0 : 42));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        if (!Program.IsAdministrator())
        {
            root.Controls.Add(BuildAdminBanner(), 0, 0);
        }

        root.Controls.Add(BuildTopPanel(), 0, 1);
        root.Controls.Add(BuildContent(), 0, 2);
        Controls.Add(root);
    }

    private Control BuildAdminBanner()
    {
        var panel = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(255, 244, 206),
            Margin = new Padding(8, 4, 8, 4)
        };

        var flow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Padding = new Padding(8, 7, 8, 4)
        };

        var label = new Label
        {
            Text = "当前未以管理员身份运行：可能无法移动提权窗口。",
            AutoSize = true,
            ForeColor = Color.FromArgb(120, 60, 0),
            Margin = new Padding(0, 5, 16, 0)
        };

        var button = new Button
        {
            Text = "以管理员身份重启",
            AutoSize = true,
            Margin = new Padding(0)
        };
        button.Click += (_, _) => ElevateAndRestart();

        flow.Controls.Add(label);
        flow.Controls.Add(button);
        panel.Controls.Add(flow);
        return panel;
    }

    private Control BuildTopPanel()
    {
        // 用表格布局代替绝对坐标，保证任何 DPI/窗口宽度下下拉框都不会压住右侧按钮。
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3,
            RowCount = 2,
            Margin = new Padding(8, 4, 8, 2),
            Padding = new Padding(4, 4, 4, 2)
        };

        panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _toggleButton.Text = "启动运行";
        _toggleButton.Size = new Size(120, 32);
        _toggleButton.Margin = new Padding(0, 2, 10, 2);
        _toggleButton.Click += (_, _) =>
        {
            if (_monitor.IsRunning)
            {
                StopMonitoring();
            }
            else
            {
                StartMonitoring();
            }
        };

        _autoStartCheck.Text = "开机自启";
        _autoStartCheck.AutoSize = true;
        _autoStartCheck.Margin = new Padding(0, 7, 0, 0);
        _autoStartCheck.CheckedChanged += OnAutoStartChanged;

        var actionRow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0)
        };
        actionRow.Controls.Add(_toggleButton);
        actionRow.Controls.Add(_autoStartCheck);

        _statusLabel.Dock = DockStyle.Fill;
        _statusLabel.AutoSize = false;
        _statusLabel.TextAlign = ContentAlignment.MiddleLeft;
        _statusLabel.Margin = new Padding(10, 0, 0, 0);

        panel.Controls.Add(actionRow, 0, 0);
        panel.Controls.Add(_statusLabel, 1, 0);
        panel.SetColumnSpan(_statusLabel, 2);

        var screenLabel = new Label
        {
            Text = "目标屏:",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoSize = false,
            Margin = new Padding(0, 0, 8, 0)
        };

        _screenCombo.DropDownStyle = ComboBoxStyle.DropDownList;
        _screenCombo.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _screenCombo.Margin = new Padding(0, 4, 8, 4);
        _screenCombo.SelectedIndexChanged += OnScreenSelected;

        _refreshScreensButton.Text = "刷新屏幕";
        _refreshScreensButton.Size = new Size(100, 29);
        _refreshScreensButton.Anchor = AnchorStyles.None;
        _refreshScreensButton.Margin = new Padding(2, 2, 2, 2);
        _refreshScreensButton.Click += (_, _) => RefreshScreens();

        panel.Controls.Add(screenLabel, 0, 1);
        panel.Controls.Add(_screenCombo, 1, 1);
        panel.Controls.Add(_refreshScreensButton, 2, 1);

        return panel;
    }

    private Control BuildContent()
    {
        var content = new Panel
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(8, 2, 8, 8)
        };

        _rulesList.Dock = DockStyle.Fill;
        _rulesList.View = View.Details;
        _rulesList.FullRowSelect = true;
        _rulesList.GridLines = true;
        _rulesList.MultiSelect = false;
        _rulesList.HideSelection = false;
        _rulesList.Columns.Add("进程", 110);
        _rulesList.Columns.Add("标题", 180);
        _rulesList.Columns.Add("匹配", 60);
        _rulesList.Columns.Add("屏幕", 130);
        _rulesList.Columns.Add("X,Y", 80);
        _rulesList.Columns.Add("宽×高", 85);
        _rulesList.Columns.Add("启用", 50);
        _rulesList.DoubleClick += (_, _) => OpenConfigFile();

        var ruleBar = new Panel { Dock = DockStyle.Bottom, Height = 42 };
        _deleteRuleButton.Text = "删除选中规则";
        _deleteRuleButton.SetBounds(0, 8, 120, 30);
        _deleteRuleButton.Click += (_, _) => DeleteSelectedRule();
        ruleBar.Controls.Add(_deleteRuleButton);

        content.Controls.Add(_rulesList);
        content.Controls.Add(ruleBar);
        return content;
    }

    private void BuildTray()
    {
        var menu = new ContextMenuStrip();

        var show = new ToolStripMenuItem("显示主界面");
        show.Click += (_, _) => ShowFromTray();

        _trayStart.Click += (_, _) => StartMonitoring();
        _trayStop.Click += (_, _) => StopMonitoring();

        var exit = new ToolStripMenuItem("退出");
        exit.Click += (_, _) => ExitApplication();

        menu.Items.Add(show);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_trayStart);
        menu.Items.Add(_trayStop);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exit);

        _tray.Icon = LoadAppIcon(SystemInformation.SmallIconSize);
        _tray.Text = "WinRecall";
        _tray.ContextMenuStrip = menu;
        _tray.Visible = true;
        _tray.DoubleClick += (_, _) => ShowFromTray();
    }

    // ---------------------------------------------------------------- 生命周期

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);

        _suppressAutoStartEvent = true;
        try
        {
            _autoStartCheck.Checked = AutoStart.IsEnabled();
        }
        finally
        {
            _suppressAutoStartEvent = false;
        }

        RefreshScreens();
        RefreshRules();
        UpdateStatus();

        if (_store.Data.AutoStartMonitoring)
        {
            StartMonitoring();
        }

        if (_startHidden)
        {
            HideToTray();
        }
        if (_store.SaveWarning != null) OnSaveWarningChanged(this, EventArgs.Empty);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);

        if (_shutdown || _reallyExit)
        {
            return;
        }

        if (WindowState == FormWindowState.Minimized && Visible)
        {
            HideToTray();
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_reallyExit && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        AppLog.Info($"主窗口关闭，原因 {e.CloseReason}，PID {Environment.ProcessId}");
        Shutdown();
        base.OnFormClosed(e);
    }

    private void HideToTray()
    {
        Hide();
        ShowInTaskbar = false;

        if (_trayHintShown || _shutdown)
        {
            return;
        }

        _trayHintShown = true;
        _tray.ShowBalloonTip(
            3000,
            "WinRecall 仍在后台运行",
            "双击托盘图标恢复窗口，右键菜单可退出。",
            ToolTipIcon.Info);
    }

    private void ShowFromTray()
    {
        Show();
        ShowInTaskbar = true;
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private void ExitApplication()
    {
        AppLog.Info("收到托盘退出请求");
        _reallyExit = true;
        Close();
    }

    private void ElevateAndRestart()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = Application.ExecutablePath,
                UseShellExecute = true,
                Verb = "runas"
            });

            _reallyExit = true;
            Close();
        }
        catch (Win32Exception)
        {
            AppLog.Warn("用户取消了管理员提权请求");
        }
        catch (Exception ex)
        {
            AppLog.Error($"提权失败: {ex.Message}");
        }
    }

    private void Shutdown()
    {
        if (_shutdown)
        {
            return;
        }

        _shutdown = true;

        try
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            _mouseHook.TeachRequested -= OnTeachRequested;
            _mouseHook.MouseDownAnywhere -= OnMouseDownAnywhere;
            _mouseHook.Dispose();
            _monitor.Dispose();
            _store.Changed -= OnConfigChanged;
            _store.SaveWarningChanged -= OnSaveWarningChanged;
            _store.Dispose();
            _teachMenu.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            AppLog.Info("WinRecall 已退出");
        }
        catch (Exception ex)
        {
            AppLog.Error($"退出清理异常: {ex.Message}");
        }
    }

    // ---------------------------------------------------------------- 运行

    private void StartMonitoring()
    {
        if (_monitor.IsRunning)
        {
            UpdateStatus();
            return;
        }

        if (!_monitor.Start())
        {
            MessageBox.Show(
                this,
                "启动失败，详情见日志。",
                "WinRecall",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            UpdateStatus();
            return;
        }

        _mouseHook.SuppressCtrlRightClick = _store.Data.SuppressCtrlRightClick;
        if (!_mouseHook.Install())
        {
            AppLog.Warn("鼠标钩子未安装：Ctrl+右键教学不可用");
        }

        UpdateStatus();
    }

    private void StopMonitoring()
    {
        _mouseHook.Uninstall();
        _monitor.Stop();
        UpdateStatus();
        RefreshRules();
    }

    private void UpdateStatus()
    {
        string running = _monitor.IsRunning ? "运行中" : "已停止";

        _statusLabel.Text = _store.SaveWarning == null
            ? $"{running} | 规则 {_store.Data.Rules.Count} 条"
            : $"{running} | 配置未保存";
        _toggleButton.Text = _monitor.IsRunning ? "停止运行" : "启动运行";
        _trayStart.Enabled = !_monitor.IsRunning;
        _trayStop.Enabled = _monitor.IsRunning;
        _tray.Text = $"WinRecall — {_statusLabel.Text}";
    }

    private void OnSaveWarningChanged(object? sender, EventArgs e)
    {
        UpdateStatus();
        if (_store.SaveWarning is string warning)
            _tray.ShowBalloonTip(5000, "WinRecall 配置未保存", warning, ToolTipIcon.Warning);
    }

    // ---------------------------------------------------------------- 配置与列表

    private void OnConfigChanged(object? sender, EventArgs e)
    {
        RefreshRules();
        UpdateStatus();
    }

    private void RefreshRules()
    {
        _rulesList.BeginUpdate();
        try
        {
            _rulesList.Items.Clear();

            foreach (WindowRule rule in _store.Data.Rules)
            {
                var item = new ListViewItem(rule.ProcessName);
                item.SubItems.Add(string.IsNullOrEmpty(rule.Title) ? "(仅进程)" : rule.Title);
                item.SubItems.Add(rule.TitleMatch.ToString());
                item.SubItems.Add(DescribeRuleScreen(rule));
                item.SubItems.Add($"{rule.X},{rule.Y}");
                item.SubItems.Add($"{rule.Width}×{rule.Height}");
                item.SubItems.Add(rule.Enabled ? "是" : "否");
                item.Tag = rule.Id;

                if (!rule.Enabled)
                {
                    item.ForeColor = Color.Gray;
                }

                _rulesList.Items.Add(item);
            }
        }
        finally
        {
            _rulesList.EndUpdate();
        }
    }

    private static string DescribeRuleScreen(WindowRule rule)
    {
        Screen? live = ScreenLocator.FindByDeviceName(rule.ScreenId) ??
                       ScreenLocator.FindBySignature(rule.ScreenSignature);

        return live != null
            ? $"{live.DeviceName}{(live.Primary ? " [主屏]" : string.Empty)}"
            : $"{rule.ScreenId} (离线)";
    }

    private void RefreshScreens()
    {
        _suppressScreenEvent = true;
        try
        {
            _screenCombo.Items.Clear();
            Screen[] screens = ScreenLocator.AllScreens;

            for (int i = 0; i < screens.Length; i++)
            {
                Screen screen = screens[i];
                _screenCombo.Items.Add(new ScreenItem
                {
                    Screen = screen,
                    Display = $"屏幕 {i + 1}: {screen.DeviceName} " +
                              $"({screen.Bounds.Width}x{screen.Bounds.Height} @ {screen.Bounds.X},{screen.Bounds.Y})" +
                              (screen.Primary ? " [主屏]" : string.Empty)
                });
            }

            int index = -1;
            for (int i = 0; i < screens.Length; i++)
            {
                if (string.Equals(screens[i].DeviceName, _store.Data.TargetScreenId, StringComparison.OrdinalIgnoreCase))
                {
                    index = i;
                    break;
                }
            }

            if (index < 0 && !string.IsNullOrEmpty(_store.Data.TargetScreenSignature))
            {
                for (int i = 0; i < screens.Length; i++)
                {
                    if (string.Equals(
                            ScreenLocator.GetSignature(screens[i]),
                            _store.Data.TargetScreenSignature,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        index = i;
                        break;
                    }
                }
            }

            if (index < 0 && _screenCombo.Items.Count > 0)
            {
                index = 0;
            }

            if (index >= 0)
            {
                _screenCombo.SelectedIndex = index;
            }

            AppLog.Info($"屏幕列表已刷新：共 {screens.Length} 块屏");
        }
        finally
        {
            _suppressScreenEvent = false;
        }
    }

    private void OnScreenSelected(object? sender, EventArgs e)
    {
        if (_suppressScreenEvent || _screenCombo.SelectedItem is not ScreenItem item)
        {
            return;
        }

        _store.Data.TargetScreenId = item.Screen.DeviceName;
        _store.Data.TargetScreenSignature = ScreenLocator.GetSignature(item.Screen);
        _store.NotifyChanged();
        AppLog.Info($"目标屏设置为 {_store.Data.TargetScreenId} ({_store.Data.TargetScreenSignature})");
    }

    private async void OnAutoStartChanged(object? sender, EventArgs e)
    {
        if (_suppressAutoStartEvent)
        {
            return;
        }

        bool enable = _autoStartCheck.Checked;
        _autoStartCheck.Enabled = false;

        (bool Success, string? Error) result;
        try
        {
            // schtasks 可能要几百毫秒甚至更久；绝不能阻塞 UI 线程，否则低层鼠标钩子可能被系统摘除。
            result = await Task.Run(() =>
            {
                bool ok = AutoStart.SetEnabled(enable, out string? error);
                return (ok, error);
            });
        }
        catch (Exception ex)
        {
            result = (false, ex.Message);
        }

        if (IsDisposed || _shutdown)
        {
            return;
        }

        _autoStartCheck.Enabled = true;

        if (result.Success)
        {
            return;
        }

        AppLog.Warn($"设置开机自启失败: {result.Error}");

        _suppressAutoStartEvent = true;
        try
        {
            _autoStartCheck.Checked = !enable;
        }
        finally
        {
            _suppressAutoStartEvent = false;
        }

        MessageBox.Show(
            this,
            $"设置开机自启失败：{result.Error}",
            "WinRecall",
            MessageBoxButtons.OK,
            MessageBoxIcon.Warning);
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (_shutdown || IsDisposed || !IsHandleCreated)
        {
            return;
        }

        try
        {
            BeginInvoke(new Action(() =>
            {
                AppLog.Info("检测到显示设置变化，刷新屏幕列表");
                RefreshScreens();
                RefreshRules();
                UpdateStatus();
            }));
        }
        catch (Exception)
        {
            // 窗口正在销毁。
        }
    }

    private void DeleteSelectedRule()
    {
        if (_rulesList.SelectedItems.Count == 0)
        {
            return;
        }

        if (_rulesList.SelectedItems[0].Tag is not string id)
        {
            return;
        }

        WindowRule? rule = _store.Data.Rules.FirstOrDefault(r => r.Id == id);
        if (rule == null)
        {
            return;
        }

        _store.Data.Rules.Remove(rule);
        _store.NotifyChanged();
        AppLog.Info(
            $"已删除规则: [{rule.ProcessName}] " +
            $"{(string.IsNullOrEmpty(rule.Title) ? "(仅进程)" : rule.Title)}");

        try
        {
            // 规则删除后，把当前仍被该规则移动过的窗口移回主屏，
            // 让应用自身保存的位置也回到主屏（否则某些应用下次仍会开在虚拟屏）。
            _monitor.MoveWindowsBoundToRules(new[] { rule.Id });
        }
        catch (Exception ex)
        {
            AppLog.Error($"删除规则后移回主屏失败: {ex.Message}");
        }
    }

    private void OpenConfigFile()
    {
        try
        {
            if (!File.Exists(_store.ConfigPath))
            {
                _store.SaveNow();
            }

            Process.Start(new ProcessStartInfo(_store.ConfigPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"无法打开配置文件：{ex.Message}",
                "WinRecall",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    // ---------------------------------------------------------------- 教学

    private void OnMouseDownAnywhere(Point screenPoint)
    {
        try
        {
            _teachMenu.CloseIfOutside(screenPoint);
        }
        catch (Exception ex)
        {
            AppLog.Error($"关闭教学菜单失败: {ex.Message}");
        }
    }

    private void OnTeachRequested(Point screenPoint)
    {
        AppLog.Debug($"Ctrl+右键 教学请求 @ {screenPoint.X},{screenPoint.Y}");

        try
        {
            _teachMenu.Show(screenPoint);
        }
        catch (Exception ex)
        {
            AppLog.Error($"教学菜单异常: {ex.Message}");
        }
    }

    private sealed class ScreenItem
    {
        public required Screen Screen { get; init; }

        public required string Display { get; init; }

        public override string ToString() => Display;
    }
}
