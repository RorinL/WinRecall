namespace WinRecall;

/// <summary>
/// 屏幕解析与回退。坐标唯一来源为 Screen.Bounds（PerMonitorV2 下即物理像素）。
/// 三级回退：DeviceName → 分辨率+位置签名 → 配置中的目标屏 → 主屏 → 第一块屏。
/// 回退只影响本次施放，绝不改写规则。
/// </summary>
public static class ScreenLocator
{
    public static Screen[] AllScreens => Screen.AllScreens;

    public static string GetSignature(Screen screen)
    {
        Rectangle bounds = screen.Bounds;
        return $"{bounds.Width}x{bounds.Height}@{bounds.X},{bounds.Y}";
    }

    public static Screen? FindByDeviceName(string? deviceName)
    {
        if (string.IsNullOrEmpty(deviceName))
        {
            return null;
        }

        return AllScreens.FirstOrDefault(s =>
            string.Equals(s.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase));
    }

    public static Screen? FindBySignature(string? signature)
    {
        if (string.IsNullOrEmpty(signature))
        {
            return null;
        }

        return AllScreens.FirstOrDefault(s =>
            string.Equals(GetSignature(s), signature, StringComparison.OrdinalIgnoreCase));
    }

    public static Screen? ScreenFromPoint(Point point)
    {
        foreach (Screen screen in AllScreens)
        {
            if (screen.Bounds.Contains(point))
            {
                return screen;
            }
        }

        return null;
    }

    /// <summary>解析规则的目标屏幕。回退时写日志（不改写规则）。</summary>
    public static Screen ResolveRuleScreen(WindowRule rule, AppConfigData config)
    {
        Screen? screen = FindByDeviceName(rule.ScreenId);
        if (screen != null)
        {
            return screen;
        }

        screen = FindBySignature(rule.ScreenSignature);
        if (screen != null)
        {
            AppLog.Warn($"屏幕 DeviceName 失效（{rule.ScreenId}），按签名 {rule.ScreenSignature} 回退到 {screen.DeviceName}");
            return screen;
        }

        Screen target = ResolveTargetScreen(config);
        AppLog.Warn($"规则屏幕不可用（{rule.ScreenId} / {rule.ScreenSignature}），回退到目标屏 {target.DeviceName}");
        return target;
    }

    /// <summary>解析当前配置的目标屏。</summary>
    public static Screen ResolveTargetScreen(AppConfigData config)
    {
        Screen? screen = FindByDeviceName(config.TargetScreenId);
        if (screen != null)
        {
            return screen;
        }

        screen = FindBySignature(config.TargetScreenSignature);
        if (screen != null)
        {
            AppLog.Warn($"目标屏 DeviceName 失效（{config.TargetScreenId}），按签名 {config.TargetScreenSignature} 回退到 {screen.DeviceName}");
            return screen;
        }

        screen = Screen.PrimaryScreen;
        if (screen != null)
        {
            AppLog.Warn($"目标屏不可用（{config.TargetScreenId}），临时回退到主屏 {screen.DeviceName}（可能是虚拟屏未串流）");
            return screen;
        }

        Screen[] screens = AllScreens;
        if (screens.Length == 0)
        {
            throw new InvalidOperationException("未检测到任何显示器。");
        }

        AppLog.Warn("无法解析目标屏，回退到第一块屏");
        return screens[0];
    }

    /// <summary>
    /// 判断规则的记忆目标是否是主屏。
    /// 用于自动记忆的“主屏毒化保护”：规则目标为虚拟屏时，不应把主屏坐标写回规则。
    /// 无法解析（虚拟屏离线）时返回 false，即按“非主屏”保守处理。
    /// </summary>
    public static bool RuleTargetsPrimary(WindowRule rule, AppConfigData config)
    {
        Screen? live = FindByDeviceName(rule.ScreenId) ?? FindBySignature(rule.ScreenSignature);
        if (live != null)
        {
            return live.Primary;
        }

        Screen? primary = Screen.PrimaryScreen;
        if (primary == null)
        {
            return true;
        }

        if (!string.IsNullOrEmpty(rule.ScreenId) &&
            string.Equals(rule.ScreenId, primary.DeviceName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !string.IsNullOrEmpty(config.TargetScreenId) &&
               string.Equals(config.TargetScreenId, primary.DeviceName, StringComparison.OrdinalIgnoreCase);
    }

    public static Rectangle ClampIntoWorkingArea(Rectangle desired, Rectangle workingArea)
    {
        if (workingArea.Width <= 0 || workingArea.Height <= 0)
        {
            return desired;
        }

        int width = Math.Clamp(desired.Width, 1, workingArea.Width);
        int height = Math.Clamp(desired.Height, 1, workingArea.Height);
        int x = Math.Clamp(desired.X, workingArea.Left, workingArea.Right - width);
        int y = Math.Clamp(desired.Y, workingArea.Top, workingArea.Bottom - height);
        return new Rectangle(x, y, width, height);
    }
}
