# HotHA 宿主级故障注入矩阵（S2/S4/S5 等价注入版）
# 单机双进程模拟双机——与 e2e-test.ps1 同构但注入方式对齐任务书 S2/S4/S5 场景：
#   S2' 心跳链路阻断（业务通道仍通）：A 重启为 peerPort=死端口（A→B 心跳单向丢），A 业务 TCP 传输端口仍通
#       → 默认模式（无见证 + 对端 IP ping 通）应不接管（防脑裂），且判死/恢复均有日志留痕
#   S4' 模拟断电（进程树全灭+立即拉起）：注入用 failHB=true 等价——真实断电=心跳+IP+业务全失联，
#       单机拓扑 127.0.0.1 恒 ping 通无法复现「IP 失联」，防脑裂的「对端彻底死亡」前提由模式显式声明
#       → Stop-Process 全杀 → 重启进程 → 数据（文件同步落盘）完整 + 角色反转后反向同步
#   S5' 双主强制：双方 FailOnHeartbeatOnly=true + 双方心跳端口互断 → 双方都接管（文档化预期）
#       → 恢复链路（重启回正确端口）后启动协商收敛单主（B 让位回备）
# 用法：powershell -ExecutionPolicy Bypass -File build\e2e\e2e-matrix-s245.ps1 [-Keep]（保留临时目录便于排查） [-Force]（-Force：本机装有真实 HotHA 产品/配置时仍然运行，默认拒跑）
param([switch]$Keep, [switch]$Force)
$ErrorActionPreference = 'Continue'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
. (Join-Path (Split-Path $PSScriptRoot -Parent) 'host-guard.ps1')   # 宿主机保护：本机装有真实 HotHA 产品/配置时默认拒跑（-Force 才继续）
Assert-HotHaE2EHost -Force:$Force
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
    # 文件任务按节点视角镜像（与 e2e-files-test 一致）：A 端 source=dataA/target=dataB，
    # B 端 source=dataB/target=dataA——升主后 B 才会把 dataB 的新文件推向 dataA（方向反转）
    $src = if($prefer){$dataA}else{$dataB}; $dst = if($prefer){$dataB}else{$dataA}
    @{
        version = 1; name = 'matrix-e2e'; preferPrimary = $prefer
        self = @{ name = $name; peerAddress = '127.0.0.1'; localAddress = '127.0.0.1' }
        peer = @{ name = if($prefer){'MX-B'}else{'MX-A'}; peerAddress = '127.0.0.1' }
        heartbeat = @{ intervalMs = 500; deadThreshold = 4; port = $selfPort; peerPort = $peerPort; witnessAddress = $null; failOnHeartbeatOnly = $failHB }
        vip = @{ ip = '203.0.113.55'; prefixLength = 24; adapterName = $null; gratuitousArpCount = 3 }
        failback = @{ policy = 'Manual' }
        guardedServices = @()
        syncJobs = @(@{ id = 'mx-files'; kind = 2; name = '附件目录'; enabled = $true; settings = @{ sourceDir = $src; targetDir = $dst; exclude = '' }; waitForCatchUpOnFailover = $false })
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
# 回环流量防火墙不拦（已实测），改用 peerPort 死端口注入：A 重启为心跳发往 59999（无监听），
# A→B 心跳单向全丢（等价心跳网断）；A 的业务 TCP 传输端口重启后仍通。注入前快照计数，窗口内增量即注入效果
$tookOverBefore = @((ReadLog 'B') | Where-Object {$_ -match '故障切换完成'}).Count
$lostBefore = @((ReadLog 'B') | Where-Object {$_ -match '心跳丢失|判定不可用'}).Count
Stop-Process -Id $procA.Id -Force -ErrorAction SilentlyContinue
Start-Sleep 2
[System.IO.File]::WriteAllText("$dirA\HotHA\cluster.json", (MkCfg 'MX-A' $hbA 59999 $tpA $tpB $true $false), (New-Object System.Text.UTF8Encoding($false)))
$env:HOTHA_CONFIG_DIR = "$dirA\HotHA"; $procA = Start-Process -FilePath "$binDir\Ha.Agent.exe" -WorkingDirectory $dirA -PassThru -WindowStyle Hidden
Start-Sleep 12
$bTookOver = @((ReadLog 'B') | Where-Object {$_ -match '故障切换完成'}).Count -gt $tookOverBefore
Check 'S2: B 未接管（默认模式防脑裂正确）' (-not $bTookOver)
$lostLog = @((ReadLog 'B') | Where-Object {$_ -match '心跳丢失|判定不可用'}).Count -gt $lostBefore
Check 'S2: B 记录心跳丢失' $lostLog
# 恢复心跳（A 重启回正确 peerPort）→ B 观测对端重新在线（判死告警有对应恢复留痕）
$recoveredBefore = @((ReadLog 'B') | Where-Object {$_ -match '心跳恢复'}).Count
Stop-Process -Id $procA.Id -Force -ErrorAction SilentlyContinue
Start-Sleep 2
[System.IO.File]::WriteAllText("$dirA\HotHA\cluster.json", (MkCfg 'MX-A' $hbA $hbB $tpA $tpB $true $false), (New-Object System.Text.UTF8Encoding($false)))
$env:HOTHA_CONFIG_DIR = "$dirA\HotHA"; $procA = Start-Process -FilePath "$binDir\Ha.Agent.exe" -WorkingDirectory $dirA -PassThru -WindowStyle Hidden
Start-Sleep 8
$recovered = @((ReadLog 'B') | Where-Object {$_ -match '心跳恢复'}).Count -gt $recoveredBefore
Check 'S2: 恢复心跳后 B 观测对端重新在线' $recovered

WStep "S4' 模拟断电：A 全杀 → 立即拉起 → 数据完整（failHB 等价注入）"
# 真实断电=心跳+IP+业务全失联；单机 127.0.0.1 恒 ping 通复现不了「IP 失联」（默认模式会正确地拒绝接管），
# 故本段重启双进程切换到 failHB=true（心跳超时即切换）——防脑裂的「对端彻底死亡」前提由模式显式声明
Stop-Process -Id $procA.Id -Force -ErrorAction SilentlyContinue; Stop-Process -Id $procB.Id -Force -ErrorAction SilentlyContinue
Start-Sleep 2
[System.IO.File]::WriteAllText("$dirA\HotHA\cluster.json", (MkCfg 'MX-A' $hbA $hbB $tpA $tpB $true  $true), (New-Object System.Text.UTF8Encoding($false)))
[System.IO.File]::WriteAllText("$dirB\HotHA\cluster.json", (MkCfg 'MX-B' $hbB $hbA $tpB $tpA $false $true), (New-Object System.Text.UTF8Encoding($false)))
$env:HOTHA_CONFIG_DIR = "$dirA\HotHA"; $procA = Start-Process -FilePath "$binDir\Ha.Agent.exe" -WorkingDirectory $dirA -PassThru -WindowStyle Hidden
Start-Sleep 3
$env:HOTHA_CONFIG_DIR = "$dirB\HotHA"; $procB = Start-Process -FilePath "$binDir\Ha.Agent.exe" -WorkingDirectory $dirB -PassThru -WindowStyle Hidden
Start-Sleep 10
# A 断电（进程全灭）
$tookOverS4Before = @((ReadLog 'B') | Where-Object {$_ -match '故障切换完成'}).Count
Stop-Process -Id $procA.Id -Force -ErrorAction SilentlyContinue
$dl = (Get-Date).AddSeconds(15); $took = $false
while((Get-Date) -lt $dl){ if(@((ReadLog 'B') | Where-Object {$_ -match '故障切换完成'}).Count -gt $tookOverS4Before){$took=$true;break}; Start-Sleep 1 }
Check 'S4: 断电后 B 接管' $took
# A 拉起（断电恢复）→ 在任者优先回归备
$env:HOTHA_CONFIG_DIR = "$dirA\HotHA"; $procA = Start-Process -FilePath "$binDir\Ha.Agent.exe" -WorkingDirectory $dirA -PassThru -WindowStyle Hidden
Start-Sleep 15
$aStandby = @((ReadLog 'A') | Where-Object {$_ -match '以备节点回归|成为备节点'}).Count -gt 0
Check 'S4: A 恢复后以备回归' $aStandby
# B 侧再写 10 个文件（B 已升主，同步方向应反转为 B→A；断电期间+之后数据无丢失）
51..60 | ForEach-Object { Set-Content -Path (Join-Path $dataB "f$_.txt") -Value "v$_" -Encoding UTF8 }
Start-Sleep 15
$totalB = (Get-ChildItem $dataB -Filter *.txt).Count
Check 'S4: 断电期间+之后数据无丢失（B 60 文件）' ($totalB -ge 60) "B=$totalB"
$totalA = (Get-ChildItem $dataA -Filter *.txt -ErrorAction SilentlyContinue).Count
Check 'S4: 角色反转后反向同步（A 收到 60 文件）' ($totalA -ge 60) "A=$totalA"

WStep "S5' 双主强制（双方 FailOnHeartbeatOnly + 心跳互断）→ 隔离期双主 → 恢复收敛单主"
Stop-Process -Id $procA.Id -Force -ErrorAction SilentlyContinue; Stop-Process -Id $procB.Id -Force -ErrorAction SilentlyContinue
Start-Sleep 2
# 双方 peerPort 指向死端口 59998（互断）+ FailOnHeartbeatOnly=true → 隔离期各自接管（文档化预期）
[System.IO.File]::WriteAllText("$dirA\HotHA\cluster.json", (MkCfg 'MX-A' $hbA 59998 $tpA $tpB $true  $true), (New-Object System.Text.UTF8Encoding($false)))
[System.IO.File]::WriteAllText("$dirB\HotHA\cluster.json", (MkCfg 'MX-B' $hbB 59998 $tpB $tpA $false $true), (New-Object System.Text.UTF8Encoding($false)))
$aTookBefore = @((ReadLog 'A') | Where-Object {$_ -match '成为主节点'}).Count
$bTookBefore = @((ReadLog 'B') | Where-Object {$_ -match '故障切换完成'}).Count
$env:HOTHA_CONFIG_DIR = "$dirA\HotHA"; $procA = Start-Process -FilePath "$binDir\Ha.Agent.exe" -WorkingDirectory $dirA -PassThru -WindowStyle Hidden
Start-Sleep 3
$env:HOTHA_CONFIG_DIR = "$dirB\HotHA"; $procB = Start-Process -FilePath "$binDir\Ha.Agent.exe" -WorkingDirectory $dirB -PassThru -WindowStyle Hidden
Start-Sleep 25   # 12s 协商窗 + 判死 + 接管
# 断言口径：A（prefer=true）盲启动走「单机模式成为主节点」（BecomePrimaryAsync）；
# B（prefer=false）盲启动先待命，再由 failHB 判死走 TakeoverAsync（记「故障切换完成」）
$aPrimary5 = @((ReadLog 'A') | Where-Object {$_ -match '成为主节点'}).Count -gt $aTookBefore
$bPrimary5 = @((ReadLog 'B') | Where-Object {$_ -match '故障切换完成'}).Count -gt $bTookBefore
Check 'S5: 隔离期双接管（文档化预期行为）' ($aPrimary5 -and $bPrimary5)
# 恢复链路（重启双进程回正确端口）→ 启动协商收敛单主：A 当选、B 让位回备（对端已是主，在任者优先）
Stop-Process -Id $procA.Id -Force -ErrorAction SilentlyContinue; Stop-Process -Id $procB.Id -Force -ErrorAction SilentlyContinue
Start-Sleep 2
[System.IO.File]::WriteAllText("$dirA\HotHA\cluster.json", (MkCfg 'MX-A' $hbA $hbB $tpA $tpB $true $false), (New-Object System.Text.UTF8Encoding($false)))
[System.IO.File]::WriteAllText("$dirB\HotHA\cluster.json", (MkCfg 'MX-B' $hbB $hbA $tpB $tpA $false $false), (New-Object System.Text.UTF8Encoding($false)))
$aPrimBefore = @((ReadLog 'A') | Where-Object {$_ -match '成为主节点'}).Count
$bYieldBefore = @((ReadLog 'B') | Where-Object {$_ -match '以备节点回归|成为备节点'}).Count
$env:HOTHA_CONFIG_DIR = "$dirA\HotHA"; $procA = Start-Process -FilePath "$binDir\Ha.Agent.exe" -WorkingDirectory $dirA -PassThru -WindowStyle Hidden
Start-Sleep 3
$env:HOTHA_CONFIG_DIR = "$dirB\HotHA"; $procB = Start-Process -FilePath "$binDir\Ha.Agent.exe" -WorkingDirectory $dirB -PassThru -WindowStyle Hidden
Start-Sleep 15
$aFinal = @((ReadLog 'A') | Where-Object {$_ -match '成为主节点'}).Count -gt $aPrimBefore
$bYield = @((ReadLog 'B') | Where-Object {$_ -match '以备节点回归|成为备节点'}).Count -gt $bYieldBefore
Check 'S5: 恢复后收敛单主（A 主 B 备）' ($aFinal -and $bYield)

foreach($p in @($procA,$procB)){ if($p -and -not $p.HasExited){ Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } }
if($Keep){ Write-Host "保留临时目录：$e2e" -f Yellow } else { Remove-Item $e2e -Recurse -Force -ErrorAction SilentlyContinue }
netsh advfirewall firewall delete rule name="HotHA-MX-Test" 2>$null | Out-Null
netsh advfirewall firewall delete rule name="HotHA-MX-S5" 2>$null | Out-Null
netsh advfirewall firewall delete rule name="HotHA-MX-S5b" 2>$null | Out-Null

Write-Host ""
if($fail -eq 0){ Write-Host '========== 宿主级 S2/S4/S5 矩阵：全部通过 ==========' -f Green; exit 0 }
else { Write-Host "========== 失败 $fail 项 ==========" -f Red; exit 1 }
