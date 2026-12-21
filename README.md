# WinRecall

把 CMD 启动链上弹出的窗口（CMD 控制台、独立 GUI 确认框/加载框、游戏主窗口）按“标记式记忆 + 父子继承”移动到
Sunshine 虚拟屏并持久化的小工具。基于 .NET 8 WinForms + WinEventHook（非轮询），常驻托盘。

## 构建与发布

```powershell
dotnet build -c Release
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true
```

构建产物在 `bin\Release\net8.0-windows\`，发布产物在 `bin\Release\net8.0-windows\win-x64\publish\`。

## 回归测试

在 Windows 上运行 `dotnet run --project tests/Regression.csproj` 和 `.\tests\verify-window-routing.ps1`。行为测试使用测试输出目录内的独立配置，不修改用户规则。

## 为什么需要清单文件

`app.manifest` 里声明了两件关键事情：

- `requestedExecutionLevel level="requireAdministrator"`：**必须提权**。Windows 的 UIPI 机制会阻止低权限进程对高权限窗口
  （例如以管理员运行的游戏）调用 `SetWindowPos`/`SetWindowPlacement`，未提权时移动会静默失败（日志里会有错误码）。
- `dpiAware=true/pm` + `dpiAwareness=PerMonitorV2, PerMonitor`：让程序在混合缩放（125%/150%/200%）下按物理像素工作，
  `Screen.Bounds` 与窗口坐标处于同一坐标系，跨屏定位误差可控制在数像素内。

程序内部还有兜底：如果不是管理员（例如清单被剥离），主界面顶部会出现黄色警告条和“以管理员身份重启”按钮。

## 配置

- 默认：`%APPDATA%\WinRecall\config.json`
- 便携模式：把 `config.json` 放在 `WinRecall.exe` 同目录即可（存在即启用）
- 保存配置时会将上一版保留为同目录的 `config.json.bak`。读取失败或保存时发现外部修改，程序将暂停写入并提示。请退出后修复配置或从备份恢复，再重新启动。暂停期间的规则修改只保留在内存中。
- 日志位于 `%APPDATA%\WinRecall\winrecall.log`，每 500 条轮换，上一份为 `winrecall.log.1`。

```json
{
  "version": 1,
  "targetScreenId": "\\\\.\\DISPLAY2",
  "targetScreenSignature": "1920x1080@1920,0",
  "autoStartMonitoring": true,
  "autoLearnOnMove": true,
  "inheritFromParent": true,
  "suppressCtrlRightClick": true,
  "rules": [
    {
      "id": "…",
      "processName": "game",
      "title": "确认",
      "titleMatch": "Exact",
      "screenId": "\\\\.\\DISPLAY2",
      "screenSignature": "1920x1080@1920,0",
      "x": 2000,
      "y": 80,
      "offsetX": 80,
      "offsetY": 80,
      "width": 1280,
      "height": 720,
      "restoreSize": true,
      "enabled": true,
      "createdUtc": "…",
      "lastUsedUtc": "…"
    }
  ]
}
```

手工编辑规则时常用的字段：

- `processName`：不带 `.exe`，例如 `game`、`cmd`、`steam`。
- `title` 为空字符串 = **仅按进程名匹配**（该进程的所有顶层窗口）。
- `titleMatch`：`Exact`（默认）、`Contains`（标题包含）、`Wildcard`（支持 `*` 和 `?`，忽略大小写）。
- `screenId` 优先，`screenSignature`（`宽x高@X,Y`）作为屏幕被改名时的回退。
- 实际施放使用的是 `offsetX/offsetY`（相对屏幕原点的偏移），`x/y` 仅便于阅读。

## 使用

1. 以管理员身份运行 `WinRecall.exe`，程序常驻托盘。
2. 在“目标屏”下拉框选择 Sunshine 虚拟屏（首次运行默认取第一块非主屏）。
3. 启动要用的脚本/游戏，等窗口出现后 **按住 Ctrl 点右键** 打开教学菜单：
   - 选择某块屏下的“移动 + 记住（进程+标题）”：生成精确规则。
   - 选择“移动 + 记住（仅该进程）”：生成进程级规则（标题为空）。
   - “临时移到目标屏”：把窗口挪到配置的目标屏，不写规则（只此一次）。
   - “移回主屏（不记忆）”：把窗口挪回主屏，不写规则（适用于重置应用自身记住的位置）。
   - “删除此窗口的规则并移回主屏”：删除规则（没有匹配规则时也照样执行）并把窗口移回主屏。
     对 Windows 11 记事本这类会自己记忆位置的应用，要在移回主屏后再关闭窗口，应用才会保存主屏坐标。
4. 之后手动把窗口微调到你想要的位置/大小，静止约 0.7 秒后会自动记忆（`autoLearnOnMove`），形成“先粗放、再精准”的调教闭环。
5. 关闭主界面 = 隐藏到托盘并继续运行；托盘菜单“退出”才真正结束。

`suppressCtrlRightClick` 为 `true`（默认）时，Ctrl+右键会完全吞掉，目标程序收不到；设为 `false` 时目标程序自己的右键菜单
和本工具菜单会同时出现。

## 开机自启

主界面“目标屏”一行的“开机自启”复选框会在任务计划程序中创建/删除名为 `WinRecall` 的登录任务：

- 以最高权限运行（`HighestAvailable`），登录时不弹 UAC；
- 以 `--tray` 参数启动，直接隐藏到托盘；
- 关闭了“仅电池时不启动 / 改用电池时停止”，并且没有运行时长限制；
- 任务记录的是当前 exe 路径，移动程序后需要在界面上取消再勾选一次以刷新路径。

手动检查/删除：`schtasks /Query /TN WinRecall`、`schtasks /Delete /TN WinRecall /F`。

## 匹配与回退逻辑

- 规则匹配：进程名大小写不敏感相等后计分——`Exact` 命中 3 分、`Contains`/`Wildcard` 命中 2 分、空标题（仅进程）1 分；
  同分时 `lastUsedUtc` 更新者优先，再按 `createdUtc` 新者优先。
- 屏幕解析三级回退：规则的 `DeviceName` → 规则的屏幕签名 → 配置的目标屏 → 主屏 → 第一块屏。回退只影响本次施放并写日志，
  **不会改写规则**，等虚拟屏恢复或下次教学即可。
- 父子继承（不写规则）：未知窗口若父进程命中任一启用规则的进程名，或父进程有顶层可见窗口完整位于目标屏内，
  则对话框类窗口在目标屏居中（尺寸夹取进工作区），其他窗口按父窗口位置 + (24,24) 级联偏移放置。
- 防循环：施放后 1.5 秒内忽略该窗口事件 + 位置 4px 容差 + 自动记忆额外 3 秒抑制。
- 主屏毒化保护：虚拟屏离线时窗口可能被临时放到主屏，此时自动记忆**不会**把主屏坐标写回“目标是虚拟屏”的规则。

## 已知限制

- **应用自身会记住窗口位置**：Windows 11 记事本等应用会把窗口位置保存到自己的状态里。
  即使删除 WinRecall 规则，应用下次启动仍可能出现在虚拟屏（WinRecall 不会施放，日志中没有 `apply`）。
  用“删除此窗口的规则并移回主屏”或“移回主屏（不记忆）”即可同时重置应用自身记忆；
  主界面的“删除选中规则”也会把当前仍被该规则移动过的窗口移回主屏。
  如果删除规则时应用窗口没打开，只能等它下次出现时再用 Ctrl+右键“移回主屏（不记忆）”，然后在主屏上关闭它。
- **Windows Terminal**：所有标签页共用一个顶层 HWND。移动到虚拟屏会整窗移动，标题还会随活动标签变化，
  导致规则反复命中/失配。建议使用经典 conhost（`conhost.exe`）或用 `start "" /wait` 启动独立窗口。
- **独占全屏游戏**可能忽略 `SetWindowPos`，建议使用无边框窗口 + Sunshine。
- **反作弊/受保护进程**会拒绝移动（日志中会有 `SetWindowPos` 错误码）。
- **DPI 不感知的旧程序**跨屏时由系统位图缩放，位置可能看起来“偏一点”。
- 低层鼠标钩子受系统 `LowLevelHooksTimeout` 限制；本工具回调内不做重活，但系统繁忙时仍可能被系统静默移除（重启运行即可）。
- 虚拟显示器驱动改名/改分辨率时依赖签名回退，日志会出现 WARN，属预期行为。

## 目录结构

```
WinRecall.csproj     工程文件
app.manifest         提权 + PerMonitorV2
Program.cs           Mutex 单实例、管理员检查、启动
MainForm.cs          主界面、托盘、装配
AppConfig.cs         模型 + ConfigStore（原子写、防抖）
NativeMethods.cs     全部 P/Invoke、常量、结构体
ScreenLocator.cs     屏幕解析/签名/回退/夹取
WindowMonitor.cs     WinEventHook、匹配、施放、自动记忆
MouseHook.cs         WH_MOUSE_LL、Ctrl+右键
TeachMenu.cs         教学菜单
ParentResolver.cs    Toolhelp 父进程解析
AutoStart.cs         开机自启（任务计划程序）
Log.cs               文件日志（每 500 条轮换）
```
