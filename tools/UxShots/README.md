# UxShots：管理控制台的离屏截图工具（开发用）

[English](README.en.md) | **简体中文**

把 HotHA 管理控制台的各个窗口按指定的**状态 × 显示配置 × DPI** 渲染成 PNG，供视觉验收与回归比对。
纯开发工具：不进 `HotHA.slnx`、不进安装包，不启动产品 exe，不改宿主机任何系统状态。

- 窗口全部建在屏幕外，用进程内 `RenderTargetBitmap` 直接出图（本机屏幕捕获对 WPF 不可靠，只信这一条通道）。
- 状态经假的管道通道注入（`IControlService`），走主窗口自身的刷新路径出画面；不连接真实 HotHA 服务。
- 配置目录与操作记录都指到工作区的 `.ai_temp\ux-cfg`，不读写 `%ProgramData%` 与 `%LocalAppData%`。

## 构建

```bat
:: 100% 档：进程不感知 DPI，根 DPI = 1.0
dotnet build tools\UxShots\UxShots.csproj -c Release -p:UxDpi=100
:: 150% 档：PerMonitorV2，窗口取宿主显示器当前缩放（显示器不在 150% 时根 DPI 仍是 1.0）
dotnet build tools\UxShots\UxShots.csproj -c Dpi150  -p:UxDpi=150
```

必须在 x64 的 dotnet 上构建（bash 里直接敲 `dotnet` 会解析到没有 SDK 的 x86 版）。

## 运行

```bat
dotnet tools\UxShots\bin\Release\net10.0-windows\UxShots.dll <输出目录> [选项]
```

| 选项 | 默认 | 说明 |
|---|---|---|
| `--sections main,icons,menus,msgbox,dialogs,wizard` | 全部 | 要出图的分段，逗号分隔 |
| `--states all` 或逗号分隔的状态名 | `all` | `unconfigured` `service-down` `engine-stopped` `waiting-peer` `negotiating` `protecting` `attention` `maintenance` `standby` `not-taken-over` |
| `--displays all` 或名称片段 | `all` | `1024x768-at-100`、`1366x768-at-100`、`1280x720-at-150`（取扣掉任务栏后的窗口尺寸） |
| `--pages all` 或 `overview,tasks,events,settings` | `all` | 只出指定页面 |
| `--scale 1.5` | `1` | 按指定倍率光栅化。宿主显示器不在目标缩放档时用它：布局仍按逻辑尺寸，等价于高 DPI 下的画面，只差像素对齐 |

分段说明：

- `main`：主窗口每种状态 × 每种显示配置 × 四个页面，文件名 `main-{状态}-{显示配置}-{页面}.png`；同时把每个滚动区的横向可滚动量写进日志（应为全 0）。
- `icons`：图标表与状态徽标表（核对矢量图标画得对不对）。
- `menus`：「更多」下拉、「切换 ▾」箭头菜单、任务行右键、本机节点卡右键，以及两张节点卡「详情」展开后的概览；菜单项的可用性与工具提示写进日志。
- `msgbox`：消息框各档（信息 / 成功 / 警告确认 / 错误 / 错误加重试 / 两种危险确认 / 80 个汉字的长句）。
- `dialogs`：对话框逐个出图，外加设置页九个分组各一张（`dlg-settings-<分组 id>.png`，1366×728 的主窗口）。全局样式或对话框改动后必须逐个回归：确认没有打开即崩、没有控件被裁。任务编辑器出添加（文件目录 / MySQL）、编辑、查看四种，另有 911×480 低工作区一张（`dlg-task-editor-lowwork`，R3G-09：内容区滚动、按钮可达）；恢复配置出未选文件与已选有效备份两种；日志查看器与资源监控各出服务在线（无后缀）与服务未运行（`-down`）两种。段末附链路带中间态两张（`main-linkband-pending` / `main-linkband-syncing`，R3G-03：待同步 / 同步中为黄色）。
- `wizard`：配置集群向导（`WizardShots.cs`）：创建支 7 步、编辑模式（已有配置，带顶部提示带）、加入支 4 步，以及「出示配对码」窗口；每步含默认态与出错 / 阻断 / 执行中 / 结果 A·B·C 等状态，保存被拒且无字段清单的结果一张（`wiz-create-07e-confirm-rejected`，R3G-02：服务端原因透出到「详细信息」）；关键页面另有 800×560 最小尺寸的图（文件名带 `-min`）与 911×480 低工作区一张（`*-lowwork`，R3G-09）。全部经假的管道通道与固定的本机探测结果（`WizardProbes`），不连真实服务、不读本机网卡。150% 档用 `--scale 1.5` 再跑一遍，建议输出到子目录（如 `%OUT%\dpi150`）。文件名 `wiz-create-*`、`wiz-edit-*`、`wiz-join-*`、`pair-dialog-*`。

每个输出目录附带 `_log.txt`（运行日志）与 `manifest.txt`（文件名、像素尺寸、窗口标题、说明）。150% 档或指定 `--scale` 时文件名带 `-x1.5` 后缀。

## 例子

```bat
set OUT=%CD%\.ai_temp\ux-shots
:: 三种显示配置的全部主窗口状态（分两批跑，单次控制在 3 分钟内）
dotnet tools\UxShots\bin\Release\net10.0-windows\UxShots.dll %OUT% --sections main --states unconfigured,service-down,engine-stopped,waiting-peer,negotiating
dotnet tools\UxShots\bin\Release\net10.0-windows\UxShots.dll %OUT% --sections main --states protecting,attention,maintenance,standby,not-taken-over
dotnet tools\UxShots\bin\Release\net10.0-windows\UxShots.dll %OUT% --sections icons,menus,msgbox,dialogs
:: 1280×720 逻辑 @150%：显示器在 150% 时用 Dpi150 构建；不在时用 --scale 等价光栅化
dotnet tools\UxShots\bin\Release\net10.0-windows\UxShots.dll %OUT%\dpi150 --sections main --displays 1280x720-at-150 --scale 1.5
```

## 依赖与注意事项

- 工具用到 `Ha.Gui` 的 internal 成员（`MainWindow` 的可注入构造函数、`SuppressAutoStart`、`PersistPlacement`、`RefreshNowAsync`，`MessageBoxExWindow`，`OperationLog.UseDirectory`，向导窗口的 `InitializeAsync` / `GoTo` / `EnterCurrentAsync` / `PrimaryAsync` 与各步骤页的 internal 成员），经 `InternalsVisibleTo("UxShots")` 开放；改这些成员的名字时同步改这里。
- 配对码窗口，以及日志查看器与资源监控的 `-down` 图，走服务未运行的真实路径（显示的是「服务没有运行」的真实画面）；以本机数据为准给「备节点、对端失联、未被隔离」的快照，前置条件才会全部通过。
- 工具不触发任何会改动集群状态的操作：切换、强制接管等只走到确认框即关闭。
- 15 分钟看门狗：某个窗口挂起未关闭时进程自杀并写日志，不会一直占着。
