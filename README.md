# WinRecall

让 Windows 记住每个窗口该在哪块屏幕上打开。按住 **Ctrl + 鼠标右键** 选择显示器，WinRecall 会记住窗口的位置和大小，下次打开时自动恢复。

[下载 Windows x64 单文件版](https://github.com/RorinL/WinRecall/releases/latest) · [快速上手](#快速上手) · [常见问题](#常见问题) · [反馈问题](https://github.com/RorinL/WinRecall/issues)

![WinRecall 主界面，示例规则包括记事本、启动器和游戏，第二块显示器处于离线状态](docs/main.png)

## 适用场景

- **多屏办公**　把指定文档放在副屏，同一应用的其他窗口仍可使用不同规则。
- **Sunshine / Moonlight 串流**　将游戏、启动器和确认框移到虚拟屏。显示器离线时，暂停学习该规则的位置，避免把临时位置写回配置。
- **脚本启动多个窗口**　开启父子进程继承后，即使没有单独创建规则，部分子进程的窗口也能跟随启动器移到目标屏。

WinRecall 可以独立使用。虚拟显示器需要事先在 Windows 中配置好。

## 快速上手

1. 从 [Releases](https://github.com/RorinL/WinRecall/releases/latest) 下载文件名以 `-win-x64.exe` 结尾的程序，放到固定目录。无需安装 .NET。
2. 运行 EXE 并确认管理员权限请求。首次运行默认开启监控，并优先选择第一块非主屏作为目标屏。
3. 把鼠标移到要管理的窗口上，按住 **Ctrl** 并单击右键。展开想用的屏幕，选择一种记忆方式。
4. 等窗口移动完毕，稍候几秒再调整大小和位置。默认开启自动记忆。重新打开该窗口，检查恢复位置。
5. 关闭主界面会隐藏到托盘。双击托盘图标可恢复主界面，右键选择 **退出** 可结束程序。

![Ctrl 加右键菜单示例，展开屏幕后可按进程和标题或仅按进程记住窗口](docs/menu.png)

两张截图均使用示例数据。菜单只列出当时在线的显示器。

| 菜单操作 | 适合什么时候用 |
| --- | --- |
| 移动 + 记住（进程+标题） | 同一程序的不同窗口要放在不同屏幕上。默认精确匹配标题，空标题时不可选。 |
| 移动 + 记住（仅该进程） | 游戏标题经常变化，或希望同名进程的所有合格窗口都使用这条规则。 |
| 临时移到目标屏 | 移到主界面选中的目标屏，本次操作不创建规则。 |
| 移回主屏（不记忆） | 临时找回窗口，保留已有规则。 |
| 删除此窗口的规则并移回主屏 | 同时删除该进程的空标题规则和标题与当前窗口完全相同的规则。只想删除一条时，请在主界面选中它并点击 **删除选中规则**。 |

主界面的 **目标屏** 用于临时移动、父子进程继承和屏幕离线时的回退。更改目标屏不会批量修改已有规则。创建或更新规则时，程序会重新检查该进程已经打开的窗口。

## 权限与隐私

- 程序清单要求管理员权限，以便操作同样以管理员身份运行的窗口。部分受保护窗口仍可能拒绝移动。
- 监控期间使用 WinEventHook 接收窗口事件，通过全局低级鼠标钩子识别 Ctrl + 右键和菜单外点击。程序会检查 Ctrl 键状态，不记录键入内容。
- 程序在本地读取进程名、窗口标题、窗口位置和显示器信息。WinRecall 不截屏，也不向服务器上传数据。
- **提交 Issue 前请检查附件。** 配置、备份和日志可能包含文档名、窗口标题、进程名、显示器信息及本机路径。请先删去私人内容。

## 开机自启与卸载

勾选 **开机自启** 后，WinRecall 在任务计划程序中创建名为 `WinRecall` 的当前用户登录任务。任务以最高可用权限运行，带 `--tray` 参数启动，默认隐藏主界面。任务没有运行时长限制，切换到电池供电也不会停止任务。

- **更新或移动程序**　若路径或文件名会变化，先取消自启，再从托盘退出。运行新文件后重新勾选自启。
- **卸载**　取消自启，从托盘退出并删除 EXE。按需保留或删除下表中的本地文件。
- **检查任务**　运行 `schtasks /Query /TN WinRecall`。若程序已被删除，可确认任务路径后以管理员身份运行 `schtasks /Delete /TN WinRecall` 移除残留任务。

## 配置文件

| 文件 | 用途 |
| --- | --- |
| `%APPDATA%\WinRecall\config.json` | 默认配置。双击主界面的规则列表可打开配置文件。 |
| EXE 同目录的 `config.json` | 存在时优先使用。要新建便携配置，可写入 `{}`。 |
| 配置同目录的 `config.json.bak` | 替换已有配置时保留的上一版。 |
| `%APPDATA%\WinRecall\winrecall.log` | 运行日志，每 500 条轮换，上一份为 `winrecall.log.1`。便携模式下日志位置不变。 |

建议从托盘退出后再手动编辑配置。读取失败或保存时检测到外部修改，程序会暂停写入。此时新改动只保存在内存中。请先备份现有文件，修复配置或从 `.bak` 恢复后重启。

<details>
<summary>展开查看配置示例和匹配规则</summary>

以下示例假设第二块显示器位于主屏右侧。请按本机实际情况替换显示器名称、分辨率和起点坐标。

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
      "enabled": true
    }
  ]
}
```

- `autoStartMonitoring` 控制启动程序后是否开始监控。登录自启单独保存在任务计划程序中。
- `processName` 不带 `.exe`。进程名和标题匹配忽略大小写。
- `titleMatch` 支持精确匹配 `Exact`、包含匹配 `Contains` 和通配符 `Wildcard`（`*`、`?`）。标题为空时只匹配进程名。
- `offsetX` 和 `offsetY` 是相对屏幕原点的像素偏移。恢复位置时使用这两个值。`x` 和 `y` 记录绝对坐标。
- `restoreSize` 设为 `false` 可保留当前大小。`autoLearnOnMove` 控制自动记忆。
- `inheritFromParent` 控制父子进程继承。若不希望启动器带动其他窗口，可设为 `false`。
- `suppressCtrlRightClick` 默认拦截 Ctrl + 右键。设为 `false` 后，目标应用的右键菜单可能同时出现。

</details>

## 常见问题

**为什么有时窗口没有移过去？**

先检查主界面是否显示“运行中”，再检查屏幕是否在线。游戏标题包含动态内容时，可改用仅按进程匹配。独占全屏游戏可能忽略移动请求，可尝试无边框窗口模式。受保护程序、旧版应用和混合 DPI 环境也可能影响移动效果。

**为什么调整后没有记住？**

应用规则后，程序会在约 1.5 秒内忽略该窗口的部分事件，并在约 3 秒内暂停自动记忆。之后的位置变化需要静止至少约 0.7 秒，才会在下一次检查时保存。原目标屏离线时会跳过学习，非主屏规则也不会自动改记到主屏。

**删除规则后，窗口为什么还在副屏？**

部分应用会自己保存上次关闭时的位置。选择“移回主屏（不记忆）”，然后在主屏关闭该应用。Windows Terminal 的多个标签页共用一个顶层窗口，移动时会一起移动。

**Ctrl + 右键失效，或者托盘图标不见了怎么办？**

先在任务管理器中检查进程。若程序仍在运行且可以打开主界面，可尝试停止再启动监控。若进程已经结束，请记录时间，检查运行日志末尾和 Windows 事件查看器的“应用程序”日志。

## 工作原理

- 启动监控时扫描已有窗口，之后监听窗口创建、显示、销毁、标题和位置变化。
- 进程名匹配后，精确标题优先于包含或通配符，最后考虑仅进程规则。同分时优先最近使用的规则，再比较创建时间。
- 依次尝试规则的设备名、分辨率与位置签名、全局目标屏、主屏和第一块可用屏幕。设备名和布局同时变化时，可能需要重新指定屏幕。
- 没有直接匹配规则时，若父进程名称有启用的规则，或查到的父窗口完全位于目标屏内，可将子窗口移到目标屏。对话框居中，普通窗口相对父窗口偏移放置。继承不会创建永久规则。

## 从源码构建

在 Windows x64 上安装 .NET 8 SDK，在仓库根目录运行 PowerShell。

```powershell
dotnet build WinRecall.csproj -c Release
dotnet run --project tests/Regression.csproj -c Release
.\tests\verify-window-routing.ps1
dotnet publish WinRecall.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None
```

单文件程序位于 `bin\Release\net8.0-windows\win-x64\publish\WinRecall.exe`。行为测试在测试输出目录中使用独立配置，另一个脚本检查窗口路由的关键代码路径。

<details>
<summary>源码导航</summary>

| 文件 | 职责 |
| --- | --- |
| `Program.cs`、`MainForm.cs`、`app.manifest` | 单实例、窗口、托盘、权限和 PerMonitorV2 DPI 感知 |
| `WindowMonitor.cs`、`ScreenLocator.cs`、`ParentResolver.cs` | 窗口事件、规则匹配、显示器定位和父进程查询 |
| `MouseHook.cs`、`TeachMenu.cs`、`NativeMethods.cs` | 鼠标快捷操作、菜单和 Win32 接口 |
| `AppConfig.cs`、`AutoStart.cs`、`Log.cs`、`LogRotation.cs` | 配置、自启和日志 |

</details>

## 许可证

WinRecall 源码采用 [MIT 许可证](LICENSE)。
