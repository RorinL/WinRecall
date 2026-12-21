using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinRecall;

public enum TitleMatchMode
{
    Exact,
    Contains,
    Wildcard
}

public sealed class WindowRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string ProcessName { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public TitleMatchMode TitleMatch { get; set; } = TitleMatchMode.Exact;

    public string ScreenId { get; set; } = string.Empty;

    public string ScreenSignature { get; set; } = string.Empty;

    public int X { get; set; }

    public int Y { get; set; }

    public int OffsetX { get; set; }

    public int OffsetY { get; set; }

    public int Width { get; set; }

    public int Height { get; set; }

    public bool RestoreSize { get; set; } = true;

    public bool Enabled { get; set; } = true;

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public DateTime LastUsedUtc { get; set; } = DateTime.UtcNow;
}

public sealed class AppConfigData
{
    public int Version { get; set; } = 1;

    public string TargetScreenId { get; set; } = string.Empty;

    public string TargetScreenSignature { get; set; } = string.Empty;

    public bool AutoStartMonitoring { get; set; } = true;

    public bool AutoLearnOnMove { get; set; } = true;

    public bool InheritFromParent { get; set; } = true;

    public bool SuppressCtrlRightClick { get; set; } = true;

    public List<WindowRule> Rules { get; set; } = new();
}

/// <summary>
/// 配置读写：APPDATA 或 exe 同目录（便携模式），tmp + File.Replace 原子写，
/// 变更后 300ms 防抖保存，退出时强制保存。
/// </summary>
public sealed class ConfigStore : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    private readonly object _sync = new();
    private readonly System.Windows.Forms.Timer _saveTimer;
    private bool _disposed;
    private bool _canSave;
    private string? _diskJson;
    private string? _savedState;
    public string? SaveWarning { get; private set; }
    public event EventHandler? SaveWarningChanged;

    public ConfigStore()
    {
        _saveTimer = new System.Windows.Forms.Timer { Interval = 300 };
        _saveTimer.Tick += (_, _) => SaveNow();
    }

    public AppConfigData Data { get; private set; } = new();

    public string ConfigPath { get; private set; } = string.Empty;

    public bool IsPortable { get; private set; }

    public event EventHandler? Changed;

    public void Load()
    {
        (string path, bool portable) = ResolveConfigPath();
        ConfigPath = path;
        IsPortable = portable;
        _canSave = false;
        _diskJson = null;
        _savedState = null;
        SaveWarning = null;

        AppConfigData? loaded = null;
        if (File.Exists(ConfigPath))
        {
            try
            {
                string json = File.ReadAllText(ConfigPath, Encoding.UTF8);
                loaded = JsonSerializer.Deserialize<AppConfigData>(json, JsonOptions)
                    ?? throw new JsonException("配置内容为空");
                _diskJson = json;
                _canSave = true;
            }
            catch (Exception ex)
            {
                SaveWarning = $"读取配置失败，已暂停保存。请修复配置或使用 .bak 恢复后重启。{ex.Message}";
                AppLog.Error(SaveWarning);
            }
        }
        else
        {
            _canSave = true;
        }

        Data = loaded ?? new AppConfigData();
        Data.Rules ??= new List<WindowRule>();
        Data.Rules.RemoveAll(rule => rule is null);
        NormalizeRules();
        EnsureTargetScreenDefault();

        AppLog.Info($"配置文件: {ConfigPath}（{(IsPortable ? "便携模式" : "APPDATA 模式")}，{Data.Rules.Count} 条规则）");

        if (loaded != null)
        {
            _savedState = JsonSerializer.Serialize(Data, JsonOptions);
        }
        else if (_canSave)
        {
            SaveNow();
        }
    }

    /// <summary>标记配置已变化：触发事件并安排 300ms 防抖保存。</summary>
    public void NotifyChanged()
    {
        if (_disposed)
        {
            return;
        }

        lock (_sync)
        {
            _saveTimer.Stop();
            _saveTimer.Start();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SaveNow()
    {
        if (_disposed)
        {
            return;
        }

        lock (_sync)
        {
            try
            {
                _saveTimer.Stop();
                if (!_canSave) return;
                string json = JsonSerializer.Serialize(Data, JsonOptions);
                if (json == _savedState) return;

                string? current = File.Exists(ConfigPath) ? File.ReadAllText(ConfigPath, Encoding.UTF8) : null;
                if (current != _diskJson)
                {
                    _canSave = false;
                    SaveWarning = "配置文件已被外部修改，暂停保存以保留外部更改。请重启 WinRecall。";
                    AppLog.Warn(SaveWarning);
                    SaveWarningChanged?.Invoke(this, EventArgs.Empty);
                    return;
                }

                string? dir = Path.GetDirectoryName(ConfigPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string tmp = ConfigPath + ".tmp";
                File.WriteAllText(tmp, json, Utf8NoBom);

                if (_diskJson != null)
                {
                    File.Replace(tmp, ConfigPath, ConfigPath + ".bak");
                }
                else
                {
                    File.Move(tmp, ConfigPath);
                }

                _diskJson = _savedState = json;
                if (SaveWarning != null)
                {
                    SaveWarning = null;
                    SaveWarningChanged?.Invoke(this, EventArgs.Empty);
                }
                AppLog.Debug($"配置已保存: {ConfigPath}");
            }
            catch (Exception ex)
            {
                string warning = $"保存配置失败: {ex.Message}";
                AppLog.Error(warning);
                if (warning != SaveWarning)
                {
                    SaveWarning = warning;
                    SaveWarningChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        SaveNow();
        _disposed = true;
        _saveTimer.Dispose();
    }

    private static (string Path, bool Portable) ResolveConfigPath()
    {
        string portablePath = Path.Combine(AppContext.BaseDirectory, "config.json");
        if (File.Exists(portablePath))
        {
            return (portablePath, true);
        }

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrEmpty(appData))
        {
            return (portablePath, true);
        }

        return (Path.Combine(appData, "WinRecall", "config.json"), false);
    }

    private void NormalizeRules()
    {
        foreach (WindowRule rule in Data.Rules)
        {
            if (string.IsNullOrEmpty(rule.Id))
            {
                rule.Id = Guid.NewGuid().ToString("N");
            }

            rule.ProcessName ??= string.Empty;
            rule.Title ??= string.Empty;
            rule.ScreenId ??= string.Empty;
            rule.ScreenSignature ??= string.Empty;

            if (rule.CreatedUtc == default)
            {
                rule.CreatedUtc = DateTime.UtcNow;
            }

            if (rule.LastUsedUtc == default)
            {
                rule.LastUsedUtc = rule.CreatedUtc;
            }
        }
    }

    private void EnsureTargetScreenDefault()
    {
        if (!string.IsNullOrEmpty(Data.TargetScreenId))
        {
            return;
        }

        Screen[] screens = ScreenLocator.AllScreens;
        Screen? target = screens.FirstOrDefault(s => !s.Primary) ?? screens.FirstOrDefault();
        if (target == null)
        {
            return;
        }

        Data.TargetScreenId = target.DeviceName;
        Data.TargetScreenSignature = ScreenLocator.GetSignature(target);
        AppLog.Info($"首次运行：默认目标屏 {target.DeviceName} {Data.TargetScreenSignature}");
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}
