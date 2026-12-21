using System.Runtime.InteropServices;

namespace WinRecall;

/// <summary>
/// Ctrl+右键 教学触发器（WH_MOUSE_LL）。
/// 低层鼠标钩子有系统超时限制（LowLevelHooksTimeout，默认约 300ms），
/// 超时会被静默移除，因此回调内只做判断与 BeginInvoke，绝不做 UI/IO。
/// 委托保存为字段，避免 GC 回收后回调触发即崩溃。
/// </summary>
public sealed class MouseHook : IDisposable
{
    private const long PendingTimeoutMs = 3000;

    private readonly NativeMethods.LowLevelMouseProc _proc;
    private readonly Control _ui;
    private IntPtr _hook = IntPtr.Zero;
    private bool _pending;
    private Point _pendingPoint;
    private long _pendingTick;

    public MouseHook(Control uiAnchor)
    {
        _ui = uiAnchor;
        _proc = HookCallback;
    }

    /// <summary>为 true 时吞掉 Ctrl+右键 事件；为 false 时让目标程序也收到自己的菜单。</summary>
    public bool SuppressCtrlRightClick { get; set; } = true;

    public bool IsInstalled => _hook != IntPtr.Zero;

    public event Action<Point>? TeachRequested;

    /// <summary>
    /// 任意鼠标键按下（左/中/非 Ctrl 右键），用于让教学菜单在点击外部时关闭。
    /// 在 UI 线程通过 BeginInvoke 触发，回调内不做窗口操作。
    /// </summary>
    public event Action<Point>? MouseDownAnywhere;

    public bool Install()
    {
        if (_hook != IntPtr.Zero)
        {
            return true;
        }

        try
        {
            IntPtr module = NativeMethods.GetModuleHandle(null);
            _hook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _proc, module, 0);
            if (_hook == IntPtr.Zero)
            {
                AppLog.Error($"鼠标钩子安装失败，错误码={Marshal.GetLastWin32Error()}");
                return false;
            }

            AppLog.Info("Ctrl+右键 教学钩子已安装");
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Error($"鼠标钩子安装异常: {ex.Message}");
            return false;
        }
    }

    public void Uninstall()
    {
        if (_hook == IntPtr.Zero)
        {
            return;
        }

        try
        {
            if (!NativeMethods.UnhookWindowsHookEx(_hook))
            {
                AppLog.Warn($"鼠标钩子卸载失败，错误码={Marshal.GetLastWin32Error()}");
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"鼠标钩子卸载异常: {ex.Message}");
        }
        finally
        {
            _hook = IntPtr.Zero;
            _pending = false;
            AppLog.Info("Ctrl+右键 教学钩子已卸载");
        }
    }

    public void Dispose() => Uninstall();

    private void PostMouseDown(Point point)
    {
        try
        {
            _ui.BeginInvoke(new Action(() => MouseDownAnywhere?.Invoke(point)));
        }
        catch
        {
            // 窗口正在销毁时忽略。
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0)
            {
                int message = wParam.ToInt32();

                if (message == NativeMethods.WM_RBUTTONDOWN)
                {
                    NativeMethods.MSLLHOOKSTRUCT data = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                    Point point = new(data.pt.X, data.pt.Y);
                    bool ctrl = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_CONTROL) & 0x8000) != 0;
                    if (ctrl)
                    {
                        _pending = true;
                        _pendingPoint = point;
                        _pendingTick = Environment.TickCount64;

                        if (SuppressCtrlRightClick)
                        {
                            return new IntPtr(1);
                        }
                    }
                    else
                    {
                        PostMouseDown(point);
                    }
                }
                else if (message == NativeMethods.WM_LBUTTONDOWN || message == NativeMethods.WM_MBUTTONDOWN)
                {
                    NativeMethods.MSLLHOOKSTRUCT data = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                    PostMouseDown(new Point(data.pt.X, data.pt.Y));
                }
                else if (message == NativeMethods.WM_RBUTTONUP && _pending)
                {
                    _pending = false;
                    if (Environment.TickCount64 - _pendingTick <= PendingTimeoutMs)
                    {
                        Point point = _pendingPoint;
                        try
                        {
                            _ui.BeginInvoke(new Action(() => TeachRequested?.Invoke(point)));
                        }
                        catch
                        {
                            // 窗口正在销毁时忽略。
                        }

                        if (SuppressCtrlRightClick)
                        {
                            return new IntPtr(1);
                        }
                    }
                }
            }
        }
        catch
        {
            // 钩子回调不得抛异常。
        }

        return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
    }
}
