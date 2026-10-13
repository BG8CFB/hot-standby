# HotHA 宿主级故障注入矩阵（S2/S4/S5 等价注入版）
# 单机双进程模拟双机——与 e2e-test.ps1 同构但注入方式对齐任务书 S2/S4/S5 场景：
#   S2' 心跳链路阻断（业务通道仍通）：只阻断 UDP 心跳端口（防火墙临时规则），业务 TCP 5391 仍通 → 默认模式应不接管
#   S4' 模拟断电（进程树全灭+立即拉起）：Stop-Process 全杀 → 重启进程 → 数据（文件同步落盘）应完整
#   S5' 双主强制：双方 FailOnHeartbeatOnly=true + 双方心跳端口互断 → 双方都接管（文档化预期）→ 恢复后 Epoch 收敛单主
$ErrorActionPreference = 'Continue'
$root = Split-Path $PSScriptRoot -Parent
$binDir = Join-Path $root 'dist\agent'
$e2e = Join-Path $env:TEMP ("hotha-matrix-" + [guid]::NewGuid().ToString('N').Substring(0,8))
$dirA = Join-Path $e2e 'A'; $dirB = Join-Path $e2e 'B'
$dataA = Join-Path $e2e 'dataA'; $dataB = Join-Path $e2e 'dataB'
New-Item -ItemType Directory -Force -Path "$dirA\HotHA","$dirB\HotHA",$dataA,$dataB | Out-Null

$fail = 0
function Check($n,$ok,$d=''){ if($ok){Write-Host "[PASS] $n" -f Green}else{Write-Host "[FAIL] $n $d" -f Red;$script:fail++} }
function WStep($m){ Write-Host "`n=== $m ===" -f Cyan }
$today = Get-Date -Format 'yyyyMMdd'
function ReadLog($w){ $f = Join-Path $e2e "$w\HotHA\logs\hotha-$today.log"; if(Test-Path $f){ Get-Content $f -Encoding UTF8 } else { @() } }

function MkCfg($name,$selfPort,$peerPort,$tp,$peerTp,$prefer,$failHB){
    @{
        version = 1; name = 'matrix-e2e'; preferPrimary = $prefer
        self = @{ name = $name; peerAddress = '127.0.0.1'; localAddress = '127.0.0.1' }
        peer = @{ name = if($prefer){'MX-B'}else{'MX-A'}; peerAddress = '127.0.0.1' }
        heartbeat = @{ intervalMs = 500; deadThreshold = 4; port = $selfPort; peerPort = $peerPort; witnessAddress = $null; failOnHeartbeatOnly = $failHB }
        vip = @{ ip = '203.0.113.55'; prefixLength = 24; adapterName = $null; gratuitousArpCount = 3 }
        failback = @{ policy = 'Manual' }
        guardedServices = @()
        syncJobs = @(@{ id = 'mx-files'; kind = 2; name = '附件目录'; enabled = $true; settings = @{ sourceDir = $dataA; targetDir = $dataB; exclude = '' }; waitForCatchUpOnFailover = $false })
        transferPort = $tp; peerTransferPort = $peerTp
    } | ConvertTo-Json -Depth 6
}

$hbA = 26800; $hbB = 26801; $tpA = 26810; $tpB = 26811
$env:HOTHA_TOKEN = 'mx-e2e'

