# HotHA 端到端验收测试（单机双进程模拟双机）
# 场景：A(主) + B(备) 双进程 → 杀 A → B 接管
# 用法：powershell -ExecutionPolicy Bypass -File build\e2e\e2e-test.ps1 [-Force]（-Force：本机装有真实 HotHA 产品/配置时仍然运行，默认拒跑）
# 兼容 Windows PowerShell 5.1（Start-Process 无 -Environment，靠环境变量快照继承）

param([switch]$Force)
$ErrorActionPreference = 'Continue'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
. (Join-Path (Split-Path $PSScriptRoot -Parent) 'host-guard.ps1')   # 宿主机保护：本机装有真实 HotHA 产品/配置时默认拒跑（-Force 才继续）
Assert-HotHaE2EHost -Force:$Force
$binDir = Join-Path $root 'dist/agent'
$e2eDir = Join-Path $env:TEMP ("hotha-e2e-" + [guid]::NewGuid().ToString('N').Substring(0,8))
$dirA = Join-Path $e2eDir 'A'
$dirB = Join-Path $e2eDir 'B'
New-Item -ItemType Directory -Force -Path "$dirA\HotHA","$dirB\HotHA" | Out-Null

function Write-Step($msg) { Write-Host "`n=== $msg ===" -ForegroundColor Cyan }

# 配置：同机不同端口模拟双机；failOnHeartbeatOnly 避免依赖网关 ICMP；VIP 用 TEST-NET-3 保留段（绑定失败不碍角色验证）
$cfgA = @{
    version = 1; name = 'e2e-cluster'; preferPrimary = $true
    self  = @{ name = 'E2E-A'; peerAddress = '127.0.0.1'; localAddress = '127.0.0.1' }
    peer  = @{ name = 'E2E-B'; peerAddress = '127.0.0.1' }
    heartbeat = @{ intervalMs = 500; deadThreshold = 4; port = 25400; peerPort = 25401; witnessAddress = $null; witnessConfirmCount = 3; failOnHeartbeatOnly = $true }
    vip = @{ ip = '203.0.113.99'; prefixLength = 24; adapterName = $null; gratuitousArpCount = 3; preventAutoFallback = $true }
    guardedServices = @(); syncJobs = @(); transferPort = 25410; peerTransferPort = 25411
} | ConvertTo-Json -Depth 6

$cfgB = @{
    version = 1; name = 'e2e-cluster'; preferPrimary = $false
    self  = @{ name = 'E2E-B'; peerAddress = '127.0.0.1'; localAddress = '127.0.0.1' }
    peer  = @{ name = 'E2E-A'; peerAddress = '127.0.0.1' }
    heartbeat = @{ intervalMs = 500; deadThreshold = 4; port = 25401; peerPort = 25400; witnessAddress = $null; witnessConfirmCount = 3; failOnHeartbeatOnly = $true }
    vip = @{ ip = '203.0.113.99'; prefixLength = 24; adapterName = $null; gratuitousArpCount = 3; preventAutoFallback = $true }
    guardedServices = @(); syncJobs = @(); transferPort = 25411; peerTransferPort = 25410
} | ConvertTo-Json -Depth 6

[System.IO.File]::WriteAllText("$dirA\HotHA\cluster.json", $cfgA, (New-Object System.Text.UTF8Encoding($false)))
[System.IO.File]::WriteAllText("$dirB\HotHA\cluster.json", $cfgB, (New-Object System.Text.UTF8Encoding($false)))

$today = Get-Date -Format 'yyyyMMdd'
function Read-AgentLog($which) {
    $f = Join-Path $e2eDir "$which\HotHA\logs\hotha-$today.log"
    if (Test-Path $f) { Get-Content $f -Encoding UTF8 } else { @() }
}

$env:HOTHA_TOKEN = 'e2e-token'

Write-Step '启动 A（主）'
$env:HOTHA_CONFIG_DIR = "$dirA\HotHA"
$procA = Start-Process -FilePath (Join-Path $binDir 'Ha.Agent.exe') -WorkingDirectory $dirA -PassThru -WindowStyle Hidden
Start-Sleep 3

Write-Step '启动 B（备）'
$env:HOTHA_CONFIG_DIR = "$dirB\HotHA"
$procB = Start-Process -FilePath (Join-Path $binDir 'Ha.Agent.exe') -WorkingDirectory $dirB -PassThru -WindowStyle Hidden

Write-Step '等待协商（最多 25s）'
$deadline = (Get-Date).AddSeconds(25)
$ok = $false
$logA = @(); $logB = @()
while ((Get-Date) -lt $deadline) {
    Start-Sleep 1
    if ($procA.HasExited -or $procB.HasExited) { break }
    $logA = Read-AgentLog 'A'
    $logB = Read-AgentLog 'B'
    $aPrimary = @($logA | Where-Object { $_ -match '成为主节点' }).Count -gt 0
    $bStandby = @($logB | Where-Object { $_ -match '成为备节点' }).Count -gt 0
    if ($aPrimary -and $bStandby) { $ok = $true; break }
}

if (-not $ok) {
    Write-Host '协商失败。A 日志尾部：' -ForegroundColor Red
    $logA | Select-Object -Last 12 | ForEach-Object { Write-Host "  $_" }
    Write-Host 'B 日志尾部：' -ForegroundColor Red
    $logB | Select-Object -Last 12 | ForEach-Object { Write-Host "  $_" }
} else {
    Write-Host '[PASS] A=主 B=备 协商成功' -ForegroundColor Green
}

if ($ok) {
    Write-Step '杀 A（模拟主机宕机）'
    Stop-Process -Id $procA.Id -Force -ErrorAction SilentlyContinue
    Write-Host 'A 已终止'

    Write-Step '等待 B 接管（500ms*4=2s 判死 + 余量，上限 20s）'
    $deadline = (Get-Date).AddSeconds(20)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep 1
        $logB = Read-AgentLog 'B'
        if (@($logB | Where-Object { $_ -match '故障切换完成' }).Count -gt 0) { $ok = $true; break }
        $ok = $false
    }

    if ($ok) {
        $line = ($logB | Where-Object { $_ -match '故障切换完成' }) | Select-Object -Last 1
        Write-Host "[PASS] B 接管成功：$line" -ForegroundColor Green
        $failLine = ($logB | Where-Object { $_ -match '故障切换开始' }) | Select-Object -Last 1
        if ($failLine) { Write-Host "  触发：$failLine" -ForegroundColor Gray }
    } else {
        Write-Host '[FAIL] B 未接管。B 日志尾部：' -ForegroundColor Red
        $logB | Select-Object -Last 20 | ForEach-Object { Write-Host "  $_" }
    }
}

Write-Host ''
if ($ok) {
    Write-Host '========== E2E 验收通过 ==========' -ForegroundColor Green
    $exit = 0
} else {
    Write-Host '========== E2E 验收失败 ==========' -ForegroundColor Red
    $exit = 1
}

if ($procB -and -not $procB.HasExited) { Stop-Process -Id $procB.Id -Force -ErrorAction SilentlyContinue }
if ($procA -and -not $procA.HasExited) { Stop-Process -Id $procA.Id -Force -ErrorAction SilentlyContinue }
Remove-Item -Recurse -Force $e2eDir -ErrorAction SilentlyContinue
exit $exit
