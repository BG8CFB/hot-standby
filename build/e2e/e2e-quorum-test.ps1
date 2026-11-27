# HotHA 仲裁与脑裂防护专项验收（单机双进程模拟双机）
# 场景① 见证不可达 + 心跳丢失 → 备机必须拒绝接管（无仲裁防脑裂）
# 场景② 无见证弱仲裁 + 仅 Agent 挂死（对端 IP 仍 ping 通）→ 不接管（防脑裂）
# 场景③ 旧主复活（preferPrimary=true）→ 在任者优先，不抢新主的位
# 用法：powershell -ExecutionPolicy Bypass -File build\e2e\e2e-quorum-test.ps1 [-Force]（-Force：本机装有真实 HotHA 产品/配置时仍然运行，默认拒跑）
param([switch]$Force)
$ErrorActionPreference = 'Continue'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
. (Join-Path (Split-Path $PSScriptRoot -Parent) 'host-guard.ps1')   # 宿主机保护：本机装有真实 HotHA 产品/配置时默认拒跑（-Force 才继续）
Assert-HotHaE2EHost -Force:$Force
$binDir = Join-Path $root 'dist/agent'
$e2eDir = Join-Path $env:TEMP ("hotha-quorum-" + [guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -ItemType Directory -Force -Path "$e2eDir\A\HotHA","$e2eDir\B\HotHA" | Out-Null

function Write-Step($msg) { Write-Host "`n=== $msg ===" -ForegroundColor Cyan }
$today = Get-Date -Format 'yyyyMMdd'
function Read-AgentLog($which) {
    $f = Join-Path $e2eDir "$which\HotHA\logs\hotha-$today.log"
    if (Test-Path $f) { Get-Content $f -Encoding UTF8 } else { @() }
}
function New-Cfg($name, $prefer, $myPort, $peerPort, $witness, $myTransfer, $peerTransfer, $failHbOnly) {
    @{
        version = 1; name = 'q-cluster'; preferPrimary = $prefer
        self  = @{ name = $name; peerAddress = '127.0.0.1'; localAddress = '127.0.0.1' }
        peer  = @{ name = if ($name -eq 'Q-A') { 'Q-B' } else { 'Q-A' }; peerAddress = '127.0.0.1' }
        heartbeat = @{ intervalMs = 500; deadThreshold = 4; port = $myPort; peerPort = $peerPort
                       witnessAddress = $witness; witnessConfirmCount = 3; failOnHeartbeatOnly = $failHbOnly }
        vip = @{ ip = '203.0.113.99'; prefixLength = 24; adapterName = $null; gratuitousArpCount = 3; preventAutoFallback = $true }
        guardedServices = @(); syncJobs = @(); transferPort = $myTransfer; peerTransferPort = $peerTransfer
    } | ConvertTo-Json -Depth 6
}
function Start-Agent($which) {
    $env:HOTHA_CONFIG_DIR = Join-Path $e2eDir "$which\HotHA"
    Start-Process -FilePath (Join-Path $binDir 'Ha.Agent.exe') -WorkingDirectory (Join-Path $e2eDir $which) -PassThru -WindowStyle Hidden
}
$env:HOTHA_TOKEN = 'quorum-token'
$pass = 0; $fail = 0
function Assert($cond, $label, $detail) {
    if ($cond) { Write-Host "[PASS] $label" -ForegroundColor Green; $script:pass++ }
    else { Write-Host "[FAIL] $label" -ForegroundColor Red; if ($detail) { $detail | Select-Object -Last 12 | ForEach-Object { Write-Host "  $_" } }; $script:fail++ }
}

# ---------- 场景① 见证不可达，拒绝接管 ----------
Write-Step '场景①：见证(203.0.113.1 不可路由)不可达 + 主机死亡 → 应拒绝接管'
[System.IO.File]::WriteAllText("$e2eDir\A\HotHA\cluster.json", (New-Cfg 'Q-A' $true 25440 25441 '203.0.113.1' 25450 25451 $false), (New-Object System.Text.UTF8Encoding($false)))
[System.IO.File]::WriteAllText("$e2eDir\B\HotHA\cluster.json", (New-Cfg 'Q-B' $false 25441 25440 '203.0.113.1' 25451 25450 $false), (New-Object System.Text.UTF8Encoding($false)))
$procA = Start-Agent 'A'; Start-Sleep 3
$procB = Start-Agent 'B'; Start-Sleep 5
# 协商窗口最长 10s，轮询等待 A 当选，避免启动时序抖动误报
$deadlineA = (Get-Date).AddSeconds(18); $aPrimary = $false; $logA = @()
while ((Get-Date) -lt $deadlineA) {
    Start-Sleep 2
    $logA = Read-AgentLog 'A'
    if (@($logA | Where-Object { $_ -match '成为主节点' }).Count -gt 0) { $aPrimary = $true; break }
}
Assert $aPrimary 'A 成为主节点' $logA
Stop-Process -Id $procA.Id -Force -ErrorAction SilentlyContinue
Write-Host 'A 已杀死（心跳丢失中，B 将做见证检查 → 不可达）'
$deadline = (Get-Date).AddSeconds(25); $refused = $false; $tookOver = $false
while ((Get-Date) -lt $deadline) {
    Start-Sleep 2
    $logB = Read-AgentLog 'B'
    if (@($logB | Where-Object { $_ -match '无仲裁' -or $_ -match '拒绝接管' }).Count -gt 0) { $refused = $true }
    if (@($logB | Where-Object { $_ -match '故障切换完成' }).Count -gt 0) { $tookOver = $true; break }
}
Assert ($refused -and -not $tookOver) 'B 拒绝接管（无仲裁防脑裂）' $logB
Stop-Process -Id $procB.Id -Force -ErrorAction SilentlyContinue
Start-Sleep 1

# ---------- 场景② 仅 Agent 挂死（无见证弱仲裁，IP 仍 ping 通）→ 不接管 ----------
Write-Step '场景②：无见证 + 仅 Agent 挂死（127.0.0.1 仍可达）→ 不接管'
foreach ($w in 'A','B') { Remove-Item "$e2eDir\$w\HotHA\logs" -Recurse -Force -ErrorAction SilentlyContinue }
[System.IO.File]::WriteAllText("$e2eDir\A\HotHA\cluster.json", (New-Cfg 'Q-A' $true 25440 25441 $null 25450 25451 $false), (New-Object System.Text.UTF8Encoding($false)))
[System.IO.File]::WriteAllText("$e2eDir\B\HotHA\cluster.json", (New-Cfg 'Q-B' $false 25441 25440 $null 25451 25450 $false), (New-Object System.Text.UTF8Encoding($false)))
$procA = Start-Agent 'A'; Start-Sleep 3
$procB = Start-Agent 'B'; Start-Sleep 5
Stop-Process -Id $procA.Id -Force -ErrorAction SilentlyContinue
Write-Host 'A 已杀死（心跳丢失但对端 IP 127.0.0.1 仍 ping 通 = 仅 Agent 挂死）'
$deadline = (Get-Date).AddSeconds(20); $waitLog = $false; $tookOver = $false
while ((Get-Date) -lt $deadline) {
    Start-Sleep 2
    $logB = Read-AgentLog 'B'
    if (@($logB | Where-Object { $_ -match 'ping 通' -and $_ -match '不接管' -or $_ -match 'Agent' }).Count -gt 0) { $waitLog = $true }
    if (@($logB | Where-Object { $_ -match '故障切换完成' }).Count -gt 0) { $tookOver = $true; break }
}
Assert ($waitLog -and -not $tookOver) 'B 保持待命（仅 Agent 挂死不接管）' $logB
Stop-Process -Id $procB.Id -Force -ErrorAction SilentlyContinue
Start-Sleep 1

# ---------- 场景③ 旧主复活不抢新主的位 ----------
# failOnHeartbeatOnly=true（心跳超时即切换模式）：单机双进程拓扑里 127.0.0.1 永远 ping 通，
# 无见证弱仲裁永不接管；此模式正是「仅心跳判定」的定义场景，用它在同拓扑下测在任者优先。
Write-Step '场景③：B 已接管后 A(preferPrimary=true) 复活 → 在任者优先，A 做备'
foreach ($w in 'A','B') { Remove-Item "$e2eDir\$w\HotHA\logs" -Recurse -Force -ErrorAction SilentlyContinue; Remove-Item "$e2eDir\$w\HotHA\node-state.json" -Force -ErrorAction SilentlyContinue }
[System.IO.File]::WriteAllText("$e2eDir\A\HotHA\cluster.json", (New-Cfg 'Q-A' $true 25440 25441 $null 25450 25451 $true), (New-Object System.Text.UTF8Encoding($false)))
[System.IO.File]::WriteAllText("$e2eDir\B\HotHA\cluster.json", (New-Cfg 'Q-B' $false 25441 25440 $null 25451 25450 $true), (New-Object System.Text.UTF8Encoding($false)))
$procA = Start-Agent 'A'; Start-Sleep 3
$procB = Start-Agent 'B'; Start-Sleep 5
Stop-Process -Id $procA.Id -Force -ErrorAction SilentlyContinue
# 弱仲裁接管路径的完成标志是「成为主节点」（无任务时无「故障切换完成」文案），两者任一命中
$deadline = (Get-Date).AddSeconds(15)
while ((Get-Date) -lt $deadline) {
    Start-Sleep 2
    $logB = Read-AgentLog 'B'
    if (@($logB | Where-Object { $_ -match '成为主节点' -or $_ -match '故障切换完成' }).Count -gt 0) { break }
}
Assert (@($logB | Where-Object { $_ -match '成为主节点' -or $_ -match '故障切换完成' }).Count -gt 0) 'B 已接管成为新主' $logB
$procA2 = Start-Agent 'A'   # preferPrimary=true 复活
Start-Sleep 15
$logA2 = Read-AgentLog 'A'; $logB2 = Read-AgentLog 'B'
# 断言语义=「当前角色」而非历史不变式：B 在初始协商期合法经历过做备（当时 A 是主），
# A1 死前也合法当过主——只看双方最后一条角色行（谁最后定格在什么角色）
$aRoleLines = @($logA2 | Where-Object { $_ -match '成为(主|备)节点' })
$bRoleLines = @($logB2 | Where-Object { $_ -match '成为(主|备)节点' })
$aStandby = $aRoleLines.Count -gt 0 -and $aRoleLines[-1] -match '成为备节点'
$bStillPrimary = $bRoleLines.Count -gt 0 -and $bRoleLines[-1] -match '成为主节点'
Assert ($aStandby -and $bStillPrimary) '复活旧主 A 归位为备，B 保持主（在任者优先）' $logA2
Stop-Process -Id $procA2.Id -Force -ErrorAction SilentlyContinue
Stop-Process -Id $procB.Id -Force -ErrorAction SilentlyContinue

Write-Host ''
Write-Host "========== 仲裁专项：通过 $pass 失败 $fail ==========" -ForegroundColor $(if ($fail -eq 0) { 'Green' } else { 'Red' })
Remove-Item -Recurse -Force $e2eDir -ErrorAction SilentlyContinue
exit $(if ($fail -eq 0) { 0 } else { 1 })
