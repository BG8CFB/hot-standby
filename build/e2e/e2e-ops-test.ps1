# HotHA M4 运维能力端到端实测（最终版）：真实 Agent 进程 + CLI rawop（@文件中转）
# 验证：probe.ports / maintenance / pause+resume / diag.collect / job.status
# 用法：powershell -ExecutionPolicy Bypass -File build\e2e\e2e-ops-test.ps1 [-Force]（-Force：本机装有真实 HotHA 产品/配置时仍然运行，默认拒跑）
param([switch]$Force)
$ErrorActionPreference = 'Continue'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
. (Join-Path (Split-Path $PSScriptRoot -Parent) 'host-guard.ps1')   # 宿主机保护：本机装有真实 HotHA 产品/配置时默认拒跑（-Force 才继续）
Assert-HotHaE2EHost -Force:$Force
$binDir = Join-Path $root 'dist\agent'
$cliExe = Join-Path $root 'dist\cli\Ha.Cli.exe'
$e2e = Join-Path $env:TEMP ("hotha-ops-" + [guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -ItemType Directory -Force -Path "$e2e\HotHA" | Out-Null

$fail = 0
function Check($n,$ok,$d=''){ if($ok){Write-Host "[PASS] $n" -f Green}else{Write-Host "[FAIL] $n $d" -f Red;$script:fail++} }
function WStep($m){ Write-Host "`n=== $m ===" -f Cyan }

$hbPort = 26700; $tpPort = 26710
$cfg = @{
    version = 1; name = 'ops-e2e'; preferPrimary = $true
    self = @{ name = 'OPS-A'; peerAddress = '127.0.0.1'; localAddress = '127.0.0.1' }
    peer = @{ name = 'OPS-B'; peerAddress = '127.0.0.1' }
    heartbeat = @{ intervalMs = 500; deadThreshold = 4; port = $hbPort; peerPort = 26701; witnessAddress = $null; failOnHeartbeatOnly = $true }
    vip = @{ ip = '203.0.113.66'; prefixLength = 24; adapterName = $null; gratuitousArpCount = 3 }
    failback = @{ policy = 'Manual'; peerStableSec = 60; resyncGateSec = 60 }
    guardedServices = @(); syncJobs = @()
    transferPort = $tpPort; peerTransferPort = 26711
} | ConvertTo-Json -Depth 6
[System.IO.File]::WriteAllText("$e2e\HotHA\cluster.json", $cfg, (New-Object System.Text.UTF8Encoding($false)))

$env:HOTHA_CONFIG_DIR = "$e2e\HotHA"
$env:HOTHA_TOKEN = 'ops-e2e-token'

function PipeCall([string]$opName, [int]$tail = 0) {
    $j = if ($tail -gt 0) { "{`"op`":`"$opName`",`"tail`":$tail}" } else { "{`"op`":`"$opName`"}" }
    $jf = Join-Path $e2e ("rawop-" + [guid]::NewGuid().ToString('N').Substring(0,6) + ".json")
    [System.IO.File]::WriteAllText($jf, $j, (New-Object System.Text.UTF8Encoding($false)))
    $out = & $cliExe "rawop" "@$jf" 2>&1 | Out-String
    Remove-Item $jf -Force -ErrorAction SilentlyContinue
    return $out
}

WStep '启动 Agent（单机主）'
$proc = Start-Process -FilePath "$binDir\Ha.Agent.exe" -WorkingDirectory $e2e -PassThru -WindowStyle Hidden
Start-Sleep 8

WStep '1) probe.ports'
$r1 = PipeCall 'probe.ports'
Check 'UDP 心跳端口 free（26700 未占用）' ($r1 -match '"proto":\s*"UDP"' -and $r1 -match '"status":\s*"free"') ($r1.Trim().Substring(0,[Math]::Min(150,$r1.Trim().Length)))
Check 'TCP 传输端口 occupied（Agent 自持 26710）+ PID 标识' ($r1 -match 'occupied' -and $r1 -match 'PID') $r1.Trim().Substring(0,[Math]::Min(150,$r1.Trim().Length))

WStep '2) maintenance.on / off'
$r2 = PipeCall 'maintenance.on'
Check '维护模式开启' ($r2 -match '"ok":\s*true') $r2.Trim()
$r2b = PipeCall 'maintenance.off'
Check '维护模式关闭' ($r2b -match '"ok":\s*true') $r2b.Trim()

WStep '3) pause / resume'
$r3 = PipeCall 'pause'
Check '暂停同步（通道 OK）' ($r3 -match '"ok":\s*true') $r3.Trim()
$r3b = PipeCall 'resume'
Check '恢复同步' ($r3b -match '"ok":\s*true') $r3b.Trim()

WStep '4) diag.collect'
$r4 = PipeCall 'diag.collect'
$diagPath = $null
if ($r4 -match '"error":\s*"([^"]+\.zip)"') { $diagPath = $Matches[1] }
Check '诊断包生成 + 路径返回' ($null -ne $diagPath -and (Test-Path $diagPath)) $r4.Trim().Substring(0,[Math]::Min(140,$r4.Trim().Length))
if ($diagPath -and (Test-Path $diagPath)) {
    Check '诊断包非空' ((Get-Item $diagPath).Length -gt 5KB) "size=$((Get-Item $diagPath).Length)"
    $tmpX = Join-Path $e2e 'x'
    Expand-Archive $diagPath $tmpX -Force
    foreach ($f in @('cluster.json','system.txt','env.txt','reason.txt','status.json')) {
        Check "zip 含 $f" (Test-Path (Join-Path $tmpX $f))
    }
}

WStep '5) job.status'
$r5 = PipeCall 'job.status'
Check 'job.status 通道' ($r5 -match '"ok":\s*true') $r5.Trim().Substring(0,[Math]::Min(100,$r5.Trim().Length))

if ($proc -and -not $proc.HasExited) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue }
Remove-Item $e2e -Recurse -Force -ErrorAction SilentlyContinue

Write-Host ""
if ($fail -eq 0) { Write-Host '========== M4 运维能力 E2E：全部通过 ==========' -f Green; exit 0 }
else { Write-Host "========== 失败 $fail 项 ==========" -f Red; exit 1 }
