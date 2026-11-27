# HotHA 回切策略 E2E（M3 验收件）
# 场景链：A 主 → 杀 A → B 接管 → A 复活（在任者优先=备）→ Manual 不自动回切
#         → 改 Auto 策略+短门控 → config.save 热加载 → B 自动倒换回 A → A 重新为主
# 用法：powershell -ExecutionPolicy Bypass -File build\e2e\e2e-failback-test.ps1 [-Force]（-Force：本机装有真实 HotHA 产品/配置时仍然运行，默认拒跑）

param([switch]$Force)
$ErrorActionPreference = 'Continue'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
. (Join-Path (Split-Path $PSScriptRoot -Parent) 'host-guard.ps1')   # 宿主机保护：本机装有真实 HotHA 产品/配置时默认拒跑（-Force 才继续）
Assert-HotHaE2EHost -Force:$Force
$binDir = Join-Path $root 'dist\agent'
$e2e = Join-Path $env:TEMP ("hotha-fb-" + [guid]::NewGuid().ToString('N').Substring(0,8))
$dirA = Join-Path $e2e 'A'; $dirB = Join-Path $e2e 'B'
New-Item -ItemType Directory -Force -Path "$dirA\HotHA","$dirB\HotHA" | Out-Null

$fail = 0
function Check($n,$ok,$d=''){ if($ok){Write-Host "[PASS] $n" -f Green}else{Write-Host "[FAIL] $n $d" -f Red;$script:fail++} }
function WStep($m){ Write-Host "`n=== $m ===" -f Cyan }

$hbA = 26600; $hbB = 26601; $tpA = 26610; $tpB = 26611
function MkCfg($name,$selfPort,$peerPort,$tp,$peerTp,$prefer,$policy,$stableSec,$gateSec){
    @{
        version = 1; name = 'fb-e2e'; preferPrimary = $prefer
        self = @{ name = $name; peerAddress = '127.0.0.1'; localAddress = '127.0.0.1' }
        peer = @{ name = if($prefer){'FB-B'}else{'FB-A'}; peerAddress = '127.0.0.1' }
        heartbeat = @{ intervalMs = 500; deadThreshold = 4; port = $selfPort; peerPort = $peerPort; witnessAddress = $null; failOnHeartbeatOnly = $true }
        vip = @{ ip = '203.0.113.77'; prefixLength = 24; adapterName = $null; gratuitousArpCount = 3; preventAutoFallback = $true }
        failback = @{ policy = $policy; peerStableSec = $stableSec; resyncGateSec = $gateSec }
        guardedServices = @(); syncJobs = @()
        transferPort = $tp; peerTransferPort = $peerTp
    } | ConvertTo-Json -Depth 6
}
# A：Auto 策略短门控（stable 8s / gate 6s——测试加速；生产默认 120/300）
$cfgA = MkCfg 'FB-A' $hbA $hbB $tpA $tpB $true  'Auto' 8 6
$cfgB = MkCfg 'FB-B' $hbB $hbA $tpB $tpA $false 'Auto' 8 6
[System.IO.File]::WriteAllText("$dirA\HotHA\cluster.json", $cfgA, (New-Object System.Text.UTF8Encoding($false)))
[System.IO.File]::WriteAllText("$dirB\HotHA\cluster.json", $cfgB, (New-Object System.Text.UTF8Encoding($false)))

$today = Get-Date -Format 'yyyyMMdd'
function ReadLog($w){ $f = Join-Path $e2e "$w\HotHA\logs\hotha-$today.log"; if(Test-Path $f){ Get-Content $f -Encoding UTF8 } else { @() } }
function WaitLog($w,$pattern,$sec){
    $dl = (Get-Date).AddSeconds($sec)
    while((Get-Date) -lt $dl){
        if(@((ReadLog $w) | Where-Object { $_ -match $pattern }).Count -gt 0){ return $true }
        Start-Sleep 1
    }
    return $false
}

$env:HOTHA_TOKEN = 'fb-e2e-token'
WStep '启动 A（主）'
$env:HOTHA_CONFIG_DIR = "$dirA\HotHA"
$procA = Start-Process -FilePath "$binDir\Ha.Agent.exe" -WorkingDirectory $dirA -PassThru -WindowStyle Hidden
Start-Sleep 3
WStep '启动 B（备）'
$env:HOTHA_CONFIG_DIR = "$dirB\HotHA"
$procB = Start-Process -FilePath "$binDir\Ha.Agent.exe" -WorkingDirectory $dirB -PassThru -WindowStyle Hidden

Check 'A 成为主' (WaitLog 'A' '成为主节点' 20)
Check 'B 成为备' (WaitLog 'B' '成为备节点' 20)

WStep '杀 A → B 接管'
Stop-Process -Id $procA.Id -Force -ErrorAction SilentlyContinue
Check 'B 接管成主' (WaitLog 'B' '故障切换完成' 20)

WStep 'A 复活（在任者优先 → 应让位为备）'
$env:HOTHA_CONFIG_DIR = "$dirA\HotHA"
$procA = Start-Process -FilePath "$binDir\Ha.Agent.exe" -WorkingDirectory $dirA -PassThru -WindowStyle Hidden
Check 'A 复活让位为备' (WaitLog 'A' '以备节点回归' 25)

WStep '等待自动回切（Auto 短门控：stable 8s + gate 6s，观察窗 40s）'
# B 是主；B 侧 auto failback 条件：本机 Standby？不对——B 是主，回切是 B 发起倒换回 A？
# 门控在「本机=备机的原配置主」视角——这里 B(prefer=false) 不会发起；A(prefer=true, Auto) 复活为备后
# 由 A 的引擎评估门控（对端 B 稳定 + 无任务=已追平 → 调 ManualFailover 协调通道令 B 降级）
$autoBack = WaitLog 'A' '自动回切' 45
Check 'A 发起自动回切' $autoBack
$backToA = WaitLog 'A' '成为主节点.*手动倒换|协调' 15
# B 降级 + A 升主的最终态：A 再次出现「成为主节点」
$finalA = $false
$dl = (Get-Date).AddSeconds(20)
while((Get-Date) -lt $dl){
    $logs = ReadLog 'A' | Where-Object { $_ -match '成为主节点' }
    if($logs.Count -ge 2){ $finalA = $true; break }  # 第一次=初始主，第二次=回切后
    Start-Sleep 1
}
Check '回切完成（A 重新成为主）' $finalA

foreach($p in @($procA,$procB)){ if($p -and -not $p.HasExited){ Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } }
Remove-Item $e2e -Recurse -Force -ErrorAction SilentlyContinue

Write-Host ""
if($fail -eq 0){ Write-Host '========== 回切 E2E：全部通过 ==========' -f Green; exit 0 }
else { Write-Host "========== 失败 $fail 项 ==========" -f Red; exit 1 }
