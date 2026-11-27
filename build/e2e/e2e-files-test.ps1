# HotHA E2E 文件同步方向翻转验证（专抓 P0 断链②）
# 场景：A 主写文件 → 同步到 B → 杀 A → B 接管 → B 写新文件（验证 B 侧以主角色推送——断链②修复前 B 永不推送）
# 本机单机双进程模拟（心跳端口隔离）；文件任务指向各自隔离目录
# 用法：powershell -ExecutionPolicy Bypass -File build\e2e\e2e-files-test.ps1 [-Force]（-Force：本机装有真实 HotHA 产品/配置时仍然运行，默认拒跑）

param([switch]$Force)
$ErrorActionPreference = 'Continue'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
. (Join-Path (Split-Path $PSScriptRoot -Parent) 'host-guard.ps1')   # 宿主机保护：本机装有真实 HotHA 产品/配置时默认拒跑（-Force 才继续）
Assert-HotHaE2EHost -Force:$Force
$binDir = Join-Path $root 'dist\agent'
if (-not (Test-Path "$binDir\Ha.Agent.exe")) { $binDir = Join-Path $root 'src\Ha.Agent\bin\Debug\net10.0' }
$e2e = Join-Path $env:TEMP ("hotha-files-" + [guid]::NewGuid().ToString('N').Substring(0,8))
$dirA = Join-Path $e2e 'A'; $dirB = Join-Path $e2e 'B'
$dataA = Join-Path $e2e 'dataA'; $dataB = Join-Path $e2e 'dataB'
New-Item -ItemType Directory -Force -Path "$dirA\HotHA","$dirB\HotHA",$dataA,$dataB | Out-Null

$fail = 0
function Check($n,$ok,$d=''){ if($ok){Write-Host "[PASS] $n" -f Green}else{Write-Host "[FAIL] $n $d" -f Red;$script:fail++} }
function WStep($m){ Write-Host "`n=== $m ===" -f Cyan }

# 双 Agent：A 主（failOnHeartbeatOnly=true 保证杀 A 后 B 接管），心跳 0.5s×4
$hbPortA = 26400; $hbPortB = 26401; $tpA = 26410; $tpB = 26411
$mk = {
    param($name,$selfPort,$peerPort,$tp,$peerTp,$prefer,$src,$dst)
    @{
        version = 1; name = 'files-e2e'; preferPrimary = $prefer
        self = @{ name = $name; peerAddress = '127.0.0.1'; localAddress = '127.0.0.1' }
        peer = @{ name = if($prefer){'FILES-B'}else{'FILES-A'}; peerAddress = '127.0.0.1' }
        heartbeat = @{ intervalMs = 500; deadThreshold = 4; port = $selfPort; peerPort = $peerPort; witnessAddress = $null; failOnHeartbeatOnly = $true }
        vip = @{ ip = '203.0.113.88'; prefixLength = 24; adapterName = $null; gratuitousArpCount = 3 }
        guardedServices = @()
        syncJobs = @(@{ id = 'job-files-1'; kind = 2; name = '附件目录'; enabled = $true; settings = @{ sourceDir = $src; targetDir = $dst; exclude = '' }; waitForCatchUpOnFailover = $false })
        transferPort = $tp; peerTransferPort = $peerTp
    } | ConvertTo-Json -Depth 6
}
$cfgA = & $mk 'FILES-A' $hbPortA $hbPortB $tpA $tpB $true  $dataA $dataB
$cfgB = & $mk 'FILES-B' $hbPortB $hbPortA $tpB $tpA $false $dataB $dataA
[System.IO.File]::WriteAllText("$dirA\HotHA\cluster.json", $cfgA, (New-Object System.Text.UTF8Encoding($false)))
[System.IO.File]::WriteAllText("$dirB\HotHA\cluster.json", $cfgB, (New-Object System.Text.UTF8Encoding($false)))
# 注意 kind=3 是 PostgreSql！Files 是 2 —— 修正

[System.IO.File]::WriteAllText("$dirA\HotHA\cluster.json", $cfgA, (New-Object System.Text.UTF8Encoding($false)))
[System.IO.File]::WriteAllText("$dirB\HotHA\cluster.json", $cfgB, (New-Object System.Text.UTF8Encoding($false)))

$today = Get-Date -Format 'yyyyMMdd'
function ReadLog($which){ $f = Join-Path $e2e "$which\HotHA\logs\hotha-$today.log"; if(Test-Path $f){ Get-Content $f -Encoding UTF8 } else { @() } }

