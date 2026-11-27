# HotHA 网络故障场景矩阵（补位三场景）
# 单机双进程模拟双机（与 e2e-matrix-s245.ps1 同构），覆盖既有矩阵缺位的三个网络场景：
#   N1 断单心跳线（双链路冗余）：A 主链路对端端口=死端口（单向全丢），附加链路（127.0.0.2↔127.0.0.3）仍通
#       → 协商与判活经链路②正常完成，不误判、不切换（双私有网语义）
#   N2 断数据链路不切换：A→B 传输端口指向死端口（心跳正常、数据断）
#       → 不切换（心跳在就不切）；断链期间的写入在恢复后差异补同步
#   N3 见证可达但对端 IP 可达（备机侧网络部分故障）：心跳单向丢 + 见证 127.0.0.2 可达 +
#       对端 IP 127.0.0.1 可达（单机拓扑天然成立）→ 三条件缺一 → 不接管
# 用法：powershell -ExecutionPolicy Bypass -File build\e2e\e2e-net-matrix.ps1 [-Keep] [-Force]（-Force：本机装有真实 HotHA 产品/配置时仍然运行，默认拒跑）
param([switch]$Keep, [switch]$Force)
$ErrorActionPreference = 'Continue'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
. (Join-Path (Split-Path $PSScriptRoot -Parent) 'host-guard.ps1')   # 宿主机保护：本机装有真实 HotHA 产品/配置时默认拒跑（-Force 才继续）
Assert-HotHaE2EHost -Force:$Force
$binDir = Join-Path $root 'dist\agent'
if (-not (Test-Path "$binDir\Ha.Agent.exe")) { Write-Host "[FAIL] 未找到 $binDir\Ha.Agent.exe（先 build\publish-all.cmd）" -f Red; exit 1 }
$e2e = Join-Path $env:TEMP ("hotha-netmx-" + [guid]::NewGuid().ToString('N').Substring(0,8))
$dirA = Join-Path $e2e 'A'; $dirB = Join-Path $e2e 'B'
$dataA = Join-Path $e2e 'dataA'; $dataB = Join-Path $e2e 'dataB'
New-Item -ItemType Directory -Force -Path "$dirA\HotHA","$dirB\HotHA",$dataA,$dataB | Out-Null

$fail = 0
function Check($n,$ok,$d=''){ if($ok){Write-Host "[PASS] $n" -f Green}else{Write-Host "[FAIL] $n $d" -f Red;$script:fail++} }
function WStep($m){ Write-Host "`n=== $m ===" -f Cyan }
$today = Get-Date -Format 'yyyyMMdd'
function ReadLog($w){ $f = Join-Path $e2e "$w\HotHA\logs\hotha-$today.log"; if(Test-Path $f){ Get-Content $f -Encoding UTF8 } else { @() } }
function StartNode($which){
    $env:HOTHA_CONFIG_DIR = Join-Path $e2e "$which\HotHA"
    Start-Process -FilePath "$binDir\Ha.Agent.exe" -WorkingDirectory (Join-Path $e2e $which) -PassThru -WindowStyle Hidden
}
function StopNode($p){ if($p){ Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } }
function WriteCfg($which,$json){ [System.IO.File]::WriteAllText((Join-Path $e2e "$which\HotHA\cluster.json"), $json, (New-Object System.Text.UTF8Encoding($false))) }

# 文件任务按节点视角镜像（A: src=dataA/dst=dataB；B 相反）——升主后 B 才会把 dataB 推向 dataA
function MkCfg($name,$selfName,$peerName,$prefer,$hbPort,$hbPeerPort,$tpPort,$tpPeerPort,$linkLocal,$linkPeer,$witness){
    $src = if($prefer){$dataA}else{$dataB}; $dst = if($prefer){$dataB}else{$dataA}
    $links = @()
    if($linkLocal){ $links = @(@{ localAddress = $linkLocal; peerAddress = $linkPeer; port = 26822 }) }
    @{
        version = 1; name = 'netmx-e2e'; preferPrimary = $prefer
        self = @{ name = $selfName; peerAddress = '127.0.0.1'; localAddress = '127.0.0.1' }
        peer = @{ name = $peerName; peerAddress = '127.0.0.1' }
        heartbeat = @{ intervalMs = 500; deadThreshold = 4; port = $hbPort; peerPort = $hbPeerPort;
                       witnessAddress = $witness; failOnHeartbeatOnly = $false;
                       extraLinks = $links }
        vip = @{ ip = '203.0.113.61'; prefixLength = 24; adapterName = $null; gratuitousArpCount = 3 }
        failback = @{ policy = 'Manual' }
        guardedServices = @()
        syncJobs = @(@{ id = 'net-files'; kind = 2; name = '附件目录'; enabled = $true; settings = @{ sourceDir = $src; targetDir = $dst; exclude = '' }; waitForCatchUpOnFailover = $false })
        transferPort = $tpPort; peerTransferPort = $tpPeerPort
    } | ConvertTo-Json -Depth 6
}