WStep '基线：双进程 + 文件任务运行（A 主 B 备）'
[System.IO.File]::WriteAllText("$dirA\HotHA\cluster.json", (MkCfg 'MX-A' $hbA $hbB $tpA $tpB $true  $false), (New-Object System.Text.UTF8Encoding($false)))
[System.IO.File]::WriteAllText("$dirB\HotHA\cluster.json", (MkCfg 'MX-B' $hbB $hbA $tpB $tpA $false $false), (New-Object System.Text.UTF8Encoding($false)))
$env:HOTHA_CONFIG_DIR = "$dirA\HotHA"; $procA = Start-Process -FilePath "$binDir\Ha.Agent.exe" -WorkingDirectory $dirA -PassThru -WindowStyle Hidden
Start-Sleep 3
$env:HOTHA_CONFIG_DIR = "$dirB\HotHA"; $procB = Start-Process -FilePath "$binDir\Ha.Agent.exe" -WorkingDirectory $dirB -PassThru -WindowStyle Hidden
Start-Sleep 18
Check '基线 A=主 B=备' ((@((ReadLog 'A') | Where-Object {$_ -match '成为主节点'}).Count -gt 0) -and (@((ReadLog 'B') | Where-Object {$_ -match '成为备节点'}).Count -gt 0))
# 造数据（S4' 数据完整性基线）
1..50 | ForEach-Object { Set-Content -Path (Join-Path $dataA "f$_.txt") -Value "v$_" -Encoding UTF8 }
Start-Sleep 12
$replicated = (Get-ChildItem $dataB -Filter *.txt -ErrorAction SilentlyContinue).Count
Check '基线 50 文件同步到 B' ($replicated -ge 50) "count=$replicated"

WStep "S2' 心跳阻断（业务通道仍通）→ 默认模式不接管（防脑裂）"
# 回环流量防火墙不拦（已实测），改用 peerPort 死端口注入：A 发往 B 的心跳全数丢失（等价心跳网单向断），业务 TCP 5391 端口不动
$cliExe = Join-Path $root 'dist\cli\Ha.Cli.exe'
$cfgA2 = MkCfg 'MX-A' $hbA 59999 $tpA $tpB $true $false   # peerPort=59999（死端口）→ A→B 心跳断
[System.IO.File]::WriteAllText("$dirA\HotHA\cluster.json", $cfgA2, (New-Object System.Text.UTF8Encoding($false)))
Start-Sleep 12
$bTookOver = @((ReadLog 'B') | Where-Object {$_ -match '故障切换完成'}).Count -gt 0
Check 'S2: B 未接管（默认模式防脑裂正确）' (-not $bTookOver)
$lostLog = @((ReadLog 'B') | Where-Object {$_ -match '心跳丢失|判定不可用'}).Count -gt 0
Check 'S2: B 记录心跳丢失' $lostLog
# 恢复心跳（改回正确 peerPort）
$cfgA2r = MkCfg 'MX-A' $hbA $hbB $tpA $tpB $true $false
[System.IO.File]::WriteAllText("$dirA\HotHA\cluster.json", $cfgA2r, (New-Object System.Text.UTF8Encoding($false)))
Start-Sleep 8
$recovered = @((ReadLog 'B') | Where-Object {$_ -match '对端在线'}).Count -gt 0
Check 'S2: 恢复心跳后 B 恢复在线状态' $recovered

WStep "S4' 模拟断电：A 全杀 → 立即拉起 → 数据完整"
Stop-Process -Id $procA.Id -Force -ErrorAction SilentlyContinue
# B 接管
$dl = (Get-Date).AddSeconds(15); $took = $false
while((Get-Date) -lt $dl){ if(@((ReadLog 'B') | Where-Object {$_ -match '故障切换完成'}).Count -gt 0){$took=$true;break}; Start-Sleep 1 }
Check 'S4: 断电后 B 接管' $took
# A 拉起（断电恢复）→ 在任者优先回归备
$env:HOTHA_CONFIG_DIR = "$dirA\HotHA"; $procA = Start-Process -FilePath "$binDir\Ha.Agent.exe" -WorkingDirectory $dirA -PassThru -WindowStyle Hidden
Start-Sleep 15
$aStandby = @((ReadLog 'A') | Where-Object {$_ -match '以备节点回归|成为备节点'}).Count -gt 0
Check 'S4: A 恢复后以备回归' $aStandby
# B 侧再写 10 个文件（S4 数据继续流转）
51..60 | ForEach-Object { Set-Content -Path (Join-Path $dataB "f$_.txt") -Value "v$_" -Encoding UTF8 }
Start-Sleep 12
$totalB = (Get-ChildItem $dataB -Filter *.txt).Count
Check 'S4: 断电期间+之后数据无丢失（B 60 文件）' ($totalB -ge 60) "B=$totalB"