$env:HOTHA_TOKEN = 'e2e-files-token'
WStep '启动 A（主）'
$env:HOTHA_CONFIG_DIR = "$dirA\HotHA"
$procA = Start-Process -FilePath "$binDir\Ha.Agent.exe" -WorkingDirectory $dirA -PassThru -WindowStyle Hidden
Start-Sleep 3
WStep '启动 B（备）'
$env:HOTHA_CONFIG_DIR = "$dirB\HotHA"
$procB = Start-Process -FilePath "$binDir\Ha.Agent.exe" -WorkingDirectory $dirB -PassThru -WindowStyle Hidden

WStep '等待协商与任务构建（30s）'
$deadline = (Get-Date).AddSeconds(30)
$neg = $false
while((Get-Date) -lt $deadline){
    Start-Sleep 1
    if($procA.HasExited -or $procB.HasExited){ break }
    $la = ReadLog 'A'; $lb = ReadLog 'B'
    $aP = @($la | Where-Object { $_ -match '成为主节点' }).Count -gt 0
    $bS = @($lb | Where-Object { $_ -match '成为备节点' }).Count -gt 0
    if($aP -and $bS){ $neg = $true; break }
}
Check '协商 A=主 B=备' $neg

# 等文件任务构建（Rebuild:Primary 日志）
$deadline = (Get-Date).AddSeconds(25)
$built = $false
while((Get-Date) -lt $deadline){
    Start-Sleep 1
    $la = ReadLog 'A'
    if(@($la | Where-Object { $_ -match '已启动（角色 Primary）|构建完成' }).Count -gt 0){ $built = $true; break }
}
Check 'A 侧文件任务构建启动（断链①修复）' $built

WStep '阶段1：A 主写文件 → 传播到 B'
'a-side-file-1','a-side-file-2' | ForEach-Object { Set-Content -Path (Join-Path $dataA $_) -Value "content-$_" -Encoding UTF8 }
$deadline = (Get-Date).AddSeconds(25); $prop1 = $false
while((Get-Date) -lt $deadline){
    Start-Sleep 1
    $ok1 = Test-Path (Join-Path $dataB 'a-side-file-1')
    $ok2 = Test-Path (Join-Path $dataB 'a-side-file-2')
    if($ok1 -and $ok2){ $prop1 = $true; break }
}
Check 'A→B 文件传播' $prop1

WStep '杀 A（模拟宕机）'
Stop-Process -Id $procA.Id -Force -ErrorAction SilentlyContinue

WStep '等待 B 接管'
$deadline = (Get-Date).AddSeconds(20); $took = $false
while((Get-Date) -lt $deadline){
    Start-Sleep 1
    $lb = ReadLog 'B'
    if(@($lb | Where-Object { $_ -match '故障切换完成' }).Count -gt 0){ $took = $true; break }
}
Check 'B 接管（VIP/引擎）' $took

# 等 B 侧任务以 Primary 重启（断链②修复点：PromoteAll → StartAsync(Primary)）
Start-Sleep 6
WStep '阶段2：A 以备角色复活（接收方）→ B 主写新文件 → 推到 A（方向翻转）'
$env:HOTHA_CONFIG_DIR = "$dirA\HotHA"
$procA = Start-Process -FilePath "$binDir\Ha.Agent.exe" -WorkingDirectory $dirA -PassThru -WindowStyle Hidden
Start-Sleep 16   # A 回归协商（10s 观察窗 + 2s 样本 + 决策余量）
$aRole = ReadLog 'A' | Select-String '成为备节点' | Select-Object -Last 1
Check 'A 复活后让位为备（回切防倒退）' ($null -ne $aRole)
Set-Content -Path (Join-Path $dataB 'b-side-file-after-takeover') -Value 'from-new-primary' -Encoding UTF8
$deadline = (Get-Date).AddSeconds(30); $prop2 = $false
while((Get-Date) -lt $deadline){
    Start-Sleep 1
    if(Test-Path (Join-Path $dataA 'b-side-file-after-takeover')){ $prop2 = $true; break }
}
Check 'B→A 方向翻转传播（断链②修复）' $prop2
if(-not $prop2){
    Write-Host 'B 日志尾部（诊断）：' -f Yellow
    ReadLog 'B' | Select-Object -Last 12 | ForEach-Object { Write-Host "  $_" }
}

if($procB -and -not $procB.HasExited){ Stop-Process -Id $procB.Id -Force -ErrorAction SilentlyContinue }
if($procA -and -not $procA.HasExited){ Stop-Process -Id $procA.Id -Force -ErrorAction SilentlyContinue }
# Remove-Item $e2e -Recurse -Force -ErrorAction SilentlyContinue  # 诊断期保留现场

Write-Host ""
if($fail -eq 0){ Write-Host '========== E2E 文件方向翻转：全部通过 ==========' -f Green; exit 0 }
else { Write-Host "========== 失败 $fail 项 ==========" -f Red; exit 1 }