$hbA = 26800; $hbB = 26801; $tpA = 26810; $tpB = 26811
$env:HOTHA_TOKEN = 'netmx-e2e'
$procA = $null; $procB = $null
try {
    # ============ N1 断单心跳线（双链路冗余不误判） ============
    WStep 'N1: A 主链路断（死端口）+ 附加链路 127.0.0.2↔127.0.0.3 通 → 不误判不切换'
    WriteCfg 'A' (MkCfg 'A' 'NX-A' 'NX-B' $true  $hbA 59999 $tpA $tpB '127.0.0.2' '127.0.0.3' $null)
    WriteCfg 'B' (MkCfg 'B' 'NX-B' 'NX-A' $false $hbB $hbA   $tpB $tpA '127.0.0.3' '127.0.0.2' $null)
    $procB = StartNode 'B'; Start-Sleep 2; $procA = StartNode 'A'
    Start-Sleep 18
    $aPrimary = @((ReadLog 'A') | Where-Object {$_ -match '成为主节点'}).Count -gt 0
    $bStandby = @((ReadLog 'B') | Where-Object {$_ -match '成为备节点'}).Count -gt 0
    Check 'N1: 协商成功 A=主 B=备（经附加链路互见）' ($aPrimary -and $bStandby)
    Check 'N1: A 日志含附加链路启动' (@((ReadLog 'A') | Where-Object {$_ -match '附加心跳链路已启动'}).Count -gt 0)
    Check 'N1: 未发生故障切换' (@((ReadLog 'B') | Where-Object {$_ -match '故障切换完成'}).Count -eq 0)
    StopNode $procA; StopNode $procB; Start-Sleep 2

    # ============ N2 断数据链路不切换 + 差异补同步 ============
    WStep 'N2: 数据链路断（传输指向死端口，心跳正常）→ 不切换；恢复后差异补同步'
    WriteCfg 'A' (MkCfg 'A' 'NX-A' 'NX-B' $true  $hbA $hbB $tpA 59998 $null $null $null)
    WriteCfg 'B' (MkCfg 'B' 'NX-B' 'NX-A' $false $hbB $hbA $tpB $tpA   $null $null $null)
    $procB = StartNode 'B'; Start-Sleep 2; $procA = StartNode 'A'
    Start-Sleep 15
    Check 'N2: 基线 A=主 B=备（心跳正常）' ((@((ReadLog 'A') | Where-Object {$_ -match '成为主节点'}).Count -gt 0) -and (@((ReadLog 'B') | Where-Object {$_ -match '成为备节点'}).Count -gt 0))
    # 断链期间在 A 写 6 个文件（推送必失败，进入重试积压）
    1..6 | ForEach-Object { Set-Content -Path (Join-Path $dataA "n2-$_.txt") -Value "outage-$_" -Encoding UTF8 }
    Start-Sleep 8
    Check 'N2: 心跳正常未切换（B 仍备、无切换日志）' (@((ReadLog 'B') | Where-Object {$_ -match '故障切换完成'}).Count -eq 0)
    $onB = (Get-ChildItem $dataB -Filter 'n2-*.txt' -ErrorAction SilentlyContinue).Count
    Check 'N2: 断链期间文件未到 B（传输确实断）' ($onB -lt 6) "count=$onB"
    # 恢复数据链路（A 重启回正确对端传输端口）→ 差异补同步
    StopNode $procA; Start-Sleep 2
    WriteCfg 'A' (MkCfg 'A' 'NX-A' 'NX-B' $true  $hbA $hbB $tpA $tpB $null $null $null)
    $procA = StartNode 'A'
    $deadline = (Get-Date).AddSeconds(40); $replicated = -1
    while((Get-Date) -lt $deadline -and $replicated -lt 6){ Start-Sleep 3; $replicated = (Get-ChildItem $dataB -Filter 'n2-*.txt' -ErrorAction SilentlyContinue).Count }
    Check 'N2: 恢复后断链期写入全部补同步到 B' ($replicated -ge 6) "count=$replicated"
    StopNode $procA; StopNode $procB; Start-Sleep 2

    # ============ N3 见证可达 + 对端 IP 可达 → 不接管（防脑裂三条件） ============
    WStep 'N3: 心跳单向丢 + 见证 127.0.0.2 可达 + 对端 IP 127.0.0.1 可达 → 三条件缺一不接管'
    WriteCfg 'A' (MkCfg 'A' 'NX-A' 'NX-B' $true  $hbA 59999 $tpA $tpB $null $null $null)
    WriteCfg 'B' (MkCfg 'B' 'NX-B' 'NX-A' $false $hbB $hbA $tpB $tpA $null $null '127.0.0.2')
    $procB = StartNode 'B'; Start-Sleep 2; $procA = StartNode 'A'
    Start-Sleep 25   # 协商窗 + 判死宽限(~12s) + 见证确认窗(3×2s) + 余量
    Check 'N3: B 观测到心跳丢失' (@((ReadLog 'B') | Where-Object {$_ -match '心跳丢失|判定不可用'}).Count -gt 0)
    Check 'N3: B 未接管（对端 IP 仍可达——防脑裂三条件缺一）' (@((ReadLog 'B') | Where-Object {$_ -match '故障切换完成'}).Count -eq 0)
    Check 'N3: B 保持备节点' (@((ReadLog 'B') | Where-Object {$_ -match '成为主节点'}).Count -eq 0)
}
finally {
    StopNode $procA; StopNode $procB
    if ($Keep) { Write-Host "`n保留临时目录: $e2e" -f Yellow } else { Start-Sleep 1; Remove-Item $e2e -Recurse -Force -ErrorAction SilentlyContinue }
}
$summary = if($fail -eq 0){'全部通过'}else{"$fail 项失败"}
$color = if($fail -eq 0){'Green'}else{'Red'}
Write-Host "`n===== 结果: $summary =====" -f $color
exit $(if($fail -eq 0){0}else{1})
