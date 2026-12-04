# UxShots: Off-Screen Screenshot Tool for the Management Console (Development Only)

**English** | [简体中文](README.md)

Renders each window of the HotHA management console as a PNG at the specified **state × display configuration × DPI**, for visual acceptance and regression comparison.
A pure development tool: it is not part of `HotHA.slnx`, not included in the installer, does not launch the product exe, and does not change any system state on the host machine.

- All windows are created off-screen and rendered directly through the in-process `RenderTargetBitmap` (screen capture is unreliable for WPF on this machine; this is the only trusted channel).
- States are injected through a fake pipe channel (`IControlService`), and the picture is produced via the main window's own refresh path; no real HotHA service is connected.
- The configuration directory and the operation records both point into the workspace's `.ai_temp\ux-cfg`; `%ProgramData%` and `%LocalAppData%` are never read or written.

## Build

```bat
:: 100% tier: the process is not DPI-aware; root DPI = 1.0
dotnet build tools\UxShots\UxShots.csproj -c Release -p:UxDpi=100
:: 150% tier: PerMonitorV2; the window uses the host monitor's current scaling (when the monitor is not at 150%, the root DPI is still 1.0)
dotnet build tools\UxShots\UxShots.csproj -c Dpi150  -p:UxDpi=150
```

The build must run on an x64 dotnet (typing `dotnet` directly in bash resolves to the x86 one, which has no SDK).

## Run

```bat
dotnet tools\UxShots\bin\Release\net10.0-windows\UxShots.dll <output-dir> [options]
```

| Option | Default | Description |
|---|---|---|
| `--sections main,icons,menus,msgbox,dialogs,wizard` | all | Sections to render, comma-separated |
| `--states all` or a comma-separated list of state names | `all` | `unconfigured` `service-down` `engine-stopped` `waiting-peer` `negotiating` `protecting` `attention` `maintenance` `standby` `not-taken-over` |
| `--displays all` or a name fragment | `all` | `1024x768-at-100`, `1366x768-at-100`, `1280x720-at-150` (window size after subtracting the taskbar) |
| `--pages all` or `overview,tasks,events,settings` | `all` | Render only the specified pages |
| `--scale 1.5` | `1` | Rasterize at the specified factor. Use it when the host display is not at the target scaling tier: layout still follows the logical size, equivalent to the picture at high DPI, differing only in pixel alignment |

Section notes:

- `main`: the main window in every state × every display configuration × four pages, file name `main-{state}-{display}-{page}.png`; also writes the horizontal scrollable amount of each scroll area into the log (it should be all 0).
- `icons`: the icon table and the state badge table (to verify the vector icons are drawn correctly).
- `menus`: the "More" dropdown, the "Switch ▾" arrow menu, the task-row right-click, the local-node card right-click, and the overview after expanding "Details" on both node cards; menu-item availability and tooltips are written into the log.
- `msgbox`: message boxes in each tier (info / success / warning confirm / error / error with retry / two kinds of dangerous confirmation / an 80-Chinese-character long sentence).
- `dialogs`: dialogs rendered one by one, plus one image for each of the nine settings-page groups (`dlg-settings-<group id>.png`, a 1366×728 main window). After any global style or dialog change, each one must be regression-tested: confirm nothing crashes on open and no control is clipped. The task editor renders four variants — add (file directory / MySQL), edit, view — plus one 911×480 low-workspace image (`dlg-task-editor-lowwork`, R3G-09: content area scrolls, buttons reachable); restore-config renders two variants — no file selected and a valid backup selected; the log viewer and the resource monitor each render two variants — service online (no suffix) and service not running (`-down`). The section ends with two link-band intermediate-state images (`main-linkband-pending` / `main-linkband-syncing`, R3G-03: pending-sync / syncing shown in yellow).
- `wizard`: the cluster configuration wizard (`WizardShots.cs`): 7 steps of the create branch, edit mode (existing configuration, with the top notice band), 4 steps of the join branch, and the "present pairing code" window; each step covers the default state plus states such as error / blocked / in-progress / results A·B·C, and one image of a save rejected without a field list (`wiz-create-07e-confirm-rejected`, R3G-02: the server-side reason surfaced in "Details"); key pages also have an 800×560 minimum-size image (file name carries `-min`) and a 911×480 low-workspace one (`*-lowwork`, R3G-09). Everything goes through the fake pipe channel and fixed local probe results (`WizardProbes`), connecting to no real service and reading no local network adapter. For the 150% tier run it again with `--scale 1.5`, preferably output into a subdirectory (such as `%OUT%\dpi150`). File names `wiz-create-*`, `wiz-edit-*`, `wiz-join-*`, `pair-dialog-*`.

Each output directory also carries `_log.txt` (the run log) and `manifest.txt` (file name, pixel size, window title, description). At the 150% tier or when `--scale` is specified, file names carry an `-x1.5` suffix.

## Examples

```bat
set OUT=%CD%\.ai_temp\ux-shots
:: All main-window states for the three display configurations (run in two batches; keep each run under 3 minutes)
dotnet tools\UxShots\bin\Release\net10.0-windows\UxShots.dll %OUT% --sections main --states unconfigured,service-down,engine-stopped,waiting-peer,negotiating
dotnet tools\UxShots\bin\Release\net10.0-windows\UxShots.dll %OUT% --sections main --states protecting,attention,maintenance,standby,not-taken-over
dotnet tools\UxShots\bin\Release\net10.0-windows\UxShots.dll %OUT% --sections icons,menus,msgbox,dialogs
:: 1280x720 logical size at 150%: build with the Dpi150 configuration when the monitor is at 150%; otherwise use --scale for an equivalent rasterization
dotnet tools\UxShots\bin\Release\net10.0-windows\UxShots.dll %OUT%\dpi150 --sections main --displays 1280x720-at-150 --scale 1.5
```

## Dependencies and Notes

- The tool uses `Ha.Gui` internal members (the injectable constructor of `MainWindow`, `SuppressAutoStart`, `PersistPlacement`, `RefreshNowAsync`, `MessageBoxExWindow`, `OperationLog.UseDirectory`, the wizard windows' `InitializeAsync` / `GoTo` / `EnterCurrentAsync` / `PrimaryAsync` and the internal members of each step page), opened up via `InternalsVisibleTo("UxShots")`; when renaming these members, rename here in sync.
- The pairing-code window, and the `-down` images of the log viewer and the resource monitor, go through the real service-not-running path (what is displayed is the real picture of "the service is not running"); the snapshot for "standby node, peer lost, not isolated" is taken with local-machine data so that all preconditions pass.
- The tool triggers no operation that would change cluster state: switchover, forced takeover, and the like only go as far as the confirmation box and then close.
- 15-minute watchdog: if a window hangs without closing, the process kills itself and writes a log; it never keeps hanging on.
