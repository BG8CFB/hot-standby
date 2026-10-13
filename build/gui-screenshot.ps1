# HotHA GUI 视觉核查截图工具：启动 HotHA.Gui.exe，等窗口就绪后截取主窗口到 PNG
# 用法：powershell -ExecutionPolicy Bypass -File build\gui-screenshot.ps1 [-OutPath xxx.png] [-WaitSec 12]
# 依赖：dist/gui/HotHA.Gui.exe 已构建；桌面会话可用（截图需真实桌面）
param(
    [string]$OutPath = (Join-Path $env:TEMP ("hotha-gui-" + (Get-Date -Format 'HHmmss') + ".png")),
    [int]$WaitSec = 12
)
$ErrorActionPreference = 'Continue'
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
public class Win32Cap {
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
}
"@
$exe = Join-Path $PSScriptRoot '..\dist\gui\HotHA.Gui.exe'
if (-not (Test-Path $exe)) { Write-Host "[FAIL] 未找到 $exe（先跑 build/publish-all.cmd）"; exit 1 }

# 指向一份「有同步任务+主节点角色」的演示配置，让界面有真实数据可渲染
$cfgDir = Join-Path $env:TEMP ("hotha-gui-cfg-" + [guid]::NewGuid().ToString('N').Substring(0,6))
New-Item -ItemType Directory -Force -Path "$cfgDir\logs" | Out-Null
$env:HOTHA_CONFIG_DIR = $cfgDir

Write-Host "启动 GUI（配置目录 $cfgDir）..."
$proc = Start-Process -FilePath $exe -PassThru
$hwnd = [IntPtr]::Zero
$deadline = (Get-Date).AddSeconds($WaitSec)
while ((Get-Date) -lt $deadline -and $hwnd -eq [IntPtr]::Zero) {
    Start-Sleep -Milliseconds 500
    $proc.Refresh()
    if ($proc.MainWindowTitle) { $hwnd = $proc.MainWindowHandle }
}
if ($hwnd -eq [IntPtr]::Zero) { Write-Host "[FAIL] $WaitSec 秒内未捕获到 GUI 主窗口"; Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue; exit 1 }
Start-Sleep 2  # 等渲染稳定
[Win32Cap]::SetForegroundWindow($hwnd) | Out-Null
Start-Sleep 1
$rect = New-Object Win32Cap+RECT
[Win32Cap]::GetWindowRect($hwnd, [ref]$rect) | Out-Null
$w = $rect.Right - $rect.Left; $h = $rect.Bottom - $rect.Top
if ($w -le 0 -or $h -le 0) { Write-Host "[FAIL] 窗口矩形异常 ${w}x${h}"; Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue; exit 1 }
$bmp = New-Object System.Drawing.Bitmap($w, $h)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($rect.Left, $rect.Top, 0, 0, $bmp.Size)
$bmp.Save($OutPath, [System.Drawing.Imaging.ImageFormat]::Png)
$g.Dispose(); $bmp.Dispose()
Write-Host "[OK] 截图 ${w}x${h} → $OutPath"
Write-Host "GUI 进程保留运行中（PID $($proc.Id)），人工核查后可 Stop-Process 关闭"
