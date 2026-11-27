# Hyper-V 双轨全链总控：一次提权跑完（本机安装器 e2e -> 2025 轨供应/DB/矩阵 -> 2012R2 轨供应/DB/矩阵）。
# 每步独立日志落 E:\HyperV\logs\，任一步非零退出即停（防带病跑后续）；末尾写 summary 文件供轮询。
# 用法（提权）：powershell -ExecutionPolicy Bypass -File build\hyperv\hyperv-runall.ps1 [-Only 2025|2012R2|local] [-LocalInstaller [-Force]]
#   本机安装器 e2e（-Only local 或全量时的第一步）默认跳过：它会停止/卸载本机 HotHA 服务并改写 %ProgramData%\HotHA，
#   须显式 -LocalInstaller 才跑；-Force 转发给该步骤（宿主机有真实产品/配置时仍运行，见 e2e-installer-test.ps1）。
param([string]$LogDir='E:\HyperV\logs', [string]$Only='', [switch]$CleanProvision, [switch]$ResetDb, [switch]$LocalInstaller, [switch]$Force)
$ErrorActionPreference = 'Continue'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$summary = "$LogDir\runall-$stamp.summary.txt"
$okAll = $true
$skipped = @()

function RunStep([string]$name, [string[]]$argv) {
    $log = "$LogDir\runall-$stamp.$name.log"
    Write-Host "`n########## $name 开始于 $(Get-Date -Format HH:mm:ss) ##########" -f Magenta
    "STEP $name START $(Get-Date -Format s)" | Add-Content $summary
    # Tee 透传必须 Out-Null：否则子进程 stdout 混进函数返回值，-not <非空数组> 恒 false，
    # 失败被吞、链条带病续跑（实测教训：provision 失败后 deploydb 假 PASS 继续跑）
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File @argv 2>&1 | Tee-Object -FilePath $log | Out-Null
    if ($LASTEXITCODE -ne 0) {
        "STEP $name FAILED exit=$LASTEXITCODE $(Get-Date -Format s)" | Add-Content $summary
        Write-Host "########## $name 失败（exit=$LASTEXITCODE），停止后续步骤 ##########" -f Red
        return $false
    }
    "STEP $name PASS $(Get-Date -Format s)" | Add-Content $summary
    Write-Host "########## $name 通过于 $(Get-Date -Format HH:mm:ss) ##########" -f Green
    return $true
}

"RUNALL START $stamp (Only=$Only)" | Set-Content $summary

if ($Only -eq '' -or $Only -eq 'local') {
    if ($LocalInstaller) {
        $instArgs = @("$root\build\e2e\e2e-installer-test.ps1")
        if ($Force) { $instArgs += '-Force' }
        if (-not (RunStep 'local-installer' $instArgs)) { $okAll = $false }
    } else {
        # 默认跳过：本机安装器 e2e 会停/卸本机 HotHA 服务并改写 %ProgramData%\HotHA（需 -LocalInstaller 显式开启）
        "STEP local-installer SKIPPED (need -LocalInstaller) $(Get-Date -Format s)" | Add-Content $summary
        Write-Host "`n########## local-installer 已跳过（本机安装器 e2e 默认不跑，需 -LocalInstaller） ##########" -f Yellow
        $skipped += 'local-installer'
    }
}
if ($okAll -and ($Only -eq '' -or $Only -eq '2025')) {
    $provArgs = @("$root\build\hyperv\hyperv-provision.ps1", '-Track', '2025')
    if ($CleanProvision) { $provArgs += '-Clean' }
    if (-not (RunStep '2025-provision' $provArgs)) { $okAll = $false }
}
if ($okAll -and ($Only -eq '' -or $Only -eq '2025')) {
    $dbArgs = @("$root\build\hyperv\hyperv-deploy-db.ps1", '-Track', '2025')
    if ($ResetDb) { $dbArgs += '-ResetDb' }
    if (-not (RunStep '2025-deploydb' $dbArgs)) { $okAll = $false }
}
if ($okAll -and ($Only -eq '' -or $Only -eq '2025')) {
    if (-not (RunStep '2025-matrix' @("$root\build\hyperv\e2e-hyperv-matrix.ps1", '-Track', '2025', '-SkipProvisionCheck'))) { $okAll = $false }
}
if ($okAll -and ($Only -eq '' -or $Only -eq '2012R2')) {
    $provArgs = @("$root\build\hyperv\hyperv-provision.ps1", '-Track', '2012R2')
    if ($CleanProvision) { $provArgs += '-Clean' }
    if (-not (RunStep '2012R2-provision' $provArgs)) { $okAll = $false }
}
if ($okAll -and ($Only -eq '' -or $Only -eq '2012R2')) {
    $dbArgs = @("$root\build\hyperv\hyperv-deploy-db.ps1", '-Track', '2012R2')
    if ($ResetDb) { $dbArgs += '-ResetDb' }
    if (-not (RunStep '2012R2-deploydb' $dbArgs)) { $okAll = $false }
}
if ($okAll -and ($Only -eq '' -or $Only -eq '2012R2')) {
    if (-not (RunStep '2012R2-matrix' @("$root\build\hyperv\e2e-hyperv-matrix.ps1", '-Track', '2012R2', '-SkipProvisionCheck'))) { $okAll = $false }
}

$skipNote = if ($skipped.Count) { " (skipped: $($skipped -join ','))" } else { '' }
if ($okAll) { "RUNALL ALL PASS$skipNote $(Get-Date -Format s)" | Add-Content $summary }
else { "RUNALL STOPPED WITH FAILURE$skipNote $(Get-Date -Format s)" | Add-Content $summary }
$color = 'Red'; if ($okAll) { $color = 'Green' }
Write-Host "`n========== 总控结束（$summary）跳过步骤: $(if ($skipped.Count) { $skipped -join ',' } else { '无' }) ==========" -f $color
if ($okAll) { exit 0 } else { exit 1 }