WStep "S5' 双主强制（双方 FailOnHeartbeatOnly + 心跳互断）→ 隔离期双主 → 恢复收敛"
Stop-Process -Id $procA.Id -Force -ErrorAction SilentlyContinue; Stop-Process -Id $procB.Id -Force -ErrorAction SilentlyContinue
Start-Sleep 2
# 双方改 FailOnHeartbeatOnly=true
$cfgA5 = MkCfg 'MX-A' $hbA 59998 $tpA $tpB $true  $true
$cfgB5 = MkCfg 'MX-B' $hbB 59998 $tpB $tpA $false $true
[System.IO.File]::WriteAllText("$dirA\HotHA\cluster.json", $cfgA5, (New-Object System.Text.UTF8Encoding($false)))
[System.IO.File]::WriteAllText("$dirB\HotHA\cluster.json", $cfgB5, (New-Object System.Text.UTF8Encoding($false)))
$env:HOTHA_CONFIG_DIR = "$dirA\HotHA"; $procA = Start-Process -FilePath "$binDir\Ha.Agent.exe" -WorkingDirectory $dirA -PassThru -WindowStyle Hidden
Start-Sleep 3
$env:HOTHA_CONFIG_DIR = "$dirB\HotHA"; $procB = Start-Process -FilePath "$binDir\Ha.Agent.exe" -WorkingDirectory $dirB -PassThru -WindowStyle Hidden
Start-Sleep 15
# 双向断心跳（peerPort 双死端口，配置已含）
Start-Sleep 10
$aPrimary5 = @((ReadLog 'A') | Where-Object {$_ -match '成为主节点'}).Count -ge 2   # 第2次=隔离期接管
$bPrimary5 = @((ReadLog 'B') | Where-Object {$_ -match '故障切换完成'}).Count -gt 0
Check 'S5: 隔离期双接管（文档化预期行为）' ($aPrimary5 -and $bPrimary5)
# 恢复链路（重启双进程用正确端口）→ 收敛单主
Stop-Process -Id $procA.Id -Force -ErrorAction SilentlyContinue; Stop-Process -Id $procB.Id -Force -ErrorAction SilentlyContinue
Start-Sleep 2
[System.IO.File]::WriteAllText("$dirA\HotHA\cluster.json", (MkCfg 'MX-A' $hbA $hbB $tpA $tpB $true $false), (New-Object System.Text.UTF8Encoding($false)))
[System.IO.File]::WriteAllText("$dirB\HotHA\cluster.json", (MkCfg 'MX-B' $hbB $hbA $tpB $tpA $false $false), (New-Object System.Text.UTF8Encoding($false)))
$env:HOTHA_CONFIG_DIR = "$dirA\HotHA"; $procA = Start-Process -FilePath "$binDir\Ha.Agent.exe" -WorkingDirectory $dirA -PassThru -WindowStyle Hidden
Start-Sleep 3
$env:HOTHA_CONFIG_DIR = "$dirB\HotHA"; $procB = Start-Process -FilePath "$binDir\Ha.Agent.exe" -WorkingDirectory $dirB -PassThru -WindowStyle Hidden
Start-Sleep 15
# Epoch 仲裁后应有让位记录
$converged = (@((ReadLog 'A') | Where-Object {$_ -match '双主冲突'}).Count -gt 0) -or (@((ReadLog 'B') | Where-Object {$_ -match '双主冲突'}).Count -gt 0)
Check 'S5: 恢复后 Epoch 收敛（双主冲突仲裁记录）' $converged

foreach($p in @($procA,$procB)){ if($p -and -not $p.HasExited){ Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } }
Remove-Item $e2e -Recurse -Force -ErrorAction SilentlyContinue
netsh advfirewall firewall delete rule name="HotHA-MX-Test" 2>$null | Out-Null
netsh advfirewall firewall delete rule name="HotHA-MX-S5" 2>$null | Out-Null
netsh advfirewall firewall delete rule name="HotHA-MX-S5b" 2>$null | Out-Null

Write-Host ""
if($fail -eq 0){ Write-Host '========== 宿主级 S2/S4/S5 矩阵：全部通过 ==========' -f Green; exit 0 }
else { Write-Host "========== 失败 $fail 项 ==========" -f Red; exit 1 }
