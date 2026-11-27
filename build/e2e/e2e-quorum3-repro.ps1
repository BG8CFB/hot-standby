# 场景③ 独立复现：B 接管后 A(preferPrimary=true) 复活 → 在任者优先，A 应归位为备
# 与 e2e-quorum-test.ps1 场景③同配置，但：保留日志目录、每步全量转储、时间戳加长观察
# 用法：powershell -ExecutionPolicy Bypass -File build\e2e\e2e-quorum3-repro.ps1 [-Force]（-Force：本机装有真实 HotHA 产品/配置时仍然运行，默认拒跑）
param([switch]$Force)
$ErrorActionPreference = 'Continue'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
. (Join-Path (Split-Path $PSScriptRoot -Parent) 'host-guard.ps1')   # 宿主机保护：本机装有真实 HotHA 产品/配置时默认拒跑（-Force 才继续）
Assert-HotHaE2EHost -Force:$Force
$binDir = Join-Path $root 'dist/agent'
$e2eDir = Join-Path $env:TEMP ("hotha-q3-" + [guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -ItemType Directory -Force -Path "$e2eDir\A\HotHA","$e2eDir\B\HotHA" | Out-Null
Write-Host "日志目录: $e2eDir"
$today = Get-Date -Format 'yyyyMMdd'
function Read-AgentLog($which) {
    $f = Join-Path $e2eDir "$which\HotHA\logs\hotha-$today.log"
    if (Test-Path $f) { Get-Content $f -Encoding UTF8 } else { @("(<无日志文件 $f>)") }
}
function New-Cfg($name, $prefer, $myPort, $peerPort, $myTransfer, $peerTransfer) {
    @{
        version = 1; name = 'q-cluster'; preferPrimary = $prefer
        self  = @{ name = $name; peerAddress = '127.0.0.1'; localAddress = '127.0.0.1' }
        peer  = @{ name = if ($name -eq 'Q-A') { 'Q-B' } else { 'Q-A' }; peerAddress = '127.0.0.1' }
        heartbeat = @{ intervalMs = 500; deadThreshold = 4; port = $myPort; peerPort = $peerPort
                       witnessAddress = $null; witnessConfirmCount = 3; failOnHeartbeatOnly = $true }
        vip = @{ ip = '203.0.113.99'; prefixLength = 24; adapterName = $null; gratuitousArpCount = 3; preventAutoFallback = $true }
        guardedServices = @(); syncJobs = @(); transferPort = $myTransfer; peerTransferPort = $peerTransfer
    } | ConvertTo-Json -Depth 6
}
function Start-Agent($which) {
    $env:HOTHA_CONFIG_DIR = Join-Path $e2eDir "$which\HotHA"
    Start-Process -FilePath (Join-Path $binDir 'Ha.Agent.exe') -WorkingDirectory (Join-Path $e2eDir $which) -PassThru -WindowStyle Hidden
}
$env:HOTHA_TOKEN = 'quorum-token'

Write-Host "`n=== 阶段1：A 启动（preferPrimary=true）==="
[System.IO.File]::WriteAllText("$e2eDir\A\HotHA\cluster.json", (New-Cfg 'Q-A' $true 25440 25441 25450 25451), (New-Object System.Text.UTF8Encoding($false)))
[System.IO.File]::WriteAllText("$e2eDir\B\HotHA\cluster.json", (New-Cfg 'Q-B' $false 25441 25440 25451 25450), (New-Object System.Text.UTF8Encoding($false)))
$procA = Start-Agent 'A'; Start-Sleep 3
Write-Host "=== 阶段2：B 启动（preferPrimary=false）==="
$procB = Start-Agent 'B'; Start-Sleep 6
Write-Host "`n--- A 日志（阶段2后）---"; Read-AgentLog 'A' | ForEach-Object { Write-Host "  A| $_" }
Write-Host "--- B 日志（阶段2后）---"; Read-AgentLog 'B' | ForEach-Object { Write-Host "  B| $_" }

Write-Host "`n=== 阶段3：杀 A，等 B 接管（failOnHeartbeatOnly）==="
Stop-Process -Id $procA.Id -Force -ErrorAction SilentlyContinue
$deadline = (Get-Date).AddSeconds(20); $bTook = $false
while ((Get-Date) -lt $deadline) {
    Start-Sleep 2
    $logB = Read-AgentLog 'B'
    if (@($logB | Where-Object { $_ -match '成为主节点' -or $_ -match '故障切换完成' }).Count -gt 0) { $bTook = $true; break }
}
Write-Host "B 接管: $bTook"
Write-Host "--- B 日志（接管检查后）---"; Read-AgentLog 'B' | Select-Object -Last 15 | ForEach-Object { Write-Host "  B| $_" }

Write-Host "`n=== 阶段4：A 复活（应让位为备）==="
$procA2 = Start-Agent 'A'
Start-Sleep 20
$logA2 = Read-AgentLog 'A'; $logB2 = Read-AgentLog 'B'
Write-Host "--- A 日志（复活后全量）---"; $logA2 | ForEach-Object { Write-Host "  A| $_" }
Write-Host "--- B 日志（A复活后新增）---"; $logB2 | Select-Object -Last 15 | ForEach-Object { Write-Host "  B| $_" }
# 断言语义=「最后一条角色行」：A1 死前合法当过主、B 协商期合法做过备，历史行不算抢主
$aRoleLines = @($logA2 | Where-Object { $_ -match '成为(主|备)节点' })
$bRoleLines = @($logB2 | Where-Object { $_ -match '成为(主|备)节点' })
$aStandby = $aRoleLines.Count -gt 0 -and $aRoleLines[-1] -match '成为备节点'
$aPrimaryAgain = $aRoleLines[-1] -match '成为主节点'
$bStillPrimary = $bRoleLines.Count -gt 0 -and $bRoleLines[-1] -match '成为主节点'
Write-Host "`n========== 结果: B接管=$bTook  A归位为备=$aStandby  A抢主=$aPrimaryAgain  B保持主=$bStillPrimary =========="
if (-not $aStandby -or $aPrimaryAgain -or -not $bStillPrimary) { Write-Host "场景③ 失败——日志目录保留: $e2eDir" -ForegroundColor Red; $code = 1 } else { Write-Host "场景③ 通过（日志目录保留: $e2eDir）" -ForegroundColor Green; $code = 0 }
foreach ($p in @($procA2, $procB) | Where-Object { $_ }) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
exit $code
